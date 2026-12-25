using System.Security.Claims;
using System.Text;
using System.Text.Json;
using App.Error;
using App.Error.V1;
using App.Modules.Bookings.API.V1;
using App.Modules.Payments.API.V1;
using App.Modules.Payments.Airwallex;
using App.StartUp.Options;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain;
using Domain.Payment;
using Domain.ServiceSwitch;
using Domain.User;
using Domain.Wallet;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.ServiceSwitches;

namespace UnitTest.Payments;

// BunnyBooker wind-down kill switches: Payment:DepositsEnabled and Booking:NewBookingsEnabled.
// Both default TRUE (nothing changes until radon sets them). Off = 409 with a stable code on the
// ONE route that starts a top-up (POST Payment/{walletId}) and the ONE customer route that
// creates a booking (POST Booking/{userId}/purchase). Everything else must keep working.
public class WindDownKillSwitchTests
{
  private static readonly Guid Wallet = Guid.Parse("00000000-0000-0000-0000-00000000000a");
  private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

  // App.StartUp.Registry.Constants.ProblemContextKey is internal to App
  private const string ProblemKey = "DomainProblemContext";

  // ------------------------------------------------------------------ helpers

  internal sealed class Snap<T>(T value) : IOptionsSnapshot<T> where T : class
  {
    public T Value => value;
    public T Get(string? name) => value;
  }

  private static IOptionsSnapshot<PaymentOption> Pay(bool depositsEnabled) =>
    new Snap<PaymentOption>(new PaymentOption { DepositsEnabled = depositsEnabled });

  // the database side: nothing paused
  private static FakeSwitchStore Open() => new();

  private static IOptionsSnapshot<BookingOption> Book(bool enabled) =>
    new Snap<BookingOption>(new BookingOption { NewBookingsEnabled = enabled });

  private sealed class Auth(string role) : IAuthHelper
  {
    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => [role];
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => scopes.All(x => x == role);
    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => scopes.Any(x => x == role);
    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }

