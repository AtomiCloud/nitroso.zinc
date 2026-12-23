using CSharp_Result;
using Domain.Audit;
using Microsoft.Extensions.Logging;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Wallet.Lots;
using Domain.Withdrawal.Pieces;

namespace Domain.Withdrawal;

// Leg execution: approve (claim + gateway submission), fresh sync, reconcile and
// the gateway observations. Every state change runs inside transactionManager.Start
// holding the wallet row lock and then the withdrawal lock (legsRepo order);
// gateway calls happen strictly outside those locks. Net and fee money is never
// collected here: SaveAndRollup collects all net slices and then all fee slices
// exactly once, when every active leg is Completed / Skipped / Switched.
public partial class WithdrawalLegService
{
  public const int MaxLegReconcileAttempts = 8;
  private const string AirwallexGateway = "Airwallex";
  private static readonly TimeSpan PayNowResendWindow = TimeSpan.FromDays(6);
  private static readonly TimeSpan MaxLegCardRefundInFlight = TimeSpan.FromDays(30);
  private static readonly string[] CardInFlightWords = ["RECEIVED", "ACCEPTED"];
  private static readonly string[] PayNowInFlightWords = ["IN_APPROVAL", "SCHEDULED", "PROCESSING", "SENT"];

  private static bool FailedWord(string? status) =>
    status?.ToUpperInvariant() is "FAILED" or "CANCELLED" or "REJECTED" or "RETURNED";
  private static string? Clip(string? text) => text is { Length: > 4096 } ? text[..4096] : text;
  private static Result<T> StaleEvent<T>(string message) => new StalePayoutEventException(message);

  // What one fresh gateway read taught us about the payments behind the card slices.
  private sealed record LegFacts(IReadOnlyDictionary<Guid, PiecePayment> Payments, PiecesSyncResult Sync, IReadOnlySet<string> Requested);

  // One gateway submission to run after the claim transaction committed.
  private sealed record LegWork(WithdrawalLeg Leg);

  private sealed record Claim(WithdrawalPrincipal Principal, Exception? Refusal, IReadOnlyList<LegWork> Work);

  private async Task<Result<Withdrawal>> PeekPieces(Guid id)
  {
    var read = await withdrawals.Get(id, null).NullToError(id.ToString());
    if (read.IsFailure()) return read.FailureOrDefault();
    var w = read.Get();
    if (w.Principal.Flow != WithdrawalFlow.Pieces)
      return Problem("pieces_required", 409, "This operation requires a pieces withdrawal.");
    return w;
  }

  // wallet row first, then the withdrawal row
  private Task<Result<T>> Locked<T>(Guid id, string userId, Func<Withdrawal, Task<Result<T>>> body) =>
    Money<T>(async () =>
    {
      var wallet = await legsRepo.LockWallet(userId).NullToError(userId);
      if (wallet.IsFailure()) return wallet.FailureOrDefault();
      var read = await legsRepo.Lock(id).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      if (read.Get().Principal.Flow != WithdrawalFlow.Pieces)
        return Problem("pieces_required", 409, "This operation requires a pieces withdrawal.");
      return await body(read.Get());
    });

  private static IReadOnlyList<WithdrawalLeg> Replace(IReadOnlyList<WithdrawalLeg> legs, params WithdrawalLeg[] changed) =>
    legs.Select(l => changed.FirstOrDefault(c => c.Id == l.Id) ?? l).ToArray();

  private static bool HasConfirmation(WithdrawalLeg leg) => leg.Rail == WithdrawalLegRail.Card
    ? leg.Refund?.AirwallexRefundId != null
    : leg.Payout?.ConfirmationNumber != null;

  private static WithdrawalPayout NewPayout(WithdrawalLeg leg, int attempt, DateTime now, string? reference = null, string? remarks = null) =>
    new() { ConfirmationNumber = null, Fee = leg.Fee, Attempt = attempt, RequestedAt = now, Reference = reference, Remarks = remarks };

  // ---------------------------------------------------------------- facts / markers

  private TimeSpan CardWindow => new PieceSettings { CardRefundMaxAgeDays = config.CardRefundMaxAgeDays, CardRefundSafetyDays = config.CardRefundSafetyDays }.CardRailWindow;

  // The gateway intents whose fresh room the given legs actually depend on: every card leg's own intent. An intent that only an
  // expired, failed or completed leg touches is never read, so it can never block an unrelated leg.
  private IReadOnlyList<string> RoomIntents(IEnumerable<WithdrawalLeg> legs)
  {
    // Contract: only executable CARD legs need a fresh room read; a PayNow leg needs no gateway fact at all.
    return legs.Where(l => l.Rail == WithdrawalLegRail.Card)
      .SelectMany(l => l.Slices.Where(s => s.Source == LotSource.Card && s.PaymentIntentId != null).Select(s => s.PaymentIntentId!))
      .Distinct(StringComparer.Ordinal).ToArray();
  }

  // Every intent the legs' eligibility depends on: the card legs' rooms, AND the card funding behind each
  // pending PayNow slice that did not come from a PayNow deposit or an admin credit. PayNow money that came
  // from a card is only paid out once a fresh read proves the card intent still backs it (review #2/#3).
  private IReadOnlyList<string> FundingIntents(IEnumerable<WithdrawalLeg> legs)
  {
    var list = legs.ToArray();
    return RoomIntents(list).Concat(list
        .Where(l => l.Rail == WithdrawalLegRail.PayNow && l.Status is WithdrawalLegStatus.Pending or WithdrawalLegStatus.Processing)
        .SelectMany(l => l.Slices.Where(s => s.Source is not (LotSource.PayNow or LotSource.AdminCredit) && s.PaymentIntentId != null)
          .Select(s => s.PaymentIntentId!)))
      .Distinct(StringComparer.Ordinal).ToArray();
  }

  private LegFacts NoFacts(bool verified) => new(new Dictionary<Guid, PiecePayment>(),
    new PiecesSyncResult { SyncedAt = Now, Verified = verified, Facts = new Dictionary<string, GatewayIntentFact>() },
    new HashSet<string>(StringComparer.Ordinal));

  // Requested = the intents this read was ASKED for. Verification is judged per intent from its own fact,
  // never from the whole batch's flag, and only for legs whose intents were requested.
  private async Task<Result<LegFacts>> FreshFacts(Withdrawal w, IEnumerable<WithdrawalLeg> legs, bool force = false, CancellationToken ct = default)
  {
    var intents = FundingIntents(legs);
    if (intents.Count == 0) return NoFacts(true);
    var snapshot = await piecesRepo.Load(w.Wallet.UserId, ct);
    if (snapshot.IsFailure()) return snapshot.FailureOrDefault();
    if (snapshot.Get() == null) return Problem(PiecesProblem.PiecesUnavailable, 409, "The wallet has no pieces.");
    var sync = await piecesSync.Sync(w.Wallet.Id, w.Wallet.UserId, intents.ToArray(), fresh: force, ct: ct, exhaustive: true);
    return new LegFacts(snapshot.Get()!.Payments, sync, intents.ToHashSet(StringComparer.Ordinal));
  }

  private bool IntentVerified(LegFacts facts, string intent) =>
    facts.Sync.Facts.TryGetValue(intent, out var f) && f.Verified
      && facts.Sync.FetchedAt.TryGetValue(intent, out var fetched) && fetched <= Now && Now - fetched < TimeSpan.FromSeconds(60);

  // Recomputes Verified / RailChanged of every unsubmitted leg from fresh facts. Reads settings and the
  // DB fragment claims inside the caller's lock; never claims or submits anything.
  private async Task<Result<IReadOnlyList<WithdrawalLeg>>> Markers(Withdrawal w, LegFacts facts)
  {
    var p = w.Principal;
    var settingsR = await settingsRepo.GetCurrent();
    if (settingsR.IsFailure()) return settingsR.FailureOrDefault();
    var settings = settingsR.Get()?.Record ?? WithdrawalSettingsRecord.Default;
    var window = CardWindow;
    var now = Now;
    var pending = p.Legs.Where(l => l.Status == WithdrawalLegStatus.Pending && !l.AbsorbedByFee).ToArray();
    // The room belongs to the gateway INTENT. Re-read every payment row of the wallet on it (lot or not) with
    // ALL its fragments under the wallet lock, so claims made since the quote are never missed.
    var rowsByIntent = new Dictionary<string, IReadOnlyList<PiecePayment>>(StringComparer.Ordinal);
    PiecesSnapshot? snapshot = null;
    if (pending.Length > 0)
    {
      var snapshotR = await piecesRepo.Load(w.Wallet.UserId);
      if (snapshotR.IsFailure()) return snapshotR.FailureOrDefault();
      if (snapshotR.Get() == null) return Problem(PiecesProblem.PiecesUnavailable, 409, "The wallet has no pieces.");
      snapshot = snapshotR.Get()!;
      foreach (var g in snapshot.Payments.Values.Where(x => x.Gateway == AirwallexGateway).GroupBy(x => x.IntentId, StringComparer.Ordinal))
        rowsByIntent[g.Key] = g.ToArray();
    }
    // one budget per intent, shared by every pending card leg on it (oldest leg first), then by the
    // card-funded PayNow slices: card legs are judged first so PayNow never takes room a card leg needs
    var roomLeft = new Dictionary<string, decimal>(StringComparer.Ordinal);
    var fundLeft = new Dictionary<string, decimal>(StringComparer.Ordinal);
    var changed = new List<WithdrawalLeg>();
    foreach (var leg in pending.OrderBy(l => l.Rail == WithdrawalLegRail.Card ? 0 : 1).ThenBy(l => l.LegNo))
    {
      bool verified; string? reason = null;
      if (leg.Rail == WithdrawalLegRail.Card)
      {
        var slice = leg.Slices.FirstOrDefault();
        if (slice?.PaymentId == null || slice.PaymentIntentId == null || !rowsByIntent.TryGetValue(slice.PaymentIntentId, out var rows)
          || rows.All(r => r.PaymentId != slice.PaymentId))
        {
          verified = true;
          reason = PieceReason.NoRefundRoom;
        }
        else
        {
          var eval = IntentRoom.Evaluate(slice.PaymentIntentId, rows, facts.Sync);
          verified = eval.Verified && IntentVerified(facts, slice.PaymentIntentId); // re-age after the wallet lock
          if (!roomLeft.TryGetValue(slice.PaymentIntentId, out var left)) left = eval.Room;
          // the same whole-piece rules as the quote: policy, age, then a failed card refund on the intent
          reason = verified && eval.ForeignLoss > 0m ? PieceReason.FundingReversed
            : !settings.CardRefundEnabled ? PieceReason.CardRefundDisabled
            : slice.PieceCreatedAt + window <= now ? PieceReason.TooOld
            : eval.CardRefundFailed ? PieceReason.CardRefundFailed
            : verified && WithdrawalQuoter.Cents(left) < leg.Net ? PieceReason.NoRefundRoom : null;
          roomLeft[slice.PaymentIntentId] = reason == null ? left - leg.Net : left;
        }
      }
      else
      {
        // A PayNow leg is cash: each slice's funding is judged on its lot's CURRENT classification
        // (a method backfill may have reclassified it since the quote), and card money must prove it.
        (verified, reason) = PayNowFunding(leg, snapshot!, rowsByIntent, facts, settings, window, now, roomLeft, fundLeft);
      }
      // The marker describes CURRENT eligibility: a reason sets it, a fresh verified read with no reason clears it
      // (policy disabled then re-enabled), and an unverified read keeps what was known rather than falsely clearing.
      var next = reason != null
        ? leg with { Verified = verified, RailChanged = true, RailChangedReason = reason }
        : verified
          ? leg with { Verified = true, RailChanged = false, RailChangedReason = null }
          : leg with { Verified = false };
      if (next != leg) changed.Add(next);
    }
    var pendingIds = pending.Select(l => l.Id).ToHashSet();
    foreach (var leg in p.Legs.Where(l => !l.AbsorbedByFee && !pendingIds.Contains(l.Id)
      && l.Status is not (WithdrawalLegStatus.SwitchedToPayNow or WithdrawalLegStatus.Cancelled or WithdrawalLegStatus.ReturnedToWallet)))
    {
      // only a leg whose intents this read was asked for is re-judged; an unread (expired / failed / completed) one is left alone
      var intents = RoomIntents([leg]);
      if (intents.Count == 0 || !intents.All(facts.Requested.Contains)) continue;
      var verified = intents.All(i => IntentVerified(facts, i));
      if (verified != leg.Verified) changed.Add(leg with { Verified = verified });
    }
    return Replace(p.Legs, changed.ToArray()).ToArray();
  }

