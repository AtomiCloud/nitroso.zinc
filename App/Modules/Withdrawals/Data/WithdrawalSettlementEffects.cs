using App.StartUp.Options;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;
namespace App.Modules.Withdrawals.Data;

public class WithdrawalSettlementEffects(
  IWithdrawalPayoutDeliveryRepository repo, IWithdrawalStorage storage,
  IPayNowPayoutReceipt pdf, WithdrawalCompletedEmail email,
  IOptionsMonitor<WithdrawalOption> options, ILogger<WithdrawalSettlementEffects> logger)
  : IWithdrawalSettlementEffects
{
  public async Task TryDeliver(Guid withdrawalId)
  {
    var result = await Regenerate(withdrawalId);
    if (result.IsFailure()) logger.LogError(result.FailureOrDefault(),
      "PayNow receipt/email delivery failed for {WithdrawalId}; use payout-receipt to retry receipt generation", withdrawalId);
  }

  public async Task<Result<Unit>> Regenerate(Guid id)
  {
    try
    {
      await using var held = await repo.Lock(id);
      var w = await repo.Get(id);
      if (w == null) return new Domain.Exceptions.NotFoundException(typeof(Withdrawal), id.ToString());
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
}
