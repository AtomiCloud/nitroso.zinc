using CSharp_Result;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;

namespace Domain.Withdrawal;

public partial class WithdrawalLegService
{
  public Task<Result<WithdrawalPrincipal>> Cancel(Guid id, string userId, string note) =>
    Restore(id, userId, userId, note, false);

  public Task<Result<WithdrawalPrincipal>> Reject(Guid id, string completerId, string note) =>
    Restore(id, null, completerId, note, true);

  private Task<Result<WithdrawalPrincipal>> Restore(Guid id, string? userId, string completerId, string note, bool reject) =>
    Money<WithdrawalPrincipal>(async () =>
    {
      var read = await legsRepo.Lock(id, userId).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.Get();
      var p = w.Principal;
      if (p.Flow != WithdrawalFlow.Pieces || p.ReserveCollectedAt != null
        || (reject ? p.Status.Status is not (WithdrawStatus.Pending or WithdrawStatus.RequireManualIntervention) : p.Status.Status != WithdrawStatus.Pending)
        || p.Legs.Any(l => l.PostSettlementFailure || l.Status is WithdrawalLegStatus.Processing or WithdrawalLegStatus.Completed
          || (l.Attempt > 0 && !l.DefinitivelyFailed && l.Status != WithdrawalLegStatus.SwitchedToPayNow)))
        return Problem("withdrawal_in_flight", 409, "The reserve cannot be released while any leg has settled or may still move money.");
      var ledger = (reject ? generator.RejectWithdrawalRequest(p.Record) : generator.CancelWithdrawalRequest(p.Record)) with { WithdrawalId = id };
      var restored = await walletRepo.CancelWithdraw(w.Wallet.Id, p.Record.Amount,
        new WalletMutation(ledger) { Strict = true }).NullToError(w.Wallet.Id.ToString());
      if (restored.IsFailure()) return restored.FailureOrDefault();
      var recorded = await transactions.Create(w.Wallet.Id, ledger);
      if (recorded.IsFailure()) return recorded.FailureOrDefault();
      return await legsRepo.Save(p with {
        Status = new WithdrawalStatus { Status = reject ? WithdrawStatus.Rejected : WithdrawStatus.Cancel },
        Complete = new WithdrawalComplete { CompletedAt = Now, CompleterId = completerId, Note = note, Receipt = null },
        Legs = p.Legs.Select(l => l.Status == WithdrawalLegStatus.SwitchedToPayNow ? l
          : l with { Status = WithdrawalLegStatus.Cancelled }).ToArray(), ManualReason = null,
      });
    });

  public async Task<Result<WithdrawalPrincipal>> SetPayNowDetails(Guid id, string userId, string? name, string? phone)
  {
    Result<WithdrawalPrincipal> result;
    await using (var held = payoutLock != null ? await payoutLock.Lock(id) : null)
    {
      result = await Money<WithdrawalPrincipal>(async () =>
    {
      var details = Details(name, phone, true);
      if (details.IsFailure()) return details.FailureOrDefault();
      var read = await legsRepo.Lock(id, userId).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.Get(); var p = w.Principal;
      if (p.Flow != WithdrawalFlow.Pieces || p.Legs.Any(l => l.Rail == WithdrawalLegRail.PayNow && (l.Attempt > 0 || l.Payout != null
          || l.Status is WithdrawalLegStatus.Processing or WithdrawalLegStatus.Completed or WithdrawalLegStatus.Failed))
        || !(p.Status.Status == WithdrawStatus.Pending
          || p.Status.Status == WithdrawStatus.RequireManualIntervention && p.ManualReason == "paynow_details_required"))
        return Problem("paynow_details_locked", 409, "PayNow details can only change before submission or while waiting for details.");
      var (legalName, mobile) = details.Get();
      p = p with { Record = p.Record with { PayeeName = legalName, PayNowNumber = mobile }, ManualReason = null };
      // Submitted beneficiaries live on their own legs and remain immutable.
      return await legsRepo.Save(p with { Status = new WithdrawalStatus { Status = WithdrawStatus.Pending } });
      });
    }
    return await AfterCommit(result);
  }

}
