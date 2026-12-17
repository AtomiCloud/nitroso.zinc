using CSharp_Result;
using Domain.Exceptions;
using Domain.Wallet;

namespace Domain.Payment;

// Reads the gateway (GET only). Never throws (but honours cancellation): a
// call that timed out or failed comes back as the last-known facts with
// Verified=false, or is simply missing from the result when nothing was ever
// read for that intent.
public interface IPaymentSyncSource
{
  // fresh=true bypasses the short-lived cache (apply mode)
  Task<IReadOnlyDictionary<string, GatewayIntentFact>> Fetch(
    Guid walletId,
    IReadOnlyCollection<string> intentIds,
    bool fresh,
    CancellationToken ct = default
  );
}

// a stored payment plus the Amount of its Deposit ledger row (null = none)
public record SyncPaymentRow
{
  public required PaymentPrincipal Payment { get; init; }

  public decimal? DepositAmount { get; init; }

  public bool HasDepositRow => this.DepositAmount is not null;
}

// RestoreSucceeded either wrote the row or left it alone
public record PaymentRestoreResult
{
  public const string ChangedSincePlan = "changed since plan";

  public required bool Restored { get; init; }

  public string? Reason { get; init; }

  public static PaymentRestoreResult Done() => new() { Restored = true };

  public static PaymentRestoreResult Skip(string reason = ChangedSincePlan) =>
    new() { Restored = false, Reason = reason };
}

public interface IPaymentSyncRepository
{
  // Read-only snapshot (untracked): the payments of one wallet and the Amount
  // of each linked TransactionType.Deposit ledger row.
  Task<Result<IEnumerable<SyncPaymentRow>>> ListForSync(Guid walletId, CancellationToken ct = default);

  // up to `take` distinct wallet ids that own a payment, ascending, strictly
  // after `after` (null = from the start)
  Task<Result<IReadOnlyList<Guid>>> WalletIdsWithPayments(
    Guid? after,
    int take,
    CancellationToken ct = default
  );

  // The ONLY write the sync makes. In one RepeatableRead transaction: lock the
  // payment row, re-read it untracked, and write SUCCEEDED + newCaptured (and a
  // 'SUCCEEDED (resync)' status history entry) only when
  //   - status and captured still equal the planned old values, AND
  //   - a linked TransactionType.Deposit ledger row exists with
  //     Amount == newCaptured.
  // Otherwise nothing is written and the result is a skip ("changed since plan").
  Task<Result<PaymentRestoreResult>> RestoreSucceeded(
    Guid paymentId,
    string expectedStatus,
    decimal expectedCaptured,
    decimal newCaptured,
    CancellationToken ct = default
  );
}

public record SkippedRepair
{
  public required Guid PaymentId { get; init; }

  public required string IntentId { get; init; }

  public required string Reason { get; init; }
}

public record SyncResult
{
  public required DateTime SyncedAt { get; init; }

  // every intent was freshly read from the gateway and every refund room is known
  public required bool Verified { get; init; }

  public required IReadOnlyList<PaymentRepair> Repairs { get; init; }

  // intent id -> refund room; an intent missing here has an unknown room
  public required IReadOnlyDictionary<string, decimal> RefundRoomByIntent { get; init; }

  // restore-succeeded repairs written (apply mode only)
  public int Applied { get; init; }

  // planned restores that were NOT written because the row changed since the plan
  public IReadOnlyList<SkippedRepair> Skipped { get; init; } = [];
}

public record ResyncReport
{
  public required string Scope { get; init; }

  public required bool DryRun { get; init; }

  public required DateTime SyncedAt { get; init; }

  public required bool Verified { get; init; }

  public required int WalletsScanned { get; init; }

  public required IReadOnlyList<PaymentRepair> Repairs { get; init; }

  public required int Applied { get; init; }

  public IReadOnlyList<SkippedRepair> Skipped { get; init; } = [];

  public required string ConfirmToken { get; init; }

