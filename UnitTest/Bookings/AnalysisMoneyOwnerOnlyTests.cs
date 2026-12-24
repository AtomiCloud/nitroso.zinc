using System.Security.Claims;
using System.Text.Json;
using App.Modules.Bookings.API.V1;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Timings;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Bookings;

// GET Booking/analysis and analysis/boosts stay callable by admins (volume, counts, directions, months,
// coverage), but every money figure is returned ONLY to an effective owner (owner decision !A174): a plain
// admin gets null — never 0 — for revenue, KTMB cost, fees, net, deposits captured, component deltas and
// the boost fee. analysis/travel carries no money at all. Who may call each route at all (customer → 403)
// is pinned by RolePolicyMatrixTests.
public class AnalysisMoneyOwnerOnlyTests
{
  // distinctive sentinels: a leak anywhere in the serialized body is found by value, whatever the field
  private static readonly decimal[] Sentinels = [11.11m, 22.22m, 33.33m, 44.44m, 55.55m, 66.66m, 77.77m, 88.88m, 99.99m, 12.34m, 23.45m, 34.56m, 45.67m, 56.78m];

  private sealed class FakeAuthHelper(string[] roles) : IAuthHelper
  {
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => scopes.All(roles.Contains);
    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => scopes.Any(roles.Contains);
    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => field == AuthRoles.Field ? roles : [];
    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }

  private sealed class FakeRepo : IBookingAnalysisRepository
  {
    public Task<Result<BookingAnalysis>> Analyze(BookingAnalysisQuery query) =>
      Task.FromResult<Result<BookingAnalysis>>(new BookingAnalysis
      {
        Rows =
        [
          new BookingAnalysisRow
          {
            Date = new DateOnly(2026, 7, 1), Direction = TrainDirection.JToW, Time = new TimeOnly(8, 0),
            TicketsCompleted = 3, GrossRevenue = 11.11m, KtmbCost = 22.22m,
          },
        ],
        Summary = new BookingAnalysisSummary
        {
          TotalTickets = 3, TotalGross = 33.33m, TotalKtmbCost = 44.44m,
          Deposits = new DepositSummary { Count = 2, Captured = 55.55m },
          InternalFees = new InternalFees { Deposit = 66.66m, Withdrawal = 77.77m, Priority = 88.88m, Termination = 99.99m },
          GatewayFees = new GatewayFeeSummary
          {
            Payments = 12.34m, Payouts = 23.45m,
            Coverage = new GatewayFeeCoverage { PaymentsWithFee = 1, PaymentsTotal = 2 },
          },
          KtmbActualCoverage = new KtmbActualCoverage { WithActual = 1, Total = 3 },
          ByDirection = [new DirectionBreakdown { Direction = TrainDirection.JToW, Tickets = 3, Gross = 34.56m, KtmbCost = 45.67m }],
        },
        Monthly =
        [
          new MonthlyAnalysisRow
          {
            Month = "07-2026", Gross = 56.78m, KtmbCost = 13.13m, GatewayPaymentFees = 14.14m, GatewayPayoutFees = 15.15m,
            InternalFees = 16.16m, Net = 17.17m,
            ByDirection = [new DirectionBreakdown { Direction = TrainDirection.WToJ, Tickets = 1, Gross = 18.18m, KtmbCost = 19.19m }],
          },
        ],
        Components = [new PriceComponentSummary { Kind = "policy", Name = "Weekend", TimesApplied = 4, TotalDelta = 21.21m }],
        ComponentsCoverage = new ComponentsCoverage { WithBreakdown = 3, Total = 3 },
      });

    public Task<Result<BookingBoostPage>> Boosts(BookingBoostQuery query) =>
      Task.FromResult<Result<BookingBoostPage>>(new BookingBoostPage
      {
        Total = 2,
        Items =
        [
          new BookingBoost
          {
            BookingId = Guid.NewGuid(), UserId = "u1", UserIdentity = "u1@example.com", Date = new DateOnly(2026, 7, 2),
            Time = new TimeOnly(9, 0), Direction = TrainDirection.JToW, Fee = 24.24m, Free = false,
            BoostedAt = DateTime.UtcNow, GrantedBy = null,
          },
          new BookingBoost
          {
            BookingId = Guid.NewGuid(), UserId = "u2", UserIdentity = "u2@example.com", Date = new DateOnly(2026, 7, 2),
            Time = new TimeOnly(9, 0), Direction = TrainDirection.WToJ, Fee = null, Free = true,
            BoostedAt = DateTime.UtcNow, GrantedBy = "admin-1",
          },
        ],
      });

