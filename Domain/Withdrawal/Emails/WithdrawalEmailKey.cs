namespace Domain.Withdrawal;

// One once-only withdrawal money email: a kind per withdrawal, or per LEG for CardRefundReturned.
public readonly record struct WithdrawalEmailKey(Guid WithdrawalId, WithdrawalEmailKind Kind, Guid? LegId = null);

public static class WithdrawalEmailOwed
{
  // Is this email still owed for the withdrawal as it is NOW? null = yes; else the reason it is not (a short code,
  // logged and kept on the delivery row). A retry never sends an email that describes a state the withdrawal left.
  public static string? NotOwedReason(WithdrawalEmailKey key, Withdrawal w)
  {
    var p = w.Principal;
    var status = p.Status.Status;
    switch (key.Kind)
    {
      case WithdrawalEmailKind.Completed:
        if (status != WithdrawStatus.Completed) return $"status_{status}";
        // a payout that failed after it settled is for a person, not for the retry job
        return p.Payout?.PostSettlementFailure == true || p.Legs.Any(l => l.PostSettlementFailure || l.Payout?.PostSettlementFailure == true)
          ? "post_settlement_failure" : null;
      case WithdrawalEmailKind.PayNowDetailsRequired:
        return status == WithdrawStatus.RequireManualIntervention && p.ManualReason == "paynow_details_required"
          ? null : $"status_{status}";
      case WithdrawalEmailKind.CancelledUpgrade:
        return status == WithdrawStatus.Cancel && p.Complete?.Note == WithdrawalUpgradeCancelService.Note
          ? null : $"status_{status}";
      case WithdrawalEmailKind.Remade:
        return status == WithdrawStatus.Cancel && p.Complete?.Note == WithdrawalRemakeService.Note
          ? null : $"status_{status}";
      case WithdrawalEmailKind.CardRefundRejected:
        return p.Record.Method == WithdrawalMethod.CardRefund && status is WithdrawStatus.Rejected or WithdrawStatus.Cancel
          ? null : $"status_{status}";
      case WithdrawalEmailKind.CardRefundReturned:
        var leg = p.Legs.FirstOrDefault(l => l.Id == key.LegId);
        if (leg == null) return "leg_missing";
        return leg.Status == WithdrawalLegStatus.ReturnedToWallet && leg.Rail == WithdrawalLegRail.Card && !leg.AbsorbedByFee
          ? null : $"leg_{leg.Status}";
      default:
        return "unknown_kind";
    }
  }
}