  // Review #2/#3/#6: may this pending PayNow leg pay cash NOW? A reason refuses it (leg_rail_changed);
  // unverified refuses it (sync_unverified). Per slice, by the lot's CURRENT source:
  //   PayNow / AdminCredit  fine
  //   Promo                 promo (never cash)
  //   Unknown               fine once at least the card window old (WithdrawalQuoter.UnknownSourceIsPayNow,
  //                         the quote's rule); younger: unknown_source (not cash until classified)
  //   other                 unknown_source (not cash until classified)
  //   Card                  no gateway payment: funding_unverified; no fresh verified fact: unverified;
  //                         the card rail is open again (refunds enabled, young enough, no failed refund):
  //                         card_rail_available (re-quote); the intent no longer backs the slice after the
  //                         card legs and the money still held on its pieces: funding_reversed
  private (bool Verified, string? Reason) PayNowFunding(WithdrawalLeg leg, PiecesSnapshot snapshot,
    IReadOnlyDictionary<string, IReadOnlyList<PiecePayment>> rowsByIntent, LegFacts facts, WithdrawalSettingsRecord settings,
    TimeSpan window, DateTime now, Dictionary<string, decimal> roomLeft, Dictionary<string, decimal> fundLeft)
  {
    var verified = true;
    var railOpen = false; // a soft reason: every other slice (and this one's backing) is still checked
    var lots = snapshot.Lots.ToDictionary(l => l.Id);
    foreach (var slice in leg.Slices)
    {
      var lot = lots.GetValueOrDefault(slice.LotId);
      switch (lot?.Source ?? slice.Source)
      {
        case LotSource.PayNow or LotSource.AdminCredit: continue;
        case LotSource.Card: break;
        case LotSource.Promo: return (true, PieceReason.Promo);
        case LotSource.Unknown when WithdrawalQuoter.UnknownSourceIsPayNow(lot?.CreatedAt ?? slice.PieceCreatedAt, window, now): continue;
        default: return (true, PieceReason.UnknownSource);
      }
      var paymentId = lot?.PaymentId ?? slice.PaymentId;
      var payment = paymentId is Guid id && snapshot.Payments.TryGetValue(id, out var p) && p.Gateway == AirwallexGateway ? p : null;
      if (payment == null || !rowsByIntent.TryGetValue(payment.IntentId, out var rows)) return (true, PieceReason.FundingUnverified);
      var intent = payment.IntentId;
      var eval = IntentRoom.Evaluate(intent, rows, facts.Sync);
      if (!(eval.Verified && IntentVerified(facts, intent)))
      {
        verified = false; // never vouched for without a fresh read of THIS card intent
        continue;
      }
      if (eval.ForeignLoss > 0m) return (true, PieceReason.FundingReversed);
      var createdAt = lot?.CreatedAt ?? slice.PieceCreatedAt;
      var closed = !settings.CardRefundEnabled ? PieceReason.CardRefundDisabled
        : createdAt + window <= now ? PieceReason.TooOld
        : eval.CardRefundFailed ? PieceReason.CardRefundFailed
        : null;
      if (closed == null) railOpen = true;
      if (!fundLeft.TryGetValue(intent, out var left))
        left = (roomLeft.TryGetValue(intent, out var afterCards) ? afterCards : eval.Room) - Owned(snapshot, intent);
      if (WithdrawalQuoter.Cents(left) < slice.Amount) return (true, PieceReason.FundingReversed);
      fundLeft[intent] = left - slice.Amount;
    }
    // funding that is gone or unproven (returned above) outranks a reopened card rail, which only asks
    // for a re-quote of a pending leg and does not stop the re-send of a claimed one
    return (verified, railOpen ? PieceReason.CardRailAvailable : null);
  }

  private async Task<Exception?> RedriveFunding(Withdrawal w, LegFacts facts, IReadOnlyList<WithdrawalLeg> legs)
  {
    var settingsR = await settingsRepo.GetCurrent();
    if (settingsR.IsFailure()) return settingsR.FailureOrDefault();
    var settings = settingsR.Get()?.Record ?? WithdrawalSettingsRecord.Default;
    var snapshotR = await piecesRepo.Load(w.Wallet.UserId);
    if (snapshotR.IsFailure()) return snapshotR.FailureOrDefault();
    if (snapshotR.Get() is not { } snapshot) return Problem(PiecesProblem.PiecesUnavailable, 409, "The wallet has no pieces.");
    var rowsByIntent = snapshot.Payments.Values.Where(x => x.Gateway == AirwallexGateway).GroupBy(x => x.IntentId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => (IReadOnlyList<PiecePayment>)g.ToArray(), StringComparer.Ordinal);
    var roomLeft = new Dictionary<string, decimal>(StringComparer.Ordinal);
    var fundLeft = new Dictionary<string, decimal>(StringComparer.Ordinal);
    foreach (var leg in legs.OrderBy(l => l.LegNo))
    {
      var (verified, reason) = PayNowFunding(leg, snapshot, rowsByIntent, facts, settings, CardWindow, Now, roomLeft, fundLeft);
      // a card rail that reopened after the claim does not stop the re-send of the SAME request: only
      // funding that is no longer proven or is gone does
      if (reason != null && reason != PieceReason.CardRailAvailable)
        return Problem("leg_rail_changed", 409, $"PayNow leg {leg.LegNo} cannot be re-sent: its funding is not eligible ({reason}). Reconcile it or resolve it manually.");
      if (!verified)
        return Problem("sync_unverified", 409, $"Fresh gateway data is missing for the funding of PayNow leg {leg.LegNo}. Re-sync and try again.");
    }
    return null;
  }

  // Card money on this intent still in the customer's hands (usable, or held by a booking that may return):
  // the intent must back it before any of its money leaves as cash.
  private static decimal Owned(PiecesSnapshot snapshot, string intent) =>
    snapshot.Lots.Where(l => l.Source == LotSource.Card && l.PaymentId is Guid id
        && snapshot.Payments.TryGetValue(id, out var p) && p.Gateway == AirwallexGateway && p.IntentId == intent)
      .Sum(l => l.Usable + l.BookingReserve);

  // ---------------------------------------------------------------- approve

  private async Task<Result<WithdrawalPrincipal>> ApproveCore(Guid id, string? payeeName, IReadOnlyList<ExpectedWithdrawalLeg>? expectedLegs)
  {
    if (!config.Enabled) return Problem(PiecesProblem.NotEnabled, 400, "Withdrawal by pieces is not enabled.");
    if (payeeName != null) return Problem("payee_name_invalid", 400, "Update PayNow details before approval; pieces withdrawals do not accept a payeeName override.");
    var peek = await PeekPieces(id);
    if (peek.IsFailure()) return peek.FailureOrDefault();
    var before = peek.Get();
    if (!MatchesExpected(before.Principal, expectedLegs)) return LegsChanged();
    if (BeneficiaryChanged(before.Principal, expectedLegs)) return BeneficiaryMoved();
    if (before.Principal.Status.Status is WithdrawStatus.Completed or WithdrawStatus.Rejected or WithdrawStatus.Cancel
      || before.Principal.ReserveCollectedAt != null || before.Principal.Complete != null)
      return new InvalidWithdrawalOperationException(
        "Approve requires a withdrawal that is Pending, Processing or waiting for manual intervention.",
        before.Principal.Status.Status, WithdrawalOperations.Approve);
    if (before.Principal.Legs.Any(l => l.PostSettlementFailure || l.Payout?.PostSettlementFailure == true))
      return new InvalidWithdrawalOperationException(
        "A leg failed after settlement and requires manual finance reconciliation.",
        before.Principal.Status.Status, WithdrawalOperations.Approve);
    if (before.Principal.Legs.Any(l => l.LateSettlementOpen)) return WithdrawalsFrozen();
    // #14: read the wallet's recently returned attempts BEFORE any money moves: a late settlement found here
    // freezes the wallet right now (checked again under the lock in ClaimLegs).
    var wallet = await ProbeWalletReturns(before);
    if (wallet.IsFailure()) return wallet.FailureOrDefault();

    // Fresh gateway read OUTSIDE the claim transaction.
    // Only the executable legs' intents are read: nothing else may block them.
    var unsubmitted = before.Principal.Legs.Where(l => Executable(before.Principal, l)).ToArray();
    LegFacts? facts = null;
    if (unsubmitted.Length > 0)
    {
      // Review #3: a wallet frozen by an unresolved funding loss is refused before any gateway read
      // (re-checked under the wallet lock in ClaimLegs, which is the authoritative check).
      if (fundingLoss != null)
      {
        var lossFrozen = await fundingLoss.IsWalletFrozen(before.Wallet.Id);
        if (lossFrozen.IsFailure()) return lossFrozen.FailureOrDefault();
        if (lossFrozen.Get()) return FundingFrozen();
      }
      var freshR = await FreshFacts(before, unsubmitted);
      if (freshR.IsFailure()) return freshR.FailureOrDefault();
      facts = freshR.Get();
    }

    var claimed = await Locked<Claim>(id, before.Wallet.UserId, w => ClaimLegs(w, facts, expectedLegs));
    if (claimed.IsFailure()) return claimed.FailureOrDefault();
    var claim = claimed.Get();
    // Markers were committed above; refuse only now, and never with any leg claimed.
    if (claim.Refusal != null) return claim.Refusal;

    Exception? firstFailure = null;
    var userId = before.Wallet.UserId;
    foreach (var work in claim.Work.OrderBy(x => x.Leg.LegNo))
    {
      // One outbound send per withdrawal at a time, OUTSIDE every money transaction (payout lock first, then the
      // wallet lock inside the short transactions): a concurrent first send and re-drive cannot race, and the lock
      // is released before any follow-up or effect.
      Sent sent;
      await using (var held = payoutLock != null ? await payoutLock.Lock(id) : null)
        sent = work.Leg.Rail == WithdrawalLegRail.Card
          ? await SubmitRefund(id, userId, work.Leg)
          : await SubmitPayout(id, userId, work.Leg);
      var failure = sent.Failure ?? (sent.After == null ? null : await sent.After());
      firstFailure ??= failure;
    }
    if (firstFailure != null) return firstFailure;
    var reread = await withdrawals.Get(id, null).NullToError(id.ToString());
    if (reread.IsFailure()) return reread.FailureOrDefault();
    return reread.Get().Principal;
  }

  // The legs an Approve click can act on right now: unsubmitted, or submitted without any confirmation and
  // still inside the gateway's idempotency window. A leg past that window is reconciled, never re-sent,
  // and neither blocks nor is part of what the approver reviewed.
  private bool Executable(WithdrawalPrincipal p, WithdrawalLeg l) => l.IsExecutable(Now);

  private bool MatchesExpected(WithdrawalPrincipal p, IReadOnlyList<ExpectedWithdrawalLeg>? expected)
  {
    // Explicit review is mandatory: no snapshot, no approval (an empty list means "no executable leg").
    if (expected == null) return false;
    var current = p.Legs.Where(l => Executable(p, l)).ToArray();
    return expected.Count == current.Length
      && expected.Select(e => e.LegId).Distinct().Count() == expected.Count
      && expected.All(e => current.Any(l => l.Id == e.LegId && l.Status == e.Status && l.Gross == e.Gross && l.Net == e.Net));
  }

  private static WithdrawalPiecesException LegsChanged() => Problem("legs_changed", 409,
    "The withdrawal legs changed. Reload and review the current legs before approving.");