    public DateOnly? BoostFloor { get; private set; }

    public Task<Result<BookingBoost?>> Boost(Guid bookingId, DateOnly? after)
    {
      BoostFloor = after;
      return Task.FromResult<Result<BookingBoost?>>(bookingId == Guid.Empty ? null : new BookingBoost
      {
        BookingId = bookingId, UserId = "u1", UserIdentity = "u1@example.com", Date = new DateOnly(2026, 7, 2),
        Time = new TimeOnly(9, 0), Direction = TrainDirection.JToW, Fee = 24.24m, Free = false,
        BoostedAt = DateTime.UtcNow, GrantedBy = "admin-1",
      });
    }

    public Task<Result<TravelAnalysisRow[]>> TravelAnalysis(TravelAnalysisQuery query) =>
      Task.FromResult<Result<TravelAnalysisRow[]>>(new[]
      {
        new TravelAnalysisRow { Date = new DateOnly(2026, 7, 3), Direction = TrainDirection.JToW, QuarterStartHour = 6, Tickets = 5 },
      });

    public Task<Result<ProfitAnalysisRow[]>> ProfitAnalysis(ProfitAnalysisQuery query) => throw new NotSupportedException();
    public Task<Result<PnlAnalysisRow[]>> PnlAnalysis(PnlAnalysisQuery query) => throw new NotSupportedException();
    public Task<Result<PnlTerminalRow[]>> PnlTerminal(PnlTerminalQuery query) => throw new NotSupportedException();
  }

  private static BookingController Controller(params string[] roles) => Controller(new FakeRepo(), roles);

  private static BookingController Controller(FakeRepo repo, params string[] roles) =>
    new(
      null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
      repo, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
      new FakeAuthHelper(roles)
    )
    {
      ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };

  private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

  private static string Json(object? value) => JsonSerializer.Serialize(value, Web);

  private static async Task<BookingAnalysisRes> Analysis(params string[] roles)
  {
    var r = await Controller(roles).Analysis(new BookingAnalysisQueryReq(null, null, null), new BookingAnalysisQueryReqValidator());
    return r.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<BookingAnalysisRes>().Subject;
  }

  [Theory]
  [InlineData("owner")]
  [InlineData("Owner")]
  public async Task An_owner_gets_every_money_field(string ownerRole)
  {
    var res = await Analysis(AuthRoles.Admin, ownerRole);

    res.Rows.Single().Should().Match<BookingAnalysisRowRes>(r => r.GrossRevenue == 11.11m && r.KtmbCost == 22.22m);
    res.Summary.TotalGross.Should().Be(33.33m);
    res.Summary.TotalKtmbCost.Should().Be(44.44m);
    res.Summary.Deposits.Captured.Should().Be(55.55m);
    res.Summary.InternalFees.Should().Be(new InternalFeesRes(66.66m, 77.77m, 88.88m, 99.99m));
    res.Summary.GatewayFees.Payments.Should().Be(12.34m);
    res.Summary.GatewayFees.Payouts.Should().Be(23.45m);
    res.Summary.ByDirection.Single().Gross.Should().Be(34.56m);
    res.Summary.ByDirection.Single().KtmbCost.Should().Be(45.67m);
    var m = res.Monthly.Single();
    (m.Gross, m.KtmbCost, m.GatewayPaymentFees, m.GatewayPayoutFees, m.InternalFees, m.Net)
      .Should().Be((56.78m, 13.13m, 14.14m, 15.15m, 16.16m, 17.17m));
    m.ByDirection.Single().Gross.Should().Be(18.18m);
    m.ByDirection.Single().KtmbCost.Should().Be(19.19m);
    res.Components.Single().TotalDelta.Should().Be(21.21m);
  }

