using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using App.Error.V1;
using App.Modules.ServiceSwitches.API.V1;
using App.StartUp.Options;
using App.StartUp.Services.Auth;
using Domain.ServiceSwitch;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.ServiceSwitches;

// The pause button endpoints: who may call them, what they accept, what they answer (the wire contract).
public class ServiceControllerTests
{
  private const string ProblemKey = "DomainProblemContext";

  private sealed class Auth : IAuthHelper
  {
    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => ["admin"];
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => true;
    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => true;
    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }

  private sealed class Status : IServiceStatusReader
  {
    public ServiceStatus Value { get; set; } = ServiceStatus.Open;
    public int Invalidated;
    public Task<ServiceStatus> Status_() => Task.FromResult(Value);
    Task<ServiceStatus> IServiceStatusReader.Status() => Task.FromResult(Value);
    public void Invalidate() => Invalidated++;
  }

  private sealed class Snap<T>(T value) : IOptionsSnapshot<T> where T : class
  {
    public T Value => value;
    public T Get(string? name) => value;
  }

  private static ServiceController Make(FakeSwitchStore db, Status? status = null, string sub = "admin-1") => new(db, status ?? new Status(), new Auth())
  {
    ControllerContext = new ControllerContext
    {
      HttpContext = new DefaultHttpContext
      {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, sub)], "test")),
      },
    },
  };

  private static int Code<T>(ActionResult<T> r) =>
    r.Result switch { StatusCodeResult s => s.StatusCode, ObjectResult o => o.StatusCode ?? 200, _ => 0 };

  private static T Body<T>(ActionResult<T> r) => r.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<T>().Subject;

  private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

  // ------------------------------------------------------------------ who may call

  [Fact]
  public void The_status_read_is_anonymous_and_both_admin_endpoints_need_OnlyAdmin()
  {
    var t = typeof(ServiceController);
    t.GetCustomAttribute<AuthorizeAttribute>().Should().BeNull("no blanket policy on the controller");
    t.GetMethod("Switches")!.GetCustomAttribute<AllowAnonymousAttribute>().Should().NotBeNull();
    t.GetMethod("Switches")!.GetCustomAttribute<AuthorizeAttribute>().Should().BeNull();
    foreach (var name in new[] { "History", "Set" })
      t.GetMethod(name)!.GetCustomAttribute<AuthorizeAttribute>()!.Policy.Should().Be("OnlyAdmin", name);
    // (the policy itself - admins and owners in, everyone else out - is proven by RolePolicyMatrixTests)
  }

  // ------------------------------------------------------------------ GET Service/switches

  [Theory]
  [InlineData(true, true, true, true, true, true)]
  [InlineData(true, true, false, true, false, true)]
  [InlineData(true, true, true, false, true, false)]
  [InlineData(false, true, true, true, false, true)]
  [InlineData(true, false, true, true, true, false)]
  public async Task The_public_status_is_config_and_database_together(
    bool cfgDep, bool cfgBook, bool dbDep, bool dbBook, bool depositsOut, bool bookingsOut)
  {
    var c = Make(new FakeSwitchStore(), new Status { Value = new ServiceStatus(dbDep, dbBook) });
    var res = Body(await c.Switches(
      new Snap<PaymentOption>(new PaymentOption { DepositsEnabled = cfgDep }),
      new Snap<BookingOption>(new BookingOption { NewBookingsEnabled = cfgBook })));
    res.Should().Be(new ServiceStatusRes(depositsOut, bookingsOut));
    JsonSerializer.Serialize(res, Web).Should().Be($"{{\"depositsEnabled\":{depositsOut.ToString().ToLowerInvariant()},\"newBookingsEnabled\":{bookingsOut.ToString().ToLowerInvariant()}}}");
  }

  // ------------------------------------------------------------------ PUT Service/switches/{key}

  [Fact]
  public async Task A_pause_flips_the_switch_with_the_callers_sub_and_the_trimmed_reason_and_answers_the_history_shape()
  {
    var db = new FakeSwitchStore();
    var status = new Status();
    var c = Make(db, status, "owner-7");
    var r = await c.Set("deposits", new SetServiceSwitchReq(false, "  gateway maintenance  "));

    Code(r).Should().Be(200);
    db.Flips.Should().ContainSingle().Which.Should().Be(("deposits", false, "gateway maintenance", "owner-7"));
    status.Invalidated.Should().Be(1, "this pod reads the database again at once");
    var body = Body(r);
    body.Deposits.Enabled.Should().BeFalse();
    body.NewBookings.Enabled.Should().BeTrue();
    body.History.Should().ContainSingle().Which.Should().Match<ServiceSwitchHistoryItemRes>(h =>
      h.Key == "deposits" && !h.Enabled && h.Action == "paused" && h.ChangedBy == "owner-7" && h.Reason == "gateway maintenance");
  }

  [Fact]
  public async Task A_resume_of_the_bookings_switch_uses_the_new_bookings_key()
  {
    var db = FakeSwitchStore.Paused("new_bookings");
    var r = await Make(db).Set("new_bookings", new SetServiceSwitchReq(true, "all clear"));
    Code(r).Should().Be(200);
    db.Flips.Should().ContainSingle().Which.Should().Be(("new_bookings", true, "all clear", "admin-1"));
    Body(r).History[0].Action.Should().Be("resumed");
  }

  [Theory]
  [InlineData("nope", true, "a good reason")]
  [InlineData("deposits", true, null)]
  [InlineData("deposits", true, "")]
  [InlineData("deposits", true, "   ")]
  [InlineData("deposits", true, "ab")]
  [InlineData("deposits", true, "  ab  ")]
  [InlineData("deposits", null, "a good reason")]
  public async Task A_bad_key_reason_or_missing_enabled_is_a_400_and_nothing_changes(string key, bool? enabled, string? reason)
  {
    var db = FakeSwitchStore.Paused("deposits");
    var status = new Status();
    var c = Make(db, status);
    var r = await c.Set(key, new SetServiceSwitchReq(enabled, reason));
    Code(r).Should().Be(400);
    db.Flips.Should().BeEmpty();
    status.Invalidated.Should().Be(0);
  }

  [Fact]
  public async Task A_reason_is_accepted_from_three_to_five_hundred_characters_after_trimming()
  {
    foreach (var (reason, ok) in new[] { ("abc", true), (new string('x', 500), true), (new string('x', 501), false), (" " + new string('x', 500) + " ", true) })
    {
      var db = new FakeSwitchStore();
      Code(await Make(db).Set("deposits", new SetServiceSwitchReq(false, reason))).Should().Be(ok ? 200 : 400, reason.Length.ToString());
    }
  }

  [Fact]
  public async Task Flipping_to_the_state_it_is_already_in_is_a_409_unchanged_and_leaves_no_trace()
  {
    var db = new FakeSwitchStore();
    var status = new Status();
    var c = Make(db, status);
    var r = await c.Set("deposits", new SetServiceSwitchReq(true, "already open"));
    Code(r).Should().Be(409);
    c.HttpContext.Items[ProblemKey].Should().BeOfType<ServiceSwitchProblem>().Which.Code.Should().Be("unchanged");
    db.Flips.Should().BeEmpty();
    status.Invalidated.Should().Be(0);
  }

  [Fact]
  public async Task A_second_pause_of_a_paused_switch_is_a_409_too()
  {
    var db = FakeSwitchStore.Paused("deposits");
    Code(await Make(db).Set("deposits", new SetServiceSwitchReq(false, "again"))).Should().Be(409);
  }

  // ------------------------------------------------------------------ GET Service/switches/history

  [Fact]
  public async Task The_history_answers_both_switches_and_the_list_in_the_contract_shape()
  {
    var db = FakeSwitchStore.Paused("deposits");
    await db.Flip("new_bookings", false, "first", "alice");
    await db.Flip("new_bookings", true, "second", "bob");
    var res = Body(await Make(db).History());

    var json = JsonSerializer.Serialize(res, Web);
    using var doc = JsonDocument.Parse(json);
    var root = doc.RootElement;
    root.EnumerateObject().Select(p => p.Name).Should().Equal("deposits", "newBookings", "history");
    root.GetProperty("deposits").EnumerateObject().Select(p => p.Name).Should().Equal("enabled", "changedAt", "changedBy", "reason");
    root.GetProperty("deposits").GetProperty("enabled").GetBoolean().Should().BeFalse();
    root.GetProperty("deposits").GetProperty("changedAt").GetString().Should().EndWith("Z", "ISO-8601 UTC");
    // a switch that never changed: enabled with nulls
    root.GetProperty("newBookings").GetProperty("enabled").GetBoolean().Should().BeTrue();
    root.GetProperty("newBookings").GetProperty("changedAt").ValueKind.Should().Be(JsonValueKind.Null);
    root.GetProperty("newBookings").GetProperty("changedBy").ValueKind.Should().Be(JsonValueKind.Null);
    root.GetProperty("newBookings").GetProperty("reason").ValueKind.Should().Be(JsonValueKind.Null);
    var first = root.GetProperty("history")[0];
    first.EnumerateObject().Select(p => p.Name).Should().Equal("key", "enabled", "action", "changedAt", "changedBy", "reason");
    first.GetProperty("key").GetString().Should().Be("new_bookings");
    first.GetProperty("action").GetString().Should().Be("resumed", "newest first");
    first.GetProperty("changedBy").GetString().Should().Be("bob");
  }
}
