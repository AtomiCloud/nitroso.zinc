using CSharp_Result;
using Domain.Withdrawal;

namespace UnitTest.Withdrawals;

// IPayNowRoomReader for unit fakes: plain sequential reads (candidates first, funding last), no snapshot and no held
// unknown money (the caller falls back to the captured amounts). The live suites use the real PayNowRoomReader.
internal sealed class SequentialRoomReader(IWithdrawalRepository repo, IWithdrawalRefundRepository refunds) : IPayNowRoomReader
{
  public async Task<Result<PayNowRoomInputs>> Read(Guid walletId, Guid? withdrawalId, TimeSpan cardRailWindow, DateTime now)
  {
    var candidates = await refunds.ListCandidatesByWallets([walletId]);
    if (candidates.IsFailure())
      return candidates.FailureOrDefault();
    var funding = await repo.LegacyFunding(walletId, withdrawalId);
    if (funding.IsFailure())
      return funding.FailureOrDefault();
    return new PayNowRoomInputs(funding.SuccessOrDefault()!, candidates.SuccessOrDefault(), null);
  }
}