  // The beneficiary every executable PayNow leg would be paid to must still be the one the approver reviewed.
  private bool BeneficiaryChanged(WithdrawalPrincipal p, IReadOnlyList<ExpectedWithdrawalLeg>? expected)
  {
    if (expected == null) return false;
    foreach (var leg in p.Legs.Where(l => l.Rail == WithdrawalLegRail.PayNow && Executable(p, l)))
    {
      var snapshot = expected.Single(e => e.LegId == leg.Id).PayNow;
      if (snapshot == null) return true;
      var reviewed = Details(snapshot.FullName, snapshot.Phone, true);
      if (reviewed.IsFailure()) return true;
      var (name, phone) = reviewed.Get();
      if ((leg.PayNowFullName ?? p.Record.PayeeName) != name || (leg.PayNowPhone ?? p.Record.PayNowNumber) != phone) return true;
    }
    return false;
  }

  private static WithdrawalPiecesException FundingFrozen() => Problem(PieceReason.FundingFrozen, 409,
    "A refund or dispute zinc did not make is recorded on this wallet's funding. An admin must resolve it before money can leave.");

  private static WithdrawalPiecesException BeneficiaryMoved() => Problem("beneficiary_changed", 409,
    "The PayNow beneficiary changed. Review the current name and number before approving.");

  private async Task<Result<Claim>> ClaimLegs(Withdrawal w, LegFacts? facts, IReadOnlyList<ExpectedWithdrawalLeg>? expectedLegs)
  {
    var p = w.Principal;
    var now = Now;
    if (!MatchesExpected(p, expectedLegs)) return LegsChanged();
    // The beneficiary is re-read under the lock: a concurrent change moves no money.
    if (BeneficiaryChanged(p, expectedLegs)) return BeneficiaryMoved();
    if (p.ReserveCollectedAt != null || p.Complete != null || p.Status.Status is WithdrawStatus.Completed or WithdrawStatus.Rejected or WithdrawStatus.Cancel
      || p.Legs.Any(l => l.PostSettlementFailure || l.Payout?.PostSettlementFailure == true))
      return new InvalidWithdrawalOperationException("Approve is not allowed in the current state.", p.Status.Status, WithdrawalOperations.Approve);

    // #14: no money leaves a wallet that has an unresolved late settlement (under the wallet lock, so a
    // concurrent late-settlement commit is seen)
    if (p.Legs.Any(l => l.LateSettlementOpen)) return WithdrawalsFrozen();
    var frozen = await legsRepo.HasOpenLateSettlement(w.Wallet.Id);
    if (frozen.IsFailure()) return frozen.FailureOrDefault();
    if (frozen.Get()) return WithdrawalsFrozen();
    var legs = p.Legs;
    var pending = legs.Where(l => l.Status == WithdrawalLegStatus.Pending && !l.AbsorbedByFee && !l.HandHeld).OrderBy(l => l.LegNo).ToArray();
    // Re-drive only inside the gateway idempotency window, on BOTH rails: the same attempt, request id and payload.
    var redrive = legs.Where(l => l.Status == WithdrawalLegStatus.Processing && Executable(p, l)).OrderBy(l => l.LegNo).ToArray();
    var pastWindow = legs.Where(l => l.Status == WithdrawalLegStatus.Processing && !l.PostSettlementFailure && !HasConfirmation(l)
      && !FailedWord(l.Payout?.GatewayStatus) && !Executable(p, l)).ToArray();
    if (pending.Length == 0 && redrive.Length == 0)
    {
      // Only a leg past its window left: say why nothing was sent. Otherwise a click on confirmed legs is a no-op.
      if (pastWindow.Length > 0)
        return new InvalidWithdrawalOperationException("This attempt is too old to safely resend. Reconcile the leg or resolve it manually.", p.Status.Status, WithdrawalOperations.Approve);
      return new Claim(p, null, []);
    }
    // An unresolved refund / dispute zinc did not make on this wallet's funding: nothing is sent or re-sent
    // on either rail until an admin resolves it (review #3). Read under the wallet lock.
    if (fundingLoss != null)
    {
      var lossFrozen = await fundingLoss.IsWalletFrozen(w.Wallet.Id);
      if (lossFrozen.IsFailure()) return lossFrozen.FailureOrDefault();
      if (lossFrozen.Get())
        return FundingFrozen();
    }
    // PayNow switched off: no PayNow attempt or re-drive, and nothing else is claimed either.
    if (pending.Concat(redrive).Any(l => l.Rail == WithdrawalLegRail.PayNow))
    {
      var policy = await settingsRepo.GetCurrent();
      if (policy.IsFailure()) return policy.FailureOrDefault();
      if ((policy.Get()?.Record ?? WithdrawalSettingsRecord.Default).PayNowMode == PayNowMode.Disabled)
        return Problem(PiecesProblem.PieceNotWithdrawable, 400, "PayNow withdrawals are currently disabled.");
    }

    if (pending.Length > 0 || redrive.Length > 0)
    {
      var marked = await Markers(w, facts ?? NoFacts(false));
      if (marked.IsFailure()) return marked.FailureOrDefault();
      var markedLegs = marked.Get();
      var pendingIds = pending.Select(l => l.Id).ToHashSet();
      var now1 = markedLegs.Where(l => pendingIds.Contains(l.Id)).ToArray();
      var changedMarkers = !markedLegs.SequenceEqual(legs) || p.SyncedAt != facts?.Sync.SyncedAt;
      p = p with { SyncedAt = facts?.Sync.SyncedAt ?? p.SyncedAt };
      w = w with { Principal = p };
      Exception? refusal = null;
      if (now1.Any(l => l.RailChanged))
        refusal = Problem("leg_rail_changed", 409,
          "A leg can no longer use its card rail: " + string.Join(", ", now1.Where(l => l.RailChanged).Select(l => $"leg {l.LegNo} ({l.RailChangedReason})")) + ".");
      else if (markedLegs.Any(l => Executable(p, l) && !l.Verified))
        refusal = Problem("sync_unverified", 409, "Fresh gateway data is missing for legs "
          + string.Join(", ", markedLegs.Where(l => Executable(p, l) && !l.Verified).Select(l => l.LegNo)) + ". Re-sync and try again.");
      if (refusal != null)
      {
        if (!changedMarkers) return new Claim(p, refusal, []);
        var saved = await SaveAndRollup(w, markedLegs);
        if (saved.IsFailure()) return saved.FailureOrDefault();
        return new Claim(saved.Get(), refusal, []);
      }
      legs = markedLegs;
      if (changedMarkers)
      {
        pending = markedLegs.Where(l => pendingIds.Contains(l.Id)).OrderBy(l => l.LegNo).ToArray();
        var redriveIds = redrive.Select(l => l.Id).ToHashSet();
        redrive = markedLegs.Where(l => redriveIds.Contains(l.Id)).OrderBy(l => l.LegNo).ToArray();
      }
    }

    // Review #2/#3: a re-drive of an unconfirmed PayNow leg may be the FIRST real send (a claim committed but
    // never submitted), so its card funding must still be eligible now. Nothing is claimed or changed on refusal;
    // an already-existing payout stays with reconcile.
    var redrivePayNow = redrive.Where(l => l.Rail == WithdrawalLegRail.PayNow).ToArray();
    if (redrivePayNow.Length > 0 && await RedriveFunding(w, facts ?? NoFacts(false), redrivePayNow) is { } ineligible)
      return ineligible;

    // Validate every PayNow submission BEFORE any leg is claimed or any fragment planned.
    var paynow = new Dictionary<Guid, (string Name, string Phone)>();
    foreach (var leg in pending.Concat(redrive).Where(l => l.Rail == WithdrawalLegRail.PayNow))
    {
      var legName = leg.PayNowFullName ?? p.Record.PayeeName;
      var phone = leg.PayNowPhone ?? p.Record.PayNowNumber;
      if (string.IsNullOrWhiteSpace(legName) || string.IsNullOrWhiteSpace(phone))
        return Problem("paynow_details_required", 400, "The legal PayNow name and mobile number are required.");
      if (!PayNowTransferFields.ValidPayeeName(legName))
        return Problem("payee_name_invalid", 400, "The PayNow name must contain 2–140 valid name characters.");
      var isRedrive = leg.Status == WithdrawalLegStatus.Processing;
      if (isRedrive)
      {
        // The complete request stays unchanged on a re-drive, and Airwallex only deduplicates for seven days.
        if (leg.PayNowFullName != null && legName != leg.PayNowFullName)
          return new InvalidWithdrawalOperationException("The payee name cannot change while a transfer may be in flight.", p.Status.Status, WithdrawalOperations.Approve);
        if (now - (leg.Payout?.RequestedAt ?? p.CreatedAt) >= PayNowResendWindow)
          return new InvalidWithdrawalOperationException("This attempt is too old to safely resend. Reconcile the transfer or resolve it manually.", p.Status.Status, WithdrawalOperations.Approve);
      }
      paynow[leg.Id] = (legName, phone);
    }

    var changed = new List<WithdrawalLeg>();
    var work = new List<LegWork>();
    var fragments = new List<WithdrawalRefundFragment>();
    foreach (var leg in pending)
    {
      var attempt = leg.Attempt + 1;   // the only place an attempt is ever incremented
      if (leg.Rail == WithdrawalLegRail.Card)
      {
        var slice = leg.Slices.Single();
        var fragment = new WithdrawalRefundFragment
        {
          Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = slice.PaymentId!.Value, PaymentIntentId = slice.PaymentIntentId!,
          AirwallexRefundId = null, RequestId = WithdrawalLegRequestId.Format(p.Id, leg.LegNo, attempt),
          Amount = leg.Net, Status = RefundFragmentStatus.Created, CreatedAt = now, SettledAt = null,
        };
        fragments.Add(fragment);
        var next = leg with { Status = WithdrawalLegStatus.Processing, Attempt = attempt, RefundFragmentId = fragment.Id,
          Refund = fragment, Payout = NewPayout(leg, attempt, now) };
        changed.Add(next);
        work.Add(new LegWork(next));
      }
      else
      {
        var (legName, phone) = paynow[leg.Id];
        var (reference, remarks) = PayNowTransferFields.Build(p.Id, leg.Gross, leg.Fee);
        var next = leg with { Status = WithdrawalLegStatus.Processing, Attempt = attempt, PayNowFullName = legName, PayNowPhone = phone,
          Payout = NewPayout(leg, attempt, now, reference, remarks) };
        changed.Add(next);
        work.Add(new LegWork(next));
      }
    }
    foreach (var leg in redrive)
    {
      var next = leg;
      if (leg.Rail == WithdrawalLegRail.PayNow)
      {
        var (legName, phone) = paynow[leg.Id];
        next = leg with { PayNowFullName = legName, PayNowPhone = phone };
      }
      if (next.Payout is { ReconcileAttempts: > 0 } payout) next = next with { Payout = payout with { ReconcileAttempts = 0 } };
      if (next != leg) changed.Add(next);
      work.Add(new LegWork(next));
    }
    // Rows are committed with the claim, BEFORE any gateway call: no row means no refund exists.
    if (fragments.Count > 0)
    {
      var created = await refunds.CreateMany(fragments);
      if (created.IsFailure()) return created.FailureOrDefault();
    }
    var saved2 = await SaveAndRollup(w, Replace(legs, changed.ToArray()));
    if (saved2.IsFailure()) return saved2.FailureOrDefault();
    // the approval decision, committed with the claim BEFORE any gateway call (one row per approve)
    var sending = work.Select(x => x.Leg).OrderBy(l => l.LegNo).ToArray();
    var approved = await audit.RecordOrSkip(AdminAuditPass.ForWithdrawal(w, AdminAuditTypes.WithdrawalApprove,
      pending.Length > 0 ? "approved" : "redrive", new Dictionary<string, string?>
      {
        ["legs"] = string.Join(";", sending.Select(l => $"{l.Id}:{l.LegNo}:{l.Rail}:{AdminAuditEntry.Money(l.Gross)}:{AdminAuditEntry.Money(l.Net)}:{l.Attempt}")),
        ["legDetail"] = AdminAuditPass.LegDetail(sending),
        ["legCount"] = sending.Length.ToString(),
        ["redriveCount"] = redrive.Length.ToString(),
        ["sendingGross"] = AdminAuditEntry.Money(sending.Sum(l => l.Gross)),
        ["sendingNet"] = AdminAuditEntry.Money(sending.Sum(l => l.Net)),
      }) with
    {
      LegId = sending.Length == 1 ? sending[0].Id : null,
      Fee = sending.Sum(l => l.Fee),
      Beneficiaries = paynow.Values.Select(b => new PayNowBeneficiary(b.Name, b.Phone)).ToArray(),
    });
    if (approved.IsFailure()) return approved.FailureOrDefault()!;
    return new Claim(saved2.Get(), null, work);
  }

