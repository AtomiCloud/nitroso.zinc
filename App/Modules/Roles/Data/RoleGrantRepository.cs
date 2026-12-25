using System.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Audit;
using EntityFramework.Exceptions.Common;
using Domain.Roles;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Roles.Data;

public class RoleGrantRepository(MainDbContext db, IAdminAuditLog audit, ILogger<RoleGrantRepository> logger)
  : IRoleGrantRepository
{
  // pg_advisory_xact_lock key shared by every grant / revoke: they run one at a time across all pods,
  // so two owners revoking each other at once can never both pass the last-owner check.
  public const long LockKey = 7_174_000_001;

  // a JWT owner zinc has seen within this window counts toward the last-owner guard (kept short: a
  // Descope owner demoted in Descope still counts until their last sighting ages out)
  public static readonly TimeSpan SightingWindow = TimeSpan.FromDays(2);

  public async Task<Result<string[]>> ActiveRoles(string userId, CancellationToken ct = default)
  {
    try
    {
      return await db.Set<UserRoleGrantData>().AsNoTracking()
        .Where(x => x.UserId == userId && x.RevokedAt == null)
        .Select(x => x.Role).Distinct().ToArrayAsync(ct);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to read role grants for {UserId}", userId);
      return e;
    }
  }

  public async Task<Result<Unit>> RecordSightings(string userId, IReadOnlyCollection<string> roles,
    CancellationToken ct = default)
  {
    try
    {
      var now = DateTime.UtcNow;
      foreach (var role in roles.Select(StaffRoles.Normalize).OfType<string>().Distinct())
        await db.Database.ExecuteSqlInterpolatedAsync($@"
          INSERT INTO ""RoleSightings"" (""Id"", ""UserId"", ""Role"", ""LastSeenAt"")
          VALUES ({Guid.NewGuid()}, {userId}, {role}, {now})
          ON CONFLICT (""UserId"", ""Role"") DO UPDATE SET ""LastSeenAt"" = EXCLUDED.""LastSeenAt""", ct);
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogWarning(e, "Failed to record JWT role sightings for {UserId}", userId);
      return e;
    }
  }

  public async Task<Result<RoleGrant[]>> List(bool includeRevoked, CancellationToken ct = default)
  {
    try
    {
      var q = db.Set<UserRoleGrantData>().AsNoTracking();
      if (!includeRevoked) q = q.Where(x => x.RevokedAt == null);
      var rows = await q.OrderByDescending(x => x.GrantedAt).ThenBy(x => x.Id).ToListAsync(ct);
      return rows.Select(x => x.ToDomain()).ToArray();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list role grants");
      return e;
    }
  }

  public async Task<Result<RoleMember[]>> Members(CancellationToken ct = default)
  {
    try
    {
      var since = DateTime.UtcNow - SightingWindow;
      var grants = await db.Set<UserRoleGrantData>().AsNoTracking()
        .Where(x => x.RevokedAt == null).ToListAsync(ct);
      var sightings = await db.Set<RoleSightingData>().AsNoTracking()
        .Where(x => x.LastSeenAt >= since).ToListAsync(ct);
      var ids = grants.Select(x => x.UserId).Concat(sightings.Select(x => x.UserId)).Distinct().ToArray();
      var users = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id))
        .Select(u => new { u.Id, u.Username, u.Email }).ToDictionaryAsync(u => u.Id, ct);
      return ids.Select(id => new RoleMember
        {
          UserId = id,
          Username = users.TryGetValue(id, out var u) ? u.Username : null,
          Email = users.TryGetValue(id, out var e) ? e.Email : null,
          Grants = grants.Where(g => g.UserId == id).OrderBy(g => g.Role).Select(g => g.ToDomain()).ToArray(),
          JwtRoles = sightings.Where(s => s.UserId == id).OrderBy(s => s.Role).Select(s => s.ToDomain()).ToArray(),
        })
        .OrderBy(m => m.Username ?? m.UserId, StringComparer.OrdinalIgnoreCase)
        .ToArray();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list role members");
      return e;
    }
  }

  public async Task<Result<string[]>> StaffEmails(CancellationToken ct = default)
  {
    try
    {
      return await db.Users.AsNoTracking()
        .Where(u => u.WipedAt == null && u.Email != null
          && db.Set<UserRoleGrantData>().Any(g => g.UserId == u.Id && g.RevokedAt == null))
        .Select(u => u.Email!)
        .ToArrayAsync(ct);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list staff email addresses");
      return e;
    }
  }

  public Task<Result<RoleGrant>> Grant(string userId, string role, string actorId, bool actorIsJwtOwner,
    string? reason) =>
    this.Locked(actorId, actorIsJwtOwner, async () =>
    {
      var canonical = StaffRoles.Normalize(role) ?? throw RoleGrantException.InvalidRole(role);
      var exists = await db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.WipedAt == null);
      if (!exists) throw RoleGrantException.UserNotFound(userId);
      var active = await db.Set<UserRoleGrantData>()
        .AnyAsync(x => x.UserId == userId && x.Role == canonical && x.RevokedAt == null);
      if (active) throw RoleGrantException.AlreadyGranted(userId, canonical);

      var row = new UserRoleGrantData
      {
        Id = Guid.NewGuid(), UserId = userId, Role = canonical, GrantedBy = actorId,
        GrantedAt = DateTime.UtcNow, Reason = Clip(reason),
      };
      db.Add(row);
      await db.SaveChangesAsync();
      return row.ToDomain();
    }, RoleAuditTypes.Grant);

  public Task<Result<RoleGrant>> Revoke(string userId, string role, string actorId, bool actorIsJwtOwner,
    string? reason) =>
    this.Locked(actorId, actorIsJwtOwner, async () =>
    {
      var canonical = StaffRoles.Normalize(role) ?? throw RoleGrantException.InvalidRole(role);
      var row = await db.Set<UserRoleGrantData>()
        .FirstOrDefaultAsync(x => x.UserId == userId && x.Role == canonical && x.RevokedAt == null);
      if (row == null) throw RoleGrantException.NotGranted(userId, canonical);

      if (canonical == StaffRoles.Owner)
      {
        // Owners zinc can still see AFTER this revoke: other active zinc owner grants, JWT owners seen
        // on a validated token within the window, and the caller if their own JWT carries owner.
        // Descope owners zinc has never seen do not count (it cannot know about them).
        var since = DateTime.UtcNow - SightingWindow;
        var remaining = (await db.Set<UserRoleGrantData>().AsNoTracking()
            .Where(x => x.Role == StaffRoles.Owner && x.RevokedAt == null && x.Id != row.Id)
            .Select(x => x.UserId).ToListAsync())
          .Concat(await db.Set<RoleSightingData>().AsNoTracking()
            .Where(x => x.Role == StaffRoles.Owner && x.LastSeenAt >= since)
            .Select(x => x.UserId).ToListAsync())
          .ToHashSet();
        if (actorIsJwtOwner) remaining.Add(actorId);
        if (remaining.Count == 0) throw RoleGrantException.LastOwner(userId);
      }

      row.RevokedAt = DateTime.UtcNow;
      row.RevokedBy = actorId;
      row.RevokeReason = Clip(reason);
      await db.SaveChangesAsync();
      return row.ToDomain();
    }, RoleAuditTypes.Revoke);

  // One READ COMMITTED transaction holding the advisory lock. READ COMMITTED (not the app's usual
  // RepeatableRead TransactionScope) matters: under REPEATABLE READ the snapshot is taken by the
  // lock statement itself, BEFORE it waits, so a revoke that committed while we waited would be
  // invisible and both racing revokes could pass the guard.
  //
  // The actor is re-checked under the lock: the OnlyOwner policy that let the request in reads a
  // per-pod cache (up to 30 s stale), so a just-revoked zinc owner could otherwise re-grant themselves
  // (making the revoke worthless) or win a mutual revoke after losing it.
  private async Task<Result<RoleGrant>> Locked(string actorId, bool actorIsJwtOwner, Func<Task<RoleGrant>> action,
    string auditType)
  {
    try
    {
      await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
      await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({LockKey})");
      if (!actorIsJwtOwner && !await db.Set<UserRoleGrantData>().AsNoTracking()
            .AnyAsync(x => x.UserId == actorId && x.Role == StaffRoles.Owner && x.RevokedAt == null))
        throw RoleGrantException.ActorNotOwner(actorId);
      var grant = await action();
      var audited = await this.Audit(auditType, grant);
      if (audited.IsFailure())
      {
        db.ChangeTracker.Clear();
        return audited.FailureOrDefault()!;
      }
      await tx.CommitAsync();
      return grant;
    }
    catch (RoleGrantException e)
    {
      db.ChangeTracker.Clear();
      return e;
    }
    catch (UniqueConstraintException e)
    {
      db.ChangeTracker.Clear();
      logger.LogWarning(e, "Role grant raced an identical active grant");
      return new RoleGrantException(RoleGrantCodes.AlreadyGranted, 409, "That role grant is already active");
    }
    catch (Exception e)
    {
      db.ChangeTracker.Clear();
      logger.LogError(e, "Role {Action} failed", auditType);
      return e;
    }
  }

  // the admin audit trail row, written inside the grant / revoke transaction (commits with it or not at all)
  private Task<Result<Unit>> Audit(string type, RoleGrant grant) => audit.Record(new AdminAuditEntry
  {
    Type = type,
    UserId = grant.UserId,
    SubjectId = grant.Id,
    SubjectKind = "UserRoleGrant",
    Reason = type == RoleAuditTypes.Revoke ? grant.RevokeReason : grant.Reason,
    Details = new Dictionary<string, string?> { ["role"] = grant.Role },
  });

  private static string? Clip(string? s) =>
    string.IsNullOrWhiteSpace(s) ? null : s.Trim() is { Length: > 1024 } t ? t[..1024] : s.Trim();
}

public static class RoleAuditTypes
{
  public const string Grant = AdminAuditTypes.RoleGrant;
  public const string Revoke = AdminAuditTypes.RoleRevoke;
}
