using Domain.Invoice;

namespace UnitTest.Invoices;

// The pure fold behind GET Invoice/inputs: sparse per-source daily rows merge
// into one month, booking-sourced measures split per direction, and the
// termination refund policy is applied in exactly one place.
//
// The June 2026 expectations here are made-up figures. Where the
// issued and computed figures disagree it is the documented snapshot drift,
// not a bug — see the TerminatedKept test.
public class InvoiceInputCalculatorTests
{
  private static readonly DateOnly June = new(2026, 6, 1);

  private static InvoiceInputDailySum Row(
    DateOnly? date = null,
    int direction = 0,
    decimal deposits = 0m,
    decimal paymentMethodFees = 0m,
    decimal gatewayFees = 0m,
    decimal refundFees = 0m,
    int completedCount = 0,
    decimal completedRevenue = 0m,
    int priorityPaidCount = 0,
    decimal priorityFee = 0m,
    int priorityFreeCount = 0,
    int terminatedCount = 0,
    decimal terminatedCollected = 0m,
    int withdrawalCount = 0,
    decimal withdrawalTotal = 0m,
    decimal withdrawalFeeIncome = 0m,
    int withdrawalWithFeeCount = 0,
    decimal topupMyr = 0m,
    decimal topupSgd = 0m
  ) =>
    new()
    {
      Date = date ?? June,
      Direction = direction,
      Deposits = deposits,
      PaymentMethodFees = paymentMethodFees,
      GatewayFees = gatewayFees,
      RefundFees = refundFees,
      CompletedCount = completedCount,
      CompletedRevenue = completedRevenue,
      PriorityPaidCount = priorityPaidCount,
      PriorityFee = priorityFee,
      PriorityFreeCount = priorityFreeCount,
      TerminatedCount = terminatedCount,
      TerminatedCollected = terminatedCollected,
      WithdrawalCount = withdrawalCount,
      WithdrawalTotal = withdrawalTotal,
      WithdrawalFeeIncome = withdrawalFeeIncome,
      WithdrawalWithFeeCount = withdrawalWithFeeCount,
      TopupMyr = topupMyr,
      TopupSgd = topupSgd,
    };

  [Fact]
  public void Gather_EmitsBothRoutes_EvenWhenADirectionSoldNothing()
  {
    // a missing route would silently drop a section from the invoice rather
    // than print a zero line, so both are always emitted in a stable order
    var row = InvoiceInputCalculator.Gather([Row(completedCount: 5, direction: 1)], June);

    row.Routes.Should().HaveCount(2);
    row.Routes[0].Key.Should().Be("jbw");
    row.Routes[0].Direction.Should().Be(InvoiceDirection.JbToWoodlands);
    row.Routes[1].Key.Should().Be("wjb");
    row.Routes[1].Direction.Should().Be(InvoiceDirection.WoodlandsToJb);
    row.Routes[1].Tickets.Should().Be(0);
  }

  [Fact]
  public void Gather_SplitsBookingMeasuresByDirection()
  {
    var row = InvoiceInputCalculator.Gather(
      [
        Row(direction: 1, completedCount: 926, completedRevenue: 9196m),
        Row(direction: 2, completedCount: 677, completedRevenue: 6718m),
      ],
      June
    );

    var jbw = row.Routes.Single(r => r.Key == "jbw");
    var wjb = row.Routes.Single(r => r.Key == "wjb");
    jbw.Tickets.Should().Be(926);
    jbw.Revenue.Should().Be(9196m);
    wjb.Tickets.Should().Be(677);
    wjb.Revenue.Should().Be(6718m);
  }

  [Fact]
  public void Gather_KeepsHalfOfTerminatedCollected()
  {
    // June collected 600.00 / 640.00 by direction; the invoices keep
    // keptRevenue 300.00 / 320.00 — exactly half
    var row = InvoiceInputCalculator.Gather(
      [
        Row(direction: 1, terminatedCount: 60, terminatedCollected: 600m),
        Row(direction: 2, terminatedCount: 64, terminatedCollected: 640m),
      ],
      June
    );

    var jbw = row.Routes.Single(r => r.Key == "jbw");
    var wjb = row.Routes.Single(r => r.Key == "wjb");
    jbw.Terminated.Count.Should().Be(60);
    jbw.Terminated.KeptRevenue.Should().Be(300m);
    wjb.Terminated.Count.Should().Be(64);
    wjb.Terminated.KeptRevenue.Should().Be(320m);
  }

  [Fact]
  public void Gather_SeparatesPaidAndFreeBoosts()
  {
    // free boosts earn nothing but drive the partner-recovery assumption, so
    // they must never be folded into the paid count
    var row = InvoiceInputCalculator.Gather(
      [Row(direction: 2, priorityPaidCount: 12, priorityFee: 120m, priorityFreeCount: 7)],
      June
    );

    var wjb = row.Routes.Single(r => r.Key == "wjb");
    wjb.Priority.Paid.Should().Be(12);
    wjb.Priority.Fee.Should().Be(120m);
    wjb.Priority.Free.Should().Be(7);
  }

  [Fact]
  public void Gather_SplitsGatewayFeesFromPaymentMethodFees()
  {
    // the invoice prints these as two separate lines: account-level Airwallex
    // billings vs per-payment acceptance fees. Refund fees are excluded from
    // the processing-fee base and reported on their own.
    var row = InvoiceInputCalculator.Gather(
      [Row(paymentMethodFees: 1037.91m, gatewayFees: 443m, refundFees: 11.1m)],
      June
    );

    row.Fees.PaymentMethod.Should().Be(1037.91m);
    row.Fees.Gateway.Should().Be(443m);
    row.RefundFeesExcluded.Should().Be(11.1m);
  }

