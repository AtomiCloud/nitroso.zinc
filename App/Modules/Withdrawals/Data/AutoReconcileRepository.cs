using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Payment;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

// The ReconcileWorker's backoff, shared by every pod (only the pod holding the job's advisory lock
// writes it). One row per in-flight withdrawal / open deposit (Kind + SubjectId) the worker looked at
// without seeing it move; removed once it moves or leaves flight. Bookkeeping only: no money, no state.
[PrimaryKey(nameof(Kind), nameof(SubjectId))]
public class AutoReconcileBackoffData
{
  [MaxLength(16)]
  public string Kind { get; set; } = string.Empty;

  public Guid SubjectId { get; set; }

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

  // An open deposit: an Airwallex payment intent not SUCCEEDED / CANCELLED that was never credited (no
  // Deposit ledger row linked, no credit marker — a credited row with a regressed status is the admin
  // resync's business, not this worker's), created inside the window (null = any time).
  public Expression<Func<App.Modules.Payments.Data.PaymentData, bool>> OpenPayment(DateTime? createdAfter, DateTime? createdBefore)
  {
    var succeeded = PaymentStatusGuard.Succeeded;
    var cancelled = PaymentStatusGuard.Cancelled;
    var credits = db.PaymentCredits;
    var ledger = db.Transactions;
    return p => p.Status.ToUpper() != succeeded && p.Status.ToUpper() != cancelled
      && (createdAfter == null || p.CreatedAt >= createdAfter) && (createdBefore == null || p.CreatedAt <= createdBefore)
      && !credits.Any(c => c.PaymentId == p.Id) && !ledger.Any(t => t.PaymentId == p.Id);
  }

  public async Task<Result<IReadOnlyList<Guid>>> DuePayments(DateTime createdAfter, DateTime createdBefore, DateTime now, int limit,
    CancellationToken ct = default)
  {
    try
    {
      if (limit <= 0) return Array.Empty<Guid>();
      var kind = AutoReconcileKinds.Payment;
      var ids = await (
          from p in db.Payments.AsNoTracking().Where(OpenPayment(createdAfter, createdBefore))
          join b in db.AutoReconcileBackoffs.AsNoTracking().Where(x => x.Kind == kind) on p.Id equals b.SubjectId into bs
          from b in bs.DefaultIfEmpty()
          where b == null || b.NextAttemptAt <= now
          orderby b == null ? 0 : 1, b!.UpdatedAt, p.CreatedAt, p.Id
          select p.Id
        )
        .Take(limit)
        .ToListAsync(ct);
      return ids;
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed listing deposits due for automatic reconcile");
      return e;
    }
  }

  public async Task<Result<IReadOnlyList<Guid>>> Due(DateTime sentBefore, DateTime now, int limit, CancellationToken ct = default)
  {
    try
    {
      if (limit <= 0) return Array.Empty<Guid>();
      var kind = AutoReconcileKinds.Withdrawal;
      var ids = await (
          from w in db.Withdrawals.AsNoTracking().Where(InFlight(sentBefore))
          join b in db.AutoReconcileBackoffs.AsNoTracking().Where(x => x.Kind == kind) on w.Id equals b.SubjectId into bs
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

  public async Task<Result<AutoReconcileBackoff?>> Get(string kind, Guid subjectId, CancellationToken ct = default)
  {
    try
    {
      var row = await db.AutoReconcileBackoffs.AsNoTracking().SingleOrDefaultAsync(x => x.Kind == kind && x.SubjectId == subjectId, ct);
      return row == null ? null : new AutoReconcileBackoff(row.Kind, row.SubjectId, row.Misses, row.NextAttemptAt, row.LastOutcome, row.UpdatedAt);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed reading the automatic reconcile backoff of {Kind} {SubjectId}", kind, subjectId);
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
        INSERT INTO ""AutoReconcileBackoffs"" (""Kind"", ""SubjectId"", ""Misses"", ""NextAttemptAt"", ""LastOutcome"", ""UpdatedAt"")
        VALUES ({backoff.Kind}, {backoff.SubjectId}, {backoff.Misses}, {backoff.NextAttemptAt}, {outcome}, {backoff.UpdatedAt})
        ON CONFLICT (""Kind"", ""SubjectId"") DO UPDATE SET ""Misses"" = EXCLUDED.""Misses"", ""NextAttemptAt"" = EXCLUDED.""NextAttemptAt"",
          ""LastOutcome"" = EXCLUDED.""LastOutcome"", ""UpdatedAt"" = EXCLUDED.""UpdatedAt""", ct);
      return new Unit();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed saving the automatic reconcile backoff of {Kind} {SubjectId}", backoff.Kind, backoff.SubjectId);
      return e;
    }
  }

  public async Task<Result<Unit>> Clear(string kind, Guid subjectId, CancellationToken ct = default)
  {
    try
    {
      await db.AutoReconcileBackoffs.Where(x => x.Kind == kind && x.SubjectId == subjectId).ExecuteDeleteAsync(ct);
      return new Unit();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed clearing the automatic reconcile backoff of {Kind} {SubjectId}", kind, subjectId);
      return e;
    }
  }

  public async Task<Result<int>> Prune(DateTime paymentsCreatedAfter, CancellationToken ct = default)
  {
    try
    {
      var withdrawal = AutoReconcileKinds.Withdrawal;
      var payment = AutoReconcileKinds.Payment;
      var inFlight = db.Withdrawals.Where(InFlight(null)).Select(w => w.Id);
      var open = db.Payments.Where(OpenPayment(paymentsCreatedAfter, null)).Select(p => p.Id);
      var gone = await db.AutoReconcileBackoffs.Where(b => b.Kind == withdrawal && !inFlight.Contains(b.SubjectId)).ExecuteDeleteAsync(ct);
      gone += await db.AutoReconcileBackoffs.Where(b => b.Kind == payment && !open.Contains(b.SubjectId)).ExecuteDeleteAsync(ct);
      return gone;
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed pruning automatic reconcile backoffs");
      return e;
    }
  }
}
