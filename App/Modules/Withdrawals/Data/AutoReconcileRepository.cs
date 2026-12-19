using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

// The ReconcileWorker's per-withdrawal backoff, shared by every pod (only the pod holding the job's
// advisory lock writes it). One row per in-flight withdrawal the worker looked at without seeing it
// move; removed once it moves or leaves flight. Bookkeeping only: no money, no withdrawal state.
public class AutoReconcileBackoffData
{
  [Key]
  public Guid WithdrawalId { get; set; }

  public int Misses { get; set; }

  public DateTime NextAttemptAt { get; set; }

  [MaxLength(32)]
  public string LastOutcome { get; set; } = string.Empty;

  public DateTime UpdatedAt { get; set; }
}

public class AutoReconcileRepository(MainDbContext db, ILogger<AutoReconcileRepository> logger) : IAutoReconcileStore
{
  // The same in-flight set as AutoReconcilePolicy.InFlight, in SQL: a Processing legacy withdrawal with
  // payout bookkeeping (PayNow transfer or card refunds), or a Processing / parked pieces withdrawal with a
  // sent (attempt > 0), unconfirmed Processing leg. sentBefore (null = any age): the payout was requested at
  // or before it (legacy: the payout request, else the row; pieces: the leg's payout request, else its
  // dispatch, else the row).
  public static Expression<Func<WithdrawalData, bool>> InFlight(DateTime? sentBefore)
  {
    var processing = (byte)WithdrawStatus.Processing;
    var parked = (byte)WithdrawStatus.RequireManualIntervention;
    var payNow = (byte)WithdrawalMethod.PayNow;
    var card = (byte)WithdrawalMethod.CardRefund;
    var pieces = (byte)WithdrawalFlow.Pieces;
    var legProcessing = (byte)WithdrawalLegStatus.Processing;
    return x =>
      (x.Flow != pieces && x.Status == processing && x.Fee != null && (x.Method == payNow || x.Method == card)
        && (sentBefore == null || (x.PayoutRequestedAt ?? x.CreatedAt) <= sentBefore))
      || (x.Flow == pieces && (x.Status == processing || x.Status == parked)
        && x.Legs.Any(l => l.Status == legProcessing && l.Attempt > 0
          && (sentBefore == null || (l.PayoutRequestedAt ?? l.DispatchStartedAt ?? x.CreatedAt) <= sentBefore)));
  }

  public async Task<Result<IReadOnlyList<Guid>>> Due(DateTime sentBefore, DateTime now, int limit, CancellationToken ct = default)
  {
    try
    {
      if (limit <= 0) return Array.Empty<Guid>();
      var ids = await (
          from w in db.Withdrawals.AsNoTracking().Where(InFlight(sentBefore))
          join b in db.AutoReconcileBackoffs.AsNoTracking() on w.Id equals b.WithdrawalId into bs
          from b in bs.DefaultIfEmpty()
          where b == null || b.NextAttemptAt <= now
          // never looked at first, then the least recently looked at, oldest first within ties: a few
          // stuck payouts can never starve the rest of a capped cycle
          orderby b == null ? 0 : 1, b!.UpdatedAt, w.CreatedAt, w.Id
          select w.Id
        )
        .Take(limit)
        .ToListAsync(ct);
      return ids;
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed listing withdrawals due for automatic reconcile");
      return e;
    }
  }

  public async Task<Result<AutoReconcileBackoff?>> Get(Guid withdrawalId, CancellationToken ct = default)
  {
    try
    {
      var row = await db.AutoReconcileBackoffs.AsNoTracking().SingleOrDefaultAsync(x => x.WithdrawalId == withdrawalId, ct);
      return row == null ? null : new AutoReconcileBackoff(row.WithdrawalId, row.Misses, row.NextAttemptAt, row.LastOutcome, row.UpdatedAt);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed reading the automatic reconcile backoff of Withdrawal {WithdrawalId}", withdrawalId);
      return e;
    }
  }

  public async Task<Result<Unit>> Save(AutoReconcileBackoff backoff, CancellationToken ct = default)
  {
    try
    {
      var outcome = backoff.LastOutcome.Length > 32 ? backoff.LastOutcome[..32] : backoff.LastOutcome;
      // one autocommit upsert: never flushes (or is flushed by) tracked entities
      await db.Database.ExecuteSqlInterpolatedAsync($@"
        INSERT INTO ""AutoReconcileBackoffs"" (""WithdrawalId"", ""Misses"", ""NextAttemptAt"", ""LastOutcome"", ""UpdatedAt"")
        VALUES ({backoff.WithdrawalId}, {backoff.Misses}, {backoff.NextAttemptAt}, {outcome}, {backoff.UpdatedAt})
        ON CONFLICT (""WithdrawalId"") DO UPDATE SET ""Misses"" = EXCLUDED.""Misses"", ""NextAttemptAt"" = EXCLUDED.""NextAttemptAt"",
          ""LastOutcome"" = EXCLUDED.""LastOutcome"", ""UpdatedAt"" = EXCLUDED.""UpdatedAt""", ct);
      return new Unit();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed saving the automatic reconcile backoff of Withdrawal {WithdrawalId}", backoff.WithdrawalId);
      return e;
    }
  }

  public async Task<Result<Unit>> Clear(Guid withdrawalId, CancellationToken ct = default)
  {
    try
    {
      await db.AutoReconcileBackoffs.Where(x => x.WithdrawalId == withdrawalId).ExecuteDeleteAsync(ct);
      return new Unit();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed clearing the automatic reconcile backoff of Withdrawal {WithdrawalId}", withdrawalId);
      return e;
    }
  }

  public async Task<Result<int>> Prune(CancellationToken ct = default)
  {
    try
    {
      var inFlight = db.Withdrawals.Where(InFlight(null)).Select(w => w.Id);
      return await db.AutoReconcileBackoffs.Where(b => !inFlight.Contains(b.WithdrawalId)).ExecuteDeleteAsync(ct);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed pruning automatic reconcile backoffs");
      return e;
    }
  }
}