  [Fact]
  public void Gather_SumsMonthLevelMeasuresAcrossDays()
  {
    var row = InvoiceInputCalculator.Gather(
      [
        Row(date: new DateOnly(2026, 6, 1), deposits: 60m, withdrawalCount: 1,
          withdrawalTotal: 50m, withdrawalFeeIncome: 0.5m, withdrawalWithFeeCount: 1),
        Row(date: new DateOnly(2026, 6, 2), deposits: 150m, withdrawalCount: 2,
          withdrawalTotal: 75m, withdrawalFeeIncome: 1m, withdrawalWithFeeCount: 2),
      ],
      June
    );

    row.GrossDeposits.Should().Be(210m);
    row.Withdrawals.Count.Should().Be(3);
    row.Withdrawals.Total.Should().Be(125m);
    row.Withdrawals.Income.Should().Be(1.5m);
    row.Withdrawals.WithFee.Should().Be(3);
  }

  [Fact]
  public void Gather_ExcludesRowsOutsideTheRequestedMonth()
  {
    // the repository bounds the scan, but the fold must not depend on that —
    // a boundary bug here would silently pull a neighbouring month's revenue
    // into an invoice
    var row = InvoiceInputCalculator.Gather(
      [
        Row(date: new DateOnly(2026, 5, 31), deposits: 599m, direction: 1, completedCount: 99),
        Row(date: new DateOnly(2026, 6, 15), deposits: 60m, direction: 1, completedCount: 10),
        Row(date: new DateOnly(2026, 7, 1), deposits: 599m, direction: 1, completedCount: 99),
      ],
      June
    );

    row.GrossDeposits.Should().Be(60m);
    row.Routes.Single(r => r.Key == "jbw").Tickets.Should().Be(10);
  }

  [Fact]
  public void Gather_LabelsTheMonthInWireFormat()
  {
    InvoiceInputCalculator.Gather([], June).Month.Should().Be("06-2026");
  }

  [Fact]
  public void Gather_OnNoDataReturnsZeroedMonthNotAnError()
  {
    // an unbilled month is a legitimate answer; the caller decides whether a
    // zero month is worth issuing
    var row = InvoiceInputCalculator.Gather([], June);

    row.GrossDeposits.Should().Be(0m);
    row.Routes.Should().HaveCount(2);
    row.Routes.Should().OnlyContain(r => r.Tickets == 0 && r.Revenue == 0m);
    row.Withdrawals.Count.Should().Be(0);
    row.Topups.Myr.Should().Be(0m);
    row.Topups.Sgd.Should().Be(0m);
  }

  // ---- KTMB card top-ups --------------------------------------------------
  //
  // The last figure that was still hand-collected. It sets the FX rate the
  // whole invoice converts fares at, so getting the blend wrong moves every
  // route's cost at once.

  [Fact]
  public void Gather_SumsTheMonthsTopupsInBothCurrencies()
  {
    var row = InvoiceInputCalculator.Gather(
      [
        Row(date: new DateOnly(2026, 6, 3), topupMyr: 30_000m, topupSgd: 9000m),
        Row(date: new DateOnly(2026, 6, 17), topupMyr: 10_000m, topupSgd: 3400m),
      ],
      June
    );

    row.Topups.Myr.Should().Be(40_000m);
    row.Topups.Sgd.Should().Be(12400m);
  }

  // The reason the pair is reported rather than a rate. These two days have
  // very different rates (0.30 and 0.34), and the blend has to be
  // sum-over-sum: averaging the two day rates would weight a RM 10,000 day the
  // same as a RM 30,000 one and move the rate the invoice actually prints.
  [Fact]
  public void The_reported_pair_blends_sum_over_sum_not_by_averaging_daily_rates()
  {
    var row = InvoiceInputCalculator.Gather(
      [
        Row(date: new DateOnly(2026, 6, 3), topupMyr: 30_000m, topupSgd: 9000m),
        Row(date: new DateOnly(2026, 6, 17), topupMyr: 10_000m, topupSgd: 3400m),
      ],
      June
    );

    var blended = row.Topups.Sgd / row.Topups.Myr;
    var averagedDaily = (9000m / 30_000m + 3400m / 10_000m) / 2m;

    blended.Should().NotBe(averagedDaily);
    // the blended rate: total SGD over total MYR
    Math.Round(blended, 5).Should().Be(0.31m);
  }

  [Fact]
  public void A_topup_from_another_month_is_not_counted()
  {
    // Deferred top-ups are real: June's last one posted on 1 July and belongs
    // to July's rate, not June's.
    var row = InvoiceInputCalculator.Gather(
      [
        Row(date: new DateOnly(2026, 6, 30), topupMyr: 5000m, topupSgd: 1600m),
        Row(date: new DateOnly(2026, 7, 1), topupMyr: 9000m, topupSgd: 2880m),
      ],
      June
    );

    row.Topups.Myr.Should().Be(5000m);
    row.Topups.Sgd.Should().Be(1600m);
  }

  [Fact]
  public void A_month_with_bookings_but_no_topups_reports_zero_rather_than_guessing()
  {
    // Real for any month invoiced before the issuing sweep existed. Zero is an
    // honest "not available" the caller has to notice — it must never be read
    // as an FX rate.
    var row = InvoiceInputCalculator.Gather(
      [Row(direction: 1, completedCount: 100, completedRevenue: 1000m)],
      June
    );

    row.Topups.Myr.Should().Be(0m);
    row.Topups.Sgd.Should().Be(0m);
    row.Routes.Single(r => r.Key == "jbw").Tickets.Should().Be(100);
  }
}
