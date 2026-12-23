using System.Net;
using System.Text;
using App.Modules.CashFloat.API.V1;
using App.Modules.CashFloat.Data;
using App.Modules.Payments.Airwallex;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Audit;
using Domain.CashFloat;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Admin;
using UnitTest.Common;
using UnitTest.Roles;
using UnitTest.Wallets;

namespace UnitTest.CashFloat;

public class CashFloatMathTests
{
  private static readonly CashFloatTotals Customers = new()
    { WalletCount = 3, Usable = 100m, WithdrawReserve = 20m, BookingReserve = 55m };

  private static AirwallexFloat Aw(params (string Cur, decimal Avail)[] b) => new()
  {
    Available = true,
    Balances = b.Select(x => new AirwallexBalance { Currency = x.Cur, Available = x.Avail, Pending = 0, Total = x.Avail }).ToArray(),
  };

  [Fact]
  public void Total_is_the_three_parts()
  {
    Customers.Total.Should().Be(175m);
  }

  [Fact]
  public void Covers_when_available_is_at_least_usable_plus_withdraw_reserve_and_ignores_booking_reserve()
  {
    var c = CashFloatMath.Cover(Aw(("SGD", 120m)), Customers)!;
    (c.Owed, c.Margin, c.Covers).Should().Be((120m, 0m, true));
    var short1 = CashFloatMath.Cover(Aw(("sgd", 119.99m)), Customers)!;
    (short1.Margin, short1.Covers).Should().Be((-0.01m, false));
  }

  [Fact]
  public void No_cover_line_when_the_gateway_is_down_or_holds_no_sgd()
  {
    CashFloatMath.Cover(new AirwallexFloat { Available = false, Balances = [] }, Customers).Should().BeNull();
    CashFloatMath.Cover(Aw(("USD", 999m)), Customers).Should().BeNull();
  }
}

public class AirwallexBalanceSourceTests
{
  private sealed class Stub(Func<HttpResponseMessage> answer) : HttpMessageHandler
  {
    public int Calls;
    public TaskCompletionSource<HttpResponseMessage>? Hang;
    public string? Path;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
      Interlocked.Increment(ref this.Calls);
      this.Path = request.RequestUri!.AbsolutePath;
      if (this.Hang != null) return this.Hang.Task;
      return Task.FromResult(answer());
    }
  }

  private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new(h, disposeHandler: false) { BaseAddress = new Uri("https://gateway.test/") };
  }

  private sealed class Auth : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() => Task.FromResult("token".ToResult());
  }

  private static (AirwallexBalanceSource Src, Stub Http, FakeClock Clock) Make(Func<HttpResponseMessage> answer, TimeSpan? timeout = null, TimeProvider? time = null)
  {
    AirwallexBalanceSource.ResetCache();
    var http = new Stub(answer);
    var clock = new FakeClock(new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero));
    var client = new AirWallexClient(new Factory(http), new Auth(), NullLogger<AirWallexClient>.Instance);
    return (new AirwallexBalanceSource(client, time ?? clock, NullLogger<AirwallexBalanceSource>.Instance, timeout), http, clock);
  }

  private static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
    new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

  private const string Body =
    """[{"currency":"SGD","available_amount":1500.5,"pending_amount":20,"reserved_amount":0,"total_amount":1520.5},{"currency":"MYR","available_amount":10,"pending_amount":0,"total_amount":10}]""";

  [Fact]
  public async Task Reads_balances_per_currency_and_caches_for_60_seconds()
  {
    var (src, http, clock) = Make(() => Json(Body));
    var first = await src.Current();
    first.Available.Should().BeTrue();
    first.Balances.Select(b => (b.Currency, b.Available, b.Pending, b.Total))
      .Should().Equal(("MYR", 10m, 0m, 10m), ("SGD", 1500.5m, 20m, 1520.5m));
    http.Path.Should().Be("/api/v1/balances/current");

    clock.Advance(TimeSpan.FromSeconds(59));
    await src.Current();
    http.Calls.Should().Be(1, "inside 60 s the cache answers");

    clock.Advance(TimeSpan.FromSeconds(2));
    await src.Current();
    http.Calls.Should().Be(2);
  }

  [Fact]
  public async Task A_failing_gateway_degrades_to_unavailable_and_is_not_retried_inside_the_window()
  {
    var (src, http, _) = Make(() => Json("""{"message":"boom"}""", HttpStatusCode.InternalServerError));
    var r = await src.Current();
    r.Available.Should().BeFalse();
    r.Balances.Should().BeEmpty();
    await src.Current();
    http.Calls.Should().Be(1);
  }

  [Fact]
  public async Task A_hanging_gateway_degrades_to_unavailable_after_the_timeout_and_is_cached()
  {
    // VIRTUAL time: the 150 ms call timeout only moves when the test advances it
    var time = new ControllableTime();
    var (src, http, _) = Make(() => Json(Body), TimeSpan.FromMilliseconds(150), time);
    http.Hang = new TaskCompletionSource<HttpResponseMessage>();
    var pending = src.Current();
    await ControllableTime.Until(() => time.ArmedTimers >= 1);
    time.Advance(TimeSpan.FromMilliseconds(149));
    await Task.Yield();
    pending.IsCompleted.Should().BeFalse("one tick before the call timeout it is still waiting");
    time.ArmedTimers.Should().Be(1, "the call timeout has not fired yet (a synchronous fact, no waiting for continuations)");
    time.Advance(TimeSpan.FromMilliseconds(1));
    var r = await pending.WaitAsync(TimeSpan.FromMinutes(1));
    r.Available.Should().BeFalse();
    r.Balances.Should().BeEmpty();
    await src.Current();
    http.Calls.Should().Be(1, "the failure is cached like any other");
    http.Hang.TrySetException(new HttpRequestException("late")); // a late failure is observed, not thrown
  }

  [Fact]
  public void The_default_timeout_is_short()
  {
    AirwallexBalanceSource.DefaultCallTimeout.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(10));
  }
}

