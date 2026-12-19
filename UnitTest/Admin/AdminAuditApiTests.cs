using System.Reflection;
using System.Security.Claims;
using App.Modules.Admin.API.V1;
using App.Modules.Admin.Data;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Admin;

// GET api/v1/admin/audit: OWNER only (!A174) — the OnlyAdmin policy (plus an inner owner role check), like
// Withdrawal/export — and read-only (no write, update or delete endpoint exists).
public class AdminAuditApiTests
{
  private sealed class CountingLog : IAdminAuditLog
  {
    public int Searches;
    public AdminAuditQuery? Last;
    public Task<Result<Unit>> Record(AdminAuditEntry entry) => throw new NotSupportedException();
    public Task<Result<AdminAuditPage>> Search(AdminAuditQuery query, CancellationToken ct = default)
    {
      Searches++;
      Last = query;
      return Task.FromResult<Result<AdminAuditPage>>(new AdminAuditPage([
        new AdminAuditEvent
        {
          Id = Guid.NewGuid(), Seq = 7, OccurredAt = DateTime.UtcNow, ActorId = "admin-1", ActorKind = AdminAuditActorKinds.Admin,
          Type = AdminAuditTypes.WalletAdminInflow, Outcome = "applied", Direction = AdminAuditDirections.Credit, Amount = 5m,
          Details = new Dictionary<string, string?>(),
        },
      ], null));
    }
  }

  private sealed class FakeAuthHelper(string[] roles) : IAuthHelper
  {
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => scopes.All(roles.Contains);
    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => scopes.Any(roles.Contains);
    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => field == AuthRoles.Field ? roles : [];
    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }

  private static (AdminAuditController Controller, CountingLog Log) Controller(params string[] roles)
  {
    var log = new CountingLog();
    return (new AdminAuditController(log, new FakeAuthHelper(roles))
    {
      ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    }, log);
  }

  [Fact]
  public async Task A_plain_admin_gets_403_and_nothing_is_read()
  {
    var (controller, log) = Controller(AuthRoles.Admin);

    var response = await controller.Search(new AdminAuditQueryReq());

    response.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    log.Searches.Should().Be(0);
  }

  [Fact]
  public async Task A_non_admin_without_owner_gets_403()
  {
    var (controller, log) = Controller();
    var response = await controller.Search(new AdminAuditQueryReq());
    response.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    log.Searches.Should().Be(0);
  }

  [Fact]
  public async Task An_owner_reads_the_page_with_the_filters_passed_through()
  {
    var (controller, log) = Controller(AuthRoles.Admin, "OwNeR");
    var wallet = Guid.NewGuid();

    var response = await controller.Search(new AdminAuditQueryReq { WalletId = wallet, ActorId = "admin-1", Cursor = 9, Limit = 10 });

    var page = response.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<AdminAuditPageRes>().Subject;
    page.Items.Should().ContainSingle().Which.Seq.Should().Be(7);
    (log.Last!.WalletId, log.Last.ActorId, log.Last.Cursor, log.Last.Limit).Should().Be((wallet, "admin-1", 9L, 10));
  }

  [Fact]
  public async Task Types_are_trimmed_deduplicated_and_passed_through_as_a_list()
  {
    var (controller, log) = Controller(AuthRoles.Admin, AuthRoles.Owner);

    await controller.Search(new AdminAuditQueryReq { Types = " wallet.admin_inflow, ,wallet.promo,wallet.admin_inflow, " });

    log.Last!.Types.Should().Equal("wallet.admin_inflow", "wallet.promo");
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("  ")]
  [InlineData(" , ,")]
  public async Task Omitted_or_empty_types_mean_no_filter(string? types)
  {
    var (controller, log) = Controller(AuthRoles.Admin, AuthRoles.Owner);
    await controller.Search(new AdminAuditQueryReq { Types = types });
    log.Last!.Types.Should().BeNull();
  }

  [Fact]
  public async Task A_plain_admin_with_types_still_gets_403()
  {
    var (controller, log) = Controller(AuthRoles.Admin);
    var response = await controller.Search(new AdminAuditQueryReq { Types = "wallet.promo" });
    response.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    log.Searches.Should().Be(0);
  }

