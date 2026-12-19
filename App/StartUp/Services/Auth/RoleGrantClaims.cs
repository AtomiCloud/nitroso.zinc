using System.Collections.Concurrent;
using System.Security.Claims;
using App.StartUp.Options.Auth;
using Domain.Roles;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace App.StartUp.Services.Auth;

// Per-pod, short-lived cache of each user's ACTIVE zinc role grants (owner decision !A174).
//
//  * TTL: a revoked grant keeps working for at most Ttl in a pod that cached it before the revoke
//    (the pod that performs the revoke drops its entry at once). Grants show up within Ttl too.
//  * Fail CLOSED: when the grant table cannot be read the user gets NO extra roles for this request
//    (their JWT roles still apply) and nothing is cached, so the next request retries.
//  * A load that started before an Invalidate never stores its (possibly stale) result.
public interface IRoleGrantCache
{
  Task<string[]> Granted(string userId, IReadOnlyCollection<string> jwtStaffRoles, CancellationToken ct = default);

  void Invalidate(string userId);
}

public class RoleGrantCache(IServiceScopeFactory scopes, TimeProvider clock, ILogger<RoleGrantCache> logger)
  : IRoleGrantCache
{
  public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
  private const int MaxEntries = 10_000;

  private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, string[] Roles)> entries = new();
  private long generation;

  public async Task<string[]> Granted(string userId, IReadOnlyCollection<string> jwtStaffRoles,
    CancellationToken ct = default)
  {
    var now = clock.GetUtcNow();
    if (this.entries.TryGetValue(userId, out var hit) && hit.Expires > now) return hit.Roles;

    var started = Interlocked.Read(ref this.generation);
    string[] roles;
    try
    {
      await using var scope = scopes.CreateAsyncScope();
      var repo = scope.ServiceProvider.GetRequiredService<IRoleGrantRepository>();
      var loaded = await repo.ActiveRoles(userId, ct);
      if (loaded.IsFailure())
      {
        logger.LogWarning(loaded.FailureOrDefault(), "Role grants unavailable for {UserId}: failing closed", userId);
        return [];
      }
      roles = loaded.Get().Select(StaffRoles.Normalize).OfType<string>().Distinct().ToArray();
      // evidence for the last-owner guard / members page; never blocks or fails the request
      if (jwtStaffRoles.Count > 0) await repo.RecordSightings(userId, jwtStaffRoles, ct);
    }
    catch (Exception e)
    {
      logger.LogWarning(e, "Role grants unavailable for {UserId}: failing closed", userId);
      return [];
    }

    if (this.entries.Count >= MaxEntries) this.Prune(now);
    if (Interlocked.Read(ref this.generation) == started)
      this.entries[userId] = (now + Ttl, roles);
    return roles;
  }

  public void Invalidate(string userId)
  {
    Interlocked.Increment(ref this.generation);
    this.entries.TryRemove(userId, out _);
  }

  private void Prune(DateTimeOffset now)
  {
    foreach (var (k, v) in this.entries)
      if (v.Expires <= now) this.entries.TryRemove(k, out _);
    if (this.entries.Count >= MaxEntries) this.entries.Clear();
  }
}

// Runs once per authenticated request: adds role claims (issued under the configured JWT issuer, so the
// existing [Authorize(Policy = ...)] policies and IAuthHelper see them) for
//   effective = JWT roles ∪ active zinc grants, canonicalised, with owner ⇒ admin.
// It only ever ADDS staff roles; it never removes or rewrites a JWT claim.
public class RoleGrantClaimsTransformation(IRoleGrantCache cache, IOptionsMonitor<AuthOption> auth)
  : IClaimsTransformation
{
  public const string RoleClaim = ClaimTypes.Role;

  // marks a principal that already went through this transformation (it may run more than once per
  // request); issued by zinc itself, so a JWT claim can never fake it into skipping AND gaining roles
  public const string MarkerType = "zinc:role_grants";
  public const string MarkerIssuer = "zinc";

  public async Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
  {
    if (principal.Identity?.IsAuthenticated != true) return principal;
    if (principal.HasClaim(c => c.Type == MarkerType && c.Issuer == MarkerIssuer)) return principal;
    var issuer = auth.CurrentValue.Settings?.Issuer;
    var sub = principal.Identity?.Name;
    if (string.IsNullOrEmpty(issuer) || string.IsNullOrEmpty(sub)) return principal;

    var jwtRoles = principal.FindAll(c => c.Type == RoleClaim && c.Issuer == issuer).Select(c => c.Value).ToArray();
    var jwtStaff = jwtRoles.Select(StaffRoles.Normalize).OfType<string>().Distinct().ToArray();
    var granted = await cache.Granted(sub, jwtStaff);
    var add = StaffRoles.Effective(jwtRoles, granted).Where(r => !jwtRoles.Contains(r)).ToArray();

    var identity = new ClaimsIdentity();
    identity.AddClaim(new Claim(MarkerType, "1", ClaimValueTypes.String, MarkerIssuer));
    foreach (var role in add) identity.AddClaim(new Claim(RoleClaim, role, ClaimValueTypes.String, issuer));
    var result = principal.Clone();
    result.AddIdentity(identity);
    return result;
  }
}

public static class RolePrincipalExtensions
{
  // true when the role (any casing) comes from the validated JWT itself — NOT from a zinc grant the
  // claims transformation added (those live on the marked identity)
  public static bool JwtHasRole(this ClaimsPrincipal? principal, string? issuer, string role) =>
    principal != null && !string.IsNullOrEmpty(issuer) && principal.Identities
      .Where(i => !i.HasClaim(c => c.Type == RoleGrantClaimsTransformation.MarkerType
                                   && c.Issuer == RoleGrantClaimsTransformation.MarkerIssuer))
      .SelectMany(i => i.FindAll(RoleGrantClaimsTransformation.RoleClaim))
      .Any(c => c.Issuer == issuer && string.Equals(c.Value, role, StringComparison.OrdinalIgnoreCase));
}
