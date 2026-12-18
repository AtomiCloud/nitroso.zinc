using Microsoft.Extensions.Logging;
using CSharp_Result;
using Domain.Exceptions;

namespace Domain.Withdrawal;

// #14 (abuse review 2026-12-18): a refund observed SETTLED after its leg was returned to the wallet (or
// cancelled with its withdrawal) means the money left the card AND is back in the wallet. That is never a
// "stale event": it is recorded, the withdrawal parks as a finance incident (RequireManualIntervention,
// late_settlement_after_return), every new withdrawal of that wallet is refused until an admin resolves it
// (ResolveLateSettlement), and reconciliation keeps looking at recently returned attempts for a bounded
// window so an unannounced late settlement is found even when its webhook never arrives.
public partial class WithdrawalLegService
{
  // How long after the money went back to the wallet reconciliation still watches the failed attempt.
  public static readonly TimeSpan LateWatchWindow = TimeSpan.FromDays(14);

  private static WithdrawalPiecesException WithdrawalsFrozen() => Problem("withdrawals_frozen", 409,
    "Withdrawals for this wallet are on hold while finance reviews a card refund that settled after it was returned to the wallet.");

  // The card attempt's money is already back in the wallet (returned, or released by a cancel/reject).
  private static bool LateTarget(WithdrawalLeg l) =>
    l.Rail == WithdrawalLegRail.Card && l.Attempt > 0 && l.Receipt == null
    && l.Status is WithdrawalLegStatus.ReturnedToWallet or WithdrawalLegStatus.Cancelled;

  // Returned / cancelled card attempts reconciliation still checks: inside the window, not yet flagged.
  private static bool LateWatched(WithdrawalPrincipal p, WithdrawalLeg l, DateTime now)
  {
    if (!LateTarget(l) || l.LateSettledAt != null || l.Refund?.Status != RefundFragmentStatus.Failed) return false;
    var since = l.Status == WithdrawalLegStatus.ReturnedToWallet ? l.ReturnedAt : p.Complete?.CompletedAt;
    return since != null && now - since.Value <= LateWatchWindow;
  }

  private async Task<Result<(WithdrawalPrincipal Principal, Exception? Late)>> RecordLateSettlement(Withdrawal w, WithdrawalLeg leg,
    WithdrawalRefundFragment fragment, string refundId, string? arn, DateTime now)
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
      LateSettledAt = now, Refund = settled,
      Payout = (leg.Payout ?? NewPayout(leg, leg.Attempt, now)) with { ConfirmationNumber = refundId, GatewayStatus = "SETTLED", GatewayCheckedAt = now,
        LastError = Clip($"LATE SETTLEMENT: refund '{refundId}' settled after this leg's money went back to the wallet. Funds and ledger require manual finance reconciliation.") },
    };
    var legs = Replace(p.Legs, flagged);
    logger?.LogError("Refund {RefundId} of withdrawal {WithdrawalId} leg {LegNo} settled AFTER the leg went back to the wallet: parked for finance", refundId, p.Id, leg.LegNo);
    // a withdrawal that already ended (Complete is set by a collect, a reject or a cancel) is never re-rolled: it
    // only parks (its reserve was settled or released already); otherwise the normal rollup keeps it parked
    var saved = p.Complete == null
      ? await SaveAndRollup(w, legs)
      : await legsRepo.Save(p with { Legs = legs, Status = new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention }, ManualReason = "late_settlement_after_return" });
    return saved.IsFailure() ? saved.FailureOrDefault() : (saved.Get(), null);
  }

  // Reads the exact refund of a recently returned attempt; only a proven SETTLED answer matters.
  private async Task<Result<WithdrawalPrincipal>> ReconcileLate(Guid id, string userId, WithdrawalLeg leg)
  {
    var fragmentR = await refunds.GetByRequestId(leg.GetRequestId());
    if (fragmentR.IsFailure()) return fragmentR.FailureOrDefault();
    var fragment = fragmentR.Get();
    var refundId = fragment?.AirwallexRefundId ?? leg.Refund?.AirwallexRefundId ?? leg.Payout?.ConfirmationNumber;
    string? arn = null;
    if (refundId == null)
    {
      // the failure was proven by an intent listing: find the refund by its exact request key the same way
      if (fragment == null) return await Current(id);
      var listed = await refundGateway.ListRefundsByPaymentIntent(fragment.PaymentIntentId);
      if (listed.IsFailure()) return await Current(id);
      var matches = listed.Get().Where(r => r.RequestId == fragment.RequestId).ToArray();
      if (matches.Length != 1 || matches[0].PaymentIntentId != fragment.PaymentIntentId || matches[0].Amount != fragment.Amount
        || matches[0].Outcome != PayoutOutcome.Settled || string.IsNullOrWhiteSpace(matches[0].Id)) return await Current(id);
      refundId = matches[0].Id;
      arn = matches[0].AcquirerReferenceNumber;
    }
    var lookup = await refundGateway.GetRefundStatus(refundId);
    if (lookup.IsFailure()) return await Current(id);
    var status = lookup.Get();
    if (status.Outcome != PayoutOutcome.Settled || !string.Equals(status.ConfirmationNumber, refundId, StringComparison.Ordinal))
      return await Current(id);
    return await ObserveRefundGuarded(id, leg.LegNo, leg.Attempt, refundId, PayoutOutcome.Settled, status.GatewayStatus ?? "SETTLED",
      status.AcquirerReferenceNumber ?? arn);
  }
}

// Which ended withdrawals still have a returned / cancelled card attempt inside the late-settlement watch
// window. Read-only, no lock: the reconcile it feeds is the authority.
public interface ILateSettlementWatch
{
  Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIds(DateTime since, int limit);
}
