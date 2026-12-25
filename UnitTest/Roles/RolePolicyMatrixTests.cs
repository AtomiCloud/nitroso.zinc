using System.Reflection;
using System.Security.Claims;
using App.Modules.Common;
using App.StartUp.Options.Auth;
using App.StartUp.Registry;
using App.StartUp.Services;
using App.StartUp.Services.Auth;
using Domain.Roles;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace UnitTest.Roles;

// OWNER vs ADMIN (owner decision !A174) through the REAL auth wiring (AuthService.AddAuthService: the
// configured OnlyAdmin / AdminOrTin policies, the code-registered OnlyOwner policy, the role handlers and
// the claims transformation), for every restricted route as declared on the controllers.
// "200" = the policy admits the caller, "403" = it refuses them.
public class RolePolicyMatrixTests
{
  // ------------------------------------------------------------------ the route table

  private static readonly string[] OwnerOnly =
  [
    // admin audit trail
    "GET api/v1/admin/audit",
    // the cash float and its exclusion list
    "GET api/v1/admin/cash-float",
    "POST api/v1/admin/cash-float/exclusions",
    "DELETE api/v1/admin/cash-float/exclusions/{userId}",
    // P&L / profit
    "GET api/v1/Booking/analysis/profit",
    "GET api/v1/Booking/analysis/pnl",
    "GET api/v1/Booking/pnl/terminal",
    // every invoice route
    "GET api/v1/Invoice/inputs",
    "GET api/v1/Invoice/settings",
    "POST api/v1/Invoice/settings",
    "POST api/v1/Invoice/settings/partners",
    "POST api/v1/Invoice/preview",
    "GET api/v1/Invoice",
    "GET api/v1/Invoice/{id:guid}",
    "POST api/v1/Invoice/drafts",
    "POST api/v1/Invoice/{id:guid}/issue",
    "POST api/v1/Invoice/{id:guid}/void",
    "GET api/v1/Invoice/{id:guid}/drift",
    "POST api/v1/Invoice/transcribe",
    "GET api/v1/Invoice/{id:guid}/document",
    "POST api/v1/Invoice/preview/document",
    // partner P&L (the partner list it is picked from was already owner-only)
    "GET api/v1/User/partners",
    "GET api/v1/User/{id}/pnl",
    // withdrawal CSV export and the (already owner-only) refund reconciliation
    "GET api/v1/Withdrawal/export",
    "GET api/v1/Withdrawal/reconcile-refunds",
    "POST api/v1/Withdrawal/reconcile-refunds",
    // adding / removing admins and owners
    "GET api/v1/roles",
    "GET api/v1/roles/grants",
    "POST api/v1/roles/grants",
    "DELETE api/v1/roles/grants/{userId}/{role}",
  ];

  // operational surfaces that must stay open to every admin (a sample across the rules)
  private static readonly string[] AdminOps =
  [
    "GET api/v1/User",
    "GET api/v1/Booking/analysis",
    "GET api/v1/Booking/analysis/travel",
    "GET api/v1/Booking/analysis/boosts",
    // a boost that costs the customer nothing, and who gave one
    "POST api/v1/Booking/{id:guid}/prioritize/free",
    "GET api/v1/Booking/{id:guid}/prioritize/free",
    "GET api/v1/Booking/{id:guid}/boost",
    "POST api/v1/Booking/ktmb-cost",
    "POST api/v1/Withdrawal/{id:guid}/reject",
    "GET api/v1/admin/withdrawals/{id:guid}/card-refund-preview",
    // the pause buttons (the status read, GET api/v1/Service/switches, is anonymous)
    "GET api/v1/Service/switches/history",
    "PUT api/v1/Service/switches/{key}",
  ];

  private static IEnumerable<(string Route, string? Policy)> Routes()
  {
    foreach (var type in typeof(AtomiControllerBase).Assembly.GetTypes()
               .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract))
    {
      var prefix = (type.GetCustomAttributes<RouteAttribute>().FirstOrDefault()?.Template ?? "")
        .Replace("v{version:apiVersion}", "v1")
        .Replace("[controller]", type.Name[..^"Controller".Length]);
      foreach (var m in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
      foreach (var http in m.GetCustomAttributes<HttpMethodAttribute>())
      {
        var route = string.IsNullOrEmpty(http.Template) ? prefix : $"{prefix}/{http.Template}";
        var policy = m.GetCustomAttribute<AuthorizeAttribute>()?.Policy
                     ?? type.GetCustomAttribute<AuthorizeAttribute>()?.Policy;
        foreach (var verb in http.HttpMethods) yield return ($"{verb} {route}", policy);
      }
    }
  }

  [Fact]
  public void Exactly_the_owner_only_routes_carry_OnlyOwner()
  {
    Routes().Where(r => r.Policy == AuthPolicies.OnlyOwner).Select(r => r.Route)
      .Should().BeEquivalentTo(OwnerOnly);
  }