public class CashFloatProblemTests
{
  [Fact]
  public void A_refused_change_has_its_own_title_and_keeps_the_code_and_detail()
  {
    var p = new App.Error.V1.CashFloatProblem(CashFloatCodes.AlreadyExcluded, "already there");
    (p.Id, p.Title, p.Code, p.Detail).Should().Be((CashFloatCodes.AlreadyExcluded, "Cash float change refused", CashFloatCodes.AlreadyExcluded, "already there"));
  }
}

// REAL Postgres (opt-in: ZINC_TEST_POSTGRES_BIN; CI skips it): the totals, the exclusion list, the audit rows.
public class CashFloatLiveTests(WalletPiecesLivePostgres pg) : IClassFixture<WalletPiecesLivePostgres>
{
  private sealed class FakeGateway(AirwallexFloat answer) : IAirwallexBalanceSource
  {
    public Task<AirwallexFloat> Current(CancellationToken ct = default) => Task.FromResult(answer);
  }

  private static readonly AirwallexFloat Down = new() { Available = false, Balances = [] };

  private static CashFloatRepository Repo(MainDbContext db, string actor) =>
    new(db, AdminAuditKit.Log(db, new TestAuditActor { Id = actor }), NullLogger<CashFloatRepository>.Instance);

  private async Task<Dictionary<string, string>> Seed(params (string Name, decimal Usable, decimal Withdraw, decimal Booking, string? Email)[] rows)
  {
    await using var db = pg.Context();
    await db.Database.ExecuteSqlRawAsync("DELETE FROM \"CashFloatExclusions\"; DELETE FROM \"Wallets\";");
    var ids = new Dictionary<string, string>();
    foreach (var r in rows)
    {
      var id = $"{r.Name}-{Guid.NewGuid():N}";
      ids[r.Name] = id;
      db.Users.Add(new UserData { Id = id, Username = id, Email = r.Email });
      db.Wallets.Add(new WalletData { Id = Guid.NewGuid(), UserId = id, Usable = r.Usable, WithdrawReserve = r.Withdraw, BookingReserve = r.Booking });
    }
    await db.SaveChangesAsync();
    return ids;
  }

  private async Task<CashFloatOverview> Overview(AirwallexFloat? aw = null)
  {
    await using var db = pg.Context();
    return (await Repo(db, "o").Overview(new FakeGateway(aw ?? Down))).Get();
  }

  [LocalPostgresFact]
  public async Task Totals_sum_every_wallet_until_the_owner_excludes_some_and_excluded_ones_show_separately()
  {
    var u = await Seed(
      ("alice", 10.5m, 1m, 2m, "alice@x.test"),
      ("bob", 20m, 0m, 3.25m, null),
      ("owner", 1000m, 500m, 250m, "boss@x.test"));

    var all = await Overview();
    (all.Customers.WalletCount, all.Customers.Usable, all.Customers.WithdrawReserve, all.Customers.BookingReserve, all.Customers.Total)
      .Should().Be((3, 1030.5m, 501m, 255.25m, 1786.75m));
    all.Excluded.WalletCount.Should().Be(0);

    await using (var db = pg.Context())
    {
      // by email, any casing
      var added = (await Repo(db, "owner-1").Exclude(" BOSS@x.test ", "my own wallet", "owner-1")).Get();
      (added.UserId, added.Usable, added.WithdrawReserve, added.BookingReserve).Should().Be((u["owner"], 1000m, 500m, 250m));
    }

    var o = await Overview(new AirwallexFloat
    {
      Available = true, AsOf = DateTime.UtcNow,
      Balances = [new AirwallexBalance { Currency = "SGD", Available = 40m, Pending = 0, Total = 40m }],
    });
    (o.Customers.WalletCount, o.Customers.Usable, o.Customers.WithdrawReserve, o.Customers.BookingReserve)
      .Should().Be((2, 30.5m, 1m, 5.25m));
    (o.Excluded.WalletCount, o.Excluded.Total).Should().Be((1, 1750m));
    o.Exclusions.Should().ContainSingle().Which.Should().BeEquivalentTo(new { UserId = u["owner"], Note = "my own wallet", AddedBy = "owner-1", Usable = 1000m });
    // covers? 40 − (30.5 + 1) = 8.5
    (o.Cover!.Margin, o.Cover.Covers).Should().Be((8.5m, true));

    await using (var db = pg.Context())
      (await Repo(db, "owner-1").Include(u["owner"], "owner-1")).IsSuccess().Should().BeTrue();
    (await Overview()).Customers.WalletCount.Should().Be(3);
  }

