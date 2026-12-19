using System.Security.Claims;
using App.StartUp.Options.Auth;
using App.StartUp.Services.Auth;
using Domain.Roles;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Roles;

// The per-pod grant cache and the claims transformation (!A174): TTL, invalidation, fail-closed, and
// effective roles = JWT roles ∪ zinc grants with owner ⇒ admin.
public class RoleGrantCacheTests
{
  private static (RoleGrantCache Cache, FakeRoleGrantRepository Repo, FakeClock Clock) Cache()
  {
    var repo = new FakeRoleGrantRepository();
    var sp = new ServiceCollection().AddSingleton<IRoleGrantRepository>(repo).BuildServiceProvider();
    var clock = new FakeClock(new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero));
    return (new RoleGrantCache(sp.GetRequiredService<IServiceScopeFactory>(), clock,
      NullLogger<RoleGrantCache>.Instance), repo, clock);
  }

  private static RoleGrantClaimsTransformation Transformation(IRoleGrantCache cache) =>
    new(cache, new StaticMonitor(new AuthOption
    {
      Enabled = true, Settings = new AuthSettingsOption { Issuer = RoleTestKit.Issuer },
    }));

  private sealed class StaticMonitor(AuthOption value) : IOptionsMonitor<AuthOption>
  {
    public AuthOption CurrentValue => value;
    public AuthOption Get(string? name) => value;
    public IDisposable? OnChange(Action<AuthOption, string?> listener) => null;
  }

  // ------------------------------------------------------------------ cache

  [Fact]
  public async Task Grants_are_cached_for_the_ttl_then_reloaded()
  {
    var (cache, repo, clock) = Cache();
    repo.Active["u1"] = [StaffRoles.Admin];

    (await cache.Granted("u1", [])).Should().Equal(StaffRoles.Admin);
    repo.Active["u1"] = [];
    clock.Advance(RoleGrantCache.Ttl - TimeSpan.FromSeconds(1));
    (await cache.Granted("u1", [])).Should().Equal(new[] { StaffRoles.Admin }, "still inside the TTL");
    repo.ActiveCalls.Should().Be(1);

    clock.Advance(TimeSpan.FromSeconds(1));
    (await cache.Granted("u1", [])).Should().BeEmpty("a revoked grant stops working once the TTL passes");
    repo.ActiveCalls.Should().Be(2);
  }

  [Fact]
  public async Task Invalidate_drops_the_entry_at_once_in_this_pod()
  {
    var (cache, repo, _) = Cache();
    repo.Active["u1"] = [StaffRoles.Owner];
    (await cache.Granted("u1", [])).Should().Equal(StaffRoles.Owner);

    repo.Active["u1"] = [];
    cache.Invalidate("u1");
    (await cache.Granted("u1", [])).Should().BeEmpty();
  }

  [Fact]
  public async Task A_failed_read_fails_closed_and_is_not_cached()
  {
    var (cache, repo, _) = Cache();
    repo.Active["u1"] = [StaffRoles.Owner];
    repo.Fail = new InvalidOperationException("db down");

    (await cache.Granted("u1", [])).Should().BeEmpty("no extra roles when grants cannot be read");
    repo.Fail = null;
    (await cache.Granted("u1", [])).Should().Equal(new[] { StaffRoles.Owner }, "the next request retries");
    repo.ActiveCalls.Should().Be(2);
  }

  [Fact]
  public async Task A_thrown_read_fails_closed()
  {
    var (cache, repo, _) = Cache();
    repo.Active["u1"] = [StaffRoles.Owner];
    repo.Throw = true;
    (await cache.Granted("u1", [])).Should().BeEmpty();
  }

  [Fact]
  public async Task A_load_racing_an_invalidate_never_stores_its_stale_answer()
  {
    var (cache, repo, _) = Cache();
    repo.Active["u1"] = [StaffRoles.Owner];
    var release = new TaskCompletionSource();
    var entered = new TaskCompletionSource();
    repo.BeforeAnswer = async () => { entered.TrySetResult(); await release.Task; };

    var load = cache.Granted("u1", []);
    await entered.Task;
    cache.Invalidate("u1"); // revoke committed while the (pre-revoke) read was in flight
    repo.Active["u1"] = [];
    release.SetResult();
    (await load).Should().Equal(new[] { StaffRoles.Owner }, "that request read before the revoke");

    repo.BeforeAnswer = null;
    (await cache.Granted("u1", [])).Should().BeEmpty("the stale answer was not cached");
  }

  [Fact]
  public async Task Jwt_staff_roles_are_recorded_as_sightings_only_when_present()
  {
    var (cache, repo, _) = Cache();
    await cache.Granted("customer", []);
    await cache.Granted("boss", [StaffRoles.Owner]);
    var only = repo.Sightings.Should().ContainSingle().Subject;
    only.User.Should().Be("boss");
    only.Roles.Should().Equal(StaffRoles.Owner);
  }

  // ------------------------------------------------------------------ claims transformation

  [Theory]
  [InlineData(new string[0], new string[0], new string[0])]
  [InlineData(new[] { "admin" }, new string[0], new[] { "admin" })]
  [InlineData(new[] { "admin", "owner" }, new string[0], new[] { "admin", "owner" })]
  [InlineData(new[] { "Owner" }, new string[0], new[] { "Owner", "admin", "owner" })]
  [InlineData(new string[0], new[] { "admin" }, new[] { "admin" })]
  [InlineData(new string[0], new[] { "owner" }, new[] { "admin", "owner" })]
  [InlineData(new[] { "tin" }, new string[0], new[] { "tin" })]
  [InlineData(new[] { "admin" }, new[] { "owner" }, new[] { "admin", "owner" })]
  public async Task Effective_roles_are_jwt_roles_union_grants_with_owner_implying_admin(
    string[] jwt, string[] granted, string[] expected)
  {
    var cache = new FakeRoleGrantCache(new() { ["u1"] = granted });
    var result = await Transformation(cache).TransformAsync(RoleTestKit.Jwt("u1", jwt));
    RoleTestKit.Roles(result).Should().Equal(expected.Order().ToArray());
  }

  [Fact]
  public async Task Grants_never_add_a_non_staff_role()
  {
    var cache = new FakeRoleGrantCache(new() { ["u1"] = ["tin", "superuser", "admin"] });
    var result = await Transformation(cache).TransformAsync(RoleTestKit.Jwt("u1"));
    RoleTestKit.Roles(result).Should().Equal("admin");
  }

  [Fact]
  public async Task When_grants_are_unavailable_only_the_jwt_roles_apply()
  {
    var cache = new FakeRoleGrantCache(new() { ["u1"] = [StaffRoles.Owner] }) { Down = true };
    var result = await Transformation(cache).TransformAsync(RoleTestKit.Jwt("u1", "admin"));
    RoleTestKit.Roles(result).Should().Equal("admin");
  }

  [Fact]
  public async Task Unauthenticated_principals_are_left_alone()
  {
    var cache = new FakeRoleGrantCache(new() { [""] = [StaffRoles.Owner] });
    var anon = new ClaimsPrincipal(new ClaimsIdentity());
    (await Transformation(cache).TransformAsync(anon)).Should().BeSameAs(anon);
    cache.Calls.Should().Be(0);
  }

  [Fact]
  public async Task Running_twice_adds_nothing_twice_and_reads_once()
  {
    var cache = new FakeRoleGrantCache(new() { ["u1"] = [StaffRoles.Owner] });
    var t = Transformation(cache);
    var once = await t.TransformAsync(RoleTestKit.Jwt("u1"));
    var twice = await t.TransformAsync(once);
    RoleTestKit.Roles(twice).Should().Equal("admin", "owner");
    cache.Calls.Should().Be(1);
  }

  [Fact]
  public async Task Roles_from_another_issuer_are_ignored_and_not_upgraded()
  {
    var cache = new FakeRoleGrantCache();
    var forged = RoleTestKit.JwtFrom("https://evil.test", "u1", "owner");
    var result = await Transformation(cache).TransformAsync(forged);
    RoleTestKit.Roles(result).Should().BeEmpty();
  }

  [Fact]
  public async Task JwtHasRole_sees_only_the_token_not_zinc_grants()
  {
    var cache = new FakeRoleGrantCache(new() { ["z"] = [StaffRoles.Owner] });
    var t = Transformation(cache);
    var zincOwner = await t.TransformAsync(RoleTestKit.Jwt("z"));
    var jwtOwner = await t.TransformAsync(RoleTestKit.Jwt("j", "OWNER"));
    zincOwner.JwtHasRole(RoleTestKit.Issuer, StaffRoles.Owner).Should().BeFalse();
    jwtOwner.JwtHasRole(RoleTestKit.Issuer, StaffRoles.Owner).Should().BeTrue();
    jwtOwner.JwtHasRole("https://evil.test", StaffRoles.Owner).Should().BeFalse();
  }
}