  [Fact]
  public async Task A_plain_admin_gets_null_for_every_money_field_and_keeps_the_volume_figures()
  {
    var res = await Analysis(AuthRoles.Admin);

    var r = res.Rows.Single();
    (r.Date, r.Direction, r.Time, r.TicketsCompleted).Should().Be(("01-07-2026", "JToW", "08:00:00", 3));
    (r.GrossRevenue, r.KtmbCost).Should().Be((null, null));

    var s = res.Summary;
    s.TotalTickets.Should().Be(3);
    (s.TotalGross, s.TotalKtmbCost).Should().Be((null, null));
    s.Deposits.Count.Should().Be(2);
    s.Deposits.Captured.Should().BeNull();
    s.InternalFees.Should().Be(new InternalFeesRes(null, null, null, null));
    (s.GatewayFees.Payments, s.GatewayFees.Payouts).Should().Be((null, null));
    s.GatewayFees.Coverage.Should().Be(new GatewayFeeCoverageRes(1, 2));
    s.KtmbActualCoverage.Should().Be(new KtmbActualCoverageRes(1, 3));
    var sd = s.ByDirection.Single();
    (sd.Tickets, sd.Gross, sd.KtmbCost).Should().Be((3, null, null));

    var m = res.Monthly.Single();
    m.Month.Should().Be("07-2026");
    (m.Gross, m.KtmbCost, m.GatewayPaymentFees, m.GatewayPayoutFees, m.InternalFees, m.Net)
      .Should().Be((null, null, null, null, null, null));
    var md = m.ByDirection.Single();
    (md.Tickets, md.Gross, md.KtmbCost).Should().Be((1, null, null));

    var c = res.Components.Single();
    (c.Kind, c.Name, c.TimesApplied, c.TotalDelta).Should().Be(("policy", "Weekend", 4, null));
    res.ComponentsCoverage.Should().Be(new ComponentsCoverageRes(3, 3));
  }

  [Fact]
  public async Task A_plain_admin_response_body_contains_no_money_value_at_all()
  {
    var body = Json(await Analysis(AuthRoles.Admin));

    foreach (var v in Sentinels.Concat([13.13m, 14.14m, 15.15m, 16.16m, 17.17m, 18.18m, 19.19m, 21.21m]))
      body.Should().NotContain(v.ToString(System.Globalization.CultureInfo.InvariantCulture), $"{v} must not reach an admin");
    // the owner's body does carry them (the check above is not vacuous)
    Json(await Analysis(AuthRoles.Admin, AuthRoles.Owner)).Should().Contain("77.77");
  }

  [Fact]
  public async Task A_plain_admin_boost_ledger_hides_the_fee_but_keeps_free_and_who()
  {
    var res = await (Controller(AuthRoles.Admin).Boosts(new BookingBoostQueryReq(null, null, null, null), new BookingBoostQueryReqValidator()));
    var page = res.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<BookingBoostPageRes>().Subject;

    page.Total.Should().Be(2);
    page.Items.Should().OnlyContain(b => b.Fee == null);
    page.Items.Select(b => b.Free).Should().Equal(new[] { false, true });
    page.Items.Select(b => b.GrantedBy).Should().Equal(new string?[] { null, "admin-1" });
    Json(page).Should().NotContain("24.24");
  }

  [Fact]
  public async Task An_owner_boost_ledger_carries_the_fee()
  {
    var res = await Controller(AuthRoles.Admin, AuthRoles.Owner).Boosts(new BookingBoostQueryReq(null, null, null, null), new BookingBoostQueryReqValidator());
    var page = res.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<BookingBoostPageRes>().Subject;

    page.Items.Select(b => b.Fee).Should().Equal(new decimal?[] { 24.24m, null });
  }

  [Theory]
  [InlineData(null)]
  [InlineData(24.24)]
  public async Task One_bookings_boost_shows_its_fee_to_an_owner_only(double? fee)
  {
    var roles = fee == null ? new[] { AuthRoles.Admin } : [AuthRoles.Admin, AuthRoles.Owner];
    var res = await Controller(roles).Boost(Guid.NewGuid());
    var boost = res.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<BookingBoostRes>().Subject;

    (boost.Fee, boost.Free, boost.GrantedBy).Should().Be(((decimal?)fee, false, "admin-1"));
  }

