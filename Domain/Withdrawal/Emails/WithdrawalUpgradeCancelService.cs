using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;

namespace Domain.Withdrawal;

// The cut-over tool is only meaningful once the pieces flow is on (legacy
// create is refused then, so no new legacy Pending can appear and the cancel
// returns the reserve to the same pieces). Apply is refused while it is off.
public interface IUpgradeCancelGate
{
  bool Open { get; }
}

public enum UpgradeCancelOutcome
{
  // dry run only: this id would be cancelled on apply
  WouldCancel,
  Cancelled,
  // cancelled earlier by this tool (the notice is retried idempotently)
  AlreadyCancelled,
  // not Pending, or not a legacy-flow withdrawal: left alone
  NotEligible,
  // the wallet has more than one Pending withdrawal of the same amount: their equal-value
  // reserved slices could be swapped on cancel, so they are reported and never cancelled
  AmbiguousLineage,
  NotFound,
  Failed,
}

public record UpgradeCancelEntry
{
  public required Guid WithdrawalId { get; init; }
  public required UpgradeCancelOutcome Outcome { get; init; }
  public WithdrawStatus? Status { get; init; }
  public decimal? Amount { get; init; }
  public bool UserEmailPresent { get; init; }
  public bool Eligible { get; init; }
  public string? Reason { get; init; }

  // apply only: what the notice email did (null = no email attempted)
  public EmailSendOutcome? Email { get; init; }
  public string? EmailError { get; init; }
}

public record UpgradeCancelReport
{
  public required bool DryRun { get; init; }
  public required string ConfirmToken { get; init; }
  public required IReadOnlyList<UpgradeCancelEntry> Entries { get; init; }
}

public interface IWithdrawalUpgradeCancelService
{
  Task<Result<UpgradeCancelReport>> Run(
    IReadOnlyCollection<Guid> withdrawalIds,
    bool dryRun,
    string? confirm,
    CancellationToken ct = default,
    // owner rule: no customer email from a migration tool unless asked for. Default: the cancellation is applied, NO email goes out
    bool notifyCustomers = false
  );
}

// Every withdrawal is read and cancelled in its OWN unit of work (in production
// a fresh DI scope, so a fresh DbContext). A failed Cancel rolls its database
// transaction back, but the tracked entities of a shared context would keep the
// rolled-back wallet/piece changes and a later Cancel in the same context could
// write them: money state must never leak from one id to the next.
public interface IUpgradeCancelScope
{
  Task<T> Run<T>(Func<IWithdrawalService, IWithdrawalEmailService, Task<T>> work);
}

