using System.Security.Claims;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain.Roles;

namespace UnitTest.Roles;

public static class RoleTestKit
{
  public const string Issuer = "https://issuer.test/P2Test";

  // a principal as the JwtBearer handler produces it: sub → NameIdentifier, roles → ClaimTypes.Role,
  // every claim issued by the token's issuer
  public static ClaimsPrincipal Jwt(string sub, params string[] roles) => JwtFrom(Issuer, sub, roles);

  public static ClaimsPrincipal JwtFrom(string issuer, string sub, params string[] roles)
  {
    var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, sub, ClaimValueTypes.String, issuer) };
    claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r, ClaimValueTypes.String, issuer)));
    return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer", ClaimTypes.NameIdentifier, ClaimTypes.Role));
  }

  public static string[] Roles(ClaimsPrincipal p, string issuer = Issuer) =>
    p.FindAll(c => c.Type == ClaimTypes.Role && c.Issuer == issuer).Select(c => c.Value).Order().ToArray();
}

public sealed class FakeClock(DateTimeOffset start) : TimeProvider
{
  public DateTimeOffset Now { get; set; } = start;
  public override DateTimeOffset GetUtcNow() => this.Now;
  public void Advance(TimeSpan by) => this.Now += by;
}

// a cache that answers from a dictionary (or fails closed like the real one when Down)
public sealed class FakeRoleGrantCache(Dictionary<string, string[]>? grants = null) : IRoleGrantCache
{
  public Dictionary<string, string[]> Grants { get; } = grants ?? [];
  public bool Down { get; set; }
  public int Calls;

  public Task<string[]> Granted(string userId, IReadOnlyCollection<string> jwtStaffRoles, CancellationToken ct = default)
  {
    Interlocked.Increment(ref this.Calls);
    if (this.Down) return Task.FromResult<string[]>([]);
    return Task.FromResult(this.Grants.TryGetValue(userId, out var r) ? r : []);
  }

  public void Invalidate(string userId) { }
}

// an in-memory grant repository for the cache tests
public sealed class FakeRoleGrantRepository : IRoleGrantRepository
{
  public Dictionary<string, string[]> Active { get; } = [];
  public List<(string User, string[] Roles)> Sightings { get; } = [];
  public int ActiveCalls;
  public Exception? Fail { get; set; }
  public bool Throw { get; set; }
  public Func<Task>? BeforeAnswer { get; set; }

  public async Task<Result<string[]>> ActiveRoles(string userId, CancellationToken ct = default)
  {
    Interlocked.Increment(ref this.ActiveCalls);
    // the read happens now; BeforeAnswer delays only the reply
    var snapshot = this.Active.TryGetValue(userId, out var r) ? r : [];
    if (this.BeforeAnswer != null) await this.BeforeAnswer();
    if (this.Throw) throw new InvalidOperationException("connection refused");
    if (this.Fail != null) return this.Fail;
    return snapshot;
  }

  public Task<Result<Unit>> RecordSightings(string userId, IReadOnlyCollection<string> roles, CancellationToken ct = default)
  {
    this.Sightings.Add((userId, roles.ToArray()));
    return Task.FromResult<Result<Unit>>(new Unit());
  }

  public Task<Result<RoleGrant[]>> List(bool includeRevoked, CancellationToken ct = default) => throw new NotSupportedException();
  public Task<Result<string[]>> StaffEmails(CancellationToken ct = default) => throw new NotSupportedException();

  public Task<Result<RoleMember[]>> Members(CancellationToken ct = default) => throw new NotSupportedException();
  public Task<Result<RoleGrant>> Grant(string userId, string role, string actorId, bool actorIsJwtOwner, string? reason) =>
    throw new NotSupportedException();
  public Task<Result<RoleGrant>> Revoke(string userId, string role, string actorId, bool actorIsJwtOwner, string? reason) =>
    throw new NotSupportedException();
}
