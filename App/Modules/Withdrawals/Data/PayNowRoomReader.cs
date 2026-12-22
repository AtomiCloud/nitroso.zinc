using App.StartUp.Database;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

// IPayNowRoomReader: the wallet's legacy funding, its withdrawals with their attached refund totals and the held
// unknown-method money, all read inside ONE RepeatableRead transaction (see PayNowRoomInputs). Joins an ambient
// transaction when there is one.
public class PayNowRoomReader(
  MainDbContext db,
  ILogger<WithdrawalRepository> withdrawalLogger,
  ILogger<WithdrawalRefundRepository> refundLogger
) : IPayNowRoomReader
{
  public async Task<Result<PayNowRoomInputs>> Read(Guid walletId, Guid? withdrawalId, TimeSpan cardRailWindow, DateTime now)
  {
    var ambient = db.Database.CurrentTransaction != null || global::System.Transactions.Transaction.Current != null;
    await using var tx = ambient
      ? null
      : await db.Database.BeginTransactionAsync(global::System.Data.IsolationLevel.RepeatableRead);
    var funding = await new WithdrawalRepository(db, withdrawalLogger)
      .LegacyFundingWithUnknown(walletId, withdrawalId, cardRailWindow, now);
    if (funding.IsFailure())
      return funding.FailureOrDefault();
    var candidates = await new WithdrawalRefundRepository(db, refundLogger).ListCandidatesByWallets([walletId]);
    if (candidates.IsFailure())
      return candidates.FailureOrDefault();
    if (tx != null)
      await tx.CommitAsync();
    var (legacy, unknownHeld) = funding.SuccessOrDefault();
    return new PayNowRoomInputs(legacy, candidates.SuccessOrDefault(), unknownHeld);
  }
}
