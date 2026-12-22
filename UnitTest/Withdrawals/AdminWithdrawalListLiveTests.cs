using System.Reflection;
using System.Text.Json;
using App.Modules.Withdrawals.API.V1;
using App.Modules.Withdrawals.Data;
using App.StartUp.Registry;
using CSharp_Result;
using Domain;
using FluentValidation;
using Domain.Withdrawal;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// GET api/v1/admin/withdrawals/list on real Postgres (opt-in: ZINC_TEST_POSTGRES_BIN): the shape, the filters, the order,
// and that the number of SQL commands does not grow with the number of rows. Synthetic rows only.
public class AdminWithdrawalListLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  internal sealed class NoFee(decimal fee = 0m) : IFeeCalculator
  {
    public Task<Result<FeeSpec>> Current(FeeType type) => Task.FromResult<Result<FeeSpec>>(new FeeSpec { Percentage = 0m, FlatAmount = fee });
    public Task<Result<decimal>> Compute(FeeType type, decimal amount) => Task.FromResult<Result<decimal>>(fee);
  }

  internal sealed class CommandCounter : ILoggerProvider, ILogger
  {
    public List<string> Sql { get; } = [];
    public ILogger CreateLogger(string categoryName) => this;
    public bool IsEnabled(LogLevel level) => true;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
    {
      if (id == RelationalEventId.CommandExecuted) Sql.Add(formatter(state, error));
    }
    public void Dispose() { }
  }

  private async Task<(AdminListPage Page, int Commands)> List(WithdrawalSearch search, string? text = null)
  {
    using var commands = new CommandCounter();
    using var logging = LoggerFactory.Create(b => b.AddProvider(commands));
    await using var db = pg.Context(logging);
    var page = await new AdminWithdrawalListReader(db, new NoFee()).List(search, text, 180, CancellationToken.None);
    return (page, commands.Sql.Count);
  }

  private static WithdrawalSearch For(string user, int limit = 50, int skip = 0) =>
    new() { UserId = user, Limit = limit, Skip = skip };

  private async Task Exec(FormattableString sql)
  {
    await using var db = pg.Context();
    await db.Database.ExecuteSqlInterpolatedAsync(sql);
  }

  // the slice keeps its own copy of the top-up date (taken when the withdrawal was created)
  private async Task Age(Guid lot, double days) =>
    await Exec($"UPDATE \"WithdrawalLegSlices\" SET \"PieceCreatedAt\" = {DateTime.UtcNow.AddDays(-days)} WHERE \"LotId\" = {lot}");

  [LocalPostgresFact]
  public async Task A_pieces_row_carries_the_customer_the_money_every_leg_and_the_deadline()
  {
    var rig = await NewRig();
    var cardA = await rig.Card(60, brand: "visa", last4: "4242");
    var cardB = await rig.Card(40, brand: "mastercard", last4: "5555");
    var payNow = await rig.PayNow(30);
    await rig.Create((cardA, 60), (cardB, 40));
    await rig.Create((payNow, 20));
    await Age(cardA.Lot, 100);

    var (page, _) = await List(For(rig.User));
    page.Total.Should().Be(2);
    var two = page.Rows.Single(r => r.Withdrawal.Principal.Legs.Count == 2);
    var res = two.ToRes(177, 180, DateTime.UtcNow);

    res.User.Should().Be(new AdminListUserRes(rig.User, rig.User));
    res.WalletId.Should().Be(rig.Wallet);
    res.Amount.Should().Be(100m);
    (res.Fee, res.Net).Should().Be((2.5m, 97.5m));
    res.Principal.Flow.Should().Be("Pieces");
    res.Legs.Should().HaveCount(2);
    res.Legs.Select(l => (l.Card!.Brand, l.Card.Last4, l.Gross)).Should().BeEquivalentTo(new[] { ("visa", "4242", 60m), ("mastercard", "5555", 40m) });
    res.Legs.SelectMany(l => l.Slices).Select(s => s.PieceCreatedAt).Min().Should().BeCloseTo(DateTime.UtcNow.AddDays(-100), TimeSpan.FromMinutes(5));
    res.Deadline.Should().NotBeNull();
    (res.Deadline!.Basis, res.Deadline.Urgent, res.Deadline.DaysLeft).Should().Be(("pieces", false, 77));
    res.Flags.Should().BeEmpty();

    var pn = page.Rows.Single(r => r.Withdrawal.Principal.Legs.Count == 1).ToRes(177, 180, DateTime.UtcNow);
    var leg = pn.Legs.Single();
    (leg.Rail, leg.PayNow!.FullName, leg.PayNow.Phone).Should().Be(("PayNow", "TAN AH KOW", "+65-91234567"));
    pn.Deadline.Should().BeNull("a PayNow-only withdrawal has no card window");
  }

  [LocalPostgresFact]
  public async Task A_card_window_under_7_days_is_flagged_and_a_closed_one_too()
  {
    var rig = await NewRig();
    var urgent = await rig.Card(10);
    var closed = await rig.Card(10);
    await rig.Create((urgent, 10));
    await rig.Create((closed, 10));
    await Age(urgent.Lot, 173);
    await Age(closed.Lot, 190);

    var (page, _) = await List(For(rig.User));
    var flags = page.Rows.Select(r => r.ToRes(177, 180, DateTime.UtcNow))
      .OrderBy(r => r.Deadline!.DaysLeft).Select(r => (r.Deadline!.DaysLeft, r.Deadline.Closed, string.Join(",", r.Flags))).ToArray();
    flags[0].Closed.Should().BeTrue();
    flags[0].Item3.Should().Be("card_window_closed");
    (flags[1].DaysLeft, flags[1].Closed, flags[1].Item3).Should().Be((4, false, "card_window_urgent"));
  }

  [LocalPostgresFact]
  public async Task The_number_of_SQL_commands_does_not_grow_with_the_rows()
  {
    var rig = await NewRig();
    var funds = new List<LegLiveKit.Fund>();
    for (var i = 0; i < 12; i++) funds.Add(await rig.Card(10 + i));
    await rig.Create((funds[0], 10));
    var (_, few) = await List(For(rig.User));
    for (var i = 1; i < 12; i++) await rig.Create((funds[i], 10 + i));
    var (page, many) = await List(For(rig.User));
    page.Rows.Should().HaveCount(12);
    page.Rows.Sum(r => r.Withdrawal.Principal.Legs.Count).Should().Be(12);
    many.Should().Be(few, "no per-row query");
    many.Should().BeLessThanOrEqualTo(6);
  }

  [LocalPostgresFact]
  public async Task Pending_first_oldest_first_then_the_rest_newest_first_and_paging_gives_the_total()
  {
    var rig = await NewRig();
    var f = new List<LegLiveKit.Fund>();
    for (var i = 0; i < 4; i++) f.Add(await rig.Card(10));
    var w = new List<Guid>();
    for (var i = 0; i < 4; i++) w.Add((await rig.Create((f[i], 10))).Id);
    // created oldest -> newest: w0 (4 d), w1 (3 d), w2 (2 d), w3 (1 d); w1 is approved (no longer Pending)
    for (var i = 0; i < 4; i++) await Exec($"UPDATE \"Withdrawals\" SET \"CreatedAt\" = {DateTime.UtcNow.AddDays(-(4 - i))} WHERE \"Id\" = {w[i]}");
    await rig.ApproveOk(w[1]);

    var (page, _) = await List(For(rig.User));
    page.Rows.Select(r => r.Withdrawal.Principal.Id).Should().Equal(w[0], w[2], w[3], w[1]);

    var (second, _) = await List(For(rig.User, limit: 2, skip: 2));
    second.Total.Should().Be(4);
    second.Rows.Select(r => r.Withdrawal.Principal.Id).Should().Equal(w[3], w[1]);
  }

  [LocalPostgresFact]
  public async Task Filters_inProgress_status_amount_and_the_search_text_work_like_the_old_list()
  {
    var rig = await NewRig();
    var a = await rig.Card(30);
    var b = await rig.Card(55.25m);
    var done = (await rig.Create((a, 30))).Id;
    var open = (await rig.Create((b, 55.25m))).Id;
    await Exec($"UPDATE \"Withdrawals\" SET \"Status\" = {(byte)WithdrawStatus.Rejected} WHERE \"Id\" = {done}");

    (await List(For(rig.User))).Page.Total.Should().Be(2);
    (await List(For(rig.User) with { Statuses = [WithdrawStatus.Pending, WithdrawStatus.Processing, WithdrawStatus.RequireManualIntervention] }))
      .Page.Rows.Select(r => r.Withdrawal.Principal.Id).Should().Equal(open);
    (await List(For(rig.User) with { Status = WithdrawStatus.Rejected })).Page.Rows.Single().Withdrawal.Principal.Id.Should().Be(done);
    (await List(For(rig.User) with { Min = 50 })).Page.Total.Should().Be(1);
    // text: the customer's username, the id, the amount; a wildcard is not a wildcard
    (await List(new WithdrawalSearch { Limit = 50 }, rig.User.ToUpperInvariant())).Page.Total.Should().Be(2);
    (await List(new WithdrawalSearch { Limit = 50 }, open.ToString())).Page.Rows.Single().Withdrawal.Principal.Id.Should().Be(open);
    (await List(For(rig.User), "55.25")).Page.Total.Should().Be(1);
    // a new-style payout confirmation sits on the leg (the withdrawal's own ConfirmationNumber stays null)
    await Exec($"UPDATE \"WithdrawalLegs\" SET \"ConfirmationNumber\" = 'LEGCONF-7781' WHERE \"WithdrawalId\" = {open}");
    (await List(new WithdrawalSearch { Limit = 50 }, "legconf-7781")).Page.Rows.Single().Withdrawal.Principal.Id.Should().Be(open);
    (await List(For(rig.User), "%")).Page.Total.Should().Be(0);
    (await List(For(rig.User), "no-such-user")).Page.Total.Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task The_wire_shape_has_no_email_and_the_route_is_admin_only()
  {
    var rig = await NewRig();
    await rig.Create((await rig.Card(20), 20));
    await Exec($"UPDATE \"Users\" SET \"Email\" = 'secret@example.test' WHERE \"Id\" = {rig.User}");
    var (page, _) = await List(For(rig.User));
    var json = JsonSerializer.Serialize(
      new AdminWithdrawalListRes(page.Total, 50, 0, page.Rows.Select(r => r.ToRes(177, 180, DateTime.UtcNow)).ToArray()),
      new JsonSerializerOptions(JsonSerializerDefaults.Web));
    json.Should().NotContain("secret@example.test").And.NotContain("\"email\"");
    var root = JsonDocument.Parse(json).RootElement;
    root.EnumerateObject().Select(p => p.Name).Should().Equal("total", "limit", "skip", "rows");
    root.GetProperty("rows")[0].EnumerateObject().Select(p => p.Name).Should().Equal(
      "principal", "user", "walletId", "amount", "fee", "net", "legs", "refunds", "plannedCards", "deadline", "flags");

    var method = typeof(AdminWithdrawalListController).GetMethod(nameof(AdminWithdrawalListController.List))!;
    method.GetCustomAttributes<AuthorizeAttribute>().Single().Policy.Should().Be(AuthPolicies.OnlyAdmin);
    typeof(AdminWithdrawalListController).GetCustomAttributes<AuthorizeAttribute>().Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task Fifty_rows_with_two_legs_each_are_read_in_one_fixed_set_of_commands_and_fast()
  {
    var rig = await NewRig();
    var funds = new List<LegLiveKit.Fund>();
    for (var i = 0; i < 100; i++) funds.Add(await rig.Card(10));
    for (var i = 0; i < 50; i++) await rig.Create((funds[2 * i], 10), (funds[2 * i + 1], 10));
    await List(For(rig.User)); // warm: model, connection, query plans
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var (page, commands) = await List(For(rig.User));
    var json = JsonSerializer.Serialize(
      new AdminWithdrawalListRes(page.Total, 50, 0, page.Rows.Select(r => r.ToRes(177, 180, DateTime.UtcNow)).ToArray()),
      new JsonSerializerOptions(JsonSerializerDefaults.Web));
    sw.Stop();
    page.Rows.Should().HaveCount(50);
    page.Rows.Sum(r => r.Withdrawal.Principal.Legs.Count).Should().Be(100);
    commands.Should().BeLessThanOrEqualTo(6);
    sw.ElapsedMilliseconds.Should().BeLessThan(500, "read + map + serialise 50 rows; measured on a throwaway local PG");
    var file = Environment.GetEnvironmentVariable("ZINC_LIST_PERF_OUT");
    if (file != null) await File.AppendAllTextAsync(file, $"rows=50 legs=100 commands={commands} ms={sw.ElapsedMilliseconds} bytes={json.Length}\n");
  }

  // Z1: the REAL controller, built by the app's own container (AddDomainServices), answers the route. A lost registration
  // is a 500 for every admin; this is the test that would have caught it.
  [Fact]
  public void The_reader_is_registered_in_the_container()
  {
    var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
    App.Modules.DomainServices.AddDomainServices(services);
    // AutoTrace wraps it, so the plain implementation type is not the descriptor to look for
    services.Should().Contain(d => d.ServiceType == typeof(IAdminWithdrawalListReader));
  }

  [LocalPostgresFact]
  public async Task The_real_controller_from_the_app_container_answers_50_rows_end_to_end()
  {
    var rig = await NewRig();
    var funds = new List<LegLiveKit.Fund>();
    for (var i = 0; i < 100; i++) funds.Add(await rig.Card(10));
    for (var i = 0; i < 50; i++) await rig.Create((funds[2 * i], 10), (funds[2 * i + 1], 10));

    var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
    services.AddLogging();
    services.AddOptions<App.StartUp.Options.WithdrawalOption>();
    services.AddOptions<App.StartUp.Options.Auth.AuthOption>();
    services.AddSingleton<App.StartUp.Services.Auth.IAuthHelper, App.StartUp.Services.Auth.AuthHelper>();
    services.AddValidatorsFromAssemblyContaining<SearchWithdrawalQueryValidator>();
    App.Modules.DomainServices.AddDomainServices(services);
    services.AddScoped<App.StartUp.Database.MainDbContext>(_ => pg.Context());
    await using var provider = services.BuildServiceProvider();

    async Task<(AdminWithdrawalListRes Body, long Ms)> Call()
    {
      using var scope = provider.CreateScope();
      var controller = Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance<AdminWithdrawalListController>(scope.ServiceProvider);
      controller.ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };
      var sw = System.Diagnostics.Stopwatch.StartNew();
      var res = await controller.List(new AdminWithdrawalListQuery(null, rig.User, null, null, null, null, null, null, null, null, 50, 0));
      var json = JsonSerializer.Serialize((res.Result as Microsoft.AspNetCore.Mvc.ObjectResult)?.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
      sw.Stop();
      return (JsonSerializer.Deserialize<AdminWithdrawalListRes>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!, sw.ElapsedMilliseconds);
    }

    await Call(); // warm
    var (body, ms) = await Call();
    body.Rows.Should().HaveCount(50);
    body.Total.Should().Be(50);
    body.Rows.Sum(r => r.Legs.Count).Should().Be(100);
    ms.Should().BeLessThan(500);
    var file = Environment.GetEnvironmentVariable("ZINC_LIST_PERF_OUT");
    if (file != null) await File.AppendAllTextAsync(file, $"controller-from-DI rows=50 legs=100 ms={ms}\n");
  }

  // Z2: a write between the page read and the include reads must not blank the legs of the rows behind it
  [LocalPostgresFact]
  public async Task A_row_that_enters_the_page_during_the_read_does_not_blank_the_other_rows()
  {
    var rig = await NewRig();
    var f = new List<LegLiveKit.Fund>();
    for (var i = 0; i < 4; i++) f.Add(await rig.Card(10));
    var w = new List<Guid>();
    for (var i = 0; i < 4; i++) w.Add((await rig.Create((f[i], 10))).Id);
    for (var i = 0; i < 4; i++) await Exec($"UPDATE \"Withdrawals\" SET \"CreatedAt\" = {DateTime.UtcNow.AddDays(-(10 - i))} WHERE \"Id\" = {w[i]}");
    await Exec($"UPDATE \"Withdrawals\" SET \"Status\" = {(byte)WithdrawStatus.Rejected} WHERE \"Id\" = {w[3]}");

    var fired = false;
    var sqls = 0;
    var hook = new Interleave(sql =>
    {
      // after the 2nd command (count, then the page): the rejected row becomes Pending and the OLDEST of all
      if (++sqls != 2 || fired) return;
      fired = true;
      Exec($"UPDATE \"Withdrawals\" SET \"Status\" = {(byte)WithdrawStatus.Pending}, \"CreatedAt\" = {DateTime.UtcNow.AddDays(-20)} WHERE \"Id\" = {w[3]}").GetAwaiter().GetResult();
    });
    using var logging = LoggerFactory.Create(b => b.AddProvider(hook));
    await using var db = pg.Context(logging);
    var page = await new AdminWithdrawalListReader(db, new NoFee()).List(For(rig.User, limit: 3), null, 180, CancellationToken.None);

    fired.Should().BeTrue("the interleaving happened");
    page.Rows.Should().HaveCount(3);
    page.Rows.Should().OnlyContain(r => r.Withdrawal.Principal.Legs.Count == 1, "every row of the snapshot keeps its legs");
    page.Rows.Select(r => r.Withdrawal.Principal.Id).Should().Equal(w[0], w[1], w[2]);
  }

  private sealed class Interleave(Action<string> on) : ILoggerProvider, ILogger
  {
    public ILogger CreateLogger(string categoryName) => this;
    public bool IsEnabled(LogLevel level) => true;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
    {
      if (id == RelationalEventId.CommandExecuted) on(formatter(state, error));
    }
    public void Dispose() { }
  }

  // A4: "@alice", a NUL byte and a part of the withdrawal id
  [LocalPostgresFact]
  public async Task Search_takes_the_at_sign_a_part_of_the_id_and_survives_a_NUL_byte()
  {
    var rig = await NewRig();
    var id = (await rig.Create((await rig.Card(20), 20))).Id;
    (await List(new WithdrawalSearch { Limit = 50 }, "@" + rig.User)).Page.Total.Should().Be(1);
    (await List(new WithdrawalSearch { Limit = 50 }, id.ToString()[..8])).Page.Rows.Single().Withdrawal.Principal.Id.Should().Be(id);
    (await List(new WithdrawalSearch { Limit = 50 }, id.ToString()[9..23].ToUpperInvariant())).Page.Rows.Single().Withdrawal.Principal.Id.Should().Be(id);
    (await List(For(rig.User), "ab\0cd")).Page.Total.Should().Be(0);
    (await List(For(rig.User), "\0")).Page.Total.Should().Be(1, "only a NUL is an empty search");
  }
}