  [Fact]
  public async Task Exactly_100_types_of_64_chars_is_accepted()
  {
    var (controller, log) = Controller(AuthRoles.Admin, AuthRoles.Owner);
    var types = string.Join(",", Enumerable.Range(0, 100).Select(i => i.ToString("D3").PadRight(64, 'x')));
    var response = await controller.Search(new AdminAuditQueryReq { Types = types });
    response.Result.Should().BeOfType<OkObjectResult>();
    log.Last!.Types.Should().HaveCount(100);
  }

  [Fact]
  public async Task More_than_100_distinct_types_is_a_400()
  {
    var (controller, log) = Controller(AuthRoles.Admin, AuthRoles.Owner);
    var response = await controller.Search(new AdminAuditQueryReq { Types = string.Join(",", Enumerable.Range(0, 101).Select(i => $"t.{i}")) });
    response.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    log.Searches.Should().Be(0);
  }

  [Fact]
  public async Task Duplicates_do_not_count_toward_the_100_limit()
  {
    var (controller, log) = Controller(AuthRoles.Admin, AuthRoles.Owner);
    var response = await controller.Search(new AdminAuditQueryReq { Types = string.Join(",", Enumerable.Repeat("wallet.promo", 150)) });
    response.Result.Should().BeOfType<OkObjectResult>();
    log.Last!.Types.Should().Equal("wallet.promo");
  }

  [Fact]
  public async Task A_type_longer_than_64_chars_is_a_400()
  {
    var (controller, log) = Controller(AuthRoles.Admin, AuthRoles.Owner);
    var response = await controller.Search(new AdminAuditQueryReq { Types = "wallet.promo," + new string('x', 65) });
    response.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    log.Searches.Should().Be(0);
  }

  [Theory]
  [InlineData(0)]
  [InlineData(201)]
  public async Task An_out_of_range_limit_is_a_400(int limit)
  {
    var (controller, log) = Controller(AuthRoles.Admin, AuthRoles.Owner);
    var response = await controller.Search(new AdminAuditQueryReq { Limit = limit });
    response.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    log.Searches.Should().Be(0);
  }

  [Fact]
  public void The_controller_has_one_get_action_behind_the_admin_policy_and_no_write_endpoint()
  {
    var actions = typeof(AdminAuditController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
      .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any()).ToArray();
    actions.Should().ContainSingle();
    actions[0].GetCustomAttributes<HttpMethodAttribute>().SelectMany(a => a.HttpMethods).Should().Equal("GET");
    actions[0].GetCustomAttribute<AuthorizeAttribute>()!.Policy.Should().Be(AuthPolicies.OnlyOwner);
    typeof(AdminAuditController).GetCustomAttribute<RouteAttribute>()!.Template.Should().Be("api/v{version:apiVersion}/admin/audit");
    typeof(IAdminAuditLog).GetMethods().Select(m => m.Name).Should().BeEquivalentTo(["Record", "Search"], "no update or delete exists");
  }

  // ---------------------------------------------------------------- who the trail records as the actor

  private static (string, string) Actor(bool authenticated, string? name, params string[] roles)
  {
    var http = new DefaultHttpContext();
    if (authenticated)
      http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name ?? "")], "Bearer"));
    return new HttpAdminAuditActor(new HttpContextAccessor { HttpContext = http }, new FakeAuthHelper(roles)).Current();
  }

  [Fact]
  public void The_actor_is_tin_whenever_the_token_carries_tin_else_admin_else_user_else_system()
  {
    Actor(true, "m2m-tin", AuthRoles.Tin, AuthRoles.Admin).Should().Be(("m2m-tin", AdminAuditActorKinds.Tin));
    Actor(true, "staff-1", AuthRoles.Admin).Should().Be(("staff-1", AdminAuditActorKinds.Admin));
    Actor(true, "customer-1").Should().Be(("customer-1", AdminAuditActorKinds.User));
    Actor(false, null).Should().Be(("system", AdminAuditActorKinds.System));
  }
}
