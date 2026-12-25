using CSharp_Result;

namespace Domain.Roles;

// Staff roles managed inside zinc (owner decision !A174), on top of the Descope JWT roles.
//
//   admin — every operational action (users, bookings, wallets, withdrawals, fees, prices, settings,
//           booking volume analysis).
//   owner — everything an admin can do, PLUS the owner-only surfaces: the admin audit trail, P&L /
//           profit analysis, invoices, partner P&L, the withdrawal CSV export, and adding/removing
//           admins and owners. An effective owner is always an effective admin.
//
// Effective roles = JWT roles ∪ active zinc grants. Zinc can only ADD roles: a role that comes from the
// Descope JWT cannot be removed from zinc (that needs the Descope console).
public static class StaffRoles
{
  public const string Admin = "admin";
  public const string Owner = "owner";

  public static readonly string[] All = [Admin, Owner];

  // case-insensitive (legacy/manual Descope role casing is not guaranteed); null = not a staff role
  public static string? Normalize(string? role) =>
    All.FirstOrDefault(r => string.Equals(r, role?.Trim(), StringComparison.OrdinalIgnoreCase));

  // The roles to ADD to a principal: the canonical (lowercase) form of every staff role it holds from
  // either source, plus admin for any effective owner. Never returns a non-staff role.
  public static string[] Effective(IEnumerable<string> jwtRoles, IEnumerable<string> grantedRoles)
  {
    var held = jwtRoles.Concat(grantedRoles).Select(Normalize).OfType<string>().ToHashSet();
    if (held.Contains(Owner)) held.Add(Admin);
    return All.Where(held.Contains).ToArray();
  }
}

public record RoleGrant
{
  public required Guid Id { get; init; }
  public required string UserId { get; init; }
  public required string Role { get; init; }
  public required string GrantedBy { get; init; }
  public required DateTime GrantedAt { get; init; }
  public string? Reason { get; init; }
  public string? RevokedBy { get; init; }
  public DateTime? RevokedAt { get; init; }
  public string? RevokeReason { get; init; }

  public bool Active => this.RevokedAt == null;
}

// A staff role zinc has SEEN on a validated Descope JWT (recorded by the auth pipeline at most once per
// cache window per pod). Read-only evidence: zinc cannot remove it.
public record RoleSighting
{
  public required string UserId { get; init; }
  public required string Role { get; init; }
  public required DateTime LastSeenAt { get; init; }
}

public record RoleMember
{
  public required string UserId { get; init; }
  public string? Username { get; init; }
  public string? Email { get; init; }
  public required IReadOnlyList<RoleGrant> Grants { get; init; }
  public required IReadOnlyList<RoleSighting> JwtRoles { get; init; }
}

public static class RoleGrantCodes
{
  public const string InvalidRole = "role_invalid";
  public const string UserNotFound = "role_user_not_found";
  public const string AlreadyGranted = "role_already_granted";
  public const string NotGranted = "role_not_granted";
  public const string LastOwner = "role_last_owner";
  public const string ActorNotOwner = "role_actor_not_owner";
}

public class RoleGrantException(string code, int status, string message) : Exception(message)
{
  public string Code => code;
  public int Status => status;

  public static RoleGrantException InvalidRole(string? role) =>
    new(RoleGrantCodes.InvalidRole, 400, $"'{role}' is not a staff role (expected admin or owner)");

  public static RoleGrantException UserNotFound(string userId) =>
    new(RoleGrantCodes.UserNotFound, 404, $"User '{userId}' does not exist (they must sign in once first)");

  public static RoleGrantException AlreadyGranted(string userId, string role) =>
    new(RoleGrantCodes.AlreadyGranted, 409, $"User '{userId}' already has an active '{role}' grant");

  public static RoleGrantException NotGranted(string userId, string role) =>
    new(RoleGrantCodes.NotGranted, 404,
      $"User '{userId}' has no active zinc '{role}' grant (roles from the Descope sign-in token can only be removed in Descope)");

  // the caller passed the (cached, up to 30 s stale) OnlyOwner policy but is no longer an owner by the
  // time the change runs: their zinc owner grant was revoked meanwhile
  public static RoleGrantException ActorNotOwner(string actorId) =>
    new(RoleGrantCodes.ActorNotOwner, 403, $"'{actorId}' is no longer an owner");

  public static RoleGrantException LastOwner(string userId) =>
    new(RoleGrantCodes.LastOwner, 409,
      $"Refused: revoking '{userId}' would leave no owner zinc can see. Grant another owner first.");
}

public interface IRoleGrantRepository
{
  // the user's ACTIVE zinc-granted roles (canonical lowercase)
  Task<Result<string[]>> ActiveRoles(string userId, CancellationToken ct = default);

  // upserts LastSeenAt for staff roles seen on the user's validated JWT
  Task<Result<Unit>> RecordSightings(string userId, IReadOnlyCollection<string> roles, CancellationToken ct = default);

  Task<Result<RoleGrant[]>> List(bool includeRevoked, CancellationToken ct = default);

  Task<Result<RoleMember[]>> Members(CancellationToken ct = default);

  // where to write to everybody who is an admin or owner by an active grant. A role seen on a sign-in does
  // not count: nothing tells zinc when it is taken away again
  Task<Result<string[]>> StaffEmails(CancellationToken ct = default);

  // Grant and Revoke serialize on one database lock (so concurrent revokes can never remove the last
  // owner), RE-CHECK under that lock that the actor is still an owner (their own validated JWT carries
  // owner — actorIsJwtOwner — or they hold an active zinc owner grant; the request-time policy reads a
  // cache that can be up to 30 s stale), and write the admin audit trail in the same transaction.
  Task<Result<RoleGrant>> Grant(string userId, string role, string actorId, bool actorIsJwtOwner, string? reason);

  // actorIsJwtOwner also counts the caller toward the last-owner guard: they stay an owner whatever
  // zinc revokes.
  Task<Result<RoleGrant>> Revoke(string userId, string role, string actorId, bool actorIsJwtOwner, string? reason);
}