public class WithdrawalUpgradeCancelService(
  IUpgradeCancelScope scope,
  IUpgradeCancelGate gate,
  IWithdrawalFlowProbe flow,
  TimeProvider? clock = null
) : IWithdrawalUpgradeCancelService
{
  public const string Note = "Cancelled for the withdrawal upgrade";
  public const string Scope = "withdrawal-upgrade-cancel";
  public const int MaxIds = 200;

  private TimeProvider Clock => clock ?? TimeProvider.System;

  public const string DeliveryFailed = "the notice email could not be delivered";
  public const string AmbiguousReason = "ambiguous_lineage: the wallet has another withdrawal of this amount still holding a reserve (Pending, Processing or parked)";

  private sealed record Plan(Guid Id, Withdrawal? Withdrawal, string? Error, bool Legacy = true, bool Ambiguous = false)
  {
    public bool Eligible => this.Withdrawal is { } w
      && w.Principal.Status.Status == WithdrawStatus.Pending
      && this.Legacy && !this.Ambiguous;

    public bool CancelledByTool => this.Withdrawal is { } w
      && w.Principal.Status.Status == WithdrawStatus.Cancel
      && w.Principal.Complete?.Note == Note;
  }

  public async Task<Result<UpgradeCancelReport>> Run(
    IReadOnlyCollection<Guid> withdrawalIds,
    bool dryRun,
    string? confirm,
    CancellationToken ct = default,
    bool notifyCustomers = false
  )
  {
    this.notify = notifyCustomers;
    var ids = withdrawalIds.Distinct().OrderBy(x => x).ToArray();
    if (ids.Length == 0) return new InvalidResyncRequestException("withdrawalIds must not be empty");
    if (ids.Length > MaxIds) return new InvalidResyncRequestException($"at most {MaxIds} withdrawalIds per request");
    if (!dryRun && !gate.Open)
      return new InvalidResyncRequestException(
        "the upgrade cancel only applies once wallet pieces are enabled (App:WalletPiecesEnabled)");

    var plans = new List<Plan>(ids.Length);
    foreach (var id in ids)
    {
      ct.ThrowIfCancellationRequested();
      plans.Add(await this.Load(id));
    }
    var hash = PlanHash(plans);
    var now = this.Clock.GetUtcNow();

    if (dryRun)
    {
      return new UpgradeCancelReport
      {
        DryRun = true,
        ConfirmToken = ResyncToken.Issue(now, Scope, null, ids.Length, hash),
        Entries = plans.Select(DryEntry).ToArray(),
      };
    }

    var refused = CheckToken(confirm, now, ids.Length, hash);
    if (refused != null) return refused;

    var entries = new List<UpgradeCancelEntry>(plans.Count);
    foreach (var p in plans)
    {
      ct.ThrowIfCancellationRequested();
      entries.Add(await this.Apply(p));
    }
    return new UpgradeCancelReport
    {
      DryRun = false,
      // a spent token is never valid again: a re-run needs a fresh dry run
      ConfirmToken = string.Empty,
      Entries = entries,
    };
  }

  private async Task<Plan> Load(Guid id)
  {
    try
    {
      var got = await scope.Run((withdrawals, _) => withdrawals.Get(id, null));
      if (got.IsFailure()) return new Plan(id, null, got.FailureOrDefault()!.Message);
      var w = got.SuccessOrDefault();
      var legacy = w == null || flow.IsLegacy(w);
      return new Plan(id, w, null, legacy, legacy && w != null && await this.IsAmbiguous(w));
    }
    catch (Exception ex) { return new Plan(id, null, ex.Message); }
  }

  // More than one Pending withdrawal of the same amount in one wallet (counting ones outside this
  // request): fail closed, also when the wallet's pending list cannot be read.
  private async Task<bool> IsAmbiguous(Withdrawal w) =>
    await scope.Run((withdrawals, _) => IsAmbiguous(withdrawals, w));

  // Statuses whose withdrawal still holds reserved slices: an equal-amount sibling in any of them
  // could have had its request link swapped with the target's by the backfill inference.
  private static readonly WithdrawStatus[] ReserveHolding =
    [WithdrawStatus.Pending, WithdrawStatus.Processing, WithdrawStatus.RequireManualIntervention];

  // ONE query over every reserve-holding status at once (same user, exactly this amount; the
  // filter runs in the database BEFORE the limit, so no page can hide a sibling). A single
  // statement reads a single snapshot: a sibling moving between statuses mid-check (Processing ->
  // Pending on a rejected payout or a requeue) is seen in one of them, never missed between two
  // separate reads. Limit 2 is enough: the target plus any one sibling. Fail closed on any error.
  public static async Task<bool> IsAmbiguous(IWithdrawalService withdrawals, Withdrawal w)
  {
    if (w.Principal.Status.Status != WithdrawStatus.Pending) return false;
    try
    {
      var batch = await withdrawals.Search(new WithdrawalSearch
      {
        UserId = w.User.Id, Statuses = ReserveHolding, Min = w.Principal.Record.Amount, Max = w.Principal.Record.Amount, Limit = 2,
      });
      if (batch.IsFailure()) return true;
      return batch.SuccessOrDefault()!.Any(x => x.Id != w.Principal.Id);
    }
    catch (Exception) { return true; }
  }

  private static UpgradeCancelEntry Describe(Plan p, UpgradeCancelOutcome outcome, string? reason = null)
  {
    var w = p.Withdrawal;
    return new UpgradeCancelEntry
    {
      WithdrawalId = p.Id,
      Outcome = outcome,
      Status = w?.Principal.Status.Status,
      Amount = w?.Principal.Record.Amount,
      UserEmailPresent = w != null && !string.IsNullOrWhiteSpace(w.User.Record.Email),
      Eligible = p.Eligible,
      Reason = reason,
    };
  }

  private static UpgradeCancelEntry DryEntry(Plan p)
  {
    if (p.Error != null) return Describe(p, UpgradeCancelOutcome.Failed, p.Error);
    if (p.Withdrawal == null) return Describe(p, UpgradeCancelOutcome.NotFound, "withdrawal not found");
    if (p.Ambiguous) return Describe(p, UpgradeCancelOutcome.AmbiguousLineage, AmbiguousReason);
    if (p.Eligible) return Describe(p, UpgradeCancelOutcome.WouldCancel);
    if (p.CancelledByTool) return Describe(p, UpgradeCancelOutcome.AlreadyCancelled, "already cancelled by this tool");
    return Describe(p, UpgradeCancelOutcome.NotEligible, NotEligibleReason(p));
  }

  private static string NotEligibleReason(Plan p) =>
    !p.Legacy
      ? "not a legacy-flow withdrawal"
      : $"status is {p.Withdrawal.Principal.Status.Status}, only Pending is cancelled";

  private async Task<UpgradeCancelEntry> Apply(Plan p)
  {
    if (p.Error != null) return Describe(p, UpgradeCancelOutcome.Failed, p.Error);
    var w = p.Withdrawal;
    if (w == null) return Describe(p, UpgradeCancelOutcome.NotFound, "withdrawal not found");
    try
    {
      if (p.CancelledByTool)
        return await scope.Run((withdrawals, mail) => Notify(withdrawals, mail, Describe(p, UpgradeCancelOutcome.AlreadyCancelled, "already cancelled by this tool"), p.Id));
      if (p.Ambiguous) return Describe(p, UpgradeCancelOutcome.AmbiguousLineage, AmbiguousReason);
      if (!p.Eligible) return Describe(p, UpgradeCancelOutcome.NotEligible, NotEligibleReason(p));

      // the NORMAL cancel path: the reserved money returns to the same pieces.
      // It re-checks Pending under the transaction, so a concurrent approve or
      // user cancel makes it fail here instead of double-moving money.
      return await scope.Run(async (withdrawals, mail) =>
      {
        // a sibling may have returned to Pending (requeue, rejected payout) since the plan
        if (await IsAmbiguous(withdrawals, w))
          return Describe(p, UpgradeCancelOutcome.AmbiguousLineage, AmbiguousReason);
        var cancelled = await withdrawals.Cancel(p.Id, w.User.Id, Note);
        if (cancelled.IsFailure())
          return Describe(p, UpgradeCancelOutcome.Failed, cancelled.FailureOrDefault()!.Message);
        return await Notify(withdrawals, mail, Describe(p, UpgradeCancelOutcome.Cancelled), p.Id);
      });
    }
    catch (Exception ex)
    {
      return Describe(p, UpgradeCancelOutcome.Failed, ex.Message);
    }
  }

  // The money side is done and final; a notice failure is reported, not fatal.
  // The withdrawal is RE-READ so the notice goes to the user's current address
  // (it may have changed or been erased since the plan was read) and only for
  // a withdrawal that is really cancelled by this tool.
  // set by Run for the whole (sequential) apply: whether this run may email the customers
  private bool notify;

  private async Task<UpgradeCancelEntry> Notify(
    IWithdrawalService withdrawals, IWithdrawalEmailService email, UpgradeCancelEntry entry, Guid id)
  {
    if (!this.notify) return entry;
    try
    {
      var fresh = await withdrawals.Get(id, null);
      var w = fresh.IsSuccess() ? fresh.SuccessOrDefault() : null;
      if (w == null) return entry with { EmailError = "could not reload the withdrawal to send the notice" };
      if (w.Principal.Status.Status != WithdrawStatus.Cancel || w.Principal.Complete?.Note != Note)
        return entry with { EmailError = "the withdrawal is no longer cancelled by this tool; no notice sent" };
      var sent = await email.SendCancelledUpgrade(w);
      // delivery diagnostics can echo the recipient address: the report only says it failed
      return sent.IsFailure()
        ? entry with { EmailError = DeliveryFailed }
        : entry with { Email = sent.SuccessOrDefault() };
    }
    catch (Exception ex)
    {
      return entry with { EmailError = DeliveryFailed };
    }
  }

  private static string PlanHash(IEnumerable<Plan> plans)
  {
    var sb = new StringBuilder();
    foreach (var p in plans.OrderBy(x => x.Id))
    {
      var w = p.Withdrawal;
      sb.Append(p.Id).Append('|')
        .Append(w?.Principal.Status.Status.ToString() ?? "-").Append('|')
        .Append(p.Legacy ? 'L' : 'P').Append(p.Ambiguous ? 'A' : 'U').Append('|')
        .Append(w == null ? "-" : w.Principal.Record.Amount.ToString("0.########", CultureInfo.InvariantCulture)).Append('|')
        .Append(p.Eligible ? '1' : '0').Append('|')
        .Append(w != null && !string.IsNullOrWhiteSpace(w.User.Record.Email) ? '1' : '0').Append('|')
        .Append(p.CancelledByTool ? '1' : '0').Append('\n');
    }
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
  }

  private static UpgradeCancelConfirmMismatchException? CheckToken(string? confirm, DateTimeOffset now, int count, string hash)
  {
    if (string.IsNullOrWhiteSpace(confirm))
      return new UpgradeCancelConfirmMismatchException("a confirm token from a dry run of these withdrawal ids is required");
    if (!ResyncToken.TryParse(confirm, out var t))
      return new UpgradeCancelConfirmMismatchException("the confirm token is not valid");
    if (!ResyncToken.IsFresh(t, now))
      return new UpgradeCancelConfirmMismatchException("the confirm token expired; run the dry run again");
    if (t.Scope != Scope || t.PageSize != count || t.Cursor.Length != 0)
      return new UpgradeCancelConfirmMismatchException("the confirm token is for a different request");
    if (!string.Equals(t.PlanHash, hash, StringComparison.Ordinal))
      return new UpgradeCancelConfirmMismatchException(
        "the withdrawals changed since the dry run; run the dry run again and review it");
    return null;
  }
}
