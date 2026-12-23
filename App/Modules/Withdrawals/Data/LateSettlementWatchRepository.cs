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

  // How many ids of one group are read from the database (ids only: cheap). Beyond it the OLDEST wait; the window is 14 days. A group that returns
  // exactly this many logs a WARNING: the fairness bound below is NOT guaranteed for it (each group is capped BEFORE the least-recently-looked-at
  // selection). The round 3 group of retained live refunds (the money-critical one) is ordered by last look in SQL, so even a capped one is fair.
  public int GroupLimit { get; init; } = 5000;
  // hand-refund fragments read before they are grouped by withdrawal and the already-flagged ones dropped (hand refunds are made by a person, a
  // handful a day: a bound only so a bug can never read the whole table)
  public int HandFragmentCap { get; init; } = 50000;
  // a hand refund (made on the dashboard) normally settles within days: one still open after this is logged
  private static readonly TimeSpan LongLivedHandRefund = TimeSpan.FromDays(7);

  // Round 3 (D): PERSISTENT fairness. Every eligible withdrawal of every group is ONE candidate; the run takes the LEAST RECENTLY LOOKED-AT first
  // (never looked at = first, then the oldest stamp), ties newest-first (the riskiest) and then by id, and the caller stamps them
  // (MarkChecked). ASSUMPTION: every group is below its cap (see GroupLimit); the bound counts ARRIVALS: with N eligible and a cap of C per run,
  // every one is reached within ceil(N / C) runs, where N includes whatever arrives in between (an id that stays eligible is reached at the latest then).
  public static List<Guid> Select(IEnumerable<(Guid Id, DateTime At)> eligible, IReadOnlyDictionary<Guid, DateTime?> checkedAt, int limit) => eligible
    .GroupBy(e => e.Id).Select(g => (Id: g.Key, At: g.Max(x => x.At)))
    .OrderBy(e => checkedAt.GetValueOrDefault(e.Id) != null).ThenBy(e => checkedAt.GetValueOrDefault(e.Id))
    .ThenByDescending(e => e.At).ThenBy(e => e.Id)
    .Take(Math.Max(1, limit)).Select(e => e.Id).ToList();

  // round 5 (3): the age signal. A withdrawal never looked at counts from when it became eligible (its group time; a group without one says MinValue and is skipped),
  // so work the watch never reached is as visible as work it reached long ago. Null = nothing to measure.
  public static DateTime? OldestUnlooked(IEnumerable<(Guid Id, DateTime At)> eligible, IReadOnlyDictionary<Guid, DateTime?> checkedAt) => eligible
    .GroupBy(e => e.Id)
    .Select(g => checkedAt.GetValueOrDefault(g.Key) ?? g.Where(x => x.At > DateTime.MinValue).Select(x => (DateTime?)x.At).Min())
    .Where(d => d != null).Min();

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

  // round 3 (A) + round 4 (3): a retained LIVE refund of a late-flagged part that has not reached a final state: asked for with no gateway id and none
  // listed (UNKNOWN), or found and BOUND but still in flight. Resolved or not (an owner override keeps it watched): until it is Settled or Failed.
  // Ordered in SQL by last look (never looked at first), then id, BEFORE the cap: even a capped group reaches all of its ids.
  public async Task<List<(Guid Id, DateTime At)>> RetainedLiveOpen() => (await db.WithdrawalLegs.AsNoTracking()
    .Where(l => l.Rail == 0 && l.LateSettledAt != null && l.Refund != null
      && (l.Refund.Status == (byte)RefundFragmentStatus.Created
        || l.Refund.Status == (byte)RefundFragmentStatus.Failed && l.LateSettledAt >= DateTime.UtcNow - WithdrawalLegService.LateWatchWindow)
      && !l.Refund.RequestId.StartsWith(WithdrawalLegService.HandFragmentPrefix))
    .GroupBy(l => new { l.WithdrawalId, Stamp = l.Withdrawal.LateWatchCheckedAt })
    .Select(g => new { Id = g.Key.WithdrawalId, g.Key.Stamp, At = g.Max(x => x.LateSettledAt) })
    .OrderBy(x => x.Stamp != null).ThenBy(x => x.Stamp).ThenBy(x => x.Id).Take(GroupLimit).ToListAsync())
    .Select(x => (x.Id, x.At ?? DateTime.MinValue)).ToList();

  public async Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIds(DateTime since, int limit)
  {
    try
    {
      var eligible = new List<(Guid Id, DateTime At)>();
      // the age of what is eligible, for the warnings ONLY: it never changes who is picked (the priority above keeps its own time per group, as before)
      var ages = new List<(Guid Id, DateTime At)>();
      // follow-up 4: a group is read one past its cap, so a group that holds MORE than the cap BEFORE it is cut is seen (a group of exactly the cap is not a warning)
      void Add(string group, IEnumerable<(Guid Id, DateTime At)> rows, IEnumerable<(Guid Id, DateTime At)>? age = null, bool probed = true)
      {
        var list = rows.ToList();
        if (probed ? list.Count > GroupLimit : list.Count >= GroupLimit)
          logger.LogWarning("Late-settlement watch group '{Group}' holds more than its cap of {Cap} ids before the cut: the fairness bound is not guaranteed for it", group, GroupLimit);
        if (probed && list.Count > GroupLimit) list = list.Take(GroupLimit).ToList();
        eligible.AddRange(list);
        ages.AddRange(age ?? list);
      }
      // recently returned / cancelled / hand-paid card attempts whose refund failed
      Add("recent-returned", (await Watched(since).GroupBy(l => l.WithdrawalId)
        .Select(g => new { Id = g.Key, At = g.Max(x => x.ReturnedAt ?? x.CompletedAt ?? x.ManualClaimedAt ?? x.HandHoldAt ?? x.Withdrawal.CompletedAt) })
        .OrderByDescending(x => x.At).Take(GroupLimit + 1).ToListAsync()).Select(x => (x.Id, x.At ?? DateTime.MinValue)));
      // already parked by an open late settlement, yet a card leg is still moving or failed: tin's sweep no
      // longer lists these (they are RequireManualIntervention), so the watch keeps reconciling them
      // follow-up 4: its PRIORITY time stays what it was (none: it never outranks a group with one); its AGE for the warnings is when the incident was parked (the
      // oldest open late settlement of the withdrawal), so a parked-only candidate the watch never reached is as visible in the age warning as any other
      var parked = await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.Rail == 0 && (l.Status == (byte)WithdrawalLegStatus.Processing || l.Status == (byte)WithdrawalLegStatus.Failed)
          && l.Withdrawal.Legs.Any(o => o.LateSettledAt != null && o.LateResolvedAt == null))
        .Select(l => new { Id = l.WithdrawalId, At = l.Withdrawal.Legs.Where(o => o.LateSettledAt != null && o.LateResolvedAt == null).Min(o => o.LateSettledAt) })
        .Distinct().Take(GroupLimit + 1).ToListAsync();
      Add("parked-open-late", parked.Select(x => (x.Id, DateTime.MinValue)), parked.Select(x => (x.Id, x.At ?? DateTime.MinValue)));
      // a refund an admin made by hand and attached to a part, still open (its FAILED webhook may have been missed) or recently
      // FAILED (its SETTLED event may have been dropped: the customer would be paid twice)
      var handWindow = DateTime.UtcNow - WithdrawalLegService.HandRefundWatchWindow;
      var handFragments = await db.WithdrawalRefunds.AsNoTracking()
        .Where(r => r.RequestId.StartsWith(WithdrawalLegService.HandFragmentPrefix) && (r.Status == (byte)RefundFragmentStatus.Created || r.Status == (byte)RefundFragmentStatus.Failed) && r.CreatedAt >= handWindow)
        .OrderByDescending(r => r.CreatedAt).Select(r => new { r.WithdrawalId, r.RequestId, r.Status, r.CreatedAt, r.AirwallexRefundId }).Take(HandFragmentCap).ToListAsync();
      if (handFragments.Count >= HandFragmentCap)
        logger.LogWarning("Late-settlement watch read its cap of {Cap} hand-refund fragments before grouping: older ones are not watched this tick", HandFragmentCap);
      // round 7 (B2'): by refund identity: a FAILED hand refund is dropped only when it IS the refund that raised the part's late flag (zinc ReconcileHandRefunds skips exactly that one)
      var handWithdrawals = handFragments.Select(h => h.WithdrawalId).Distinct().ToList();
      var flaggedLegs = handWithdrawals.Count == 0 ? [] : await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.LateSettledAt != null && handWithdrawals.Contains(l.WithdrawalId)).Select(l => new { l.Id, l.ConfirmationNumber }).ToListAsync();
      Add("hand-refunds", handFragments
        .Where(h => h.Status == (byte)RefundFragmentStatus.Created || !(WithdrawalLegService.HandLegId(h.RequestId) is { } hl
          && flaggedLegs.Any(fl => fl.Id == hl && fl.ConfirmationNumber == h.AirwallexRefundId)))
        .GroupBy(h => h.WithdrawalId).Select(g => (g.Key, g.Max(x => x.CreatedAt))).OrderByDescending(x => x.Item2).Take(GroupLimit + 1));
      // follow-up 4: a hand refund that is STILL open long after it was made (card refunds take days) is visible in the log; the eligibility is not touched
      var longOpen = handFragments.Where(h => h.Status == (byte)RefundFragmentStatus.Created && h.CreatedAt < DateTime.UtcNow - LongLivedHandRefund).ToList();
      if (longOpen.Count > 0)
        logger.LogWarning("Late-settlement watch: {Count} hand refund(s) are still open after more than {Days} days (oldest made {At:O})", longOpen.Count, (int)LongLivedHandRefund.TotalDays, longOpen.Min(h => h.CreatedAt));
      Add("held-paynow-failed", (await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.Rail == 1 && l.Status == (byte)WithdrawalLegStatus.Failed && l.HandHoldAt != null && l.Attempt > 0 && l.HandHoldAt >= since)
        .GroupBy(l => l.WithdrawalId).Select(g => new { Id = g.Key, At = g.Max(x => x.HandHoldAt) }).OrderByDescending(x => x.At).Take(GroupLimit + 1).ToListAsync())
        .Select(x => (x.Id, x.At ?? DateTime.MinValue)));
      // a PayNow part completed by hand (a receipt) that had an Airwallex transfer id: Airwallex may still PAY it (lead decision)
      Add("hand-paid-paynow", (await db.WithdrawalLegs.AsNoTracking()
        .Where(l => l.Rail == 1 && l.Status == (byte)WithdrawalLegStatus.Completed && l.Receipt != null && l.ConfirmationNumber != null
          && !l.PostSettlementFailure && l.LateSettledAt == null && l.CompletedAt >= since)
        .GroupBy(l => l.WithdrawalId).Select(g => new { Id = g.Key, At = g.Max(x => x.CompletedAt) }).OrderByDescending(x => x.At).Take(GroupLimit + 1).ToListAsync())
        .Select(x => (x.Id, x.At ?? DateTime.MinValue)));
      Add("retained-live-open", await RetainedLiveOpen(), probed: false);
      var ids = eligible.Select(e => e.Id).Distinct().ToList();
      var stamps = ids.Count == 0 ? new Dictionary<Guid, DateTime?>()
        : (await db.Withdrawals.AsNoTracking().Where(w => ids.Contains(w.Id)).Select(w => new { w.Id, w.LateWatchCheckedAt }).ToListAsync())
          .ToDictionary(x => x.Id, x => x.LateWatchCheckedAt);
      // the watch is falling behind when the oldest look of anything still eligible (never looked at: when it became eligible) is more than a day old
      if (OldestUnlooked(ages, stamps) is { } oldest && oldest < DateTime.UtcNow.AddHours(-24))
        logger.LogWarning("Late-settlement watch is falling behind: the oldest look (or, never looked at, the eligibility) of an eligible withdrawal was {At:O}", oldest);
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
