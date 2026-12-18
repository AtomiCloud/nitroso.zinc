using App.StartUp.Database;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

public class LateSettlementWatchRepository(MainDbContext db, ILogger<LateSettlementWatchRepository> logger) : ILateSettlementWatch
{
  public async Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIds(DateTime since, int limit)
  {
    try
    {
      // card attempts (rail 0) whose refund FAILED and whose money went back to the wallet (returned 7 /
      // cancelled 5), not yet flagged: oldest first so none starves
      var ids = await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.Rail == 0 && l.Attempt > 0 && l.LateSettledAt == null && l.Receipt == null
          && l.Refund != null && l.Refund.Status == (byte)Domain.Withdrawal.RefundFragmentStatus.Failed
          && (l.Status == (byte)WithdrawalLegStatus.ReturnedToWallet && l.ReturnedAt >= since
            || l.Status == (byte)WithdrawalLegStatus.Cancelled && l.Withdrawal.CompletedAt >= since))
        .OrderBy(l => l.Withdrawal.CompletedAt ?? l.ReturnedAt).Select(l => l.WithdrawalId).Distinct().Take(Math.Max(1, limit)).ToListAsync();
      return ids;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing recently returned withdrawals");
      return e;
    }
  }
}
