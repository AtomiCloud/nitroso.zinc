namespace Domain.Withdrawal;

public static class WithdrawalLegExecutability
{
  public static DateTime? RedrivableUntil(this WithdrawalLeg leg) =>
    leg.Status == WithdrawalLegStatus.Processing && leg.Attempt > 0 && !HasConfirmation(leg)
      && leg.Payout?.RequestedAt is { } requested ? requested.AddDays(6) : null;

  public static bool IsExecutable(this WithdrawalLeg leg, DateTime now) =>
    !leg.AbsorbedByFee && !leg.PostSettlementFailure && leg.Payout?.PostSettlementFailure != true
    && (leg.Status == WithdrawalLegStatus.Pending
      || leg.Status == WithdrawalLegStatus.Processing && leg.RedrivableUntil() is { } until && now < until
        && leg.Payout?.GatewayStatus?.ToUpperInvariant() is not ("FAILED" or "CANCELLED" or "REJECTED" or "RETURNED"));

  private static bool HasConfirmation(WithdrawalLeg leg) => leg.Rail == WithdrawalLegRail.Card
    ? leg.Refund?.AirwallexRefundId != null : leg.Payout?.ConfirmationNumber != null;
}