  private static ControllerContext Ctx(string sub, byte[]? body = null, Action<HttpRequest>? req = null)
  {
    var http = new DefaultHttpContext
    {
      User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, sub)], "test")),
    };
    if (body != null)
    {
      http.Request.Method = "POST";
      http.Request.Body = new MemoryStream(body);
      http.Request.ContentLength = body.Length;
    }
    req?.Invoke(http.Request);
    return new ControllerContext { HttpContext = http };
  }

  private static int Status<T>(ActionResult<T> r) =>
    r.Result switch { StatusCodeResult s => s.StatusCode, ObjectResult o => o.StatusCode ?? 200, _ => 0 };

  private static ServiceClosed Problem<T>(ControllerBase c, ActionResult<T> r)
  {
    Status(r).Should().Be(409);
    return c.HttpContext.Items[ProblemKey].Should().BeOfType<ServiceClosed>().Subject;
  }

  // ------------------------------------------------------------------ defaults + config

  [Fact]
  public void Both_switches_default_to_enabled_so_nothing_changes_until_radon_sets_them()
  {
    new PaymentOption().DepositsEnabled.Should().BeTrue();
    new BookingOption().NewBookingsEnabled.Should().BeTrue();
    BookingOption.Key.Should().Be("Booking");
    PaymentOption.Key.Should().Be("Payment");
  }

  [Theory]
  [InlineData("App/Config")]
  [InlineData("infra/api_chart/app")]
  [InlineData("infra/migration_chart/app")]
  public async Task Every_settings_copy_enables_both_switches_and_the_schema_knows_them(string folder)
  {
    var dir = AppContext.BaseDirectory;
    while (dir != null && !File.Exists(Path.Combine(dir, "App", "Config", "settings.yaml")))
      dir = Path.GetDirectoryName(dir);
    var config = Path.Combine(dir!, folder);
    var yaml = await File.ReadAllTextAsync(Path.Combine(config, "settings.yaml"));
    yaml.Should().Contain("  DepositsEnabled: true", folder).And.Contain("  NewBookingsEnabled: true", folder);
    foreach (var landscape in new[] { "lapras", "pichu", "pikachu", "raichu", "tauros" })
      (await File.ReadAllTextAsync(Path.Combine(config, $"settings.{landscape}.yaml")))
        .Should().NotContain("DepositsEnabled", $"{folder} {landscape}").And.NotContain("NewBookingsEnabled", $"{folder} {landscape}");

    // the schema forbids unknown keys, so it must describe both
    var shipped = await NJsonSchema.JsonSchema.FromFileAsync(Path.Combine(config, "schema.json"));
    shipped.Definitions["Payment"].Properties["DepositsEnabled"].Type.Should().Be(NJsonSchema.JsonObjectType.Boolean);
    shipped.Definitions["Booking"].Properties["NewBookingsEnabled"].Type.Should().Be(NJsonSchema.JsonObjectType.Boolean);
    shipped.Properties["Booking"].Reference.Should().BeSameAs(shipped.Definitions["Booking"]);
  }

  // ------------------------------------------------------------------ deposits: the one start route

  private sealed class PayRig
  {
    public List<Guid> Created { get; } = [];
    public PaymentController Controller { get; }

    public PayRig(string sub = "user-A", string role = "customer", FakePay? pay = null, AirwallexWebhookService? web = null)
    {
      Controller = new PaymentController(
        pay ?? new FakePay(Created), new FakeWallets(), new SearchPaymentQueryValidator(),
        new CreatePaymentReqValidator(), web!, new Auth(role))
      {
        ControllerContext = Ctx(sub),
      };
    }
  }

  [Fact]
  public async Task With_deposits_off_a_top_up_is_refused_with_deposits_disabled_and_no_gateway_intent()
  {
    var rig = new PayRig();
    var r = await rig.Controller.CreatePayment(Wallet, "user-A", new CreatePaymentReq(10m, "SGD"), Pay(false), Open());
    var problem = Problem(rig.Controller, r);
    problem.Id.Should().Be("deposits_disabled");
    problem.Code.Should().Be("deposits_disabled");
    problem.Detail.Should().Contain("Top-ups are closed");
    rig.Created.Should().BeEmpty("no payment intent may be created at the gateway");
  }

  [Theory]
  [InlineData("user-A", "customer")]
  [InlineData("admin-1", "admin")]
  public async Task The_closed_switch_answers_the_same_to_everyone_and_runs_before_any_other_check(string sub, string role)
  {
    var rig = new PayRig(sub, role);
    // even a request that would otherwise be 403 (someone else's wallet) or invalid is told "closed"
    var r = await rig.Controller.CreatePayment(Wallet, "user-B", new CreatePaymentReq(0.01m, "USD"), Pay(false), Open());
    Problem(rig.Controller, r).Code.Should().Be("deposits_disabled");
    rig.Created.Should().BeEmpty();
  }

  [Fact]
  public async Task With_deposits_on_a_top_up_still_works_exactly_as_before()
  {
    var rig = new PayRig();
    var r = await rig.Controller.CreatePayment(Wallet, "user-A", new CreatePaymentReq(10m, "SGD"), Pay(true), Open());
    Status(r).Should().Be(200);
    rig.Created.Should().Equal(Wallet);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task GET_limits_tells_the_client_whether_deposits_are_enabled(bool enabled)
  {
    var rig = new PayRig();
    var res = (await rig.Controller.Limits(Pay(enabled), Open())).Result.Should().BeOfType<OkObjectResult>().Subject
      .Value.Should().BeOfType<PaymentLimitsRes>().Subject;
    res.DepositsEnabled.Should().Be(enabled);
    res.MinDepositAmount.Should().Be(5m);
  }

  [Fact]
  public void The_limits_wire_shape_carries_depositsEnabled_in_camelCase()
  {
    var json = JsonSerializer.Serialize(new PaymentLimitsRes(5m, "SGD", 5m, 5m, false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
    using var doc = JsonDocument.Parse(json);
    doc.RootElement.GetProperty("depositsEnabled").GetBoolean().Should().BeFalse();
  }

  // ------------------------------------------------------------------ a payment started earlier still credits

  private static readonly AirwallexHmacCalculator Calc = new(
    Options.Create(new PaymentOption
    {
      Airwallex = new AirwallexOption { WebhookKey = "killswitch-key", ApiKey = "", BaseAddress = "", ClientId = "" },
    }));

  private static string Ts(DateTimeOffset t) => t.ToUnixTimeMilliseconds().ToString();

  [Fact]
  public async Task A_webhook_for_an_earlier_payment_still_credits_when_deposits_are_off()
  {
    var paymentId = Guid.NewGuid();
    var pay = new FakePay([]) { KnownPayment = paymentId };
    var web = new AirwallexWebhookService(pay, null!, new AirwallexEventAdapter(), Calc,
      NullLogger<AirwallexWebhookService>.Instance, eventStore: new WebhookIngressTests.MemoryEventStore())
    { UtcNow = () => Now };
    var rig = new PayRig(pay: pay, web: web);

    // deposits are OFF for new top-ups ...
    var refused = await rig.Controller.CreatePayment(Wallet, "user-A", new CreatePaymentReq(10m, "SGD"), Pay(false), Open());
    Problem(rig.Controller, refused).Code.Should().Be("deposits_disabled");

    // ... but the gateway's payment_intent.succeeded for the intent made BEFORE the switch credits the wallet
    var raw = Encoding.UTF8.GetBytes($$"""
      { "id": "evt_ks_1", "name": "payment_intent.succeeded", "created_at": "2026-12-18T11:59:50+0000",
        "data": { "object": { "id": "int_1", "request_id": "{{paymentId}}", "status": "SUCCEEDED",
          "amount": 10, "captured_amount": 10, "currency": "SGD", "merchant_order_id": "{{paymentId}}",
          "updated_at": "2026-12-18T11:59:49+0000" } } }
      """);
    var ts = Ts(Now);
    rig.Controller.ControllerContext = Ctx("gateway", raw, r =>
    {
      r.Headers["x-timestamp"] = ts;
      r.Headers["x-signature"] = Calc.Compute(ts, raw).SuccessOrDefault()!;
    });
    var result = await rig.Controller.Webhook();

    result.Should().BeOfType<NoContentResult>();
    pay.Completed.Should().ContainSingle().Which.Should().Be(paymentId, "the earlier payment is credited even with deposits off");
  }

  // the file without its // comment lines
  private static async Task<string> CodeOf(string file) =>
    string.Join("\n", (await File.ReadAllLinesAsync(file)).Where(l => !l.TrimStart().StartsWith("//")));

  [Fact]
  public async Task Only_the_create_route_and_the_limits_read_look_at_the_deposit_switch()
  {
    // webhook, sync, reconcile, auto-credit, withdrawals and admin routes must never read it:
    // a switch read anywhere else could strand a payment that already took the customer's money
    var root = AppContext.BaseDirectory;
    while (root != null && !File.Exists(Path.Combine(root, "App", "Config", "settings.yaml")))
      root = Path.GetDirectoryName(root);
    var readers = new List<string>();
    foreach (var file in Directory.EnumerateFiles(Path.Combine(root!, "App"), "*.cs", SearchOption.AllDirectories)
               .Concat(Directory.EnumerateFiles(Path.Combine(root!, "Domain"), "*.cs", SearchOption.AllDirectories)))
    {
      if ((await CodeOf(file)).Contains("DepositsEnabled")) readers.Add(Path.GetFileName(file));
    }
    // ServiceController answers the public status; ServiceGate is the one place config and the database switch meet.
    // The two guards and the two client reads go through ServiceGate (see the holders check below).
    readers.Should().BeEquivalentTo(
      ["PaymentModel.cs", "PaymentOption.cs", "ServiceController.cs", "ServiceGate.cs", "ServiceSwitch.cs"]);

    var createUsers = new List<string>();
    foreach (var file in Directory.EnumerateFiles(Path.Combine(root!, "App"), "*.cs", SearchOption.AllDirectories))
      if ((await CodeOf(file)).Contains("NewBookingsEnabled")) createUsers.Add(Path.GetFileName(file));
    createUsers.Should().BeEquivalentTo(
      ["BookingModel.cs", "BookingOption.cs", "ServiceController.cs", "ServiceGate.cs"]);

    // the database side: only the two guards, the two client reads, the admin endpoints and the switch plumbing
    // itself may hold a store or the status reader. A webhook, sync, reconcile, withdrawal, cancel, refund, tin or
    // other admin route that took one could strand money that already moved.
    var holders = new List<string>();
    foreach (var file in Directory.EnumerateFiles(Path.Combine(root!, "App"), "*.cs", SearchOption.AllDirectories)
               .Concat(Directory.EnumerateFiles(Path.Combine(root!, "Domain"), "*.cs", SearchOption.AllDirectories)))
    {
      var code = await CodeOf(file);
      if (code.Contains("IServiceSwitchStore") || code.Contains("IServiceStatusReader") || code.Contains("ServiceGate"))
        holders.Add(Path.GetFileName(file));
    }
    holders.Should().BeEquivalentTo([
      "PaymentController.cs", "BookingController.cs", "ServiceController.cs", "ServiceGate.cs", "ServiceSwitch.cs",
      "ServiceSwitchStore.cs", "ServiceStatusCache.cs", "DomainServices.cs",
    ]);
  }

  // ------------------------------------------------------------------ bookings: the one customer create route

  private static BookingController Bookings(string sub, string role)
  {
    var c = new BookingController(
      null!, null!, new CreateBookingReqValidator(), null!, null!, null!, null!, null!, null!, null!, null!, null!,
      null!, null!, null!, Options.Create(new TerminatorOption { QueueName = "q", MinBuffer = 0 }),
      Options.Create(new RecoveryOption()), null!, null!, NullLogger<BookingController>.Instance,
      null!, null!, null!, new Auth(role))
    { ControllerContext = Ctx(sub) };
    return c;
  }

  // not a valid request: if the gate lets the call through the real validator answers 400, no mocks needed
  private static CreateBookingReq Invalid() =>
    new("not-a-date", "08:30:00", "JToW", new BookingPassengerReq("Jane Doe", "F", "10-08-2030", "E1234567"), null);

  [Fact]
  public async Task With_new_bookings_off_a_customer_purchase_is_refused_with_bookings_disabled()
  {
    var c = Bookings("user-A", "customer");
    var r = await c.Purchase("user-A", Invalid(), Book(false), Open());
    var problem = Problem(c, r);
    problem.Code.Should().Be("bookings_disabled");
    problem.Detail.Should().Contain("New bookings are closed");
  }

  [Fact]
  public async Task With_new_bookings_off_an_admin_buying_for_themselves_is_closed_too()
  {
    var c = Bookings("admin-1", "admin");
    var r = await c.Purchase("admin-1", Invalid(), Book(false), Open());
    Problem(c, r).Code.Should().Be("bookings_disabled");
  }

  [Fact]
  public async Task With_new_bookings_off_an_admin_assisted_purchase_for_another_user_is_not_a_customer_route()
  {
    var c = Bookings("admin-1", "admin");
    var r = await c.Purchase("user-B", Invalid(), Book(false), Open());
    Status(r).Should().Be(400, "the gate passed and the real validator rejected the malformed date");
    c.HttpContext.Items[ProblemKey].Should().NotBeOfType<ServiceClosed>();
  }

  [Fact]
  public async Task With_new_bookings_on_a_customer_purchase_reaches_the_normal_checks()
  {
    var c = Bookings("user-A", "customer");
    var r = await c.Purchase("user-A", Invalid(), Book(true), Open());
    Status(r).Should().Be(400);
    c.HttpContext.Items[ProblemKey].Should().NotBeOfType<ServiceClosed>();
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task GET_booking_availability_tells_the_client_whether_new_bookings_are_enabled(bool enabled)
  {
    var res = (await Bookings("user-A", "customer").Availability(Book(enabled), Open())).Result
      .Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<BookingAvailabilityRes>().Subject;
    res.NewBookingsEnabled.Should().Be(enabled);
    var json = JsonSerializer.Serialize(res, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    json.Should().Be($"{{\"newBookingsEnabled\":{enabled.ToString().ToLowerInvariant()}}}");
  }

  [Fact]
  public void Cancel_terminate_refund_prioritize_and_the_tin_buy_routes_take_no_kill_switch()
  {
    // only Purchase asks for the booking options; every route that finishes, cancels or pays for an
    // existing booking (and tin buying a pending one) is untouched by the switch
    var asking = typeof(BookingController).GetMethods()
      .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(IOptionsSnapshot<BookingOption>)))
      .Select(m => m.Name).OrderBy(x => x).ToArray();
    asking.Should().Equal("Availability", "Purchase");
    var switchAsking = typeof(BookingController).GetMethods()
      .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(IServiceSwitchStore)))
      .Select(m => m.Name).OrderBy(x => x).ToArray();
    switchAsking.Should().Equal("Availability", "Purchase");

    var payAsking = typeof(PaymentController).GetMethods()
      .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(IOptionsSnapshot<PaymentOption>)))
      .Select(m => m.Name).OrderBy(x => x).ToArray();
    payAsking.Should().Equal("CreatePayment", "Limits");
    typeof(PaymentController).GetMethods()
      .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(IServiceSwitchStore)))
      .Select(m => m.Name).OrderBy(x => x).Should().Equal("CreatePayment", "Limits");
  }

  // ------------------------------------------------------------------ the pause buttons (database switch)

  [Fact]
  public async Task A_deposit_pause_refuses_the_very_next_top_up_and_a_resume_reopens_it_with_no_cache_between()
  {
    var rig = new PayRig();
    var db = new FakeSwitchStore();

    (await rig.Controller.CreatePayment(Wallet, "user-A", new CreatePaymentReq(10m, "SGD"), Pay(true), db)).Should().NotBeNull();
    rig.Created.Should().HaveCount(1);

    await db.Flip(ServiceSwitchKeys.Deposits, false, "paused for a check", "admin-1");
    var refused = await rig.Controller.CreatePayment(Wallet, "user-A", new CreatePaymentReq(10m, "SGD"), Pay(true), db);
    Problem(rig.Controller, refused).Code.Should().Be("deposits_disabled");
    rig.Created.Should().HaveCount(1, "no gateway intent after the pause");

    await db.Flip(ServiceSwitchKeys.Deposits, true, "all clear", "admin-1");
    rig.Controller.HttpContext.Items.Remove(ProblemKey);
    var reopened = await rig.Controller.CreatePayment(Wallet, "user-A", new CreatePaymentReq(10m, "SGD"), Pay(true), db);
    Status(reopened).Should().Be(200);
    rig.Created.Should().HaveCount(2);
    db.Reads.Should().Be(3, "every call read the switch itself: nothing was cached");
  }

  [Fact]
  public async Task The_deposit_guard_reads_the_deposits_switch_and_nothing_else()
  {
    var rig = new PayRig();
    var db = FakeSwitchStore.Paused(ServiceSwitchKeys.NewBookings);
    var r = await rig.Controller.CreatePayment(Wallet, "user-A", new CreatePaymentReq(10m, "SGD"), Pay(true), db);
    Status(r).Should().Be(200, "pausing bookings must not close top-ups");
    db.Asked.Should().Equal(ServiceSwitchKeys.Deposits);
  }

  [Fact]
  public async Task Config_off_is_a_hard_floor_for_top_ups_whatever_the_database_says()
  {
    var rig = new PayRig();
    var db = new FakeSwitchStore(); // the database says OPEN
    var r = await rig.Controller.CreatePayment(Wallet, "user-A", new CreatePaymentReq(10m, "SGD"), Pay(false), db);
    Problem(rig.Controller, r).Code.Should().Be("deposits_disabled");
    db.Reads.Should().Be(0, "config off decides alone: the database is not even asked");
  }

  [Fact]
  public async Task A_failing_database_read_leaves_top_ups_open()
  {
    var rig = new PayRig();
    var db = new FakeSwitchStore { Failing = true };
    db.Closed.Add(ServiceSwitchKeys.Deposits);
    Status(await rig.Controller.CreatePayment(Wallet, "user-A", new CreatePaymentReq(10m, "SGD"), Pay(true), db)).Should().Be(200);
  }

  [Fact]
  public async Task A_bookings_pause_refuses_the_very_next_customer_purchase_and_a_resume_reopens_it()
  {
    var c = Bookings("user-A", "customer");
    var db = new FakeSwitchStore();
    Status(await c.Purchase("user-A", Invalid(), Book(true), db)).Should().Be(400, "open: the normal checks answer");

    await db.Flip(ServiceSwitchKeys.NewBookings, false, "paused for a check", "admin-1");
    Problem(c, await c.Purchase("user-A", Invalid(), Book(true), db)).Code.Should().Be("bookings_disabled");

    await db.Flip(ServiceSwitchKeys.NewBookings, true, "all clear", "admin-1");
    c.HttpContext.Items.Remove(ProblemKey);
    Status(await c.Purchase("user-A", Invalid(), Book(true), db)).Should().Be(400);
    db.Reads.Should().Be(3, "every call read the switch itself: nothing was cached");
    db.Asked.Should().OnlyContain(k => k == ServiceSwitchKeys.NewBookings);
  }

  [Fact]
  public async Task A_bookings_pause_keeps_an_admin_buying_for_another_user_open_and_closes_a_self_purchase()
  {
    var c = Bookings("admin-1", "admin");
    var db = FakeSwitchStore.Paused(ServiceSwitchKeys.NewBookings);
    Status(await c.Purchase("user-B", Invalid(), Book(true), db)).Should().Be(400, "staff-assisted purchase is not a customer route");
    db.Reads.Should().Be(0);
    Problem(c, await c.Purchase("admin-1", Invalid(), Book(true), db)).Code.Should().Be("bookings_disabled");
  }

  [Fact]
  public async Task A_deposits_pause_does_not_close_bookings()
  {
    var c = Bookings("user-A", "customer");
    var db = FakeSwitchStore.Paused(ServiceSwitchKeys.Deposits);
    Status(await c.Purchase("user-A", Invalid(), Book(true), db)).Should().Be(400);
  }

  [Fact]
  public async Task Config_off_is_a_hard_floor_for_bookings_whatever_the_database_says()
  {
    var c = Bookings("user-A", "customer");
    var db = new FakeSwitchStore();
    Problem(c, await c.Purchase("user-A", Invalid(), Book(false), db)).Code.Should().Be("bookings_disabled");
    db.Reads.Should().Be(0);
  }

  [Fact]
  public async Task A_failing_database_read_leaves_purchases_open()
  {
    var c = Bookings("user-A", "customer");
    var db = new FakeSwitchStore { Failing = true };
    db.Closed.Add(ServiceSwitchKeys.NewBookings);
    Status(await c.Purchase("user-A", Invalid(), Book(true), db)).Should().Be(400);
  }

  [Theory]
  [InlineData(false, false, false)]
  [InlineData(true, false, false)]
  [InlineData(false, true, false)]
  [InlineData(true, true, true)]
  public async Task The_limits_and_availability_reads_tell_the_effective_value(bool config, bool dbOpen, bool expected)
  {
    var db = new FakeSwitchStore();
    if (!dbOpen) db.Closed.Add(ServiceSwitchKeys.Deposits).Should().BeTrue();
    if (!dbOpen) db.Closed.Add(ServiceSwitchKeys.NewBookings);
    var limits = (await new PayRig().Controller.Limits(Pay(config), db)).Result.Should().BeOfType<OkObjectResult>().Subject
      .Value.Should().BeOfType<PaymentLimitsRes>().Subject;
    limits.DepositsEnabled.Should().Be(expected);
    var avail = (await Bookings("user-A", "customer").Availability(Book(config), db)).Result.Should().BeOfType<OkObjectResult>().Subject
      .Value.Should().BeOfType<BookingAvailabilityRes>().Subject;
    avail.NewBookingsEnabled.Should().Be(expected);
  }

  // ------------------------------------------------------------------ fakes

  private sealed class FakeWallets : IWalletService
  {
    public Task<Result<Wallet?>> Get(Guid id, string? userId) =>
      Task.FromResult<Result<Wallet?>>(id != Wallet || (userId != null && userId != "user-A")
        ? (Wallet?)null
        : new Wallet
        {
          Principal = new WalletPrincipal { Id = id, UserId = "user-A", Record = new WalletRecord { Usable = 0m, WithdrawReserve = 0m, BookingReserve = 0m } },
          User = new UserPrincipal { Id = "user-A", Record = new UserRecord { Username = "user-A" } },
        });

    public Task<Result<IEnumerable<WalletPrincipal>>> Search(WalletSearch search) => throw new NotSupportedException();
    public Task<Result<Wallet?>> GetByUserId(string userId) => throw new NotSupportedException();
  }

  private sealed class FakePay(List<Guid> created) : IPaymentService
  {
    public Guid? KnownPayment { get; init; }
    public List<Guid> Completed { get; } = [];

    private static PaymentPrincipal Principal(Guid id, decimal amount, string status) => new()
    {
      Reference = new PaymentReference { Id = id, ExternalReference = "int_1", Gateway = "Airwallex" },
      Record = new PaymentRecord
      {
        Amount = amount, CapturedAmount = 0m, Currency = "SGD", LastUpdated = DateTime.UtcNow,
        Status = status, AdditionalData = JsonDocument.Parse("{}"),
      },
      CreatedAt = DateTime.UtcNow,
      Statuses = [],
    };

    public Task<Result<(PaymentPrincipal, PaymentSecret)>> Create(Guid walletId, decimal amount, string currency, Guid id)
    {
      created.Add(walletId);
      return Task.FromResult<Result<(PaymentPrincipal, PaymentSecret)>>((Principal(id, amount, "REQUIRES_PAYMENT_METHOD"), new PaymentSecret { Secret = "s" }));
    }

    public Task<Result<Payment?>> GetById(Guid id) =>
      Task.FromResult<Result<Payment?>>(id == KnownPayment
        ? new Payment
        {
          Transaction = null,
          Principal = Principal(id, 10m, "REQUIRES_PAYMENT_METHOD"),
          Wallet = new WalletPrincipal { Id = Wallet, UserId = "user-A", Record = new WalletRecord { Usable = 0m, WithdrawReserve = 0m, BookingReserve = 0m } },
        }
        : (Payment?)null);

    public Task<Result<Payment>> CompleteById(Guid id, PaymentRecord record)
    {
      Completed.Add(id);
      return Task.FromResult<Result<Payment>>(new Payment
      {
        Transaction = null,
        Principal = Principal(id, record.Amount, record.Status),
        Wallet = new WalletPrincipal { Id = Wallet, UserId = "user-A", Record = new WalletRecord { Usable = record.CapturedAmount, WithdrawReserve = 0m, BookingReserve = 0m } },
      });
    }

    public Task<Result<IEnumerable<PaymentPrincipal>>> Search(PaymentSearch search) => throw new NotSupportedException();
    public Task<Result<IEnumerable<CapturedPayment>>> ListCaptured(CapturedPaymentsQuery query) => throw new NotSupportedException();
    public Task<Result<Payment?>> GetByRef(string id) => throw new NotSupportedException();
    public Task<Result<Payment?>> UpdateById(Guid id, PaymentRecord record) => throw new NotSupportedException();
    public Task<Result<Payment?>> UpdateByRef(string reference, PaymentRecord record) => throw new NotSupportedException();
    public Task<Result<Payment>> CompleteByRef(string reference, PaymentRecord record) => throw new NotSupportedException();
    public Task<Result<Unit?>> DeleteById(Guid id) => throw new NotSupportedException();
    public Task<Result<Unit?>> DeleteByRef(string reference) => throw new NotSupportedException();
  }
}