  // The outcome of one outbound send: a failure to surface, and follow-up processing of what the gateway
  // answered synchronously. The follow-up runs AFTER the per-withdrawal send lock is released, because a
  // FAILED observation takes that same lock.
  private sealed record Sent(Exception? Failure, Func<Task<Exception?>>? After = null);

  // Immediately before an outbound POST: the exact leg, attempt and request id must STILL be an unconfirmed
  // Processing leg inside its six day idempotency window. A callback that landed while this send was queued,
  // or earlier slow work that pushed this send past the cutoff, skips the POST (leg == null, no failure).
  private sealed record Dispatch(WithdrawalLeg Leg, bool First);

  private async Task<(WithdrawalLeg? Leg, Exception? Failure, bool First)> StillSendable(Guid id, string userId, WithdrawalLeg sent)
  {
    var ready = await Locked<Dispatch?>(id, userId, async w => {
      var principal = w.Principal;
      if (principal.ReserveCollectedAt != null || principal.Legs.Any(l => l.PostSettlementFailure || l.Payout?.PostSettlementFailure == true))
        return (Dispatch?)null;
      var leg = principal.Legs.SingleOrDefault(l => l.LegNo == sent.LegNo);
      if (leg == null || leg.Id != sent.Id || leg.Attempt != sent.Attempt || leg.Status != WithdrawalLegStatus.Processing
        || principal.Status.Status is WithdrawStatus.Completed or WithdrawStatus.Rejected or WithdrawStatus.Cancel
        || !leg.IsExecutable(Now) || leg.GetRequestId() != sent.GetRequestId()) return (Dispatch?)null;
      if (leg.DispatchStartedAt != null) return new Dispatch(leg, false);
      // Persist BEFORE the network under the send mutex. A newer approval may
      // dispatch before older queued work; claim order is not proof of first send.
      var marked = leg with { DispatchStartedAt = Now };
      var saved = await legsRepo.Save(principal with { Legs = Replace(principal.Legs, marked) });
      return saved.IsFailure() ? saved.FailureOrDefault() : new Dispatch(saved.Get().Legs.Single(l => l.Id == leg.Id), true);
    });
    return ready.IsFailure() ? (null, ready.FailureOrDefault(), false) : (ready.Get()?.Leg, null, ready.Get()?.First == true);
  }

  // Gateway call for one card leg. ANY create failure leaves the leg Processing (never classified as definitive).
  private async Task<Sent> SubmitRefund(Guid id, string userId, WithdrawalLeg queued)
  {
    var (leg, stale, _) = await StillSendable(id, userId, queued);
    if (leg == null) return new Sent(stale);
    var read = await refunds.GetByRequestId(leg.GetRequestId());
    if (read.IsFailure()) return new Sent(read.FailureOrDefault());
    var fragment = read.Get();
    if (fragment == null || fragment.WithdrawalId != id || fragment.Amount != leg.Net
      || (leg.RefundFragmentId != null && leg.RefundFragmentId != fragment.Id))
      return new Sent(new InvalidOperationException($"Leg {leg.LegNo} has no matching persisted refund fragment."));
    if (fragment.AirwallexRefundId != null || fragment.Status != RefundFragmentStatus.Created) return new Sent(null);
    if (!leg.IsExecutable(Now)) return new Sent(null);
    var created = await refundGateway.CreateRefund(new RefundRequest
    {
      RequestId = fragment.RequestId, PaymentIntentId = fragment.PaymentIntentId, Amount = fragment.Amount,
    });
    if (created.IsFailure())
    {
      var failure = created.FailureOrDefault()!;
      var diagnostic = failure is RefundCreateFailedException rcfe ? rcfe.Diagnostic : "Airwallex refund creation failed (see API logs)";
      // Fenced: a callback may have bound an id or decided the refund while this response was lost.
      var noted = await Locked<WithdrawalPrincipal>(id, userId, async w =>
      {
        var l = w.Principal.Legs.SingleOrDefault(x => x.LegNo == leg.LegNo);
        if (l == null || l.Id != leg.Id || l.Attempt != leg.Attempt || l.Status != WithdrawalLegStatus.Processing || HasConfirmation(l))
          return w.Principal;
        var current = await refunds.GetByRequestId(l.GetRequestId());
        if (current.IsFailure()) return current.FailureOrDefault();
        if (current.Get() is { Status: RefundFragmentStatus.Created, AirwallexRefundId: null } f)
        {
          var recorded = await refunds.RecordCreateError(f.Id, diagnostic);
          if (recorded.IsFailure()) return recorded.FailureOrDefault();
        }
        return w.Principal;
      });
      return new Sent(failure);
    }
    var confirmation = created.Get();
    // Bind the refund id atomically with the leg, under wallet + withdrawal lock, and only to the exact
    // unconfirmed attempt. A callback that already bound or decided it wins.
    var bound = await Locked<WithdrawalPrincipal>(id, userId, async w =>
    {
      var l = w.Principal.Legs.SingleOrDefault(x => x.LegNo == leg.LegNo);
      if (l == null || l.Id != leg.Id || l.Attempt != leg.Attempt || l.Status != WithdrawalLegStatus.Processing
        || l.PostSettlementFailure || HasConfirmation(l))
        return w.Principal;
      var current = await refunds.GetByRequestId(l.GetRequestId());
      if (current.IsFailure()) return current.FailureOrDefault();
      var f = current.Get();
      if (f == null || f.WithdrawalId != id || f.Status != RefundFragmentStatus.Created || f.AirwallexRefundId != null)
        return w.Principal;
      var stored = await refunds.Update(f.Id, null, confirmation.Id, null, null);
      if (stored.IsFailure()) return stored.FailureOrDefault();
      var next = l with
      {
        Refund = (stored.Get() ?? f) with { AirwallexRefundId = confirmation.Id },
        Payout = (l.Payout ?? NewPayout(l, l.Attempt, Now)) with { ConfirmationNumber = confirmation.Id, GatewayStatus = confirmation.GatewayStatus, GatewayCheckedAt = Now },
      };
      return await SaveAndRollup(w, Replace(w.Principal.Legs, next));
    });
    if (bound.IsFailure()) return new Sent(bound.FailureOrDefault());
    // A synchronous terminal answer is handled at once, exactly like the callback that would carry it.
    if (confirmation.Outcome is PayoutOutcome.Settled or PayoutOutcome.Failed)
      return new Sent(null, async () =>
      {
        var observed = await ObserveRefundGuarded(id, leg.LegNo, leg.Attempt, confirmation.Id, confirmation.Outcome,
          confirmation.GatewayStatus, confirmation.AcquirerReferenceNumber);
        return observed.IsFailure() ? observed.FailureOrDefault() : null;
      });
    return new Sent(null);
  }

  // Gateway call for one PayNow leg: own snapshotted beneficiary, reference, net and request id.
  private async Task<Sent> SubmitPayout(Guid id, string userId, WithdrawalLeg queued)
  {
    var (leg, stale, firstDispatch) = await StillSendable(id, userId, queued);
    if (leg == null) return new Sent(stale);
    if (!leg.IsExecutable(Now)) return new Sent(null);
    var created = await payoutGateway.CreatePayout(new PayoutRequest
    {
      PayeeName = leg.PayNowFullName!, Reference = leg.Payout!.Reference ?? "", Remarks = leg.Payout.Remarks ?? "",
      RequestId = leg.GetRequestId(), Amount = leg.Net, PayNowNumber = leg.PayNowPhone!,
    });
    if (created.IsFailure())
    {
      var failure = created.FailureOrDefault()!;
      var message = Clip("Airwallex could not confirm this payout. " + failure.Message);
      // Only a definitive rejection of a FIRST send proves no transfer exists; everything else is ambiguous.
      // CreateRefused is the durable proof that ProveFailure accepts (with a fresh NotFound on the request key).
      var definitive = firstDispatch && failure is PayoutRejectedException;
      await ConditionalLeg(id, userId, leg.LegNo, leg.Attempt, l =>
        l.Status != WithdrawalLegStatus.Processing || HasConfirmation(l) || l.Payout == null ? null
          : definitive
            ? l with { Status = WithdrawalLegStatus.Failed, CreateRefused = true, Payout = l.Payout with { GatewayStatus = "REJECTED", GatewayCheckedAt = Now, LastError = message } }
            : l with { Payout = l.Payout with { LastError = message } });
      return new Sent(failure is PayoutRejectedException ? failure : new PayoutUnconfirmedException(failure));
    }
    var confirmation = created.Get();
    var saved = await ConditionalLeg(id, userId, leg.LegNo, leg.Attempt, l =>
      l.Status != WithdrawalLegStatus.Processing || HasConfirmation(l) || l.Payout == null ? null
        : l with { Payout = l.Payout with { ConfirmationNumber = confirmation.Id, GatewayStatus = confirmation.GatewayStatus,
            GatewayCheckedAt = Now, LastError = confirmation.LastError } });
    if (saved.IsFailure()) return new Sent(saved.FailureOrDefault());
    var raw = confirmation.GatewayStatus?.ToUpperInvariant();
    if (raw is "PAID" or "SETTLED")
      return new Sent(null, async () =>
      {
        var settled = await ObservePayoutGuarded(id, leg.LegNo, leg.Attempt, confirmation.Id, PayoutOutcome.Settled, raw);
        return settled.IsFailure() ? settled.FailureOrDefault() : null;
      });
    if (FailedWord(raw))
      return new Sent(null, async () =>
      {
        var failed = await ObservePayoutGuarded(id, leg.LegNo, leg.Attempt, confirmation.Id, PayoutOutcome.Failed, raw, confirmation.LastError);
        return failed.IsFailure() ? failed.FailureOrDefault() : null;
      });
    return new Sent(null);
  }

  // Conditional write: same exact leg and attempt, otherwise a harmless no-op. update returns null to skip.
  private async Task<Result<WithdrawalPrincipal>> ConditionalLeg(Guid id, string userId, int legNo, int attempt,
    Func<WithdrawalLeg, WithdrawalLeg?> update, bool parkAtCap = true) =>
    await Locked<WithdrawalPrincipal>(id, userId, async w =>
    {
      var leg = w.Principal.Legs.SingleOrDefault(l => l.LegNo == legNo);
      if (leg == null || leg.Attempt != attempt) return w.Principal;
      var next = update(leg);
      if (next == null || next == leg) return w.Principal;
      var principal = w.Principal;
      var legs = Replace(principal.Legs, next);
      // The strike cap parks the withdrawal for a human; SaveAndRollup keeps RMI while it holds.
      if (parkAtCap && next.Status == WithdrawalLegStatus.Processing && next.Payout?.ReconcileAttempts >= MaxLegReconcileAttempts)
        principal = principal with { ManualReason = "payout_unknown" };
      return await SaveAndRollup(w with { Principal = principal }, legs);
    });

  // ---------------------------------------------------------------- public entry points
  // Effects (receipt PDF / email) run only after the money transaction committed, outside every lock.

  private async Task<Result<WithdrawalPrincipal>> RunWithEffects(Guid id, Func<Task<Result<WithdrawalPrincipal>>> run)
  {
    Result<WithdrawalPrincipal> result;
    try { result = await run(); } catch (Exception error) { result = error; }
    // Single-source (contract v2.0): a card leg that definitively failed goes back to the
    // wallet. Runs after every path that can record a failure (approve, sync, reconcile,
    // gateway events), so a failed return (e.g. the gateway proof timed out) is retried by
    // the next sync / reconcile.
    try
    {
      var returned = await ReturnFailedCardLegs(id);
      if (returned.IsFailure())
        logger?.LogError(returned.FailureOrDefault(), "Returning failed card legs of withdrawal {WithdrawalId} to the wallet failed; will retry", id);
      else if (result.IsSuccess() && returned.Get() is { } after) result = after;
    }
    catch (Exception error) { logger?.LogError(error, "Returning failed card legs of withdrawal {WithdrawalId} threw; will retry", id); }
    return await AfterCommit(result, id);
  }

