using App.Modules.Bookings.API.V1;
using Domain.Booking;

namespace UnitTest.Bookings;

// The one MYR -> SGD rate of the invoice and the profit pages, from December 2026 on.
public class KtmbMonthRatesTests
{
  private static readonly DateOnly Oct = new(2026, 10, 1);
  private static readonly DateOnly Nov = new(2026, 11, 1);
  private static readonly DateOnly Dec = new(2026, 12, 1);
  private static readonly DateOnly Jan = new(2027, 1, 1);
  private static readonly DateOnly Feb = new(2027, 2, 1);

  private static KtmbMonthTopups Topups(DateOnly month, decimal myr, decimal sgd) => new() { Month = month, Myr = myr, Sgd = sgd };

  private static KtmbMonthRate Rate(DateOnly month, decimal rate, DateOnly measuredIn) =>
    new() { Month = month, Rate = rate, MeasuredIn = measuredIn };

  [Fact]
  public void A_month_uses_what_its_own_top_ups_cost()
  {
    var rates = KtmbMonthRates.Build([Topups(Jan, 100m, 33m), Topups(Nov, 100m, 32m), Topups(Dec, 100m, 31m)]);
    rates.Should().Equal(Rate(Dec, 0.31m, Dec), Rate(Jan, 0.33m, Jan));
  }

  [Fact]
  public void Until_the_first_top_up_a_month_uses_the_latest_earlier_one()
  {
    var november = KtmbMonthRates.Build([Topups(Oct, 100m, 30m), Topups(Nov, 100m, 32m)]);
    KtmbMonthRates.For(november, Dec).Should().Be(Rate(Dec, 0.32m, Nov));

    // January empty: December's rate carries on, and February has its own again
    var gap = KtmbMonthRates.Build([Topups(Dec, 100m, 31m), Topups(Feb, 100m, 34m)]);
    KtmbMonthRates.For(gap, Jan)!.Should().Be(Rate(Dec, 0.31m, Dec));
    KtmbMonthRates.For(gap, Feb)!.MeasuredIn.Should().Be(Feb);
  }

  [Fact]
  public void Months_before_december_2026_have_no_measured_rate()
  {
    var rates = KtmbMonthRates.Build([Topups(Oct, 100m, 30m), Topups(Nov, 100m, 32m), Topups(Dec, 100m, 31m)]);
    KtmbMonthRates.For(rates, Nov).Should().BeNull();
    KtmbMonthRates.For(rates, new DateOnly(2026, 12, 31))!.Rate.Should().Be(0.31m);
  }

  [Fact]
  public void A_month_that_cannot_give_a_rate_is_treated_as_having_no_top_up()
  {
    KtmbMonthRates.Build([]).Should().BeEmpty();
    KtmbMonthRates.Build([Topups(Nov, 100m, 32m), Topups(Dec, 0m, 31m)]).Should().Equal(Rate(Dec, 0.32m, Nov));
  }

  [Fact]
  public void The_profit_row_names_the_rate_and_where_it_was_measured_only_from_december()
  {
    var rows = PnlTerminalCalculator.Analyze(new[] { Nov, Dec, Jan }.Select(PnlTerminalCalculatorTests.Deposit), Nov, new DateOnly(2027, 1, 31),
      ktmbRates: KtmbMonthRates.Build([Topups(Nov, 100m, 32m), Topups(Dec, 100m, 31m)]));
    rows.Select(r => r.ToRes().KtmbRate).Should().Equal(
      null, new BookingPnlTerminalKtmbRateRes(0.31m, "12-2026"), new BookingPnlTerminalKtmbRateRes(0.31m, "12-2026"));
    System.Text.Json.JsonSerializer.Serialize(rows[0].ToRes()).Should().NotContain("KtmbRate", "an old month answers as it always has");
  }
}