  [Fact]
  public async Task One_bookings_boost_has_the_history_floor_for_everyone_but_an_owner()
  {
    var repo = new FakeRepo();

    await Controller(repo, AuthRoles.Admin).Boost(Guid.NewGuid());
    repo.BoostFloor.Should().Be(RangeClamp.NonOwnerFloor);
    await Controller(repo, AuthRoles.Admin, AuthRoles.Owner).Boost(Guid.NewGuid());
    repo.BoostFloor.Should().BeNull();
  }

  [Fact]
  public async Task A_booking_without_a_boost_is_not_found()
  {
    var res = await Controller(AuthRoles.Admin).Boost(Guid.Empty);
    res.Result.Should().BeAssignableTo<Microsoft.AspNetCore.Mvc.Infrastructure.IStatusCodeActionResult>().Which.StatusCode.Should().Be(404);
  }

  // analysis/travel never carried a money figure — pinned so one cannot be added without this suite noticing
  [Fact]
  public void The_travel_response_has_no_money_field()
  {
    typeof(BookingTravelAnalysisRowRes).GetProperties().Select(p => p.PropertyType)
      .Should().NotContain(t => t == typeof(decimal) || t == typeof(decimal?) || t == typeof(double) || t == typeof(float));
  }
}

// A captured-payment evidence row sums to the owner-only Deposits.Captured, so its amount is owner-only too.
public class CapturedPaymentMoneyOwnerOnlyTests
{
  private static readonly Domain.Payment.CapturedPayment Row = new()
  {
    PaymentIntentId = "int_1", CapturedAmount = 77.77m, Currency = "SGD", CreatedAt = DateTime.UtcNow, Status = "SUCCEEDED",
  };

  [Fact]
  public void An_owner_sees_the_captured_amount()
  {
    App.Modules.Payments.API.V1.PaymentMapper.ToRes(Row, true).CapturedAmount.Should().Be(77.77m);
  }

  [Fact]
  public void A_plain_admin_gets_null_amount_but_keeps_the_evidence_columns()
  {
    var res = App.Modules.Payments.API.V1.PaymentMapper.ToRes(Row, false);
    res.CapturedAmount.Should().BeNull();
    (res.PaymentIntentId, res.Currency, res.Status).Should().Be(("int_1", "SGD", "SUCCEEDED"));
  }
}

// Reflection guard: every money (decimal) member reachable from the owner-gated responses must be nullable, so a
// money field added later cannot be forgotten by the mapper's owner switch (it would have to be made nullable to
// be hidden, and this fails until it is).
public class AnalysisResponsesMoneyIsNullableTests
{
  private static IEnumerable<string> NonNullableDecimals(Type t, HashSet<Type> seen, string path)
  {
    if (!seen.Add(t)) yield break;
    foreach (var p in t.GetProperties())
    {
      var pt = p.PropertyType;
      var name = $"{path}.{p.Name}";
      if (pt == typeof(decimal) || pt == typeof(double) || pt == typeof(float)) { yield return name; continue; }
      var elem = pt.IsArray ? pt.GetElementType()! : pt.IsGenericType ? pt.GetGenericArguments().LastOrDefault() : pt;
      var inner = Nullable.GetUnderlyingType(elem ?? pt) ?? elem ?? pt;
      if (inner.Namespace?.StartsWith("App.") == true)
        foreach (var n in NonNullableDecimals(inner, seen, name)) yield return n;
    }
  }

  [Theory]
  [InlineData(typeof(App.Modules.Bookings.API.V1.BookingAnalysisRes))]
  [InlineData(typeof(App.Modules.Bookings.API.V1.BookingBoostPageRes))]
  [InlineData(typeof(App.Modules.Payments.API.V1.CapturedPaymentRes))]
  public void No_non_nullable_money_field_is_reachable(Type root)
  {
    NonNullableDecimals(root, [], root.Name).Should().BeEmpty();
  }
}
