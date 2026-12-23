namespace Domain.Withdrawal;

public static class WithdrawalLegExecutability
{
  public static DateTime? RedrivableUntil(this WithdrawalLeg leg) =>
    leg.Status == WithdrawalLegStatus.Processing && leg.Attempt > 0 && !HasConfirmation(leg)
      && leg.Payout?.RequestedAt is { } requested ? requested.AddDays(6) : null;

  // a day after Airwallex was asked to move this Processing leg: before that it may still be paid by Airwallex, so
  // it cannot be taken over by hand. null = not a Processing leg, or no time to count from (then never offered).
  public static readonly TimeSpan HandPayAfter = TimeSpan.FromHours(24);

  public static DateTime? HandPayableFrom(this WithdrawalLeg leg) =>
    leg.Status != WithdrawalLegStatus.Processing ? null
      : (leg.Payout?.RequestedAt ?? leg.Refund?.CreatedAt ?? leg.DispatchStartedAt) is { } sent ? sent + HandPayAfter : null;

  // a leg an admin holds for a hand payment is never sent or re-sent by Approve
  public static bool IsExecutable(this WithdrawalLeg leg, DateTime now) =>
    !leg.AbsorbedByFee && !leg.HandHeld && !leg.PostSettlementFailure && leg.Payout?.PostSettlementFailure != true
    && (leg.Status == WithdrawalLegStatus.Pending
      || leg.Status == WithdrawalLegStatus.Processing && leg.RedrivableUntil() is { } until && now < until
        && leg.Payout?.GatewayStatus?.ToUpperInvariant() is not ("FAILED" or "CANCELLED" or "REJECTED" or "RETURNED"));

  private static bool HasConfirmation(WithdrawalLeg leg) => leg.Rail == WithdrawalLegRail.Card
    ? leg.Refund?.AirwallexRefundId != null : leg.Payout?.ConfirmationNumber != null;
}
