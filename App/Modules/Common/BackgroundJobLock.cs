using App.StartUp.Database;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace App.Modules.Common;

// "Only one pod runs this job tick": a Postgres session-level advisory lock
// with a fixed key per job, taken with pg_try_advisory_lock so a pod that
// finds it held simply skips its tick instead of waiting.
public interface IBackgroundJobLock
{
  // null = another runner holds it (skip the tick); otherwise dispose the
  // handle to release the lock
  Task<IAsyncDisposable?> TryAcquire(string jobKey, CancellationToken ct = default);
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
// Same key derivation as the withdrawal payout lock (hashtextextended).
public class PostgresBackgroundJobLock(MainDbContext db, ILogger<PostgresBackgroundJobLock> logger)
  : IBackgroundJobLock
{
  public const string KeyPrefix = "zinc:background-job:";

  public async Task<IAsyncDisposable?> TryAcquire(string jobKey, CancellationToken ct = default)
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

  private sealed class Held(NpgsqlConnection conn, string jobKey, ILogger logger) : IAsyncDisposable
  {
    private bool released;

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
