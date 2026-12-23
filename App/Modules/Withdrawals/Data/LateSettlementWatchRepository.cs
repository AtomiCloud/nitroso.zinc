using App.StartUp.Database;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

public class LateSettlementWatchRepository(MainDbContext db, ILogger<LateSettlementWatchRepository> logger) : ILateSettlementWatch
{
  // card attempts (rail 0) whose refund FAILED and whose money already reached the customer another way (returned 7,
  // cancelled 5, paid by hand 2 with a receipt), inside the window and not yet flagged
  private IQueryable<WithdrawalLegData> Watched(DateTime since) => db.WithdrawalLegs.AsNoTracking()
    .Where(l => l.Rail == 0 && l.Attempt > 0 && l.LateSettledAt == null
      && l.Refund != null && l.Refund.Status == (byte)Domain.Withdrawal.RefundFragmentStatus.Failed
      && (l.Status == (byte)WithdrawalLegStatus.ReturnedToWallet && l.ReturnedAt >= since
        || l.Status == (byte)WithdrawalLegStatus.Cancelled && l.Withdrawal.CompletedAt >= since
        || l.Status == (byte)WithdrawalLegStatus.Completed && l.Receipt != null && l.CompletedAt >= since
        || l.Status == (byte)WithdrawalLegStatus.Failed && (l.ManualClaimedAt >= since || l.HandHoldAt >= since)));

  private static IQueryable<Guid> Newest(IQueryable<WithdrawalLegData> legs, int limit) => legs
    .GroupBy(l => l.WithdrawalId)
    .Select(g => new { Id = g.Key, At = g.Max(x => x.ReturnedAt ?? x.CompletedAt ?? x.ManualClaimedAt ?? x.HandHoldAt ?? x.Withdrawal.CompletedAt) })
    .OrderByDescending(x => x.At).Take(Math.Max(1, limit)).Select(x => x.Id);

  public async Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIds(DateTime since, int limit)
  {
    try
    {
      var recent = await Newest(Watched(since), limit).ToListAsync();
      // already parked by an open late settlement, yet a card leg is still moving or failed: tin's sweep no
      // longer lists these (they are RequireManualIntervention), so the watch keeps reconciling them
      var parked = await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.Rail == 0 && (l.Status == (byte)WithdrawalLegStatus.Processing || l.Status == (byte)WithdrawalLegStatus.Failed)
          && l.Withdrawal.Legs.Any(o => o.LateSettledAt != null && o.LateResolvedAt == null))
        .Select(l => l.WithdrawalId).Distinct().Take(Math.Max(1, limit)).ToListAsync();
      // keep a quarter of every run for the parked ones so a long recent list cannot starve them
      var quarter = Math.Max(1, limit / 4);
      // a refund an admin made by hand and attached to a part, still open (its FAILED webhook may have been missed) or recently
      // FAILED (its SETTLED event may have been dropped: the customer would be paid twice)
      var handOpen = await db.WithdrawalRefunds.AsNoTracking()
        .Where(r => r.RequestId.StartsWith(WithdrawalLegService.HandFragmentPrefix) && (r.Status == (byte)RefundFragmentStatus.Created || r.Status == (byte)RefundFragmentStatus.Failed) && r.CreatedAt >= DateTime.UtcNow - WithdrawalLegService.HandRefundWatchWindow)
        .OrderByDescending(r => r.CreatedAt).Select(r => r.WithdrawalId).Distinct().Take(Math.Max(1, limit)).ToListAsync();
      var heldPayNow = await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.Rail == 1 && l.Status == (byte)WithdrawalLegStatus.Failed && l.HandHoldAt != null && !l.PostSettlementFailure && l.Attempt > 0 && l.HandHoldAt >= since)
        .OrderByDescending(l => l.HandHoldAt).Select(l => l.WithdrawalId).Take(Math.Max(1, limit)).ToListAsync();
      // a PayNow part completed by hand (a receipt) that had an Airwallex transfer id: Airwallex may still PAY it (lead decision)
      var handPaidPayNow = await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.Rail == 1 && l.Status == (byte)WithdrawalLegStatus.Completed && l.Receipt != null && l.ConfirmationNumber != null
          && !l.PostSettlementFailure && l.LateSettledAt == null && l.CompletedAt >= since)
        .GroupBy(l => l.WithdrawalId).Select(g => new { Id = g.Key, At = g.Max(x => x.CompletedAt) }).OrderByDescending(x => x.At).Select(x => x.Id).Take(Math.Max(1, limit)).ToListAsync();
      parked = heldPayNow.Concat(parked).Concat(handOpen).Concat(handPaidPayNow).Distinct().ToList();
      var picked = recent.Take(Math.Max(1, limit - quarter)).Concat(parked.Take(Math.Max(quarter, limit - recent.Count))).Distinct().ToList();
      return picked.Concat(recent.Where(r => !picked.Contains(r))).Take(Math.Max(1, limit)).ToList();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing recently returned withdrawals");
      return e;
    }
  }

  public async Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIdsOfWallet(Guid walletId, DateTime since, int limit)
  {
    try
    {
      return await Newest(Watched(since).Where(l => l.Withdrawal.WalletId == walletId), limit).ToListAsync();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing recently returned withdrawals of wallet {WalletId}", walletId);
      return e;
    }
  }
}
