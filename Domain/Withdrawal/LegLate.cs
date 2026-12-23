using CSharp_Result;
using Domain.Audit;
using Domain.Exceptions;
using Microsoft.Extensions.Logging;

namespace Domain.Withdrawal;

// #14 (abuse review 2026-12-18): a refund observed SETTLED after its leg was returned to the wallet (or
// cancelled with its withdrawal, or paid by hand) means the money left the card AND went to the customer
// another way. That is never a "stale event": it is recorded, the withdrawal parks as a finance incident
// (RequireManualIntervention, late_settlement_after_return), every new withdrawal of that wallet is refused
// until an admin resolves it (ResolveLateSettlement), and reconciliation keeps looking at recently returned
// attempts for a bounded window so an unannounced late settlement is found even when its webhook never arrives.
public partial class WithdrawalLegService
{
  // How long after the money went back to the wallet reconciliation still watches the failed attempt.
  public static readonly TimeSpan LateWatchWindow = TimeSpan.FromDays(14);

  private static WithdrawalPiecesException WithdrawalsFrozen() => Problem("withdrawals_frozen", 409,
    "Withdrawals for this wallet are on hold while finance reviews a card refund that settled after it was returned to the wallet.");

  // A card attempt whose money already reached the customer another way: returned to the wallet, released by a
  // cancel/reject, or paid by hand (receipt). A refund that SETTLES for it means the customer is paid twice.
  private static bool LateTarget(WithdrawalLeg l) =>
    l.Rail == WithdrawalLegRail.Card && l.Attempt > 0
    && (l.Status is WithdrawalLegStatus.ReturnedToWallet or WithdrawalLegStatus.Cancelled
      || l.Status == WithdrawalLegStatus.Completed && l.Receipt != null
      // an admin claimed the failed leg to pay it by hand: a refund that settles anyway is a double payment too
      || l.Status == WithdrawalLegStatus.Failed && l.HeldForManual);

  // Such attempts reconciliation still checks: inside the window, not yet flagged, refund recorded as failed.
  private static bool LateWatched(WithdrawalPrincipal p, WithdrawalLeg l, DateTime now)
  {
    if (!LateTarget(l) || l.LateSettledAt != null || l.Refund?.Status != RefundFragmentStatus.Failed) return false;
    var since = l.Status switch
    {
      WithdrawalLegStatus.ReturnedToWallet => l.ReturnedAt,
      WithdrawalLegStatus.Completed => l.CompletedAt,
      WithdrawalLegStatus.Failed => l.ManualClaimedAt ?? l.HandHoldAt,
      _ => p.Complete?.CompletedAt,
    };
    return since != null && now - since.Value <= LateWatchWindow;
  }

