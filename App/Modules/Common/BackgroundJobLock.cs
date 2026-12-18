using App.StartUp.Database;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace App.Modules.Common;

// "Only one pod runs this job, about once per interval across the fleet":
//   - a Postgres session-level advisory lock with a fixed key per job, taken
//     with pg_try_advisory_lock, so a pod that finds it held simply skips its
//     tick instead of waiting (no overlap), and
//   - while holding it, a shared "last run started at" per job key
//     (BackgroundJobRuns), stamped with the DATABASE clock, so a pod whose
//     tick comes round shortly after another pod's run skips too (no N runs
//     an hour with N pods).
public interface IBackgroundJobLock
{
  // null = another runner holds it (skip the tick); otherwise dispose the
  // lease to release the lock
  Task<IBackgroundJobLease?> TryAcquire(string jobKey, CancellationToken ct = default);
}

public interface IBackgroundJobLease : IAsyncDisposable
{
  // Atomically: when the job's last run started at least minGap ago (or it
  // never ran), record now() as its new start and return true; otherwise
  // change nothing and return false (skip the tick). Database clock only.
  Task<bool> TryClaimRun(TimeSpan minGap, CancellationToken ct = default);
}

// The lock lives on its OWN short-lived, NON-POOLED connection (same
// credentials as MainDbContext), never on the DbContext connection the job
// uses. So:
//   - it is never held across, nor entangled with, a transaction the job
//     owns (the job's repositories keep their own connection/transactions)
//   - release is explicit (pg_advisory_unlock on that same connection), and
//     disposing the connection physically closes the session, which releases
//     the lock in Postgres even when the unlock failed or the pod died
//   - a non-pooled connection can never hand a still-held lock back to the
//     pool for some unrelated request to inherit
// The last-run claim is one autocommit statement on that same connection.
// Same key derivation as the withdrawal payout lock (hashtextextended).
public class PostgresBackgroundJobLock(MainDbContext db, ILogger<PostgresBackgroundJobLock> logger)
  : IBackgroundJobLock
{
  public const string KeyPrefix = "zinc:background-job:";

  public async Task<IBackgroundJobLease?> TryAcquire(string jobKey, CancellationToken ct = default)
  {
    var builder = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
    {
      Pooling = false,
      ApplicationName = $"zinc-job-lock:{jobKey}",
    };
    var conn = new NpgsqlConnection(builder.ConnectionString);
    try
    {
      await conn.OpenAsync(ct);
      await using var cmd = new NpgsqlCommand(
        "SELECT pg_try_advisory_lock(hashtextextended(@key, 0))",
        conn
      );
      cmd.Parameters.AddWithValue("key", KeyPrefix + jobKey);
      if (await cmd.ExecuteScalarAsync(ct) is true)
        return new Held(conn, jobKey, logger);
      await conn.DisposeAsync();
      return null;
    }
    catch
    {
      await conn.DisposeAsync();
      throw;
    }
  }

  private sealed class Held(NpgsqlConnection conn, string jobKey, ILogger logger) : IBackgroundJobLease
  {
    private bool released;

    public async Task<bool> TryClaimRun(TimeSpan minGap, CancellationToken ct = default)
    {
      // the conditional upsert writes only when the stored start is old
      // enough; RETURNING yields a row only when it wrote
      await using var cmd = new NpgsqlCommand(
        """
        INSERT INTO "BackgroundJobRuns" ("JobKey", "LastStartedAt") VALUES (@job, now())
        ON CONFLICT ("JobKey") DO UPDATE SET "LastStartedAt" = EXCLUDED."LastStartedAt"
        WHERE "BackgroundJobRuns"."LastStartedAt" <= now() - @gap
        RETURNING 1
        """,
        conn
      );
      cmd.Parameters.AddWithValue("job", jobKey);
      cmd.Parameters.AddWithValue("gap", minGap < TimeSpan.Zero ? TimeSpan.Zero : minGap);
      return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public async ValueTask DisposeAsync()
    {
      if (this.released)
        return;
      this.released = true;
      try
      {
        await using var cmd = new NpgsqlCommand(
          "SELECT pg_advisory_unlock(hashtextextended(@key, 0))",
          conn
        );
        cmd.Parameters.AddWithValue("key", KeyPrefix + jobKey);
        await cmd.ExecuteScalarAsync(CancellationToken.None);
      }
      catch (Exception e)
      {
        // closing the session below releases it regardless
        logger.LogWarning(e, "Explicit unlock of background job '{Job}' failed; closing its session", jobKey);
      }
      finally
      {
        await conn.DisposeAsync();
      }
    }
  }
}
