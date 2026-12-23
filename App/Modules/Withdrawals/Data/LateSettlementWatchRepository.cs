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

  // How many ids of one group are read from the database (ids only: cheap). Beyond it the OLDEST wait; the window is 14 days.
  private const int GroupCap = 5000;
  // hand-refund fragments read before they are grouped by withdrawal and the already-flagged ones dropped (hand refunds are made by a person, a
  // handful a day: a bound only so a bug can never read the whole table)
  private const int HandFragmentCap = 50000;

  // Round 3 (D): PERSISTENT fairness. Every eligible withdrawal of every group is ONE candidate; the run takes the LEAST RECENTLY LOOKED-AT first
  // (never looked at = first, then the oldest stamp), ties newest-first (the riskiest) and then by id, and the caller stamps them
  // (MarkChecked). So with N eligible and a cap of C, every one is reached within ceil(N / C) runs however the membership changes in between.
  public static List<Guid> Select(IEnumerable<(Guid Id, DateTime At)> eligible, IReadOnlyDictionary<Guid, DateTime?> checkedAt, int limit) => eligible
    .GroupBy(e => e.Id).Select(g => (Id: g.Key, At: g.Max(x => x.At)))
    .OrderBy(e => checkedAt.GetValueOrDefault(e.Id) != null).ThenBy(e => checkedAt.GetValueOrDefault(e.Id))
    .ThenByDescending(e => e.At).ThenBy(e => e.Id)
    .Take(Math.Max(1, limit)).Select(e => e.Id).ToList();

  public async Task<Result<Unit>> MarkChecked(IReadOnlyCollection<Guid> ids, DateTime at)
  {
    try
    {
      if (ids.Count == 0) return new Unit();
      await db.Withdrawals.Where(w => ids.Contains(w.Id)).ExecuteUpdateAsync(u => u.SetProperty(w => w.LateWatchCheckedAt, at));
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed stamping the watch time on {Count} withdrawal(s)", ids.Count);
      return e;
    }
  }

  public async Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIds(DateTime since, int limit)
  {
    try
    {
      var eligible = new List<(Guid Id, DateTime At)>();
      // recently returned / cancelled / hand-paid card attempts whose refund failed
      eligible.AddRange((await Watched(since).GroupBy(l => l.WithdrawalId)
        .Select(g => new { Id = g.Key, At = g.Max(x => x.ReturnedAt ?? x.CompletedAt ?? x.ManualClaimedAt ?? x.HandHoldAt ?? x.Withdrawal.CompletedAt) })
        .OrderByDescending(x => x.At).Take(GroupCap).ToListAsync()).Select(x => (x.Id, x.At ?? DateTime.MinValue)));
      // already parked by an open late settlement, yet a card leg is still moving or failed: tin's sweep no
      // longer lists these (they are RequireManualIntervention), so the watch keeps reconciling them
      eligible.AddRange((await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.Rail == 0 && (l.Status == (byte)WithdrawalLegStatus.Processing || l.Status == (byte)WithdrawalLegStatus.Failed)
          && l.Withdrawal.Legs.Any(o => o.LateSettledAt != null && o.LateResolvedAt == null))
        .Select(l => l.WithdrawalId).Distinct().Take(GroupCap).ToListAsync()).Select(x => (x, DateTime.MinValue)));
      // a refund an admin made by hand and attached to a part, still open (its FAILED webhook may have been missed) or recently
      // FAILED (its SETTLED event may have been dropped: the customer would be paid twice)
      var handWindow = DateTime.UtcNow - WithdrawalLegService.HandRefundWatchWindow;
      var handFragments = await db.WithdrawalRefunds.AsNoTracking()
        .Where(r => r.RequestId.StartsWith(WithdrawalLegService.HandFragmentPrefix) && (r.Status == (byte)RefundFragmentStatus.Created || r.Status == (byte)RefundFragmentStatus.Failed) && r.CreatedAt >= handWindow)
        .OrderByDescending(r => r.CreatedAt).Select(r => new { r.WithdrawalId, r.RequestId, r.Status, r.CreatedAt }).Take(HandFragmentCap).ToListAsync();
      // a FAILED hand refund of a part that is already flagged late has nothing left to find: dropped (zinc ReconcileHandRefunds skips it too)
      var handWithdrawals = handFragments.Select(h => h.WithdrawalId).Distinct().ToList();
      var flaggedLegs = handWithdrawals.Count == 0 ? [] : await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.LateSettledAt != null && handWithdrawals.Contains(l.WithdrawalId)).Select(l => l.Id).ToListAsync();
      eligible.AddRange(handFragments
        .Where(h => h.Status == (byte)RefundFragmentStatus.Created || !(WithdrawalLegService.HandLegId(h.RequestId) is { } hl && flaggedLegs.Contains(hl)))
        .GroupBy(h => h.WithdrawalId).Select(g => (g.Key, g.Max(x => x.CreatedAt))).OrderByDescending(x => x.Item2).Take(GroupCap));
      eligible.AddRange((await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.Rail == 1 && l.Status == (byte)WithdrawalLegStatus.Failed && l.HandHoldAt != null && l.Attempt > 0 && l.HandHoldAt >= since)
        .GroupBy(l => l.WithdrawalId).Select(g => new { Id = g.Key, At = g.Max(x => x.HandHoldAt) }).OrderByDescending(x => x.At).Take(GroupCap).ToListAsync())
        .Select(x => (x.Id, x.At ?? DateTime.MinValue)));
      // a PayNow part completed by hand (a receipt) that had an Airwallex transfer id: Airwallex may still PAY it (lead decision)
      eligible.AddRange((await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.Rail == 1 && l.Status == (byte)WithdrawalLegStatus.Completed && l.Receipt != null && l.ConfirmationNumber != null
          && !l.PostSettlementFailure && l.LateSettledAt == null && l.CompletedAt >= since)
        .GroupBy(l => l.WithdrawalId).Select(g => new { Id = g.Key, At = g.Max(x => x.CompletedAt) }).OrderByDescending(x => x.At).Take(GroupCap).ToListAsync())
        .Select(x => (x.Id, x.At ?? DateTime.MinValue)));
      // round 3 (A): a retained live refund that is UNKNOWN (asked for, no gateway id, none listed) is looked up again until it is found; resolved or not
      eligible.AddRange((await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.Rail == 0 && l.LateSettledAt != null && l.Refund != null && l.Refund.Status == (byte)RefundFragmentStatus.Created
          && l.Refund.AirwallexRefundId == null && !l.Refund.RequestId.StartsWith(WithdrawalLegService.HandFragmentPrefix))
        .GroupBy(l => l.WithdrawalId).Select(g => new { Id = g.Key, At = g.Max(x => x.LateSettledAt) }).Take(GroupCap).ToListAsync())
        .Select(x => (x.Id, x.At ?? DateTime.MinValue)));
      var ids = eligible.Select(e => e.Id).Distinct().ToList();
      var stamps = ids.Count == 0 ? new Dictionary<Guid, DateTime?>()
        : (await db.Withdrawals.AsNoTracking().Where(w => ids.Contains(w.Id)).Select(w => new { w.Id, w.LateWatchCheckedAt }).ToListAsync())
          .ToDictionary(x => x.Id, x => x.LateWatchCheckedAt);
      return Select(eligible, stamps, limit);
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