  // The LIVE refund of a part that was flagged late (its failed hand refund settled while Approve had re-claimed the part): the flag made the part
  // Failed, but the new refund can still settle or fail. Its final state is stored on the part, and if BOTH refunds settled the
  // double payment is audited once, so finance always sees whether the customer got both.
  // Final review: the refund made by hand keeps its id in Payout.ConfirmationNumber, the live refund keeps its own in Refund; BOTH ids and BOTH
  // outcomes are on the leg's text and in the audit row. A Created live refund settles or fails once; a FAILED one that is later
  // authoritatively SETTLED (fresh read) becomes both-settled too. A SETTLED live refund is never believed without the fresh read (the `verified` fence is
  // re-checked here, under the lock: a part flagged between the unlocked pre-check and the row lock still needs the proof).
  private async Task<Result<WithdrawalPrincipal>> RecordLiveAfterLate(Withdrawal w, WithdrawalLeg leg, WithdrawalRefundFragment fragment,
    PayoutOutcome outcome, string refundId, string? arn, DateTime now, bool verified)
  {
    var p = w.Principal;
    if (outcome is not (PayoutOutcome.Settled or PayoutOutcome.Failed)) return p;
    var settled = outcome == PayoutOutcome.Settled;
    // final already (Settled), or already recorded Failed and failing again: nothing to record; Failed -> Settled and Created -> either are recorded
    if (fragment.Status == RefundFragmentStatus.Settled || fragment.Status == RefundFragmentStatus.Failed && !settled) return p;
    if (fragment.Status is not (RefundFragmentStatus.Created or RefundFragmentStatus.Failed)) return p;
    if (settled && !verified)
      return Problem("late_unverified", 409, "The settled event must be verified against the gateway first. Retry.");
    var updated = await refunds.Update(fragment.Id, settled ? RefundFragmentStatus.Settled : RefundFragmentStatus.Failed, refundId, settled ? now : null, arn);
    if (updated.IsFailure()) return updated.FailureOrDefault();
    var fresh = updated.Get() ?? fragment with { Status = settled ? RefundFragmentStatus.Settled : RefundFragmentStatus.Failed, AirwallexRefundId = refundId };
    var handRefundId = leg.Payout?.ConfirmationNumber;
    var next = leg with
    {
      Refund = fresh,
      Payout = (leg.Payout ?? NewPayout(leg, leg.Attempt, now)) with { ConfirmationNumber = handRefundId ?? refundId, GatewayStatus = settled ? "SETTLED" : "FAILED", GatewayCheckedAt = now,
        LastError = Clip(settled
          ? $"DOUBLE PAYMENT: the refund made by hand ('{handRefundId}') AND the refund zinc sent ('{refundId}') both settled. Funds and ledger require manual finance reconciliation."
          : $"The refund zinc sent ('{refundId}') FAILED: only the refund made by hand ('{handRefundId}') reached the card. Finance confirms.") },
    };
    var legs = Replace(p.Legs, next);
    var saved = p.Complete == null ? await SaveAndRollup(w, legs) : await legsRepo.Save(p with { Legs = legs });
    if (!settled) return saved;
    logger?.LogError("Both the hand refund {HandRefundId} and the live refund {RefundId} of withdrawal {WithdrawalId} leg {LegNo} settled: parked for finance", handRefundId, refundId, p.Id, leg.LegNo);
    var entry = LegEntry(w, leg, AdminAuditTypes.WithdrawalLegBothRefundsSettled, "both_refunds_settled");
    var details = entry.Details.ToDictionary(x => x.Key, x => x.Value);
    details["refundId"] = refundId; details["handRefundId"] = handRefundId; details["liveRefundId"] = refundId;
    details["handRefundOutcome"] = "settled"; details["liveRefundOutcome"] = "settled";
    return await Audited(saved, entry with { Details = details });
  }

  private static WithdrawalPiecesException RefundOutcomePending() => Problem("refund_outcome_pending", 409,
    "A refund tied to this part has not finished yet. Wait until Airwallex shows it as settled or failed, then resolve again.");

  // Final review (lead decision): an incident is resolved only when EVERY refund tied to the part is final. One fresh Airwallex read
  // (outside every lock) of each refund still open: the live refund of the part and any hand refund still Created. A final answer is recorded
  // (live refund like an event, so a double payment is audited once); an answer that is not final, or cannot be read, refuses the resolve.
  private async Task<Exception?> SettleOpenRefunds(Guid id, WithdrawalLeg leg)
  {
    var open = new List<(WithdrawalRefundFragment Fragment, bool Live)>();
    if (leg.Refund is { Status: RefundFragmentStatus.Created } live) open.Add((live, true));
    var listed = await refunds.ListByWithdrawal(id);
    if (listed.IsFailure()) return RefundOutcomePending();
    foreach (var f in listed.Get().Where(f => f.Status == RefundFragmentStatus.Created && f.RequestId.StartsWith(HandFragmentPrefix, StringComparison.Ordinal)
      && HandLegId(f.RequestId) == leg.Id)) open.Add((f, false));
    foreach (var (fragment, isLive) in open)
    {
      if (string.IsNullOrWhiteSpace(fragment.AirwallexRefundId)) return RefundOutcomePending();
      var read = await refundGateway.GetRefundStatus(fragment.AirwallexRefundId);
      if (read.IsFailure()) return RefundOutcomePending();
      var seen = read.Get();
      if (!string.Equals(seen.ConfirmationNumber, fragment.AirwallexRefundId, StringComparison.Ordinal)
        || seen.Outcome is not (PayoutOutcome.Settled or PayoutOutcome.Failed))
        return RefundOutcomePending();
      if (isLive)
      {
        var recorded = await ObserveRefundGuarded(id, leg.LegNo, leg.Attempt, fragment.AirwallexRefundId, seen.Outcome, seen.GatewayStatus, seen.AcquirerReferenceNumber, verified: true);
        if (recorded.IsFailure() && recorded.FailureOrDefault() is not StalePayoutEventException) return recorded.FailureOrDefault();
      }
      else
      {
        var updated = await refunds.Update(fragment.Id, seen.Outcome == PayoutOutcome.Settled ? RefundFragmentStatus.Settled : RefundFragmentStatus.Failed,
          fragment.AirwallexRefundId, seen.Outcome == PayoutOutcome.Settled ? Now : null, seen.AcquirerReferenceNumber);
        if (updated.IsFailure()) return updated.FailureOrDefault();
      }
    }
    return null;
  }