  public Task<Result<WithdrawalPrincipal>> Approve(Guid id, string? payeeName = null) => Approve(id, payeeName, null);

  public async Task<Result<WithdrawalPrincipal>> Approve(Guid id, string? payeeName, IReadOnlyList<ExpectedWithdrawalLeg>? expectedLegs) =>
    await RunWithEffects(id, () => ApproveCore(id, payeeName, expectedLegs));

  public async Task<Result<WithdrawalPrincipal>> Sync(Guid id) => await RunWithEffects(id, () => SyncCore(id));

  public Task<Result<WithdrawalPrincipal>> Reconcile(Guid id) => Reconcile(id, true);
  public async Task<Result<WithdrawalPrincipal>> Reconcile(Guid id, bool countInconclusive) => await RunWithEffects(id, () => ReconcileCore(id, countInconclusive));
  public async Task<Result<WithdrawalPrincipal>> Reconcile(Guid id, bool countInconclusive, bool allRails) =>
    await RunWithEffects(id, () => ReconcileCore(id, countInconclusive, allRails));

  public async Task<Result<WithdrawalPrincipal>> ObserveRefund(Guid id, int legNo, int attempt, string refundId,
    PayoutOutcome outcome, string? status, string? arn = null) =>
    await RunWithEffects(id, () => ObserveRefundGuarded(id, legNo, attempt, refundId, outcome, status, arn));

  public async Task<Result<WithdrawalPrincipal>> ObservePayout(Guid id, int legNo, int attempt, string transferId,
    PayoutOutcome outcome, string? status, string? reason = null) =>
    await RunWithEffects(id, () => ObservePayoutGuarded(id, legNo, attempt, transferId, outcome, status, reason));

  // EVERY observation (in-flight, settled, failed, and any id binding) shares the per-withdrawal send lock: a
  // binding can never race an outbound send or a re-drive, and a FAILED one cannot race receipt delivery. The
  // lock is released BEFORE any follow-up or effect, so nothing here is re-entrant.
  private async Task<Result<WithdrawalPrincipal>> ObserveRefundGuarded(Guid id, int legNo, int attempt, string refundId,
    PayoutOutcome outcome, string? status, string? arn, bool verified = false)
  {
    // #14: a SETTLED event for an attempt whose money already reached the customer another way is only believed
    // after one fresh gateway read (a reordered / redelivered old event must not raise a false incident and
    // freeze a wallet). The read happens outside every lock; a gateway that cannot answer makes the event retry.
    // a SETTLED event for the LIVE refund of a part that was flagged late (the failed hand refund settled first) is believed only after one fresh read too
    if (outcome == PayoutOutcome.Settled && !verified)
    {
      var flagged = await withdrawals.Get(id, null);
      if (flagged.IsFailure()) return flagged.FailureOrDefault()!;
      if (flagged.Get()?.Principal.Legs.SingleOrDefault(l => l.LegNo == legNo) is { LateSettledAt: not null, Status: WithdrawalLegStatus.Failed or WithdrawalLegStatus.Completed, Refund.Status: RefundFragmentStatus.Created or RefundFragmentStatus.Failed } live
        && live.Attempt == attempt)
      {
        var seenNow = await Metered(() => refundGateway.GetRefundStatus(refundId));
        if (seenNow.IsFailure()) return seenNow.FailureOrDefault()!;
        if (seenNow.Get().Outcome != PayoutOutcome.Settled || !string.Equals(seenNow.Get().ConfirmationNumber, refundId, StringComparison.Ordinal))
          return StaleEvent<WithdrawalPrincipal>($"settled event for refund '{refundId}' but the gateway does not report it settled");
        verified = true;
      }
    }
    if (outcome == PayoutOutcome.Settled && !verified)
    {
      var peek = await withdrawals.Get(id, null);
      if (peek.IsFailure()) return peek.FailureOrDefault()!;
      if (peek.Get()?.Principal.Legs.SingleOrDefault(l => l.LegNo == legNo) is { } candidate
        && LateTarget(candidate) && candidate.LateSettledAt == null && candidate.Attempt == attempt)
      {
        var read = await Probe(candidate);
        if (read.IsFailure()) return read.FailureOrDefault()!;
        if (read.Get() is not { } confirmed || confirmed.RefundId != refundId)
          return StaleEvent<WithdrawalPrincipal>($"settled event for refund '{refundId}' but the gateway does not report it settled");
        verified = true; // only a probe that CONFIRMED the settlement counts: the body below must see exactly that
      }
    }
    await using var held = payoutLock != null ? await payoutLock.Lock(id) : null;
    return await ObserveRefundPlain(id, legNo, attempt, refundId, outcome, status, arn, verified);
  }

  private async Task<Result<WithdrawalPrincipal>> ObservePayoutGuarded(Guid id, int legNo, int attempt, string transferId,
    PayoutOutcome outcome, string? status, string? reason = null)
  {
    // a PAID event for a transfer that failed while an admin holds the part to pay it by hand is only believed after ONE fresh
    // read, outside every lock (an old event must not park a withdrawal while Airwallex still says FAILED)
    if (outcome == PayoutOutcome.Settled)
    {
      var peek = await withdrawals.Get(id, null);
      if (peek.IsFailure()) return peek.FailureOrDefault()!;
      if (peek.Get()?.Principal.Legs.SingleOrDefault(l => l.LegNo == legNo) is { Status: WithdrawalLegStatus.Failed, HandHeld: true, Rail: WithdrawalLegRail.PayNow } held0
        && held0.Attempt == attempt)
      {
        var proof = await Metered(() => payoutGateway.GetPayoutStatus(held0.GetRequestId(), held0.Payout?.ConfirmationNumber));
        if (proof.IsFailure()) return proof.FailureOrDefault()!;
        if (proof.Get().Outcome != PayoutOutcome.Settled || (held0.Payout?.ConfirmationNumber != null && proof.Get().ConfirmationNumber != held0.Payout.ConfirmationNumber))
          return StaleEvent<WithdrawalPrincipal>($"paid event for transfer '{transferId}' but the gateway does not report it paid");
      }
    }
    if (outcome == PayoutOutcome.Settled)
    {
      var again = await withdrawals.Get(id, null);
      if (again.IsFailure()) return again.FailureOrDefault()!;
      if (again.Get()?.Principal.Legs.SingleOrDefault(l => l.LegNo == legNo) is { } handDone && PayNowLateTarget(handDone) && handDone.Attempt == attempt
        && handDone.Payout!.ConfirmationNumber == transferId)
        return await ReconcilePayNowLate(id, handDone, fromEvent: true);
    }
    await using var held = payoutLock != null ? await payoutLock.Lock(id) : null;
    return await ObservePayoutPlain(id, legNo, attempt, transferId, outcome, status, reason);
  }

  // ---------------------------------------------------------------- sync

  private async Task<Result<WithdrawalPrincipal>> SyncCore(Guid id)
  {
    if (!config.Enabled) return Problem(PiecesProblem.NotEnabled, 400, "Withdrawal by pieces is not enabled.");
    var peek = await PeekPieces(id);
    if (peek.IsFailure()) return peek.FailureOrDefault();
    var before = peek.Get();
    if (before.Principal.Status.Status is WithdrawStatus.Rejected or WithdrawStatus.Cancel) return before.Principal;
    var principal = before.Principal;
    var unsubmitted = principal.Legs.Where(l => !l.AbsorbedByFee
      && l.Status is not (WithdrawalLegStatus.SwitchedToPayNow or WithdrawalLegStatus.Cancelled or WithdrawalLegStatus.ReturnedToWallet)).ToArray();
    if (unsubmitted.Length > 0)
    {
      var freshR = await FreshFacts(before, unsubmitted, force: true);
      if (freshR.IsFailure()) return freshR.FailureOrDefault();
      var facts = freshR.Get();
      var saved = await Locked<WithdrawalPrincipal>(id, before.Wallet.UserId, async w =>
      {
        if (w.Principal.ReserveCollectedAt != null || w.Principal.Status.Status is WithdrawStatus.Rejected or WithdrawStatus.Cancel)
          return w.Principal;
        var marked = await Markers(w, facts);
        if (marked.IsFailure()) return marked.FailureOrDefault();
        return await SaveAndRollup(w with { Principal = w.Principal with { SyncedAt = facts.Sync.SyncedAt } }, marked.Get());
      });
      if (saved.IsFailure()) return saved.FailureOrDefault();
      principal = saved.Get();
    }
    // Reconcile only reads the gateway and only matters once something was submitted.
    var safe = principal.Legs.Any(l => l.Status is WithdrawalLegStatus.Processing or WithdrawalLegStatus.Failed
      || l.Status == WithdrawalLegStatus.Completed && HasConfirmation(l)
      // a card part reopened after a failed hand refund has no attempt yet but its refund may still settle (N3)
      || principal.Flow == WithdrawalFlow.Pieces && l.Rail == WithdrawalLegRail.Card && l.Status == WithdrawalLegStatus.Pending);
    return safe ? await ReconcileCore(id) : principal;
  }

  // ---------------------------------------------------------------- reconcile

