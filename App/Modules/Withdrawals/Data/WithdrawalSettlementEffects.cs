using App.StartUp.Options;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;
namespace App.Modules.Withdrawals.Data;

public class WithdrawalSettlementEffects(
  IWithdrawalPayoutDeliveryRepository repo, IWithdrawalStorage storage,
  IPayNowPayoutReceipt pdf, WithdrawalCompletedEmail email,
  IOptionsMonitor<WithdrawalOption> options, ILogger<WithdrawalSettlementEffects> logger,
  IWithdrawalEmailService? cardEmails = null)
  : IWithdrawalSettlementEffects
{
  public async Task TryDeliver(Guid withdrawalId)
  {
    var result = await Regenerate(withdrawalId);
    if (result.IsFailure()) logger.LogError(result.FailureOrDefault(),
      "Withdrawal receipt/email delivery failed for {WithdrawalId}; use payout-receipt to retry", withdrawalId);
  }

  public async Task<Result<Unit>> Regenerate(Guid id)
  {
    try
    {
      await using var held = await repo.Lock(id);
      var w = await repo.Get(id);
      if (w == null) return new Domain.Exceptions.NotFoundException(typeof(Withdrawal), id.ToString());
      if (w.Principal.Record.Method == WithdrawalMethod.CardRefund) return await DeliverCardRefundEmail(w);
      if (w.Principal.Record.Method != WithdrawalMethod.PayNow || w.Principal.Status.Status != WithdrawStatus.Completed
          || w.Principal.Payout?.PostSettlementFailure == true
          || w.Principal.Payout?.GatewayStatus is not ("PAID" or "SETTLED")
          || w.Principal.Complete?.Receipt != null
          || w.Principal.Complete == null || w.Principal.Payout?.ConfirmationNumber == null)
        return new Domain.Exceptions.InvalidWithdrawalOperationException(
          "A payout receipt requires a completed PayNow transfer confirmed PAID/SETTLED. Reconcile the transfer first if its gateway status is missing.", w.Principal.Status.Status, "PayoutReceipt");
      byte[]? bytes = null;
      if (w.Principal.PayoutReceipt == null)
      {
        bytes = pdf.Render(w, options.CurrentValue.SenderBusinessName);
        using var stream = new MemoryStream(bytes, writable: false);
        var saved = await storage.SavePayoutReceipt(w.Principal.Payout.ConfirmationNumber, stream);
        if (saved.IsFailure()) return saved.FailureOrDefault();
        if (!await repo.SaveReceipt(id, w.Principal.Payout.ConfirmationNumber, saved.SuccessOrDefault())) return new Unit();
        w = w with { Principal = w.Principal with { PayoutReceipt = saved.SuccessOrDefault() } };
      }
      // Same opt-out semantics as ordinary booking confirmation email.
      if (w.User.Record.EmailNotifications && !string.IsNullOrWhiteSpace(w.User.Record.Email)
          && w.Principal.PayoutEmailClaimedAt == null)
      {
        if (bytes == null)
        {
          var read = await storage.ReadPayoutReceipt(w.Principal.PayoutReceipt!);
          if (read.IsFailure()) return read.FailureOrDefault();
          bytes = read.SuccessOrDefault();
        }
        var prepared = await email.Prepare(w, bytes);
        if (prepared.IsFailure()) return prepared.FailureOrDefault();
        if (await repo.ClaimEmail(id, w.Principal.Payout!.ConfirmationNumber!)) return await email.SendPrepared(prepared.SuccessOrDefault());
      }
      return new Unit();
    }
    catch (Exception ex) { return ex; }
  }

  // Legacy card refund completion email. Deliverable ONLY for a row whose own completion transition
  // stamped CardRefundEmailDueAt (see WithdrawalService.SettleRefundFragment): a card withdrawal that
  // was Completed before that existed has no marker, so neither a redelivery, the admin retry endpoint
  // nor any sweep can ever email it. The once-only claim (PayoutEmailClaimedAt) and the opt-out/missing
  // address checks live in IWithdrawalEmailService.SendWithdrawalCompleted, like the pieces flow.
  private async Task<Result<Unit>> DeliverCardRefundEmail(Withdrawal w)
  {
    var p = w.Principal;
    if (p.Flow != WithdrawalFlow.Legacy || p.Status.Status != WithdrawStatus.Completed || p.CardRefundEmailDueAt == null
        || p.Complete == null || p.Payout == null || p.Payout.PostSettlementFailure)
      return new Domain.Exceptions.InvalidWithdrawalOperationException(
        "A completion email is only sent by the completion of a card refund withdrawal; this one did not owe one.", p.Status.Status, "PayoutReceipt");
    if (p.PayoutEmailClaimedAt != null) return new Unit();
    if (cardEmails == null) return new InvalidOperationException("The withdrawal email service is not configured.");
    var settled = await repo.SettledCardRefunds(p.Id, p.Payout.Attempt);
    var paid = settled.Sum(x => x.Amount);
    var net = p.Record.Amount - p.Payout.Fee;
    // never send a receipt whose lines do not add up to what was withdrawn
    if (settled.Count == 0 || Math.Round(paid, 2) != Math.Round(net, 2))
      return new InvalidOperationException(
        $"Settled card refunds (SGD {paid:0.00}) do not match the net withdrawal (SGD {net:0.00}); the completion email was not sent.");
    var legs = settled.Select((x, i) => new WithdrawalEmailLeg
    {
      Id = i.ToString(), Rail = WithdrawalEmailLegRail.Card, Status = WithdrawalEmailLegStatus.Completed,
      Gross = x.Amount, Fee = 0, Net = x.Amount, CardBrand = x.Brand, CardLast4 = x.Last4,
    }).ToArray();
    // the fee is the legacy payout fee, stated once (FinalFee: not persisted, a projection for the email)
    var projected = w with { Principal = p with { FinalFee = p.Payout.Fee } };
    var sent = await cardEmails.SendWithdrawalCompleted(projected, legs);
    return sent.IsFailure() ? sent.FailureOrDefault() : new Unit();
  }
}
