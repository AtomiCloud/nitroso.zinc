using System.ComponentModel.DataAnnotations;
using Domain.Roles;

namespace App.Modules.Roles.Data;

// One staff role grant made inside zinc (owner decision !A174). Additive and append-mostly: a revoke
// stamps RevokedAt/RevokedBy, the row is never deleted, so the table doubles as the grant history.
// At most ONE active (RevokedAt IS NULL) row per (UserId, Role) — enforced by a partial unique index.
public class UserRoleGrantData
{
  public Guid Id { get; set; }

  // the JWT sub of the user receiving the role
  [MaxLength(128)] public string UserId { get; set; } = string.Empty;

  // admin | owner (canonical lowercase)
  [MaxLength(16)] public string Role { get; set; } = string.Empty;

  [MaxLength(128)] public string GrantedBy { get; set; } = string.Empty;
  public DateTime GrantedAt { get; set; }
  [MaxLength(1024)] public string? Reason { get; set; }

  [MaxLength(128)] public string? RevokedBy { get; set; }
  public DateTime? RevokedAt { get; set; }
  [MaxLength(1024)] public string? RevokeReason { get; set; }
}

// A staff role zinc saw on a VALIDATED Descope JWT (signature checked by the auth pipeline; never read
// from the unverified tokens the user sync accepts). Unique per (UserId, Role).
public class RoleSightingData
{
  public Guid Id { get; set; }
  [MaxLength(128)] public string UserId { get; set; } = string.Empty;
  [MaxLength(16)] public string Role { get; set; } = string.Empty;
  public DateTime LastSeenAt { get; set; }
}

public static class RoleDataMapper
{
  public static RoleGrant ToDomain(this UserRoleGrantData d) => new()
  {
    Id = d.Id, UserId = d.UserId, Role = d.Role, GrantedBy = d.GrantedBy, GrantedAt = d.GrantedAt,
    Reason = d.Reason, RevokedBy = d.RevokedBy, RevokedAt = d.RevokedAt, RevokeReason = d.RevokeReason,
  };

  public static RoleSighting ToDomain(this RoleSightingData d) => new()
  {
    UserId = d.UserId, Role = d.Role, LastSeenAt = d.LastSeenAt,
  };
}