  [LocalPostgresFact]
  public async Task Counts_are_per_part_non_zero_wallets_and_walletCount_stays_every_row()
  {
    var u = await Seed(
      ("a", 10m, 0m, 0m, null),     // usable only
      ("b", 0m, 5m, 0m, null),      // withdrawing only
      ("c", 1m, 2m, 3m, null),      // all three
      ("d", 0m, 0m, 4m, null),      // in bookings only
      ("e", 0m, 0m, 0m, null),      // empty wallet: counted in WalletCount only
      ("own", 0m, 7m, 8m, null));   // will be excluded

    await using (var db = pg.Context())
      (await Repo(db, "o").Exclude(u["own"], "owner wallet", "o")).IsSuccess().Should().BeTrue();

    var o = await Overview();
    var c = o.Customers;
    (c.WalletCount, c.UsableWallets, c.WithdrawingWallets, c.InBookingsWallets, c.AnyMoneyWallets).Should().Be((5, 2, 2, 2, 4));
    var x = o.Excluded;
    (x.WalletCount, x.UsableWallets, x.WithdrawingWallets, x.InBookingsWallets, x.AnyMoneyWallets).Should().Be((1, 0, 1, 1, 1));

    // the wire shape carries the new numbers and still the old walletCount
    var res = c.ToRes();
    (res.WalletCount, res.UsableWallets, res.WithdrawingWallets, res.InBookingsWallets, res.AnyMoneyWallets).Should().Be((5, 2, 2, 2, 4));
  }

  [LocalPostgresFact]
  public async Task No_wallets_means_every_count_is_zero()
  {
    await Seed();
    var o = await Overview();
    (o.Customers.WalletCount, o.Customers.UsableWallets, o.Customers.AnyMoneyWallets, o.Excluded.AnyMoneyWallets).Should().Be((0, 0, 0, 0));
  }

  [LocalPostgresFact]
  public async Task Every_change_writes_one_audit_row_and_refusals_write_none()
  {
    var u = await Seed(("a", 1m, 0m, 0m, "a@x.test"), ("b", 2m, 0m, 0m, null));
    await using var db = pg.Context();
    var repo = Repo(db, "owner-9");

    var ok = await repo.Exclude(u["a"], "  test account ", "owner-9");
    ok.Get().Note.Should().Be("test account");
    (await repo.Include(u["a"], "owner-9")).IsSuccess().Should().BeTrue();

    string Code<T>(Result<T> r) => r.FailureOrDefault().Should().BeOfType<CashFloatException>().Subject.Code;
    Code(await repo.Exclude("nobody", "x", "owner-9")).Should().Be(CashFloatCodes.UserNotFound);
    Code(await repo.Exclude(u["a"], "   ", "owner-9")).Should().Be(CashFloatCodes.NoteRequired);
    Code(await repo.Include(u["b"], "owner-9")).Should().Be(CashFloatCodes.NotExcluded);
    (await repo.Exclude(u["b"], "n", "owner-9")).IsSuccess().Should().BeTrue();
    Code(await repo.Exclude(u["b"], "again", "owner-9")).Should().Be(CashFloatCodes.AlreadyExcluded);

    await using var read = pg.Context();
    var rows = await AdminAuditKit.Rows(read, q => q.Where(x => x.Type.StartsWith("cash_float.")));
    rows.Select(r => (r.Type, r.ActorId, r.UserId, r.Reason)).Should().Equal(
      (AdminAuditTypes.CashFloatExclude, "owner-9", u["a"], "test account"),
      (AdminAuditTypes.CashFloatInclude, "owner-9", u["a"], null),
      (AdminAuditTypes.CashFloatExclude, "owner-9", u["b"], "n"));
  }

  [LocalPostgresFact]
  public async Task An_audit_failure_rolls_the_change_back()
  {
    var u = await Seed(("a", 1m, 0m, 0m, null));
    await using var db = pg.Context();
    var repo = new CashFloatRepository(db, new FailingAuditLog(), NullLogger<CashFloatRepository>.Instance);
    (await repo.Exclude(u["a"], "n", "o")).IsFailure().Should().BeTrue();
    await using var read = pg.Context();
    (await read.Set<CashFloatExclusionData>().CountAsync()).Should().Be(0);
  }
}