  private async Task<Result<WithdrawalPrincipal>> ReconcileCore(Guid id, bool countInconclusive = true, bool allRails = false)
  {
    var peek = await PeekPieces(id);
    if (peek.IsFailure()) return peek.FailureOrDefault();
    var w0 = peek.Get();
    var userId = w0.Wallet.UserId;
    // #14: an ended withdrawal is only looked at for recently returned attempts (a late settlement), for a bounded window
    var ended = w0.Principal.Status.Status is WithdrawStatus.Rejected or WithdrawStatus.Cancel;
    var watched = w0.Principal.Legs.Where(l => LateWatched(w0.Principal, l, Now)).OrderBy(l => l.LegNo).ToArray();
    // a Failed hand refund that settles after the withdrawal was cancelled / rejected is a double payment too: look at those as well
    var handWatch = w0.Principal.Flow == WithdrawalFlow.Pieces && w0.Principal.Legs.Any(l => l.Rail == WithdrawalLegRail.Card);
    // round 3 (A) + round 4 (3): a retained live refund of a late-flagged part that is not final (UNKNOWN: no gateway id and none listed; or BOUND and
    // still in flight) is read fresh on every run, resolved or not, until it is Settled or Failed
    var unknownRetained = w0.Principal.Legs.Where(l => IsOpenRetainedLive(l, Now)).OrderBy(l => l.LegNo).ToArray();
    if (ended && watched.Length == 0 && unknownRetained.Length == 0 && !(handWatch && await HasWatchedHandRefund(id, w0.Principal))) return w0.Principal;
    Result<WithdrawalPrincipal> last = w0.Principal;

    // Gateway reads happen outside any lock; every state change goes through the guarded observers.
    var candidates = w0.Principal.Legs.Where(l => !ended && l.Attempt > 0 && l.Receipt == null && !l.PostSettlementFailure
      && (countInconclusive || allRails || l.Rail == WithdrawalLegRail.PayNow));
    var ordered = countInconclusive ? candidates.OrderBy(l => l.LegNo)
      // the automatic reconcile is there for legs still in flight: those first, so a slow look at a settled
      // leg can never use up the time box before them
      : allRails ? candidates.OrderBy(l => l.Status != WithdrawalLegStatus.Processing).ThenBy(l => l.Payout?.GatewayCheckedAt != null)
        .ThenBy(l => l.Payout?.GatewayCheckedAt).ThenBy(l => l.LegNo)
      : candidates.OrderBy(l => l.Payout?.GatewayCheckedAt != null).ThenBy(l => l.Payout?.GatewayCheckedAt).ThenBy(l => l.LegNo);
    var budget = global::System.Diagnostics.Stopwatch.StartNew(); var checkedLegs = 0;
    foreach (var leg in unknownRetained)
    {
      if (!countInconclusive && checkedLegs > 0 && budget.Elapsed >= TimeSpan.FromSeconds(8)) break;
      checkedLegs++;
      // found later = id bound + authoritative status stored + audited; none listed = stays unknown (never Failed), read again next time
      Exception? found;
      if (string.IsNullOrWhiteSpace(leg.Refund!.AirwallexRefundId)) (found, _) = await RecoverLateLiveRefund(id, userId, leg, leg.Refund!);
      else found = await ReadBoundLiveRefund(id, userId, leg, leg.Refund!);
      if (found != null && found is not WithdrawalPiecesException { Code: "refund_outcome_unknown" or "refund_outcome_pending" }) return found;
      last = await Current(id);
    }
    foreach (var leg in ordered)
    {
      if (!countInconclusive && checkedLegs > 0 && budget.Elapsed >= TimeSpan.FromSeconds(8)) break;
      checkedLegs++;
      var processing = leg.Status == WithdrawalLegStatus.Processing;
      var failed = leg.Status == WithdrawalLegStatus.Failed;
      var completed = leg.Status == WithdrawalLegStatus.Completed && HasConfirmation(leg);
      if (!processing && !failed && !completed) continue;
      Result<WithdrawalPrincipal> step = leg.Rail == WithdrawalLegRail.Card
        ? await ReconcileCard(id, userId, leg, processing, failed, countInconclusive)
        : await ReconcilePayNow(id, userId, leg, processing, failed, countInconclusive);
      if (step.IsFailure() && !(step.FailureOrDefault() is StalePayoutEventException)) return step;
      if (step.IsSuccess()) last = step;
    }
    // a parked held PayNow part (Airwallex PAID it after it failed): a FAILED that arrives later is STORED on it, so the owner's locked resolve
    // sees it even when no event reached zinc in the gap (one fresh read each)
    foreach (var leg in w0.Principal.Legs.Where(l => IsPaidAfterFailure(l) && l.HandHeld).OrderBy(l => l.LegNo))
    {
      if (!countInconclusive && checkedLegs > 0 && budget.Elapsed >= TimeSpan.FromSeconds(8)) break;
      checkedLegs++;
      var read = await Metered(() => payoutGateway.GetPayoutStatus(leg.GetRequestId(), leg.Payout?.ConfirmationNumber));
      if (read.IsFailure() || read.Get().Outcome != PayoutOutcome.Failed
        || !string.Equals(read.Get().ConfirmationNumber, leg.Payout?.ConfirmationNumber, StringComparison.Ordinal)) continue;
      var step = await ObservePayoutGuarded(id, leg.LegNo, leg.Attempt, leg.Payout!.ConfirmationNumber!, PayoutOutcome.Failed, read.Get().GatewayStatus, read.Get().LastError);
      if (step.IsFailure() && !(step.FailureOrDefault() is StalePayoutEventException)) return step;
      if (step.IsSuccess()) last = step;
    }
    // a PayNow part paid by hand whose transfer Airwallex may still pay: one fresh read each (bounded by the same time box)
    foreach (var leg in w0.Principal.Legs.Where(l => PayNowLateWatched(l, Now)).OrderBy(l => l.LegNo))
    {
      if (!countInconclusive && checkedLegs > 0 && budget.Elapsed >= TimeSpan.FromSeconds(8)) break;
      checkedLegs++;
      var step = await ReconcilePayNowLate(id, leg);
      if (step.IsFailure() && !(step.FailureOrDefault() is StalePayoutEventException)) return step;
      if (step.IsSuccess()) last = step;
    }
    foreach (var leg in watched)
    {
      if (!countInconclusive && checkedLegs > 0 && budget.Elapsed >= TimeSpan.FromSeconds(8)) break;
      checkedLegs++;
      var step = await ReconcileLate(id, leg);
      if (step.IsFailure() && !(step.FailureOrDefault() is StalePayoutEventException)) return step;
      if (step.IsSuccess()) last = step;
    }
    // a refund an admin made by hand and attached to a part: its FAILED webhook may have been missed (GET only, bounded)
    if (handWatch)
    {
      var step = await ReconcileHandRefunds(id, w0.Principal);
      if (step.IsFailure() && !(step.FailureOrDefault() is StalePayoutEventException)) return step;
      if (step.IsSuccess() && step.Get() != null) last = step.Get()!;
    }
    if (last.IsSuccess() && ReferenceEquals(last.Get(), w0.Principal))
    {
      var reread = await withdrawals.Get(id, null).NullToError(id.ToString());
      if (reread.IsFailure()) return reread.FailureOrDefault();
      return reread.Get().Principal;
    }
    return last;
  }

  // a read the watch's pacer gave up on (429, budget spent) is DEFERRED work, not an inconclusive check: no strike, no state change, the next tick reads it
  private async Task<Result<WithdrawalPrincipal>> Strike(Guid id, string userId, WithdrawalLeg leg, bool countInconclusive) =>
    Domain.Payment.WatchMetering.Current is { Deferred: true } ? await Current(id) : await ConditionalLeg(id, userId, leg.LegNo, leg.Attempt, l =>
      l.Status != WithdrawalLegStatus.Processing || l.Payout == null ? null
        : l with { Payout = l.Payout with { ReconcileAttempts = countInconclusive ? l.Payout.ReconcileAttempts + 1 : l.Payout.ReconcileAttempts, GatewayCheckedAt = Now } }, parkAtCap: countInconclusive);

  private async Task<Result<WithdrawalPrincipal>> ClearStrikes(Guid id, string userId, WithdrawalLeg leg) =>
    await ConditionalLeg(id, userId, leg.LegNo, leg.Attempt, l =>
      l.Status != WithdrawalLegStatus.Processing || l.Payout == null ? null
        : l with { Payout = l.Payout with { ReconcileAttempts = 0, GatewayCheckedAt = Now } });

  private async Task<Result<WithdrawalPrincipal>> Current(Guid id)
  {
    var read = await withdrawals.Get(id, null).NullToError(id.ToString());
    if (read.IsFailure()) return read.FailureOrDefault();
    return read.Get().Principal;
  }

  // A refund whose create response was lost holds no id. The COMPLETE fresh list of the payment intent is
  // matched on the exact request key, intent and amount; only a unique match is bound (and its outcome
  // processed like a callback). No match is never a failure; several or a mismatching one parks the leg.
  private async Task<Result<WithdrawalPrincipal>> RecoverLostRefundId(Guid id, string userId, WithdrawalLeg leg, WithdrawalRefundFragment? fragment, bool countInconclusive)
  {
    if (fragment == null || fragment.WithdrawalId != id) return await Strike(id, userId, leg, countInconclusive);
    var listed = await Metered(() => refundGateway.ListRefundsByPaymentIntent(fragment.PaymentIntentId));
    if (listed.IsFailure()) return await Strike(id, userId, leg, countInconclusive);
    var key = leg.GetRequestId();
    var matches = listed.Get().Where(r => string.Equals(r.RequestId, key, StringComparison.Ordinal)).ToArray();
    if (matches.Length == 0) return await Strike(id, userId, leg, countInconclusive);   // never a failure
    if (matches.Length > 1 || string.IsNullOrWhiteSpace(matches[0].Id) || matches[0].PaymentIntentId != fragment.PaymentIntentId
      || matches[0].Amount != fragment.Amount)
      return await Park(id, userId, leg, countInconclusive);
    var match = matches[0];
    return await ObserveRefundGuarded(id, leg.LegNo, leg.Attempt, match.Id, match.Outcome,
      match.Outcome == PayoutOutcome.InFlight ? "IN_FLIGHT" : null, match.AcquirerReferenceNumber);
  }

  // Ambiguous gateway evidence: stop automatic handling and hand the leg to a human (the strike cap).
  private async Task<Result<WithdrawalPrincipal>> Park(Guid id, string userId, WithdrawalLeg leg, bool countInconclusive) =>
    await ConditionalLeg(id, userId, leg.LegNo, leg.Attempt, l =>
      l.Status != WithdrawalLegStatus.Processing || l.Payout == null ? null
        : l with { Payout = l.Payout with { ReconcileAttempts = countInconclusive ? MaxLegReconcileAttempts : l.Payout.ReconcileAttempts, GatewayCheckedAt = Now } }, parkAtCap: countInconclusive);

  // a card part flagged late whose retained LIVE refund was asked for but has no gateway id yet (hand refunds always have one)
  private static bool IsUnknownRetained(WithdrawalLeg l) => l.UnknownRefundRequestKey != null;

  // a retained LIVE card refund of a late-flagged part that has not reached a final state (Created, with or without a gateway id)
  // Round 6 (B2/B3): a retained refund recorded FAILED stays looked at for LateWatchWindow after the flag (an authoritative SETTLED later re-opens the
  // incident, resolved or not; one recorded Failed with no gateway id gets the exact-request recovery), by refund identity, never by the leg's status.
  private static bool IsOpenRetainedLive(WithdrawalLeg l, DateTime now) =>
    l.Rail == WithdrawalLegRail.Card && l.LateSettledAt != null && l.Attempt > 0
    && l.Refund is { } f && !f.RequestId.StartsWith(HandFragmentPrefix, StringComparison.Ordinal)
    && (f.Status == RefundFragmentStatus.Created || f.Status == RefundFragmentStatus.Failed && now - l.LateSettledAt.Value <= LateWatchWindow);

  private async Task<Result<WithdrawalPrincipal>> ReconcileCard(Guid id, string userId, WithdrawalLeg leg, bool processing, bool failed, bool countInconclusive)
  {
    var fragmentR = await refunds.GetByRequestId(leg.GetRequestId());
    if (fragmentR.IsFailure()) return fragmentR.FailureOrDefault();
    var fragment = fragmentR.Get();
    // a late-flagged part's retained live refund with NO gateway id is looked up by its request key in ReconcileCore (UnknownRetained pass): never driven here
    if (leg.LateSettledAt != null && leg.Rail == WithdrawalLegRail.Card && fragment is { Status: RefundFragmentStatus.Created } lost && string.IsNullOrWhiteSpace(lost.AirwallexRefundId))
      return await Current(id);
    var refundId = fragment?.AirwallexRefundId ?? leg.Refund?.AirwallexRefundId ?? leg.Payout?.ConfirmationNumber;
    // No refund id (the create response was lost): look the refund up by its exact request key.
    if (refundId == null) return processing ? await RecoverLostRefundId(id, userId, leg, fragment, countInconclusive) : await Current(id);
    var lookup = await Metered(() => refundGateway.GetRefundStatus(refundId));
    if (lookup.IsFailure()) return processing ? await Strike(id, userId, leg, countInconclusive) : await Current(id);
    var status = lookup.Get();
    // A response about a DIFFERENT refund (or one that names none) is never applied or bound: unresolved.
    if (status.Outcome != PayoutOutcome.NotFound && !string.Equals(status.ConfirmationNumber, refundId, StringComparison.Ordinal))
      return processing ? await Strike(id, userId, leg, countInconclusive) : await Current(id);
    var seen = refundId;
    switch (status.Outcome)
    {
      case PayoutOutcome.Settled when failed && leg.HeldForManual:
        // an admin took this failed leg over to pay it by hand and the refund settled anyway: park it, never revive it
        return await ObserveRefundGuarded(id, leg.LegNo, leg.Attempt, seen, PayoutOutcome.Settled, status.GatewayStatus, status.AcquirerReferenceNumber, verified: true);
      case PayoutOutcome.InFlight when failed && leg.HeldForManual:
        return await Current(id);   // a claimed leg is never reopened as Processing; its settlement is a late settlement
      case PayoutOutcome.Settled when failed:
      case PayoutOutcome.InFlight when failed:
        // A live gateway refund voids a recorded failure: money may still move, so manual payment must stay blocked.
        return await Revive(id, userId, leg, status.Outcome, status.GatewayStatus, status.AcquirerReferenceNumber, null, seen);
      case PayoutOutcome.Settled:
      case PayoutOutcome.Failed:
        return await ObserveRefundGuarded(id, leg.LegNo, leg.Attempt, seen, status.Outcome, status.GatewayStatus, status.AcquirerReferenceNumber);
      case PayoutOutcome.InFlight when processing:
        var observed = await ObserveRefundGuarded(id, leg.LegNo, leg.Attempt, seen, PayoutOutcome.InFlight, status.GatewayStatus, status.AcquirerReferenceNumber);
        if (observed.IsFailure()) return observed;
        var healthy = status.GatewayStatus != null && CardInFlightWords.Contains(status.GatewayStatus.ToUpperInvariant())
          && Now - (fragment?.CreatedAt ?? leg.Payout?.RequestedAt ?? Now) <= MaxLegCardRefundInFlight;
        return healthy ? await ClearStrikes(id, userId, leg) : await Strike(id, userId, leg, countInconclusive);
      case PayoutOutcome.NotFound when processing:
        return await Strike(id, userId, leg, countInconclusive);   // NotFound is never a failure
      default:
        return await Current(id);
    }
  }