  // Lead decision: a PayNow part completed BY HAND (hand-pay, or the old mark-paid: both leave a receipt) that had an Airwallex transfer id may
  // still be PAID by Airwallex. It is watched for LateWatchWindow after the hand completion; a PAID raises the late-settlement incident once.
  private static bool PayNowLateTarget(WithdrawalLeg l) =>
    l.Rail == WithdrawalLegRail.PayNow && l.Status == WithdrawalLegStatus.Completed && l.Receipt != null
    && l.Payout?.ConfirmationNumber != null && !l.PostSettlementFailure && l.LateSettledAt == null;

  private static bool PayNowLateWatched(WithdrawalLeg l, DateTime now) =>
    PayNowLateTarget(l) && l.CompletedAt != null && now - l.CompletedAt.Value <= LateWatchWindow;

  // ONE fresh read of the exact transfer; only a proven PAID raises the incident (never a gateway failure, never a foreign transfer id)
  // fromEvent: a PAID event that cannot be checked is NOT consumed: the read failure is returned so the gateway sends it again (the watch
  // only covers the 14 days after the hand completion)
  private async Task<Result<WithdrawalPrincipal>> ReconcilePayNowLate(Guid id, WithdrawalLeg leg, bool fromEvent = false)
  {
    var read = await payoutGateway.GetPayoutStatus(leg.GetRequestId(), leg.Payout?.ConfirmationNumber);
    if (read.IsFailure()) return fromEvent ? read.FailureOrDefault()! : await Current(id);
    var status = read.Get();
    if (status.Outcome != PayoutOutcome.Settled || !string.Equals(status.ConfirmationNumber, leg.Payout!.ConfirmationNumber, StringComparison.Ordinal))
      return await Current(id);
    var peek = await PeekPieces(id);
    if (peek.IsFailure()) return peek.FailureOrDefault();
    return await Locked<WithdrawalPrincipal>(id, peek.Get().Wallet.UserId, async w =>
    {
      var p = w.Principal;
      var current = p.Legs.SingleOrDefault(l => l.Id == leg.Id);
      if (current == null || !PayNowLateTarget(current) || current.Payout!.ConfirmationNumber != leg.Payout!.ConfirmationNumber) return p;   // already recorded / changed: a no-op
      var now = Now;
      var flagged = current with
      {
        LateSettledAt = now,
        Payout = current.Payout with { GatewayStatus = "PAID", GatewayCheckedAt = now,
          LastError = Clip($"LATE PAYMENT: Airwallex PAID transfer '{current.Payout.ConfirmationNumber}' after an admin had already paid this part by hand. The customer was paid twice: funds and ledger require manual finance reconciliation.") },
      };
      var legs = Replace(p.Legs, flagged);
      logger?.LogError("Transfer {TransferId} of withdrawal {WithdrawalId} leg {LegNo} was PAID after the part was paid by hand: parked for finance", current.Payout.ConfirmationNumber, p.Id, current.LegNo);
      var saved = p.Complete == null
        ? await SaveAndRollup(w, legs)
        : await legsRepo.Save(p with { Legs = legs, Status = new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention }, ManualReason = "late_settlement_after_return" });
      var entry = LegEntry(w, current, AdminAuditTypes.WithdrawalLegPaidAfterHandPayment, "paid_after_hand_payment");
      var details = entry.Details.ToDictionary(x => x.Key, x => x.Value);
      details["transferId"] = current.Payout.ConfirmationNumber; details["handCompletedAt"] = current.CompletedAt?.ToString("O");
      return await Audited(saved, entry with { Details = details, Beneficiaries = LegBeneficiary(p, current) });
    });
  }

  private async Task<Result<(WithdrawalPrincipal Principal, Exception? Late)>> RecordLateSettlement(Withdrawal w, WithdrawalLeg leg,
    WithdrawalRefundFragment fragment, string refundId, string? arn, DateTime now, bool keepRefund = false)
  {
    var p = w.Principal;
    if (leg.LateSettledAt != null) return (p, null); // already recorded (or resolved): replays are no-ops
    var settled = fragment;
    if (fragment.Status != RefundFragmentStatus.Settled)
    {
      var recorded = await refunds.Update(fragment.Id, RefundFragmentStatus.Settled, refundId, now, arn);
      if (recorded.IsFailure()) return recorded.FailureOrDefault();
      settled = recorded.Get() ?? fragment with { Status = RefundFragmentStatus.Settled, AirwallexRefundId = refundId, SettledAt = now };
    }
    var flagged = leg with
    {
      LateSettledAt = now, Refund = keepRefund ? leg.Refund : settled,
      Payout = (leg.Payout ?? NewPayout(leg, leg.Attempt, now)) with { ConfirmationNumber = refundId, GatewayStatus = "SETTLED", GatewayCheckedAt = now,
        LastError = Clip($"LATE SETTLEMENT: refund '{refundId}' settled after this leg's money already reached the customer another way. Funds and ledger require manual finance reconciliation.") },
    };
    var legs = Replace(p.Legs, flagged);
    logger?.LogError("Refund {RefundId} of withdrawal {WithdrawalId} leg {LegNo} settled AFTER the leg went back to the wallet or was paid by hand: parked for finance", refundId, p.Id, leg.LegNo);
    // a withdrawal that already ended (Complete is set by a collect, a reject or a cancel) is never re-rolled: it
    // only parks (its reserve was settled or released already); otherwise the normal rollup keeps it parked
    var saved = p.Complete == null
      ? await SaveAndRollup(w, legs)
      : await legsRepo.Save(p with { Legs = legs, Status = new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention }, ManualReason = "late_settlement_after_return" });
    return saved.IsFailure() ? saved.FailureOrDefault() : (saved.Get(), null);
  }

  // One fresh gateway read of the exact refund of a late target. Success(null) = conclusively NOT settled;
  // Success(settled refund) = it settled; failure = inconclusive (the gateway could not tell).
  private async Task<Result<LateProbe?>> Probe(WithdrawalLeg leg)
  {
    var fragmentR = await refunds.GetByRequestId(leg.GetRequestId());
    if (fragmentR.IsFailure()) return fragmentR.FailureOrDefault()!;
    var fragment = fragmentR.Get();
    var refundId = fragment?.AirwallexRefundId ?? leg.Refund?.AirwallexRefundId ?? leg.Payout?.ConfirmationNumber;
    string? arn = null;
    // a background run (the late-settlement watch) hands in a pacer: spacing between reads, 429 backoff, fail fast once exhausted
    Task<Result<T>> Paced<T>(Func<Task<Result<T>>> call) => pacer == null ? call() : pacer.Call(call);
    if (refundId == null)
    {
      // the failure was proven by an intent listing: find the refund by its exact request key the same way
      if (fragment == null) return (LateProbe?)null;
      var listed = await Paced(() => refundGateway.ListRefundsByPaymentIntent(fragment.PaymentIntentId));
      if (listed.IsFailure()) return listed.FailureOrDefault()!;
      var matches = listed.Get().Where(r => r.RequestId == fragment.RequestId).ToArray();
      if (matches.Length == 0) return (LateProbe?)null;
      if (matches.Length != 1 || matches[0].PaymentIntentId != fragment.PaymentIntentId || matches[0].Amount != fragment.Amount
        || string.IsNullOrWhiteSpace(matches[0].Id))
        return Problem("late_probe_ambiguous", 409, "The gateway listing of this refund request is ambiguous.");
      if (matches[0].Outcome != PayoutOutcome.Settled) return (LateProbe?)null;
      refundId = matches[0].Id;
      arn = matches[0].AcquirerReferenceNumber;
    }
    var lookup = await Paced(() => refundGateway.GetRefundStatus(refundId));
    if (lookup.IsFailure()) return lookup.FailureOrDefault()!;
    var status = lookup.Get();
    if (status.Outcome == PayoutOutcome.NotFound) return (LateProbe?)null;
    if (!string.Equals(status.ConfirmationNumber, refundId, StringComparison.Ordinal))
      return Problem("late_probe_ambiguous", 409, "The gateway answered about a different refund.");
    return status.Outcome != PayoutOutcome.Settled ? (LateProbe?)null
      : new LateProbe(refundId, status.GatewayStatus ?? "SETTLED", status.AcquirerReferenceNumber ?? arn);
  }

  private sealed record LateProbe(string RefundId, string GatewayStatus, string? Arn);

  // Reads the exact refund of a recently returned attempt; only a proven SETTLED answer matters.
  private async Task<Result<WithdrawalPrincipal>> ReconcileLate(Guid id, WithdrawalLeg leg)
  {
    var probe = await Probe(leg);
    if (probe.IsFailure() || probe.Get() is not { } settled) return await Current(id);
    return await ObserveRefundGuarded(id, leg.LegNo, leg.Attempt, settled.RefundId, PayoutOutcome.Settled, settled.GatewayStatus, settled.Arn, verified: true);
  }

  // Before money leaves the wallet: every recently returned attempt of THIS wallet that is not flagged yet is
  // read once. A settled one is parked (and the wallet frozen) right here; one the gateway cannot answer for
  // blocks the approval instead of being guessed, so an approval can never race ahead of an undetected late settlement.
  private async Task<Result<Unit>> ProbeWalletReturns(Withdrawal before)
  {
    if (lateWatch == null) return new Unit();
    var listed = await lateWatch.RecentlyReturnedWithdrawalIdsOfWallet(before.Wallet.Id, Now - LateWatchWindow, 20);
    if (listed.IsFailure()) return listed.FailureOrDefault()!;
    foreach (var otherId in listed.Get())
    {
      var read = await withdrawals.Get(otherId, null);
      if (read.IsFailure()) return read.FailureOrDefault()!;
      if (read.Get() is not { } other) continue;
      foreach (var leg in other.Principal.Legs.Where(l => LateWatched(other.Principal, l, Now)))
      {
        var probe = await Probe(leg);
        if (probe.IsFailure())
          return Problem("late_check_unavailable", 409, "The card refund history of this wallet could not be checked right now. Try again shortly.");
        if (probe.Get() is { } settled)
        {
          var observed = await ObserveRefundGuarded(otherId, leg.LegNo, leg.Attempt, settled.RefundId, PayoutOutcome.Settled, settled.GatewayStatus, settled.Arn, verified: true);
          if (observed.IsFailure() && observed.FailureOrDefault() is not StalePayoutEventException) return observed.FailureOrDefault()!;
        }
      }
    }
    return new Unit();
  }
}

// Which ended withdrawals still have a returned / cancelled / hand-paid card attempt inside the late-settlement
// watch window. Read-only, no lock: the reconcile it feeds is the authority.
public interface ILateSettlementWatch
{
  // newest first, so the riskiest (just returned) attempts are never starved by older ones; also withdrawals
  // already parked by a late settlement that still have a card leg moving (tin's sweep no longer lists those)
  Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIds(DateTime since, int limit);
  Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIdsOfWallet(Guid walletId, DateTime since, int limit);
}
