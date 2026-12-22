using Domain.Withdrawal;

namespace App.Modules.Withdrawals.Data;

// Z7 owns opt-out checks and durable once-only email claims. This adapter only
// supplies the exact, committed legs and each transfer's own generated PDF.
public class WithdrawalLegNotifications(IWithdrawalEmailService emails, ILogger<WithdrawalLegNotifications> logger)
  : IWithdrawalLegNotifications
{
  public async Task TryNotify(Withdrawal withdrawal, IReadOnlyDictionary<Guid, byte[]> receipts, WithdrawalEmailKey? only = null)
  {
    var p = withdrawal.Principal;
    if (p.Flow != WithdrawalFlow.Pieces || p.Legs.Any(l => l.PostSettlementFailure || l.Payout?.PostSettlementFailure == true)) return;
    if (p.ManualReason == "paynow_details_required" && (only == null || only.Value.Kind == WithdrawalEmailKind.PayNowDetailsRequired))
    {
      var result = await emails.SendPayNowDetailsRequired(withdrawal);
      if (result.IsFailure()) logger.LogError(result.FailureOrDefault(), "PayNow details email failed for {WithdrawalId}", p.Id);
    }
    // single-source: one notice per card leg whose refund failed and went back to the wallet
    foreach (var returned in p.Legs.Where(l => l.Status == WithdrawalLegStatus.ReturnedToWallet
      && l.Rail == WithdrawalLegRail.Card && !l.AbsorbedByFee
      && (only == null || (only.Value.Kind == WithdrawalEmailKind.CardRefundReturned && only.Value.LegId == l.Id))))
    {
      var sent = await emails.SendCardRefundReturned(withdrawal, returned);
      if (sent.IsFailure()) logger.LogError(sent.FailureOrDefault(), "Card refund returned email failed for {WithdrawalId} leg {LegId}", p.Id, returned.Id);
    }
    if (p.Status.Status != WithdrawStatus.Completed || (only != null && only.Value.Kind != WithdrawalEmailKind.Completed)) return;
    var legs = p.Legs.Select(l => new WithdrawalEmailLeg {
      Id = l.Id.ToString("D"), Rail = l.Rail == WithdrawalLegRail.Card ? WithdrawalEmailLegRail.Card : WithdrawalEmailLegRail.PayNow,
      Status = Enum.Parse<WithdrawalEmailLegStatus>(l.Status.ToString()),
      Gross = l.Gross, Fee = l.Fee, Net = l.Net, AbsorbedByFee = l.AbsorbedByFee,
      CardBrand = l.Rail == WithdrawalLegRail.Card ? l.Card?.Brand : null,
      CardLast4 = l.Rail == WithdrawalLegRail.Card ? l.Card?.Last4 : null,
      CardVia = l.ViaFor(p.Source),
      PayNowFullName = l.PayNowFullName ?? p.Record.PayeeName, PayNowPhone = l.PayNowPhone ?? p.Record.PayNowNumber,
      PaidByHand = l.Receipt != null,
      // card money paid out as PayNow / bank cash is not a card refund of ours: no card, no statement note
      ManualRemainder = l.Rail == WithdrawalLegRail.Card && l.HandPaidVia is HandPaidVia.PayNow or HandPaidVia.Bank,
      // only a SETTLED refund that nobody paid by hand: a failed refund's ARN (an in-flight event can store one) would send the
      // customer's bank after a refund that never arrived
      CardArn = l.Rail == WithdrawalLegRail.Card && l.Receipt == null && l.Refund?.Status == RefundFragmentStatus.Settled
        ? l.Refund.AcquirerReferenceNumber : null,
      SettledAt = l.Rail == WithdrawalLegRail.Card && l.Receipt == null && l.Refund?.Status == RefundFragmentStatus.Settled
        ? l.Refund.SettledAt : null,
      ReceiptPdf = l.Rail == WithdrawalLegRail.PayNow ? receipts.GetValueOrDefault(l.Id) : null,
    }).ToArray();
    var completed = await emails.SendWithdrawalCompleted(withdrawal, legs);
    if (completed.IsFailure()) logger.LogError(completed.FailureOrDefault(), "Withdrawal completion email failed for {WithdrawalId}", p.Id);
  }
}

public class WithdrawalPiecesFlowProbe : IWithdrawalFlowProbe
{
  public bool IsLegacy(Withdrawal withdrawal) => withdrawal.Principal.Flow == WithdrawalFlow.Legacy;
}