  private async Task<Result<WithdrawalPrincipal>> ReconcilePayNow(Guid id, string userId, WithdrawalLeg leg, bool processing, bool failed, bool countInconclusive)
  {
    var lookup = await Metered(() => payoutGateway.GetPayoutStatus(leg.GetRequestId(), leg.Payout?.ConfirmationNumber));
    if (lookup.IsFailure()) return processing ? await Strike(id, userId, leg, countInconclusive) : await Current(id);
    var status = lookup.Get();
    // Once a transfer id is held, only that exact transfer may be applied; a foreign or unnamed answer is unresolved.
    var known = leg.Payout?.ConfirmationNumber;
    if (status.Outcome != PayoutOutcome.NotFound && known != null && !string.Equals(status.ConfirmationNumber, known, StringComparison.Ordinal))
      return processing ? await Strike(id, userId, leg, countInconclusive) : await Current(id);
    var transferId = status.ConfirmationNumber ?? known;
    switch (status.Outcome)
    {
      case PayoutOutcome.Settled when failed && transferId != null:
      case PayoutOutcome.InFlight when failed && transferId != null:
        return await Revive(id, userId, leg, status.Outcome, status.GatewayStatus, null, status.LastError, transferId);
      case PayoutOutcome.Settled when transferId != null:
        return await ObservePayoutGuarded(id, leg.LegNo, leg.Attempt, transferId, PayoutOutcome.Settled, status.GatewayStatus);
      case PayoutOutcome.Failed when transferId != null:
        return await ObservePayoutGuarded(id, leg.LegNo, leg.Attempt, transferId, PayoutOutcome.Failed, status.GatewayStatus, status.LastError);
      case PayoutOutcome.InFlight when processing && transferId != null:
        var observed = await ObservePayoutGuarded(id, leg.LegNo, leg.Attempt, transferId, PayoutOutcome.InFlight, status.GatewayStatus);
        if (observed.IsFailure()) return observed;
        var healthy = status.GatewayStatus != null && PayNowInFlightWords.Contains(status.GatewayStatus.ToUpperInvariant());
        return healthy ? await ClearStrikes(id, userId, leg) : await Strike(id, userId, leg, countInconclusive);
      case PayoutOutcome.Settled:
      case PayoutOutcome.InFlight:
      case PayoutOutcome.NotFound when processing:
        return await Strike(id, userId, leg, countInconclusive);
      default:
        return await Current(id);
    }
  }

  // A Failed leg whose gateway object turned out to be live: Settled completes it, InFlight reopens it as
  // Processing. Either way SwitchToPayNow / MarkPaid no longer see a definitive failure.
  private async Task<Result<WithdrawalPrincipal>> Revive(Guid id, string userId, WithdrawalLeg leg, PayoutOutcome outcome,
    string? gatewayStatus, string? arn, string? lastError, string gatewayId)
  {
    await using var held = payoutLock != null ? await payoutLock.Lock(id) : null;
    return await ReviveLocked(id, userId, leg, outcome, gatewayStatus, arn, lastError, gatewayId);
  }

  private async Task<Result<WithdrawalPrincipal>> ReviveLocked(Guid id, string userId, WithdrawalLeg leg, PayoutOutcome outcome,
    string? gatewayStatus, string? arn, string? lastError, string gatewayId) =>
    await Locked<WithdrawalPrincipal>(id, userId, async w =>
    {
      var current = w.Principal.Legs.SingleOrDefault(l => l.LegNo == leg.LegNo);
      if (current == null || current.Attempt != leg.Attempt || current.Status != WithdrawalLegStatus.Failed
        || current.PostSettlementFailure || current.Receipt != null)
        return w.Principal;
      var now = Now;
      // a part flagged late is never revived, but the outcome of its live refund is recorded (finance sees whether the customer got both).
      // The refund is matched by its OWN fragment (the part's retained Refund), never by the payout confirmation: that holds the id of the late
      // refund made by hand. A reconcile read is a fresh gateway read, so a SETTLED here counts as verified.
      if (current.LateSettledAt != null)
      {
        if (current.Rail != WithdrawalLegRail.Card || current.Refund is not { } liveFragment || liveFragment.AirwallexRefundId != gatewayId || outcome == PayoutOutcome.InFlight)
          return w.Principal;
        return await RecordLiveAfterLate(w, current, liveFragment, outcome, gatewayId, arn, now, verified: true);
      }
      if (current.Payout?.ConfirmationNumber is { } confirmed && confirmed != gatewayId
        || current.Refund?.AirwallexRefundId is { } refunded && refunded != gatewayId)
        return w.Principal;
      // an admin claimed this failed leg to pay it by hand (possibly between the unlocked gateway read and this lock):
      // it is never revived, because a revived leg that later settles would complete and collect with no incident
      if (current.HeldForManual)
      {
        if (outcome != PayoutOutcome.Settled) return w.Principal;   // still moving: stays Failed + claimed, a later settlement parks as a late settlement
        // a held PayNow part whose failed transfer is PAID after all (found by reconcile when its event was dropped): parked like the event path
        if (current.Rail == WithdrawalLegRail.PayNow && current.HandHeld)
        {
          logger?.LogError("Transfer {TransferId} of withdrawal {WithdrawalId} leg {LegNo} was found PAID after it failed, while an admin holds the part to pay it by hand: parked for finance", gatewayId, id, current.LegNo);
          return await SaveAndRollup(w, Replace(w.Principal.Legs, PaidAfterFailure(current, gatewayId, gatewayStatus?.ToUpperInvariant(), now)));
        }
        var claimedFragmentR = await refunds.GetByRequestId(current.RequestId);
        if (claimedFragmentR.IsFailure()) return claimedFragmentR.FailureOrDefault();
        var claimedFragment = claimedFragmentR.Get();
        if (claimedFragment == null || claimedFragment.WithdrawalId != id || claimedFragment.AirwallexRefundId is { } held && held != gatewayId) return w.Principal;
        var late = await RecordLateSettlement(w, current, claimedFragment, gatewayId, arn, now);
        return late.IsFailure() ? late.FailureOrDefault() : late.Get().Principal;
      }
      var word = gatewayStatus?.ToUpperInvariant();
      WithdrawalLeg next;
      if (current.Rail == WithdrawalLegRail.Card)
      {
        var fragmentR = await refunds.GetByRequestId(current.RequestId);
        if (fragmentR.IsFailure()) return fragmentR.FailureOrDefault();
        var fragment = fragmentR.Get();
        if (fragment == null || fragment.WithdrawalId != id || fragment.AirwallexRefundId is { } known && known != gatewayId) return w.Principal;
        var updated = await refunds.Update(fragment.Id,
          outcome == PayoutOutcome.Settled ? RefundFragmentStatus.Settled : RefundFragmentStatus.Created,
          gatewayId, outcome == PayoutOutcome.Settled ? now : null, arn);
        if (updated.IsFailure()) return updated.FailureOrDefault();
        var fresh = updated.Get() ?? fragment;
        next = current with
        {
          Status = outcome == PayoutOutcome.Settled ? WithdrawalLegStatus.Completed : WithdrawalLegStatus.Processing,
          CompletedAt = outcome == PayoutOutcome.Settled ? now : null, Refund = fresh,
          Payout = (current.Payout ?? NewPayout(current, current.Attempt, now)) with { ConfirmationNumber = gatewayId, GatewayStatus = word, GatewayCheckedAt = now, ReconcileAttempts = 0 },
        };
      }
      else
      {
        next = current with
        {
          Status = outcome == PayoutOutcome.Settled ? WithdrawalLegStatus.Completed : WithdrawalLegStatus.Processing,
          CompletedAt = outcome == PayoutOutcome.Settled ? now : null,
          CreateRefused = false,
          Payout = (current.Payout ?? NewPayout(current, current.Attempt, now)) with { ConfirmationNumber = gatewayId,
            GatewayStatus = outcome == PayoutOutcome.Settled && word is not ("PAID" or "SETTLED") ? "PAID" : word,
            GatewayCheckedAt = now, LastError = lastError, ReconcileAttempts = 0 },
        };
      }
      return await SaveAndRollup(w, Replace(w.Principal.Legs, next));
    });

  // ---------------------------------------------------------------- observations

  private async Task<Result<WithdrawalPrincipal>> ObserveRefundPlain(Guid id, int legNo, int attempt, string refundId,
    PayoutOutcome outcome, string? status, string? arn = null, bool verified = false)
  {
    var peek = await PeekPieces(id);
    if (peek.IsFailure()) return peek.FailureOrDefault();
    var observed = await Locked<(WithdrawalPrincipal Principal, Exception? Late)>(id, peek.Get().Wallet.UserId,
      w => ObserveRefundBody(w, legNo, attempt, refundId, outcome, status, arn, verified));
    if (observed.IsFailure()) return observed.FailureOrDefault();
    return observed.Get().Late != null ? observed.Get().Late! : observed.Get().Principal;
  }

