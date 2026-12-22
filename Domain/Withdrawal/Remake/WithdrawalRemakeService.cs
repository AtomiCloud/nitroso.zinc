using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Withdrawal.Pieces;

namespace Domain.Withdrawal;

// The wallet's pieces state the tool needs to judge eligibility (read, never written)
public record RemakeWalletState(bool Activated, bool Broken);

// The card part of one legacy withdrawal's money and the quote hash a create needs for it
public record RemakeQuote(RemakePlan Plan, string? QuoteHash);

// Everything one withdrawal needs, from ONE fresh DI scope (so a fresh DbContext): the legacy service
// (read + cancel), the pieces create, the mail, and the read-only planner. Money state must never leak
// from one id (or one step) to the next.
public interface IRemakeUnit
{
  IWithdrawalService Withdrawals { get; }
  IWithdrawalLegService Legs { get; }
  IWithdrawalEmailService Mail { get; }

  Task<RemakeWalletState> WalletState(Guid walletId);

  // How much of THIS withdrawal's money the "card" source can take, and the legs, fee and net of that.
  // cancelledAlready = false (the withdrawal is still Pending): quoted against the wallet AS IF it were cancelled,
  // by moving its own reserved slices back to usable in memory (nothing is written). true: the money is
  // already back, the quote is of the real state, and `fresh` re-reads the gateway. Read-only.
  Task<Result<RemakeQuote>> Quote(Withdrawal w, bool cancelledAlready, bool fresh);

  // the pieces withdrawal created under this clientRequestId, null = none
  Task<Withdrawal?> FindByClientRequest(Guid walletId, Guid clientRequestId);

  // the "upgraded" notice of this cancelled withdrawal was already claimed (sent, or at least attempted)
  Task<bool> NoticeClaimed(Guid withdrawalId);

  // Durable "this one is finished" marker for a re-make that created NO card withdrawal (all wallet): without it, a run with
  // notifyCustomers=false leaves nothing behind (no notice claim, no new withdrawal), so a later run would plan it again
  // and could create a card withdrawal once the card part becomes available. Idempotent.
  Task MarkRemade(Guid withdrawalId);

  // a late settlement of a card leg of this wallet is still open (the create refuses such a wallet)
  Task<bool> HasOpenLateSettlement(Guid walletId);

  // For a withdrawal this tool already cancelled: did the customer act on that money since the cancel's ledger row?
  // Returns the reason in words when money left Usable on a released piece, or the wallet has a newer withdrawal or
  // booking (or the cancel's ledger row cannot be found), null when nothing moved. Read-only.
  Task<string?> MovedSinceCancel(Withdrawal cancelled);
}

public interface IRemakeScope
{
  Task<T> Run<T>(Func<IRemakeUnit, Task<T>> work);
}

public interface IWithdrawalRemakeService
{
  Task<Result<RemakeReport>> Run(
    IReadOnlyCollection<Guid> withdrawalIds,
    bool dryRun,
    string? confirm,
    CancellationToken ct = default,
    // Owner rule (2026-12-22): no customer email from a migration unless the owner approved it. false (the default)
    // sends NO notice; only an explicit true sends the "upgraded" email (once, behind its claim). Never retried by a job.
    bool notifyCustomers = false
  );
}

