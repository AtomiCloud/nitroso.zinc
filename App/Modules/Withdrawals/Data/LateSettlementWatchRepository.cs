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

  // FAIR pick: the recent list keeps most of the places, a quarter (or whatever the recent list leaves free) goes to the parked groups, and the
  // groups are INTERLEAVED (the first of each in turn), so no group can use every place of the quarter and starve the others.
  public static List<Guid> Pick(IReadOnlyList<Guid> recent, IReadOnlyList<IReadOnlyList<Guid>> groups, int limit)
  {
    var cap = Math.Max(1, limit);
    // a quarter of the places, and at least one for every group that has something to look at (none starves)
    var quarter = Math.Min(cap, Math.Max(Math.Max(1, cap / 4), groups.Count(g => g.Count > 0)));
    var parked = Enumerable.Range(0, groups.Count == 0 ? 0 : groups.Max(g => g.Count))
      .SelectMany(i => groups.Where(g => i < g.Count).Select(g => g[i])).Distinct().ToList();
    var picked = recent.Take(Math.Max(1, cap - quarter)).Concat(parked.Take(Math.Max(quarter, cap - recent.Count))).Distinct().ToList();
    return picked.Concat(recent).Concat(parked).Distinct().Take(cap).ToList();
  }

  // How many ids of one group are read from the database before the rotation takes its share (ids only: cheap). Beyond it the OLDEST wait.
  private const int GroupCap = 5000;
  // hand-refund fragments read before they are grouped by withdrawal and the already-flagged ones dropped (hand refunds are made by a person, a
  // handful a day: a bound only so a bug can never read the whole table)
  private const int HandFragmentCap = 50000;

  // ROTATION inside a group that has more ids than places. Every group is rotated through the SAME places Pick will give it: the parked share
  // (a quarter of the run, or whatever the recent list leaves free, at least one per group) divided by the number of groups with something to
  // look at. The ids are put in a STABLE order (their own) so the window does not jump when newer ones arrive, and the window advances by its own
  // width ONCE PER TICK of the worker (the clock divided by the worker interval, not a shorter stride the 6-hourly tick would sample unevenly):
  // every eligible id is reached within ceil(count / share) ticks (80 ids, one group, cap 100: 4 ticks; 200: 8; 5000: 200 = 50 days).
  public static List<Guid> Rotate(IReadOnlyList<Guid> ids, int limit, DateTime now, int groups = 1, int recentCount = int.MaxValue)
  {
    var cap = Math.Max(1, limit);
    var share = Share(cap, Math.Max(1, groups), recentCount);
    if (ids.Count <= share) return [.. ids];
    var sorted = ids.OrderBy(x => x).ToList();
    var step = (long)((now - DateTime.UnixEpoch).Ticks / LateSettlementWatchWorker.BaseInterval.Ticks);
    var start = (int)(step * share % sorted.Count);
    return Enumerable.Range(0, share).Select(i => sorted[(start + i) % sorted.Count]).ToList();
  }

  // (recentCount defaults to "the recent list is full": only the quarter is free)
  // the places one of `groups` parked groups gets in Pick: (a quarter of the run, at least one per group, or what the recent list leaves) / groups
  public static int Share(int cap, int groups, int recentCount)
  {
    var quarter = Math.Min(cap, Math.Max(Math.Max(1, cap / 4), groups));
    var places = Math.Max(quarter, cap - recentCount);
    return Math.Max(1, places / Math.Max(1, groups));
  }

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
        .Select(l => l.WithdrawalId).Distinct().Take(GroupCap).ToListAsync();
      // keep a quarter of every run for the parked ones so a long recent list cannot starve them
      var quarter = Math.Max(1, limit / 4);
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
      var handOpen = handFragments
        .Where(h => h.Status == (byte)RefundFragmentStatus.Created || !(WithdrawalLegService.HandLegId(h.RequestId) is { } hl && flaggedLegs.Contains(hl)))
        .GroupBy(h => h.WithdrawalId).Select(g => new { Id = g.Key, At = g.Max(x => x.CreatedAt) }).OrderByDescending(x => x.At).Select(x => x.Id).Take(GroupCap).ToList();
      var heldPayNow = await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.Rail == 1 && l.Status == (byte)WithdrawalLegStatus.Failed && l.HandHoldAt != null && l.Attempt > 0 && l.HandHoldAt >= since)
        .GroupBy(l => l.WithdrawalId).Select(g => new { Id = g.Key, At = g.Max(x => x.HandHoldAt) }).OrderByDescending(x => x.At).Select(x => x.Id).Take(GroupCap).ToListAsync();
      // a PayNow part completed by hand (a receipt) that had an Airwallex transfer id: Airwallex may still PAY it (lead decision)
      var handPaidPayNow = await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.Rail == 1 && l.Status == (byte)WithdrawalLegStatus.Completed && l.Receipt != null && l.ConfirmationNumber != null
          && !l.PostSettlementFailure && l.LateSettledAt == null && l.CompletedAt >= since)
        .GroupBy(l => l.WithdrawalId).Select(g => new { Id = g.Key, At = g.Max(x => x.CompletedAt) }).OrderByDescending(x => x.At).Select(x => x.Id).Take(GroupCap).ToListAsync();
      // FAIR: the groups are INTERLEAVED (one of each in turn), so no group can take every slot of the parked quarter; the free places
      // the recent list leaves are given to them too
      var now = DateTime.UtcNow;
      var all = new List<List<Guid>> { heldPayNow, parked, handOpen, handPaidPayNow };
      var active = Math.Max(1, all.Count(g => g.Count > 0));
      return Pick(recent, all.Select(g => (IReadOnlyList<Guid>)Rotate(g, limit, now, active, recent.Count)).ToList(), limit);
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
