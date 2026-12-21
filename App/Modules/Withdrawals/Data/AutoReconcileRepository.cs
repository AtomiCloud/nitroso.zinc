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

  public DateTime FirstMissAt { get; set; }

  public DateTime? GaveUpAt { get; set; }

  [MaxLength(4096)]
  public string? Fingerprint { get; set; }
}

// The worker's shared Airwallex call budget (one row per key): a token bucket and a 429 pause.
public class AutoReconcileBudgetData
{
  [Key, MaxLength(32)]
  public string Key { get; set; } = string.Empty;

  public double Tokens { get; set; }

  public DateTime UpdatedAt { get; set; }

  public DateTime? PausedUntil { get; set; }
}

// IGatewayCallBudget on Postgres. Every statement runs on its OWN connection that never enlists in an
// ambient transaction (a budget take must stand even if the action around it rolls back), on the
// database clock, as one atomic upsert.
public class PostgresGatewayCallBudget(MainDbContext db, string key = "airwallex:auto-reconcile") : IGatewayCallBudget
{
  public const string WorkerKey = "airwallex:auto-reconcile";

  private Npgsql.NpgsqlConnection Connection() =>
    new(new Npgsql.NpgsqlConnectionStringBuilder(db.Database.GetConnectionString()) { Enlist = false }.ConnectionString);

  public async Task<bool> TryTake(int perMinute, CancellationToken ct = default)
  {
    await using var conn = this.Connection();
    await conn.OpenAsync(ct);
    // refill perMinute tokens a minute up to perMinute; take one when at least one is there and not paused
    await using var cmd = new Npgsql.NpgsqlCommand("""
      INSERT INTO "AutoReconcileBudgets" AS b ("Key", "Tokens", "UpdatedAt", "PausedUntil") VALUES (@key, @cap - 1, now(), NULL)
      ON CONFLICT ("Key") DO UPDATE SET
        "Tokens" = LEAST(@cap, b."Tokens" + EXTRACT(EPOCH FROM (now() - b."UpdatedAt")) * @cap / 60.0) - 1,
        "UpdatedAt" = now()
      WHERE (b."PausedUntil" IS NULL OR b."PausedUntil" <= now())
        AND LEAST(@cap, b."Tokens" + EXTRACT(EPOCH FROM (now() - b."UpdatedAt")) * @cap / 60.0) >= 1
      RETURNING 1
      """, conn);
    cmd.Parameters.AddWithValue("key", key);
    cmd.Parameters.AddWithValue("cap", (double)Math.Max(1, perMinute));
    return await cmd.ExecuteScalarAsync(ct) is not null;
  }