  // pass back as `cursor` to read the next page; null = this was the last page
  public string? NextCursor { get; init; }

  public int PageSize { get; init; }
}

public interface IPaymentSyncService
{
  Task<Result<SyncResult>> SyncWallet(Guid walletId, bool apply, CancellationToken ct = default);

  // scope: "all" (paged by wallet id) or a user id (one page). dryRun reports
  // and returns a confirm token; applying needs dryRun=false and the token of
  // a dry run of the same scope / cursor / pageSize (see ResyncToken).
  Task<Result<ResyncReport>> Resync(
    string scope,
    bool dryRun,
    string? confirm,
    string? cursor = null,
    int? pageSize = null,
    CancellationToken ct = default
  );
}

public class PaymentSyncService(
  IPaymentSyncRepository syncRepo,
  IPaymentSyncSource source,
  IWalletRepository walletRepo,
  TimeProvider? clock = null
) : IPaymentSyncService
{
  public const string AllScope = "all";
  public const int DefaultPageSize = 100;
  public const int MaxPageSize = 200;
  private const int WalletConcurrency = 4;

  private TimeProvider Clock => clock ?? TimeProvider.System;

  private record WalletWork(
    Guid WalletId,
    IReadOnlyList<SyncPaymentRow> Rows,
    PaymentSyncPlan Plan,
    bool Verified
  );

  // DB-free: gateway reads + the pure plan (safe to run concurrently)
  private async Task<WalletWork> Plan(
    Guid walletId,
    IReadOnlyList<SyncPaymentRow> rows,
    bool fresh,
    CancellationToken ct,
    bool repairOnly = false
  )
  {
    // a resync repairs only rows that are not SUCCEEDED yet, so only those
    // intents are read from the gateway; refund room (wallet sync) needs all
    var scoped = repairOnly
      ? rows.Where(x => !string.Equals(x.Payment.Record.Status, PaymentStatusGuard.Succeeded, StringComparison.OrdinalIgnoreCase)).ToArray()
      : rows;
    rows = scoped;
    var intentIds = rows
      .Select(x => x.Payment.Reference.ExternalReference)
      .Distinct(StringComparer.Ordinal)
      .ToArray();
    var facts = intentIds.Length == 0
      ? new Dictionary<string, GatewayIntentFact>()
      : await source.Fetch(walletId, intentIds, fresh, ct);
    var plan = PaymentSync.Plan(
      rows.Select(x => new StoredPaymentFact
      {
        PaymentId = x.Payment.Reference.Id,
        IntentId = x.Payment.Reference.ExternalReference,
        Status = x.Payment.Record.Status,
        Amount = x.Payment.Record.Amount,
        CapturedAmount = x.Payment.Record.CapturedAmount,
        DepositAmount = x.DepositAmount,
      }),
      facts
    );
    var verified =
      intentIds.All(id => facts.TryGetValue(id, out var f) && f.Verified)
      && (repairOnly || plan.UnknownRoomIntents.Count == 0);
    return new WalletWork(walletId, rows, plan, verified);
  }

  // Writes ONLY verified restore-succeeded repairs, each through the
  // repository's RestoreSucceeded: row lock, untracked re-read, and a check
  // that the row is still what was planned and that the Deposit ledger row
  // matches. A row that moved since the plan is skipped, never overwritten.
  private async Task<Result<(int Applied, IReadOnlyList<SkippedRepair> Skipped)>> Apply(
    WalletWork work,
    CancellationToken ct
  )
  {
    var applied = 0;
    var skipped = new List<SkippedRepair>();
    foreach (var repair in work.Plan.Repairs.Where(x => x.IsApplicable))
    {
      ct.ThrowIfCancellationRequested();
      var r = await syncRepo.RestoreSucceeded(
        repair.PaymentId,
        repair.OldStatus,
        repair.OldCaptured,
        repair.NewCaptured,
        ct
      );
      if (!r.IsSuccess())
        return r.FailureOrDefault()!;
      if (r.Get().Restored)
        applied++;
      else
        skipped.Add(
          new SkippedRepair
          {
            PaymentId = repair.PaymentId,
            IntentId = repair.IntentId,
            Reason = r.Get().Reason ?? PaymentRestoreResult.ChangedSincePlan,
          }
        );
    }

    return (applied, (IReadOnlyList<SkippedRepair>)skipped);
  }

  public async Task<Result<SyncResult>> SyncWallet(
    Guid walletId,
    bool apply,
    CancellationToken ct = default
  )
  {
    var rows = await syncRepo.ListForSync(walletId, ct);
    if (!rows.IsSuccess())
      return rows.FailureOrDefault()!;

    var work = await this.Plan(walletId, rows.Get().ToArray(), fresh: apply, ct);
    var applied = 0;
    IReadOnlyList<SkippedRepair> skipped = [];
    if (apply)
    {
      var a = await this.Apply(work, ct);
      if (!a.IsSuccess())
        return a.FailureOrDefault()!;
      (applied, skipped) = a.Get();
    }

    return new SyncResult
    {
      SyncedAt = this.Clock.GetUtcNow().UtcDateTime,
      Verified = work.Verified,
      Repairs = work.Plan.Repairs,
      RefundRoomByIntent = work.Plan.RefundRoomByIntent,
      Applied = applied,
      Skipped = skipped,
    };
  }

  public async Task<Result<ResyncReport>> Resync(
    string scope,
    bool dryRun,
    string? confirm,
    string? cursor = null,
    int? pageSize = null,
    CancellationToken ct = default
  )
  {
    var key = scope.Trim();
    var isAll = string.Equals(key, AllScope, StringComparison.OrdinalIgnoreCase);
    var scopeKey = isAll ? AllScope : key;

    // a user scope is a single page: no cursor, no page size
    var size = 0;
    Guid? after = null;
    if (isAll)
    {
      size = pageSize ?? DefaultPageSize;
      if (size < 1 || size > MaxPageSize)
        return new InvalidResyncRequestException($"pageSize must be between 1 and {MaxPageSize}");
      if (!string.IsNullOrEmpty(cursor))
      {
        if (!ResyncCursor.TryDecode(cursor, out var id))
          return new InvalidResyncRequestException("cursor is not a valid page cursor");
        after = id;
      }
    }
    else if (!string.IsNullOrEmpty(cursor))
      return new InvalidResyncRequestException("cursor is only valid with scope 'all'");

    var walletIds = new List<Guid>();
    string? nextCursor = null;
    if (isAll)
    {
      // one extra id tells whether another page follows
      var ids = await syncRepo.WalletIdsWithPayments(after, size + 1, ct);
      if (!ids.IsSuccess())
        return ids.FailureOrDefault()!;
      var page = ids.Get().Take(size).ToArray();
      walletIds.AddRange(page);
      if (ids.Get().Count > size)
        nextCursor = ResyncCursor.Encode(page[^1]);
    }
    else
    {
      var wallet = await walletRepo.GetByUserId(key);
      if (!wallet.IsSuccess())
        return wallet.FailureOrDefault()!;
      if (wallet.Get() is null)
        return new NotFoundException($"No wallet for user '{key}'", typeof(Wallet.Wallet), key);
      walletIds.Add(wallet.Get()!.Principal.Id);
    }

    var tokenCursor = isAll ? cursor ?? string.Empty : string.Empty;

    // an apply is refused before any gateway call when its token is unusable
    ResyncTokenData? presented = null;
    if (!dryRun)
    {
      if (!ResyncToken.TryParse(confirm, out var parsed))
        return Mismatch("Confirm token is missing or malformed: run a dry run and echo its confirm token.");
      if (!ResyncToken.IsFresh(parsed, this.Clock.GetUtcNow()))
        return Mismatch(
          $"Confirm token is older than {(int)ResyncToken.MaxAge.TotalMinutes} minutes: run a dry run again."
        );
      if (
        !string.Equals(parsed.Scope, scopeKey, StringComparison.Ordinal)
        || !string.Equals(parsed.Cursor, tokenCursor, StringComparison.Ordinal)
        || parsed.PageSize != size
      )
        return Mismatch("Confirm token was issued for a different scope, cursor or pageSize.");
      presented = parsed;
    }

    // 1. DB reads, one wallet at a time (one DbContext); wallets with no
    //    payments are skipped
    var loaded = new List<(Guid WalletId, IReadOnlyList<SyncPaymentRow> Rows)>();
    foreach (var id in walletIds)
    {
      ct.ThrowIfCancellationRequested();
      var rows = await syncRepo.ListForSync(id, ct);
      if (!rows.IsSuccess())
        return rows.FailureOrDefault()!;
      var list = rows.Get().ToArray();
      if (list.Length > 0)
        loaded.Add((id, list));
    }

    // 2. gateway reads + planning: no DB, so wallets run concurrently
    //    (bounded; the source additionally gates every gateway call)
    // apply reads fresh so the diff it compares is not a cached one
    var fresh = !dryRun;
    using var gate = new SemaphoreSlim(WalletConcurrency);
    var works = await Task.WhenAll(
      loaded.Select(async w =>
      {
        await gate.WaitAsync(ct);
        try
        {
          return await this.Plan(w.WalletId, w.Rows, fresh, ct, repairOnly: true);
        }
        finally
        {
          gate.Release();
        }
      })
    );

    var repairs = works
      .SelectMany(w => w.Plan.Repairs)
      .OrderBy(r => r.IntentId, StringComparer.Ordinal)
      .ThenBy(r => r.PaymentId)
      .ToArray();
    var planHash = PaymentSync.PlanHash(repairs);
    var syncedAt = this.Clock.GetUtcNow().UtcDateTime;
    var verified = works.All(w => w.Verified);

    if (dryRun)
      return new ResyncReport
      {
        Scope = key,
        DryRun = true,
        SyncedAt = syncedAt,
        Verified = verified,
        WalletsScanned = works.Length,
        Repairs = repairs,
        Applied = 0,
        ConfirmToken = ResyncToken.Issue(
          this.Clock.GetUtcNow(),
          scopeKey,
          tokenCursor,
          size,
          planHash
        ),
        NextCursor = nextCursor,
        PageSize = size,
      };

    if (!string.Equals(presented!.PlanHash, planHash, StringComparison.Ordinal))
      return Mismatch(
        "Confirm token does not match a fresh plan of this page: the data changed since the dry run. "
          + "Run a dry run again and echo its confirm token."
      );

    // 3. writes, one wallet at a time. Freshness is enforced again here: a slow
    //    fresh plan must not carry a token past its 30 minutes into the writes
    if (!ResyncToken.IsFresh(presented!, this.Clock.GetUtcNow()))
      return Mismatch(
        $"Confirm token expired while the page was being planned (older than {(int)ResyncToken.MaxAge.TotalMinutes} minutes): run a dry run again."
      );
    var applied = 0;
    var skipped = new List<SkippedRepair>();
    foreach (var work in works)
    {
      var a = await this.Apply(work, ct);
      if (!a.IsSuccess())
        return a.FailureOrDefault()!;
      applied += a.Get().Applied;
      skipped.AddRange(a.Get().Skipped);
    }

    return new ResyncReport
    {
      Scope = key,
      DryRun = false,
      SyncedAt = syncedAt,
      Verified = verified,
      WalletsScanned = works.Length,
      Repairs = repairs,
      Applied = applied,
      Skipped = skipped,
      ConfirmToken = confirm!.Trim(),
      NextCursor = nextCursor,
      PageSize = size,
    };
  }

  private static ResyncConfirmMismatchException Mismatch(string message) => new(message);
}