  [Fact]
  public void Admin_operations_stay_on_OnlyAdmin()
  {
    var table = Routes().ToDictionary(r => r.Route, r => r.Policy);
    foreach (var route in AdminOps)
      table.Should().ContainKey(route).WhoseValue.Should().Be(AuthPolicies.OnlyAdmin, route);
  }

  [Fact]
  public void My_roles_is_open_to_any_signed_in_user()
  {
    var me = typeof(App.Modules.Roles.API.V1.RoleController).GetMethod("Me")!;
    me.GetCustomAttribute<AuthorizeAttribute>().Should().NotBeNull();
    me.GetCustomAttribute<AuthorizeAttribute>()!.Policy.Should().BeNull();
  }

  // ------------------------------------------------------------------ the callers

  public static readonly TheoryData<string> Personas = new()
  {
    "anonymous", "customer", "tin", "admin-jwt", "owner-jwt", "owner-jwt-casing", "zinc-admin", "zinc-owner",
    "zinc-owner-revoked", "zinc-owner-db-down", "forged-issuer-owner",
  };

  private static (ClaimsPrincipal Principal, FakeRoleGrantCache Cache) Persona(string name) => name switch
  {
    "anonymous" => (new ClaimsPrincipal(new ClaimsIdentity()), new()),
    "customer" => (RoleTestKit.Jwt("c1"), new()),
    "tin" => (RoleTestKit.Jwt("tin-client", "tin"), new()),
    "admin-jwt" => (RoleTestKit.Jwt("a1", "admin"), new()),
    "owner-jwt" => (RoleTestKit.Jwt("o1", "admin", "owner"), new()),
    // legacy Descope casing, and no separate admin role: owner ⇒ admin
    "owner-jwt-casing" => (RoleTestKit.Jwt("o2", "Owner"), new()),
    "zinc-admin" => (RoleTestKit.Jwt("za"), new(new() { ["za"] = [StaffRoles.Admin] })),
    "zinc-owner" => (RoleTestKit.Jwt("zo"), new(new() { ["zo"] = [StaffRoles.Owner] })),
    "zinc-owner-revoked" => (RoleTestKit.Jwt("zr"), new(new() { ["zr"] = [] })),
    "zinc-owner-db-down" => (RoleTestKit.Jwt("zd"), new(new() { ["zd"] = [StaffRoles.Owner] }) { Down = true }),
    "forged-issuer-owner" => (RoleTestKit.JwtFrom("https://evil.test", "f1", "admin", "owner"), new()),
    _ => throw new ArgumentOutOfRangeException(name),
  };

  private static readonly HashSet<string> Owners = ["owner-jwt", "owner-jwt-casing", "zinc-owner"];
  private static readonly HashSet<string> Admins = ["admin-jwt", "zinc-admin", .. Owners];

  private static async Task<int> Status(string persona, string policy)
  {
    var (principal, cache) = Persona(persona);
    var settings = new AuthSettingsOption
    {
      Domain = "issuer.test/P2Test", Audience = "P2Test", Issuer = RoleTestKit.Issuer,
      // same shape as settings.yaml
      Policies = new()
      {
        [AuthPolicies.OnlyAdmin] = new AuthPolicyOption { Type = "All", Field = "roles", Target = ["admin"] },
        [AuthPolicies.AdminOrTin] = new AuthPolicyOption { Type = "Any", Field = "roles", Target = ["tin", "admin"] },
      },
    };
    var services = new ServiceCollection().AddLogging().AddHttpContextAccessor();
    services.AddOptions<AuthOption>().Configure(o => { o.Enabled = true; o.Settings = settings; });
    services.AddAuthService(new AuthOption { Enabled = true, Settings = settings });
    services.AddSingleton<IRoleGrantCache>(cache);
    await using var sp = services.BuildServiceProvider();

    var transformed = await sp.GetRequiredService<IClaimsTransformation>().TransformAsync(principal);
    var result = await sp.GetRequiredService<IAuthorizationService>().AuthorizeAsync(transformed, policy);
    return result.Succeeded ? 200 : 403;
  }

  [Theory]
  [MemberData(nameof(Personas))]
  public async Task Owner_only_routes_admit_only_effective_owners(string persona)
  {
    var expected = Owners.Contains(persona) ? 200 : 403;
    foreach (var route in OwnerOnly)
      (await Status(persona, Routes().Single(r => r.Route == route).Policy!))
        .Should().Be(expected, $"{persona} on {route}");
  }

  [Theory]
  [MemberData(nameof(Personas))]
  public async Task Admin_routes_admit_every_effective_admin_including_owners(string persona)
  {
    var expected = Admins.Contains(persona) ? 200 : 403;
    foreach (var route in AdminOps)
      (await Status(persona, Routes().Single(r => r.Route == route).Policy!))
        .Should().Be(expected, $"{persona} on {route}");
  }

  [Theory]
  [MemberData(nameof(Personas))]
  public async Task Admin_or_tin_routes_admit_admins_and_tin(string persona)
  {
    var expected = Admins.Contains(persona) || persona == "tin" ? 200 : 403;
    (await Status(persona, AuthPolicies.AdminOrTin)).Should().Be(expected, persona);
  }
}
