using System.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Audit;
using Domain.ServiceSwitch;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.ServiceSwitches.Data;

public class ServiceSwitchStore(MainDbContext db, IAdminAuditLog audit, ILogger<ServiceSwitchStore> logger)
  : IServiceSwitchStore
{
  public const int MaxHistory = 50;

  // one lock for every flip (a transaction-scoped advisory lock, released at commit or rollback)
  private const long FlipLock = 7_319_001;

  public async Task<bool> IsOpen(string key)
  {
    try
    {
      var enabled = await db.Set<ServiceSwitchData>().AsNoTracking()
        .Where(x => x.Key == key).Select(x => (bool?)x.Enabled).FirstOrDefaultAsync();
      return enabled ?? true;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Could not read the '{Key}' service switch; treating it as open", key);
      return true;
    }
  }

  public async Task<Result<ServiceStatus>> ReadStatus(CancellationToken ct = default)
  {
    try
    {
      var rows = await db.Set<ServiceSwitchData>().AsNoTracking().ToListAsync(ct);
      return new ServiceStatus(Of(rows, ServiceSwitchKeys.Deposits), Of(rows, ServiceSwitchKeys.NewBookings));
    }
    catch (Exception e)
    {
      logger.LogError(e, "Could not read the service switches");
      return e;
    }
  }

  private static bool Of(List<ServiceSwitchData> rows, string key) => rows.FirstOrDefault(x => x.Key == key)?.Enabled ?? true;

  public async Task<Result<ServiceSwitchView>> View(int limit)
  {
    try
    {
      var rows = await db.Set<ServiceSwitchData>().AsNoTracking().ToListAsync();
      var page = await audit.Search(new AdminAuditQuery
      {
        Types = HistoryTypes, Limit = Math.Clamp(limit, 1, MaxHistory),
      });
      if (page.IsFailure()) return page.FailureOrDefault()!;
      var events = page.Get().Items;

      // changedBy = the username, else the user id
      var ids = rows.Select(r => r.ChangedBy).Concat(events.Select(e => e.ActorId)).Where(x => x.Length > 0).Distinct().ToArray();
      var names = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.Username }).ToListAsync();
      string Who(string id) => names.FirstOrDefault(n => n.Id == id)?.Username is { Length: > 0 } name ? name : id;

      ServiceSwitchState State(string key)
      {
        var r = rows.FirstOrDefault(x => x.Key == key);
        return r == null
          ? ServiceSwitchState.Open(key)
          : new ServiceSwitchState(key, r.Enabled, Utc(r.ChangedAt), Who(r.ChangedBy), r.Reason);
      }

      var history = events.Select(e => KeyOf(e.Type) is { } key
        ? new ServiceSwitchHistoryItem(key, e.Type.EndsWith("_resumed", StringComparison.Ordinal),
          e.Type.EndsWith("_resumed", StringComparison.Ordinal) ? "resumed" : "paused", e.OccurredAt, Who(e.ActorId), e.Reason ?? "")
        : null).Where(x => x != null).Select(x => x!).ToArray();
      return new ServiceSwitchView(State(ServiceSwitchKeys.Deposits), State(ServiceSwitchKeys.NewBookings), history);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Could not read the service switch history");
      return e;
    }
  }

  public async Task<Result<ServiceSwitchState>> Flip(string key, bool enabled, string reason, string actorId)
  {
    try
    {
      await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
      await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({FlipLock})");
      var row = await db.Set<ServiceSwitchData>().FirstOrDefaultAsync(x => x.Key == key);
      if ((row?.Enabled ?? true) == enabled) throw ServiceSwitchException.Unchanged(key, enabled);

      var now = DateTime.UtcNow;
      if (row == null)
      {
        row = new ServiceSwitchData { Key = key };
        db.Add(row);
      }
      row.Enabled = enabled;
      row.Reason = reason;
      row.ChangedBy = actorId.Length > 128 ? actorId[..128] : actorId;
      row.ChangedAt = now;
      await db.SaveChangesAsync();

      var recorded = await audit.Record(new AdminAuditEntry
      {
        Type = AuditType(key, enabled), SubjectKind = "ServiceSwitch", Reason = reason,
        Details = new Dictionary<string, string?> { ["key"] = key, ["enabled"] = enabled ? "true" : "false" },
      });
      if (recorded.IsFailure())
      {
        db.ChangeTracker.Clear();
        return recorded.FailureOrDefault()!;
      }
      await tx.CommitAsync();
      return new ServiceSwitchState(key, enabled, Utc(now), actorId, reason);
    }
    catch (ServiceSwitchException e)
    {
      db.ChangeTracker.Clear();
      return e;
    }
    catch (Exception e)
    {
      db.ChangeTracker.Clear();
      logger.LogError(e, "Failed to flip the '{Key}' service switch", key);
      return e;
    }
  }

  private static readonly string[] HistoryTypes =
  [
    AdminAuditTypes.ServiceDepositsPaused, AdminAuditTypes.ServiceDepositsResumed,
    AdminAuditTypes.ServiceBookingsPaused, AdminAuditTypes.ServiceBookingsResumed,
  ];

  public static string AuditType(string key, bool enabled) => (key, enabled) switch
  {
    (ServiceSwitchKeys.Deposits, false) => AdminAuditTypes.ServiceDepositsPaused,
    (ServiceSwitchKeys.Deposits, true) => AdminAuditTypes.ServiceDepositsResumed,
    (ServiceSwitchKeys.NewBookings, false) => AdminAuditTypes.ServiceBookingsPaused,
    (ServiceSwitchKeys.NewBookings, true) => AdminAuditTypes.ServiceBookingsResumed,
    _ => throw new ArgumentOutOfRangeException(nameof(key), key, "unknown service switch"),
  };

  private static string? KeyOf(string type) => type switch
  {
    AdminAuditTypes.ServiceDepositsPaused or AdminAuditTypes.ServiceDepositsResumed => ServiceSwitchKeys.Deposits,
    AdminAuditTypes.ServiceBookingsPaused or AdminAuditTypes.ServiceBookingsResumed => ServiceSwitchKeys.NewBookings,
    _ => null,
  };

  private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