// Re-makes legacy Pending withdrawals as new-style "pieces" withdrawals on the customer's behalf:
//   (a) cancel the old one through the NORMAL legacy cancel (its reserve returns to the same pieces);
//   (b) create the card part as one new card withdrawal from the "card" source (one leg per top-up);
//   (c) the audit row is written by that create, inside its own money transaction;
//   (d) ONE notice email per customer.
// Whatever the card cannot take stays in the wallet. See the PR description for the dry-run method.
public class WithdrawalRemakeService(
  IRemakeScope scope,
  IUpgradeCancelGate gate,
  IWithdrawalFlowProbe flow,
  TimeProvider? clock = null
) : IWithdrawalRemakeService
{
  // The note the cancel carries. The customer-facing cancel refuses it (CancelWithdrawalReqValidator), so a
  // withdrawal cancelled with it was cancelled by this tool.
  public const string Note = "Remade as a new withdrawal";
  public const string Scope = "withdrawal-remake";
  public const int MaxIds = 50;
  public const string CardSource = "card";

  // fixed namespace of the deterministic client request ids
  private static readonly Guid RequestNamespace = new("5b0f3c1e-8a42-4d6e-9f7a-2c1d6e0b4a91");

  // the same id for the same original withdrawal, always: a re-run replays the earlier create
  public static Guid CardRequestId(Guid originalId) => Uuid5.Create(RequestNamespace, $"{originalId:D}|card");

  private TimeProvider Clock => clock ?? TimeProvider.System;

  private sealed record Made(WithdrawalPrincipal? Created, string? Error);

  private enum Kind { NotFound, Failed, NotEligible, Ambiguous, Eligible, Resume, Done }

  // Eligible: Pending, plan = the split. Resume: cancelled by this tool, no card withdrawal yet, notice not
  // claimed (an earlier run stopped after the cancel). Done: finished earlier (the card withdrawal exists, or
  // the notice was claimed).
  private sealed record Plan(Guid Id, Kind Kind, Withdrawal? W = null, string? Reason = null, RemakeQuote? Quote = null,
    Withdrawal? Existing = null)
  {
    public RemakePlan? Split => this.Quote?.Plan;
    public bool NeedsWork => this.Kind is Kind.Eligible or Kind.Resume;
  }

  public async Task<Result<RemakeReport>> Run(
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
        "the remake tool only applies once wallet pieces are enabled (App:WalletPiecesEnabled)");

    var plans = new List<Plan>(ids.Length);
    foreach (var id in ids)
    {
      ct.ThrowIfCancellationRequested();
      plans.Add(await scope.Run(unit => this.Load(unit, id)));
    }
    var hash = PlanHash(plans);
    var now = this.Clock.GetUtcNow();

    if (dryRun)
    {
      return new RemakeReport
      {
        DryRun = true,
        ConfirmToken = ResyncToken.Issue(now, Scope, null, ids.Length, hash),
        Entries = plans.Select(DryEntry).ToArray(),
      };
    }

    var refused = CheckToken(confirm, now, ids.Length, hash);
    if (refused != null) return refused;

    var entries = new List<RemakeEntry>(plans.Count);
    foreach (var p in plans)
    {
      ct.ThrowIfCancellationRequested();
      entries.Add(await this.Apply(p));
    }
    return new RemakeReport
    {
      DryRun = false,
      // a spent token is never valid again: a re-run needs a fresh dry run
      ConfirmToken = string.Empty,
      Entries = entries,
    };
  }

  // ---------------------------------------------------------------- plan

  private async Task<Plan> Load(IRemakeUnit unit, Guid id)
  {
    try
    {
      var got = await unit.Withdrawals.Get(id, null);
      if (got.IsFailure()) return new Plan(id, Kind.Failed, Reason: got.FailureOrDefault()!.Message);
      var w = got.SuccessOrDefault();
      if (w == null) return new Plan(id, Kind.NotFound, Reason: "withdrawal not found");
      var status = w.Principal.Status.Status;

      if (status == WithdrawStatus.Cancel && w.Principal.Complete?.Note == Note)
      {
        var existing = await unit.FindByClientRequest(w.Wallet.Id, CardRequestId(id));
        if (existing != null) return new Plan(id, Kind.Done, w, Existing: existing);
        if (await unit.NoticeClaimed(id)) return new Plan(id, Kind.Done, w);
        // The customer may have used the money since the cancel (withdrawn it themselves, booked a ticket): the
        // planner only sees the wallet as it is now, so it would reserve it a second time or tell them it is "back in
        // your wallet". Refuse, with no email and no create: the owner looks at the wallet by hand.
        if (await unit.MovedSinceCancel(w) is { } moved)
          return new Plan(id, Kind.NotEligible, w,
            $"cancelled earlier by this tool, but the wallet moved since: {moved}. Check the wallet by hand; nothing was changed");
        if (await unit.HasOpenLateSettlement(w.Wallet.Id))
          return new Plan(id, Kind.Failed, w, LateSettlementReason);
        var resumed = await unit.Quote(w, true, false);
        if (resumed.IsFailure()) return new Plan(id, Kind.Failed, w, resumed.FailureOrDefault()!.Message);
        // already cancelled: never tell the customer "add your PayNow details" for money that is blocked right now
        return Blocked(resumed.SuccessOrDefault().Plan) is { } why
          ? new Plan(id, Kind.Failed, w, why, resumed.SuccessOrDefault())
          : new Plan(id, Kind.Resume, w, Quote: resumed.SuccessOrDefault());
      }

      if (status != WithdrawStatus.Pending)
        return new Plan(id, Kind.NotEligible, w, $"status is {status}, only Pending is re-made");
      if (!flow.IsLegacy(w)) return new Plan(id, Kind.NotEligible, w, "not a legacy-flow withdrawal");
      if (w.Principal.Record.Method != WithdrawalMethod.CardRefund)
        return new Plan(id, Kind.NotEligible, w,
          "only legacy card-refund withdrawals are re-made (a PayNow withdrawal carries the customer's own payee details)");
      var wallet = await unit.WalletState(w.Wallet.Id);
      if (wallet.Broken) return new Plan(id, Kind.NotEligible, w, "the wallet's pieces are marked broken");
      if (!wallet.Activated) return new Plan(id, Kind.NotEligible, w, "the wallet's pieces are not activated");
      if (await IsAmbiguous(unit.Withdrawals, w))
        return new Plan(id, Kind.Ambiguous, w, WithdrawalUpgradeCancelService.AmbiguousReason);
      // the create refuses such a wallet, so the tool must not cancel first and fail after
      if (await unit.HasOpenLateSettlement(w.Wallet.Id))
        return new Plan(id, Kind.NotEligible, w, LateSettlementReason);

      var quote = await unit.Quote(w, false, false);
      if (quote.IsFailure()) return new Plan(id, Kind.Failed, w, quote.FailureOrDefault()!.Message);
      return Blocked(quote.SuccessOrDefault().Plan) is { } blocked
        ? new Plan(id, Kind.NotEligible, w, blocked, quote.SuccessOrDefault())
        : new Plan(id, Kind.Eligible, w, Quote: quote.SuccessOrDefault());
    }
    catch (Exception ex) { return new Plan(id, Kind.Failed, Reason: ex.Message); }
  }

  public const string LateSettlementReason =
    "the wallet has an open late settlement of a card refund: resolve that first; nothing was changed";

  // Money that is blocked right now (a frozen or reversed funding, a gateway read that could not be verified, promotional
  // credit) is neither card money nor something "add your PayNow details" would release: the customer would be told
  // the wrong thing and the old withdrawal cancelled for nothing. Such an id is left exactly as it is.
  private static readonly string[] BlockingReasons =
    [PieceReason.FundingUnverified, PieceReason.FundingReversed, PieceReason.FundingFrozen, PieceReason.Promo];

  // The rule is by RAIL, not by reason: what stays in the wallet must be held by the PayNow rail of its piece
  // (RemakePlan.RemainderPayNowable), whatever the reason code says. That covers the reasons known today (an unknown
  // source younger than 177 days, PayNow off, older card money first, below the minimum or the fee, a piece that is
  // not withdrawable) and any future one.
  private static string? Blocked(RemakePlan plan)
  {
    var reasons = plan.RemainderReasons.Intersect(BlockingReasons).ToArray();
    if (reasons.Length > 0)
      return $"part of the money is blocked ({string.Join(", ", reasons)}): resolve that first; nothing was changed";
    if (!plan.RemainderPayNowable)
      return $"part of the money that would stay in the wallet cannot be withdrawn with PayNow ({string.Join(", ", plan.RemainderReasons)}): "
        + "\"add your PayNow details\" would be wrong for it; resolve that first; nothing was changed";
    return plan.Verified ? null : "the gateway reads behind the card part are not verified right now: try again later; nothing was changed";
  }

  // same guard as cancel-for-upgrade: fail closed on any error
  private static Task<bool> IsAmbiguous(IWithdrawalService withdrawals, Withdrawal w) =>
    WithdrawalUpgradeCancelService.IsAmbiguous(withdrawals, w);

  private static RemakeEntry Describe(Plan p, RemakeOutcome outcome, string? reason = null, RemakePlan? split = null) => new()
  {
    WithdrawalId = p.Id,
    Outcome = outcome,
    Status = p.W?.Principal.Status.Status,
    Amount = p.W?.Principal.Record.Amount,
    UserEmailPresent = p.W != null && !string.IsNullOrWhiteSpace(p.W.User.Record.Email),
    Eligible = p.Kind is Kind.Eligible or Kind.Resume,
    Reason = reason,
    Plan = split ?? p.Split,
  };

  private static RemakeEntry DryEntry(Plan p) => p.Kind switch
  {
    Kind.NotFound => Describe(p, RemakeOutcome.NotFound, p.Reason),
    Kind.Failed => Describe(p, RemakeOutcome.Failed, p.Reason),
    Kind.NotEligible => Describe(p, RemakeOutcome.NotEligible, p.Reason),
    Kind.Ambiguous => Describe(p, RemakeOutcome.AmbiguousLineage, p.Reason),
    Kind.Done => Describe(p, RemakeOutcome.AlreadyRemade, "already re-made by this tool", DonePlan(p)) with { NewWithdrawalId = p.Existing?.Principal.Id },
    Kind.Resume => Describe(p, RemakeOutcome.WouldRemake, "cancelled earlier by this tool; the card withdrawal is still to be created"),
    _ => Describe(p, RemakeOutcome.WouldRemake),
  };

  // the plan of a finished one: what the card withdrawal that exists holds
  private static RemakePlan? DonePlan(Plan p)
  {
    if (p.Existing == null || p.W == null) return null;
    var legs = p.Existing.Principal.Legs.Where(l => l.Rail == WithdrawalLegRail.Card).Select(ToLeg).ToArray();
    var card = p.Existing.Principal.Record.Amount;
    return new RemakePlan
    {
      CardAmount = card, Legs = legs, Fee = legs.Sum(l => l.Fee), Net = legs.Sum(l => l.AbsorbedByFee ? 0m : l.Net),
      Remainder = Math.Max(0m, p.W.Principal.Record.Amount - card), RemainderReasons = [],
    };
  }

  private static RemakeLeg ToLeg(WithdrawalLeg l) => new(l.Card?.Brand, l.Card?.Last4, l.CardVia, l.Gross, l.Fee, l.Net,
    l.Slices.Count == 0 ? null : l.Slices.Min(s => s.PieceCreatedAt), l.AbsorbedByFee);

  // ---------------------------------------------------------------- apply

  private async Task<RemakeEntry> Apply(Plan p)
  {
    switch (p.Kind)
    {
      case Kind.NotFound: return Describe(p, RemakeOutcome.NotFound, p.Reason);
      case Kind.Failed: return Describe(p, RemakeOutcome.Failed, p.Reason);
      case Kind.NotEligible: return Describe(p, RemakeOutcome.NotEligible, p.Reason);
      case Kind.Ambiguous: return Describe(p, RemakeOutcome.AmbiguousLineage, p.Reason);
    }
    var w = p.W!;
    try
    {
      if (p.Kind == Kind.Done)
      {
        // the notice is retried idempotently (the claim makes it at most once): it only goes out when an earlier run
        // created the card withdrawal but stopped before sending
        var done = Describe(p, RemakeOutcome.AlreadyRemade, "already re-made by this tool", DonePlan(p)) with { NewWithdrawalId = p.Existing?.Principal.Id };
        return p.Existing == null ? done : await this.Notify(done, p, DonePlan(p)!);
      }

      if (p.Kind is Kind.Eligible or Kind.Resume)
      {
        // (a0) the plan is read again immediately before any money moves: a customer who cancelled, or used the money
        // of an earlier cancel, or a gateway fact that moved, since the plan was read stops this id here with nothing
        // changed
        var current = await scope.Run(unit => this.Load(unit, p.Id));
        if (!Same(p, current))
          return Describe(p, RemakeOutcome.Changed, "the withdrawal or its plan changed since the dry run; nothing was changed",
            current.Split);
      }

      if (p.Kind == Kind.Eligible)
      {

        // (a) the NORMAL legacy cancel: the reserved money returns to the same pieces (audited, no email). It
        // re-checks Pending under its own transaction, so a concurrent approve or customer cancel fails here.
        var cancelled = await scope.Run(unit => unit.Withdrawals.Cancel(p.Id, w.User.Id, Note));
        if (cancelled.IsFailure())
        {
          var now = await scope.Run(unit => this.Load(unit, p.Id));
          // Our own note on the cancel can only come from this tool (the customer cancel refuses it): another run of
          // it, or this run whose answer was lost. The old withdrawal IS cancelled, so never say nothing changed.
          var byThisTool = now.W is { } nw && nw.Principal.Status.Status == WithdrawStatus.Cancel && nw.Principal.Complete?.Note == Note;
          if (now.Kind == Kind.Done)
            return Describe(p, RemakeOutcome.Changed, "another run of this tool already re-made this withdrawal; this run changed nothing",
              DonePlan(now)) with { NewWithdrawalId = now.Existing?.Principal.Id };
          if (byThisTool)
            return Describe(p, RemakeOutcome.CancelledNotRemade,
              "the withdrawal is cancelled by this tool (a concurrent run, or an answer that was lost) and its money is back in the wallet, "
              + "but the new card withdrawal is not created yet: re-run the tool (dry run first) to finish it"
              + (now.Kind == Kind.Resume ? string.Empty : $" [{now.Reason}]"), p.Split);
          return now.W?.Principal.Status.Status != WithdrawStatus.Pending
            ? Describe(p, RemakeOutcome.Changed, $"the withdrawal is no longer Pending (status {now.W?.Principal.Status.Status}); nothing was changed")
            : Describe(p, RemakeOutcome.Failed, cancelled.FailureOrDefault()!.Message);
        }
      }

      // (b) + (c): the card withdrawal, for what the card source takes of this money
      return await this.Create(p);
    }
    catch (Exception ex)
    {
      return Describe(p, RemakeOutcome.Failed, ex.Message);
    }
  }

  // After the cancel (or a resume): the old money is usable again; quote the REAL state fresh and create.
  private async Task<RemakeEntry> Create(Plan p)
  {
    var w = p.W!;
    var planned = p.Split!;
    var requestId = CardRequestId(p.Id);
    WithdrawalPrincipal? created = null;
    try
    {
      // a card withdrawal already there (a racing run, or this run's retry) is replayed, never duplicated
      var existing = await scope.Run(unit => unit.FindByClientRequest(w.Wallet.Id, requestId));
      if (existing != null) return await this.Finish(p, existing.Principal, planned);

      if (planned.CardAmount > 0m)
      {
        var made = await scope.Run(async unit =>
        {
          var quote = await unit.Quote(w, true, true);
          if (quote.IsFailure()) return new Made(null, quote.FailureOrDefault()!.Message);
          var q = quote.SuccessOrDefault();
          if (q.Plan.CardAmount != planned.CardAmount)
            return new Made(null, $"the card part moved after the cancel (planned {planned.CardAmount:0.00}, now {q.Plan.CardAmount:0.00})");
          var result = await unit.Legs.CreateWithOutcome(w.User.Id,
            CreatePiecesWithdrawal.FromSource(CardSource, planned.CardAmount, q.QuoteHash, null, null, requestId) with { RemadeFrom = p.Id });
          if (result.IsFailure()) return new Made(null, Describe(result.FailureOrDefault()!));
          return new Made(result.SuccessOrDefault().Principal, null);
        });
        created = made.Created;
        if (created == null)
          return Describe(p, RemakeOutcome.CancelledNotRemade,
            $"the withdrawal is cancelled and its money is back in the wallet, but the new card withdrawal was not created: {made.Error}",
            planned);
      }
      else
      {
        // nothing the card can take: check it is still so on the real state before telling the customer that
        var check = await scope.Run(unit => unit.Quote(w, true, true));
        if (check.IsFailure())
          return Describe(p, RemakeOutcome.CancelledNotRemade,
            $"the withdrawal is cancelled and its money is back in the wallet, but the card part could not be checked: {check.FailureOrDefault()!.Message}", planned);
        if (check.SuccessOrDefault().Plan.CardAmount > 0m)
          return Describe(p, RemakeOutcome.CancelledNotRemade,
            "the withdrawal is cancelled and its money is back in the wallet, but the card part moved after the cancel; re-run the tool", planned);
      }
    }
    catch (Exception ex)
    {
      return Describe(p, RemakeOutcome.CancelledNotRemade,
        $"the withdrawal may be cancelled and its money back in the wallet, but the new card withdrawal was not created: {ex.Message}", planned);
    }
    return await this.Finish(p, created, planned);
  }

  // The money side is done and final. The notice is claimed once and a failure of it is reported, not fatal.
  private async Task<RemakeEntry> Finish(Plan p, WithdrawalPrincipal? made, RemakePlan planned)
  {
    var legs = made == null
      ? planned.Legs
      : made.Legs.Where(l => l.Rail == WithdrawalLegRail.Card).Select(ToLeg).ToArray();
    var original = p.W!.Principal.Record.Amount;
    var card = made?.Record.Amount ?? 0m;
    var actual = planned with
    {
      CardAmount = card, Legs = legs, Fee = legs.Sum(l => l.Fee), Net = legs.Sum(l => l.AbsorbedByFee ? 0m : l.Net),
      Remainder = Math.Max(0m, original - card),
    };
    var outcome = made == null ? RemakeOutcome.WalletOnly
      : actual.Remainder > 0m ? RemakeOutcome.RemadeCardOnly : RemakeOutcome.Remade;
    var entry = Describe(p, outcome, null, actual) with { NewWithdrawalId = made?.Id };
    // with notifyCustomers the notice claim is the marker (as before); without it nothing else would remember
    if (made == null && !this.notify)
    {
      try { await scope.Run(async unit => { await unit.MarkRemade(p.Id); return 0; }); }
      catch (Exception)
      {
        entry = entry with { Reason = "the finished marker could not be written: do not re-run this id until it is checked by hand" };
      }
    }
    return await this.Notify(entry, p, actual);
  }

  // set by Run for the whole (sequential) apply: whether this run may email the customers
  private bool notify;

  private async Task<RemakeEntry> Notify(RemakeEntry entry, Plan p, RemakePlan actual)
  {
    if (!this.notify) return entry;
    try
    {
      return await scope.Run(async unit =>
      {
        // RE-READ: the notice goes to the customer's current address, and only for a withdrawal that is really
        // cancelled by this tool
        var fresh = await unit.Withdrawals.Get(p.Id, null);
        var w = fresh.IsSuccess() ? fresh.SuccessOrDefault() : null;
        if (w == null) return entry with { EmailError = "could not reload the withdrawal to send the notice" };
        if (w.Principal.Status.Status != WithdrawStatus.Cancel || w.Principal.Complete?.Note != Note)
          return entry with { EmailError = "the withdrawal is no longer cancelled by this tool; no notice sent" };
        var model = RemadeEmailModel.From(w.Principal.Record.Amount, actual.Legs, actual.Remainder, entry.NewWithdrawalId);
        var sent = await unit.Mail.SendRemade(w, model);
        // delivery diagnostics can echo the recipient address: the report only says it failed
        return sent.IsFailure()
          ? entry with { EmailError = DeliveryFailed }
          : entry with { Email = sent.SuccessOrDefault() };
      });
    }
    catch (Exception) { return entry with { EmailError = DeliveryFailed }; }
  }

  public const string DeliveryFailed = "the notice email could not be delivered";

  private static string Describe(Exception e) =>
    e is WithdrawalPiecesException pe ? $"{pe.Code}: {pe.Message}" : e.Message;

  // ---------------------------------------------------------------- hash + token

  private static bool Same(Plan a, Plan b) => Line(a) == Line(b);

  private static string D(decimal v) => v.ToString("0.########", CultureInfo.InvariantCulture);

  // everything the owner reviewed for one id; nothing time-dependent (no synced-at, no token times)
  private static string Line(Plan p)
  {
    var sb = new StringBuilder();
    var w = p.W;
    sb.Append(p.Id).Append('|').Append(p.Kind).Append('|')
      .Append(w?.Principal.Status.Status.ToString() ?? "-").Append('|')
      .Append(w == null ? "-" : D(w.Principal.Record.Amount)).Append('|')
      .Append(w != null && !string.IsNullOrWhiteSpace(w.User.Record.Email) ? '1' : '0').Append('|')
      .Append(p.Existing?.Principal.Id.ToString() ?? "-").Append('|');
    if (p.Split is { } s)
    {
      sb.Append(D(s.CardAmount)).Append('|').Append(D(s.Fee)).Append('|').Append(D(s.Net)).Append('|').Append(D(s.Remainder)).Append('|');
      foreach (var l in s.Legs)
        sb.Append(l.Brand).Append(':').Append(l.Last4).Append(':').Append(l.Via).Append(':').Append(D(l.Gross)).Append(':')
          .Append(D(l.Fee)).Append(':').Append(D(l.Net)).Append(':').Append(l.TopUpAt?.ToString("O", CultureInfo.InvariantCulture)).Append(',');
      sb.Append('|').Append(string.Join(',', s.RemainderReasons.OrderBy(x => x, StringComparer.Ordinal)))
        .Append('|').Append(s.RemainderPayNowable ? '1' : '0');
    }
    return sb.ToString();
  }

  private static string PlanHash(IEnumerable<Plan> plans)
  {
    var sb = new StringBuilder();
    foreach (var p in plans.OrderBy(x => x.Id)) sb.Append(Line(p)).Append('\n');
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