  public async Task Pause(TimeSpan duration, CancellationToken ct = default)
  {
    await using var conn = this.Connection();
    await conn.OpenAsync(ct);
    await using var cmd = new Npgsql.NpgsqlCommand("""
      INSERT INTO "AutoReconcileBudgets" AS b ("Key", "Tokens", "UpdatedAt", "PausedUntil") VALUES (@key, 0, now() + @wait, now() + @wait)
      ON CONFLICT ("Key") DO UPDATE SET
        "PausedUntil" = GREATEST(COALESCE(b."PausedUntil", now()), now() + @wait),
        -- drained, refilling only from the end of the pause: no burst of a full bucket right after a 429
        "Tokens" = 0,
        "UpdatedAt" = GREATEST(COALESCE(b."PausedUntil", now()), now() + @wait)
      """, conn);
    cmd.Parameters.AddWithValue("key", key);
    cmd.Parameters.AddWithValue("wait", duration < TimeSpan.Zero ? TimeSpan.Zero : duration);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  public async Task<DateTime?> PausedUntil(CancellationToken ct = default)
  {
    await using var conn = this.Connection();
    await conn.OpenAsync(ct);
    await using var cmd = new Npgsql.NpgsqlCommand(
      """SELECT "PausedUntil" FROM "AutoReconcileBudgets" WHERE "Key" = @key AND "PausedUntil" > now()""", conn);
    cmd.Parameters.AddWithValue("key", key);
    return await cmd.ExecuteScalarAsync(ct) is DateTime until ? DateTime.SpecifyKind(until, DateTimeKind.Utc) : null;
  }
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
      // picked up only while young (created inside the window); once watched it is followed until it settles
      // or is given up, even past the window
      // two bounded reads: never-looked-at ones (created inside the window) first, then watched ones that are due
      var watched = db.AutoReconcileBackoffs.Where(x => x.Kind == kind).Select(x => x.SubjectId);
      var fresh = await db.Payments.AsNoTracking().Where(OpenPayment(createdAfter, createdBefore))
        .Where(p => !watched.Contains(p.Id))
        .OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).Select(p => p.Id).Take(limit).ToListAsync(ct);
      if (fresh.Count >= limit) return fresh;
      var due = await (
          from b in db.AutoReconcileBackoffs.AsNoTracking().Where(x => x.Kind == kind && x.GaveUpAt == null && x.NextAttemptAt <= now)
          join p in db.Payments.AsNoTracking().Where(OpenPayment(null, createdBefore)) on b.SubjectId equals p.Id
          orderby b.UpdatedAt, p.CreatedAt, p.Id
          select p.Id
        )
        .Take(limit - fresh.Count)
        .ToListAsync(ct);
      return fresh.Concat(due).ToList();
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
          where b == null || (b.GaveUpAt == null && b.NextAttemptAt <= now)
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
      return row == null ? null : ToDomain(row);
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
        INSERT INTO ""AutoReconcileBackoffs"" (""Kind"", ""SubjectId"", ""Misses"", ""NextAttemptAt"", ""LastOutcome"", ""UpdatedAt"", ""FirstMissAt"", ""GaveUpAt"", ""Fingerprint"")
        VALUES ({backoff.Kind}, {backoff.SubjectId}, {backoff.Misses}, {backoff.NextAttemptAt}, {outcome}, {backoff.UpdatedAt}, {backoff.FirstMissAt}, {backoff.GaveUpAt}, {backoff.Fingerprint})
        ON CONFLICT (""Kind"", ""SubjectId"") DO UPDATE SET ""Misses"" = EXCLUDED.""Misses"", ""NextAttemptAt"" = EXCLUDED.""NextAttemptAt"",
          ""LastOutcome"" = EXCLUDED.""LastOutcome"", ""UpdatedAt"" = EXCLUDED.""UpdatedAt"", ""FirstMissAt"" = EXCLUDED.""FirstMissAt"", ""Fingerprint"" = EXCLUDED.""Fingerprint"",
          -- only Clear() un-gives-up a row
          ""GaveUpAt"" = COALESCE(EXCLUDED.""GaveUpAt"", ""AutoReconcileBackoffs"".""GaveUpAt"")", ct);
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

  private static AutoReconcileBackoff ToDomain(AutoReconcileBackoffData row) =>
    new(row.Kind, row.SubjectId, row.Misses, row.NextAttemptAt, row.LastOutcome, row.UpdatedAt, row.FirstMissAt, row.GaveUpAt, row.Fingerprint);

  public async Task<Result<IReadOnlyList<AutoReconcileBackoff>>> GivenUp(string kind, int limit, CancellationToken ct = default)
  {
    try
    {
      var rows = await db.AutoReconcileBackoffs.AsNoTracking().Where(b => b.Kind == kind && b.GaveUpAt != null)
        .OrderBy(b => b.UpdatedAt).ThenBy(b => b.SubjectId).Take(limit).ToListAsync(ct);
      return rows.Select(ToDomain).ToList();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed listing given-up automatic reconciles of {Kind}", kind);
      return e;
    }
  }

  public async Task<Result<Unit>> GiveUp(string kind, Guid subjectId, DateTime at, CancellationToken ct = default)
  {
    try
    {
      // raw SQL on the scope's connection: joins the caller's transaction (the audit row commits with it)
      await db.Database.ExecuteSqlInterpolatedAsync(
        $@"UPDATE ""AutoReconcileBackoffs"" SET ""GaveUpAt"" = {at}, ""UpdatedAt"" = {at} WHERE ""Kind"" = {kind} AND ""SubjectId"" = {subjectId}", ct);
      return new Unit();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed giving up the automatic reconcile of {Kind} {SubjectId}", kind, subjectId);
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
      var open = db.Payments.Where(OpenPayment(null, null)).Select(p => p.Id);
      var gone = await db.AutoReconcileBackoffs.Where(b => b.Kind == withdrawal && !inFlight.Contains(b.SubjectId)).ExecuteDeleteAsync(ct);
      gone += await db.AutoReconcileBackoffs.Where(b => b.Kind == payment && !open.Contains(b.SubjectId)).ExecuteDeleteAsync(ct);
      // a given-up deposit long past the window is never listed again either way: drop its row
      var stale = paymentsCreatedAfter.AddDays(-30);
      gone += await db.AutoReconcileBackoffs.Where(b => b.Kind == payment && b.GaveUpAt != null && b.GaveUpAt < stale).ExecuteDeleteAsync(ct);
      return gone;
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed pruning automatic reconcile backoffs");
      return e;
    }
  }
}