  // Late is raised only AFTER the evidence committed, so a fenced event never erases what really happened.
  private async Task<Result<(WithdrawalPrincipal Principal, Exception? Late)>> ObserveRefundBody(Withdrawal w, int legNo, int attempt,
    string refundId, PayoutOutcome outcome, string? status, string? arn, bool verified = true)
  {
    var p = w.Principal;
    var leg = p.Legs.SingleOrDefault(l => l.LegNo == legNo);
    if (leg == null || leg.Rail != WithdrawalLegRail.Card || attempt <= 0 || leg.Attempt != attempt || string.IsNullOrWhiteSpace(refundId))
      return StaleEvent<(WithdrawalPrincipal, Exception?)>($"refund event for unknown leg {legNo} attempt {attempt} of withdrawal '{p.Id}'");
    var fragmentR = await refunds.GetByRequestId(leg.GetRequestId());
    if (fragmentR.IsFailure()) return fragmentR.FailureOrDefault();
    var fragment = fragmentR.Get();
    if (fragment == null || fragment.WithdrawalId != p.Id || (leg.RefundFragmentId != null && leg.RefundFragmentId != fragment.Id)
      || (fragment.AirwallexRefundId != null && fragment.AirwallexRefundId != refundId))
      return StaleEvent<(WithdrawalPrincipal, Exception?)>($"refund '{refundId}' does not belong to leg {legNo} attempt {attempt}");
    // A manually paid leg is never undone, nor re-settled, by an old gateway event. The one exception is a
    // refund that really SETTLED for it: the customer was paid twice, which is a finance incident (#14).
    if (leg.Receipt != null && !(outcome == PayoutOutcome.Settled && LateTarget(leg)))
      return StaleEvent<(WithdrawalPrincipal, Exception?)>("A gateway event cannot change a manually completed leg.");
    var now = Now;
    // the LIVE refund of a part flagged late (re-claimed after its hand refund failed): its outcome is recorded, never dropped
    // round 6 (B2): by REFUND IDENTITY, whether the incident is still open or an owner / finance already resolved it (the part then ends Completed)
    if (leg.LateSettledAt != null && leg.Status is WithdrawalLegStatus.Failed or WithdrawalLegStatus.Completed
      && (fragment.Status == RefundFragmentStatus.Created || fragment.Status == RefundFragmentStatus.Failed && outcome == PayoutOutcome.Settled)
      && outcome is PayoutOutcome.Settled or PayoutOutcome.Failed)
    {
      var livePart = await RecordLiveAfterLate(w, leg, fragment, outcome, refundId, arn, now, verified);
      return livePart.IsFailure() ? livePart.FailureOrDefault() : (livePart.Get(), null);
    }

    switch (outcome)
    {
      case PayoutOutcome.NotFound:
        return (p, null);

      case PayoutOutcome.InFlight:
      {
        if (leg.Status != WithdrawalLegStatus.Processing || fragment.Status != RefundFragmentStatus.Created) return (p, null);
        var gateway = (status ?? "IN_FLIGHT").ToUpperInvariant();
        var progress = await refunds.RecordGatewayProgress(fragment.Id, gateway, now, arn);
        if (progress.IsFailure()) return progress.FailureOrDefault();
        if (fragment.AirwallexRefundId != null && leg.Payout?.ConfirmationNumber != null) return (p, null);
        // A webhook can be the first to carry the refund id when the create response was lost.
        var stored = await refunds.Update(fragment.Id, null, refundId, null, null);
        if (stored.IsFailure()) return stored.FailureOrDefault();
        var linked = leg with
        {
          Refund = stored.Get() ?? fragment with { AirwallexRefundId = refundId },
          Payout = (leg.Payout ?? NewPayout(leg, attempt, now)) with { ConfirmationNumber = refundId, GatewayStatus = gateway, GatewayCheckedAt = now },
        };
        var savedLink = await SaveAndRollup(w, Replace(p.Legs, linked));
        return savedLink.IsFailure() ? savedLink.FailureOrDefault() : (savedLink.Get(), null);
      }

      case PayoutOutcome.Settled:
      {
        // #14: this exact refund really settled although its leg already went back to the wallet (or was
        // cancelled with its withdrawal): never acknowledge it as stale, park it for finance (LegLate.cs).
        if (LateTarget(leg))
        {
          // the leg became a late target after the unlocked pre-check (a return or a hand payment committed in
          // between): never record an unverified event, let it retry through the check
          if (!verified && leg.LateSettledAt == null)
            return Problem("late_unverified", 409, "The settled event must be verified against the gateway first. Retry.");
          return await RecordLateSettlement(w, leg, fragment, refundId, arn, now);
        }
        // A terminal failure dominates an older settlement event.
        if (fragment.Status == RefundFragmentStatus.Failed || leg.PostSettlementFailure || leg.Status == WithdrawalLegStatus.Failed)
          return StaleEvent<(WithdrawalPrincipal, Exception?)>($"settled event for refund '{refundId}' but leg {legNo} already failed");
        WithdrawalRefundFragment settled = fragment;
        if (fragment.Status != RefundFragmentStatus.Settled)
        {
          var recorded = await refunds.Update(fragment.Id, RefundFragmentStatus.Settled, refundId, now, arn);
          if (recorded.IsFailure()) return recorded.FailureOrDefault();
          settled = recorded.Get() ?? fragment with { Status = RefundFragmentStatus.Settled, AirwallexRefundId = refundId, SettledAt = now };
        }
        else if (arn != null && fragment.AcquirerReferenceNumber == null)
        {
          var recorded = await refunds.Update(fragment.Id, null, null, null, arn);
          if (recorded.IsFailure()) return recorded.FailureOrDefault();
          settled = recorded.Get() ?? fragment;
        }
        if (leg.Status == WithdrawalLegStatus.Completed) return (p, null);
        if (leg.Status != WithdrawalLegStatus.Processing)
          return (p, StaleEvent<WithdrawalPrincipal>($"settled refund '{refundId}' but leg {legNo} is '{leg.Status}'").FailureOrDefault());
        var completed = leg with
        {
          Status = WithdrawalLegStatus.Completed, CompletedAt = now, Refund = settled,
          Payout = (leg.Payout ?? NewPayout(leg, attempt, now)) with { ConfirmationNumber = refundId, GatewayStatus = "SETTLED", GatewayCheckedAt = now, LastError = null },
        };
        var saved = await SaveAndRollup(w, Replace(p.Legs, completed));
        return saved.IsFailure() ? saved.FailureOrDefault() : (saved.Get(), null);
      }

      default: // Failed
      {
        if (fragment.Status == RefundFragmentStatus.Failed && leg.Status == WithdrawalLegStatus.Failed) return (p, null);
        // a late-settled leg keeps its evidence: a later FAILED event cannot overwrite what really settled
        if (leg.PostSettlementFailure || leg.LateSettledAt != null) return (p, null);
        var reason = Clip($"Airwallex reports refund '{refundId}' {status?.ToUpperInvariant() ?? "FAILED"}.");
        var recorded = fragment.Status == RefundFragmentStatus.Failed ? fragment : null;
        if (recorded == null)
        {
          var updated = await refunds.Update(fragment.Id, RefundFragmentStatus.Failed, refundId, null, null);
          if (updated.IsFailure()) return updated.FailureOrDefault();
          recorded = updated.Get() ?? fragment with { Status = RefundFragmentStatus.Failed, AirwallexRefundId = refundId };
        }
        if (leg.Status == WithdrawalLegStatus.Completed || fragment.Status == RefundFragmentStatus.Settled)
        {
          // Settled, then failed: the money and ledger need finance; the reserve is never released.
          var post = leg with
          {
            Status = WithdrawalLegStatus.Failed, PostSettlementFailure = true, Refund = recorded,
            Payout = (leg.Payout ?? NewPayout(leg, attempt, now)) with { PostSettlementFailure = true, GatewayStatus = "FAILED", GatewayCheckedAt = now,
              LastError = "POST-SETTLEMENT FAILURE: " + reason + " Funds and ledger require manual finance reconciliation." },
          };
          var savedPost = await SaveAndRollup(w, Replace(p.Legs, post));
          return savedPost.IsFailure() ? savedPost.FailureOrDefault() : (savedPost.Get(), null);
        }
        if (leg.Status != WithdrawalLegStatus.Processing)
          return (p, StaleEvent<WithdrawalPrincipal>($"failed refund '{refundId}' but leg {legNo} is '{leg.Status}'").FailureOrDefault());
        var failed = leg with
        {
          Status = WithdrawalLegStatus.Failed, Refund = recorded,
          Payout = (leg.Payout ?? NewPayout(leg, attempt, now)) with { ConfirmationNumber = refundId, GatewayStatus = "FAILED", GatewayCheckedAt = now, LastError = reason },
        };
        var savedFail = await SaveAndRollup(w, Replace(p.Legs, failed));
        return savedFail.IsFailure() ? savedFail.FailureOrDefault() : (savedFail.Get(), null);
      }
    }
  }

  private async Task<Result<WithdrawalPrincipal>> ObservePayoutPlain(Guid id, int legNo, int attempt, string transferId,
    PayoutOutcome outcome, string? status, string? reason = null)
  {
    var peek = await PeekPieces(id);
    if (peek.IsFailure()) return peek.FailureOrDefault();
    return await Locked<WithdrawalPrincipal>(id, peek.Get().Wallet.UserId, async w =>
    {
      var p = w.Principal;
      var leg = p.Legs.SingleOrDefault(l => l.LegNo == legNo);
      if (leg == null || leg.Rail != WithdrawalLegRail.PayNow || attempt <= 0 || leg.Attempt != attempt
        || leg.Payout == null || string.IsNullOrWhiteSpace(transferId)
        || (leg.Payout.ConfirmationNumber != null && leg.Payout.ConfirmationNumber != transferId))
        return StaleEvent<WithdrawalPrincipal>($"payout event for leg {legNo} attempt {attempt} of withdrawal '{p.Id}' does not match");
      // A manually paid leg is never undone, nor re-settled, by an old gateway event.
      if (leg.Receipt != null)
        return StaleEvent<WithdrawalPrincipal>("A gateway event cannot change a manually completed leg.");
      var payout = leg.Payout;
      var now = Now;
      var word = status?.ToUpperInvariant();
      switch (outcome)
      {
        case PayoutOutcome.NotFound:
          return p;

        case PayoutOutcome.InFlight:
        {
          if (leg.Status != WithdrawalLegStatus.Processing || FailedWord(payout.GatewayStatus) || payout.PostSettlementFailure) return p;
          var next = leg with { Payout = payout with { ConfirmationNumber = transferId, GatewayStatus = word ?? payout.GatewayStatus, GatewayCheckedAt = now } };
          if (next.Payout!.ConfirmationNumber == payout.ConfirmationNumber && next.Payout.GatewayStatus == payout.GatewayStatus) return p;
          return await SaveAndRollup(w, Replace(p.Legs, next));
        }

        case PayoutOutcome.Settled:
        {
          // A FAILED transfer that Airwallex then PAID, on a part an admin holds to pay by hand: the customer may be paid twice.
          // Never a quiet stale event: the part is parked for finance (the submit is refused as leg_not_payable) and it is logged.
          if (leg.Status == WithdrawalLegStatus.Failed && leg.HandHeld && !leg.PostSettlementFailure && !payout.PostSettlementFailure)
          {
            logger?.LogError("Transfer {TransferId} of withdrawal {WithdrawalId} leg {LegNo} was PAID after it failed, while an admin holds the part to pay it by hand: parked for finance", transferId, p.Id, legNo);
            return await SaveAndRollup(w, Replace(p.Legs, PaidAfterFailure(leg, transferId, word, now)));
          }
          // A terminal failure dominates an older settlement event.
          if (FailedWord(payout.GatewayStatus) || payout.PostSettlementFailure || leg.PostSettlementFailure || leg.Status == WithdrawalLegStatus.Failed)
            return StaleEvent<WithdrawalPrincipal>($"settled event for transfer '{transferId}' but leg {legNo} already failed");
          if (leg.Status == WithdrawalLegStatus.Completed) return p;
          if (leg.Status != WithdrawalLegStatus.Processing)
            return StaleEvent<WithdrawalPrincipal>($"settled event for transfer '{transferId}' but leg {legNo} is '{leg.Status}'");
          var completed = leg with
          {
            Status = WithdrawalLegStatus.Completed, CompletedAt = now,
            Payout = payout with { ConfirmationNumber = transferId, GatewayStatus = word is "PAID" or "SETTLED" ? word : "PAID", GatewayCheckedAt = now, LastError = null },
          };
          return await SaveAndRollup(w, Replace(p.Legs, completed));
        }

        default: // Failed
        {
          var failedWord = FailedWord(word) ? word! : "FAILED";
          // CR1 / F5: a FAILED after the PAID that parked a held PayNow part is STORED (the owner's resolve re-checks it under the lock)
          if (IsPaidAfterFailure(leg) && leg.HandHeld)
          {
            logger?.LogError("Transfer {TransferId} of withdrawal {WithdrawalId} leg {LegNo} FAILED again after it was paid, while an admin holds the part", transferId, p.Id, legNo);
            return await SaveAndRollup(w, Replace(p.Legs, leg with { Payout = payout with { GatewayStatus = failedWord, GatewayCheckedAt = now,
              LastError = Clip("FAILED AGAIN: Airwallex reported this transfer paid and then failed. An owner decides (resolve) after a fresh read.") } }));
          }
          if (leg.PostSettlementFailure || payout.PostSettlementFailure) return p;
          if (leg.Status == WithdrawalLegStatus.Failed && FailedWord(payout.GatewayStatus)) return p;
          if (leg.Status == WithdrawalLegStatus.Completed)
          {
            var post = leg with
            {
              Status = WithdrawalLegStatus.Failed, PostSettlementFailure = true,
              Payout = payout with { PostSettlementFailure = true, GatewayStatus = failedWord, GatewayCheckedAt = now,
                LastError = Clip("POST-SETTLEMENT FAILURE: " + reason + " Funds and ledger require manual finance reconciliation.") },
            };
            return await SaveAndRollup(w, Replace(p.Legs, post));
          }
          if (leg.Status != WithdrawalLegStatus.Processing)
            return StaleEvent<WithdrawalPrincipal>($"failure event for transfer '{transferId}' but leg {legNo} is '{leg.Status}'");
          // Evidence (id, status, reason) is retained; only an explicit manual proof can complete it.
          var failed = leg with
          {
            Status = WithdrawalLegStatus.Failed,
            Payout = payout with { ConfirmationNumber = transferId, GatewayStatus = failedWord, GatewayCheckedAt = now, LastError = Clip(reason) },
          };
          return await SaveAndRollup(w, Replace(p.Legs, failed));
        }
      }
    });
  }
}
