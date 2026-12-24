using App.Modules.Invoices.API.V1;
using Domain.Invoice;

namespace UnitTest.Invoices;

// The December 2026 rules on made-up tickets: what is kept, what KTMB really gave back, and which
// tickets are taken back out of an earlier month.
public class InvoiceActualsTests
{
  private static readonly DateOnly Nov = new(2026, 11, 1);
  private static readonly DateOnly Dec = new(2026, 12, 1);
  private static readonly DateOnly Jan = new(2027, 1, 1);

  private static readonly Dictionary<string, decimal> Fares = new() { ["jbw"] = 5m, ["wjb"] = 16m };

  private static readonly Dictionary<DateOnly, InvoiceMonthRates> Rates = new[]
    {
      new DateOnly(2026, 9, 1), new DateOnly(2026, 10, 1), Nov, Dec,
    }
    .ToDictionary(m => m, _ => new InvoiceMonthRates { FxRate = 0.32m, FeeRatePct = 4m, FareRm = Fares });

  // SGT wall clock
  private static DateTime Sgt(int y, int mo, int d, int h = 12, int mi = 0) =>
    new DateTimeOffset(y, mo, d, h, mi, 0, TimeSpan.FromHours(8)).UtcDateTime;

  private static InvoiceTerminatedTicket Ticket(DateTime? completed, DateTime terminated) => new()
  {
    Direction = InvoiceDirection.WoodlandsToJb,
    CompletedAt = completed,
    TerminatedAt = terminated,
    Paid = 14m,
    Refunded = 9m,
    Fare = 16m,
    FareCurrency = "MYR",
    KtmbRefund = 10m,
    KtmbRefundCurrency = "MYR",
  };

  private static InvoiceActuals Build(DateOnly month, params InvoiceTerminatedTicket[] tickets) =>
    InvoiceActualsCalculator.Build(month, tickets, Delivered(Input()), Rates, Funded);

  private static readonly InvoiceInputTopups Funded = new() { Myr = 1000m, Sgd = 310m };

  // the records behind `m`'s delivered tickets, every one at its route's fare
  private static Dictionary<string, InvoiceActualCompleted> Delivered(InvoiceMonthInput m) => m.Routes.ToDictionary(
    r => r.Key,
    r =>
    {
      var boost = m.Priority.PerRoute.GetValueOrDefault(r.Key);
      return new InvoiceActualCompleted
      {
        Tickets = r.Tickets, Revenue = r.Revenue, FareRm = r.Tickets * Fares[r.Key], FareSgd = 0m, AssumedFares = 0,
        MonthFareRm = Fares[r.Key], BoostPaid = boost?.Paid ?? 0, BoostFees = boost?.Fee ?? 0m, BoostFree = boost?.Free ?? 0,
      };
    });

  private static InvoiceActualRoute Wjb(InvoiceActuals a) => a.Routes.Single(r => r.Key == "wjb");

  // ---- the cut-over ----

  [Theory]
  [InlineData(2026, 7, false)]
  [InlineData(2026, 11, false)]
  [InlineData(2026, 12, true)]
  [InlineData(2027, 1, true)]
  public void The_rules_start_with_december_2026(int year, int month, bool expected)
  {
    InvoiceCutOver.UsesActuals(new DateOnly(year, month, 28)).Should().Be(expected);
  }

  [Fact]
  public void Months_are_singapore_months()
  {
    InvoiceCutOver.MonthOf(new DateTime(2026, 11, 30, 15, 59, 59, DateTimeKind.Utc)).Should().Be(Nov);
    InvoiceCutOver.MonthOf(new DateTime(2026, 11, 30, 16, 0, 0, DateTimeKind.Utc)).Should().Be(Dec);
    InvoiceCutOver.EndUtc(Dec).Should().Be(new DateTime(2026, 12, 31, 16, 0, 0, DateTimeKind.Utc));
  }

  // ---- kept, KTMB, boosts ----

  [Fact]
  public void Kept_is_what_was_not_refunded_and_the_loss_is_what_ktmb_did_not_give_back()
  {
    var r = Wjb(Build(Dec, Ticket(Sgt(2026, 12, 3), Sgt(2026, 12, 9))));
    (r.Count, r.Paid, r.Refunded, r.Kept).Should().Be((1, 14m, 9m, 5m), "half would be 7");
    (r.FareRm, r.KtmbRefundRm, r.EstimatedKtmbRefunds, r.EstimatedRefunds, r.AssumedFares).Should().Be((16m, 10m, 0, 0, 0));
  }

  [Fact]
  public void A_figure_that_was_never_recorded_is_estimated_and_counted()
  {
    var t = Ticket(Sgt(2026, 12, 3), Sgt(2026, 12, 9));
    var r = Wjb(Build(Dec,
      t with { KtmbRefund = null, KtmbRefundCurrency = null },
      t with { Fare = null, FareCurrency = null },
      t with { Refunded = null },
      t with { KtmbRefund = 3m, KtmbRefundCurrency = "USD" }));
    (r.FareRm, r.KtmbRefundRm).Should().Be((64m, 8m + 10m + 10m + 8m));
    (r.EstimatedKtmbRefunds, r.AssumedFares, r.EstimatedRefunds).Should().Be((2, 1, 1));
    r.Kept.Should().Be(5m + 5m + 7m + 5m);
  }

  [Fact]
  public void Ringgit_and_singapore_dollars_are_never_added_together()
  {
    var t = Ticket(Sgt(2026, 12, 3), Sgt(2026, 12, 9));
    var actuals = Build(Dec, t,
      t with { Fare = 5m, FareCurrency = "SGD", KtmbRefund = 3m, KtmbRefundCurrency = "SGD" },
      // no refund recorded: half the fare, in the fare's own currency
      t with { Fare = 5m, FareCurrency = "SGD", KtmbRefund = null });
    var r = Wjb(actuals);
    (r.FareRm, r.FareSgd, r.KtmbRefundRm, r.KtmbRefundSgd).Should().Be((16m, 10m, 10m, 5.5m));

    var m = InvoiceActualsCalculator.Apply(Input(), actuals);
    m.Routes.Single(x => x.Key == "wjb").Terminated.HalfFareSgd.Should().Be(6m * 0.31m + 4.5m);
  }

  [Fact]
  public void A_ticket_with_no_fare_in_a_month_with_no_fare_is_refused_not_priced_at_zero()
  {
    var noFare = Delivered(Input()).ToDictionary(c => c.Key, c => c.Value with { MonthFareRm = null });
    var act = () => InvoiceActualsCalculator.Build(
      Dec, [Ticket(Sgt(2026, 12, 3), Sgt(2026, 12, 9)) with { Fare = null }], noFare, Rates, Funded);
    act.Should().Throw<InvoiceRecordsException>().WithMessage("*wjb*");
  }

  [Fact]
  public void Only_a_paid_boost_is_kept()
  {
    var t = Ticket(Sgt(2026, 12, 3), Sgt(2026, 12, 9));
    var r = Wjb(Build(Dec, t, t with { Boosted = true }, t with { Boosted = true, BoostFee = 10m }));
    (r.BoostCount, r.BoostFees).Should().Be((1, 10m));
  }

  // ---- never counted twice ----

  [Fact]
  public void A_ticket_completed_and_terminated_in_the_same_month_is_not_taken_back()
  {
    var a = Build(Dec, Ticket(Sgt(2026, 12, 1, 0), Sgt(2026, 12, 31, 23, 59)));
    a.TakeBacks.Should().BeEmpty();
    Wjb(a).Count.Should().Be(1);
  }

  // November's figures were taken on 4 Dec, 08:00 SGT. A November ticket terminated before that was
  // already gone from November's invoice; one terminated from then on was paid for in it.
  [Fact]
  public void A_november_ticket_is_taken_back_only_when_it_ended_after_novembers_figures_were_taken()
  {
    var cut = InvoiceCutOver.NovemberTakenAtUtc;
    cut.Should().Be(Sgt(2026, 12, 4, 8));

    Build(Dec, Ticket(Sgt(2026, 11, 20), cut.AddTicks(-1))).TakeBacks.Should().BeEmpty();
    var t = Build(Dec, Ticket(Sgt(2026, 11, 20), cut)).TakeBacks.Should().ContainSingle().Subject;
    (t.Month, t.Key, t.Tickets, t.Revenue).Should().Be((Nov, "wjb", 1, 14m));
  }

  [Fact]
  public void An_older_ticket_ended_in_december_is_taken_back_from_its_own_month()
  {
    var a = Build(Dec, Ticket(Sgt(2026, 10, 20), Sgt(2026, 12, 1, 0)), Ticket(Sgt(2026, 9, 20), Sgt(2026, 12, 1, 1)));
    a.TakeBacks.Select(t => (t.Month, t.Tickets))
      .Should().Equal((new DateOnly(2026, 9, 1), 1), (new DateOnly(2026, 10, 1), 1));
  }

  [Fact]
  public void From_december_a_month_counts_a_ticket_as_it_stood_when_the_month_ended()
  {
    var lastSecond = Ticket(Sgt(2026, 12, 20), InvoiceCutOver.EndUtc(Dec).AddTicks(-1));
    var newYear = Ticket(Sgt(2026, 12, 20), InvoiceCutOver.EndUtc(Dec));

    InvoiceActualsCalculator.StillCounted([lastSecond, newYear], Dec).Should().Equal(newYear);
    Wjb(Build(Dec, lastSecond, newYear)).Count.Should().Be(1);

    // and January gives back exactly the one December kept
    var jan = Build(Jan, lastSecond, newYear);
    jan.TakeBacks.Should().ContainSingle().Which.Should().Match<InvoiceTakeBack>(t => t.Month == Dec && t.Tickets == 1);
    Wjb(jan).Count.Should().Be(1);
  }

  [Fact]
  public void A_ticket_with_no_completion_record_is_counted_and_not_taken_back()
  {
    var a = Build(Dec, Ticket(null, Sgt(2026, 12, 9)));
    (a.UnknownCompletions, a.TakeBacks.Length, Wjb(a).Count).Should().Be((1, 0, 1));
  }

  // The whole life of one ticket over two invoices earns exactly what the termination left.
  [Fact]
  public void Across_the_two_months_a_terminated_ticket_earns_only_what_it_left()
  {
    var t = Ticket(Sgt(2026, 12, 20), Sgt(2027, 1, 5)) with { Boosted = true, BoostFee = 10m };
    var none = new InvoicePriorityRouteInput { Paid = 0, Fee = 0m, Free = 0 };
    var empty = Input();
    empty = empty with
    {
      Priority = empty.Priority with
      {
        PerRoute = new Dictionary<string, InvoicePriorityRouteInput> { ["jbw"] = none, ["wjb"] = none },
      },
    };
    var withTicket = empty with
    {
      Routes = empty.Routes.Select(r => r.Key != "wjb" ? r : r with { Tickets = r.Tickets + 1, Revenue = r.Revenue + 14m }).ToArray(),
      Priority = empty.Priority with
      {
        PerRoute = new Dictionary<string, InvoicePriorityRouteInput> { ["jbw"] = none, ["wjb"] = none with { Paid = 1, Fee = 10m } },
      },
    };
    decimal Net(InvoiceMonthInput m, InvoiceActuals a) =>
      InvoiceCalculator.Compute(InvoiceActualsCalculator.Apply(m, a)).Result.NetProfit;
    var decRates = new Dictionary<DateOnly, InvoiceMonthRates>
    {
      [Dec] = new() { FxRate = 0.31m, FeeRatePct = 3m, FareRm = Fares },
    };
    InvoiceActuals For(DateOnly m, InvoiceMonthInput input, params InvoiceTerminatedTicket[] ts) =>
      InvoiceActualsCalculator.Build(m, ts, Delivered(input), decRates, Funded);

    var december = Net(withTicket, For(Dec, withTicket, t)) - Net(empty, For(Dec, empty));
    var january = Net(empty, For(Jan, empty, t)) - Net(empty, For(Jan, empty));

    december.Should().Be(14m + 10m - 16m * 0.31m - 0.42m - 0.30m);
    (december + january).Should().Be(5m + 10m - 0.45m - 6m * 0.31m,
      "kept 5, the boost 10, their 3% card fee, and RM 6 KTMB did not give back");
  }

  // ---- the delivered tickets' own fares ----

  private static InvoiceInputRoute Gathered(int tickets, decimal? monthFare) => new()
  {
    Key = "wjb", Direction = InvoiceDirection.WoodlandsToJb, Tickets = tickets, Revenue = 0m,
    Terminated = new InvoiceInputTerminated { Count = 0, KeptRevenue = 0m },
    Priority = new InvoiceInputPriority { Paid = 0, Fee = 0m, Free = 0 },
    MeasuredFare = monthFare,
  };

  [Fact]
  public void Delivered_tickets_are_priced_one_by_one_and_a_missing_fare_is_estimated_and_counted()
  {
    var recorded = new InvoiceRecordedFares { RmTickets = 3, Rm = 48.10m, SgdTickets = 1, Sgd = 5.20m };
    var held = Ticket(Sgt(2026, 12, 20), Sgt(2027, 1, 5));
    var c = InvoiceActualsCalculator.Completed(Gathered(8, 16.03m), recorded,
      [held, held with { Fare = 5.30m, FareCurrency = "SGD" }, held with { Fare = null }, held with { Direction = InvoiceDirection.JbToWoodlands }]);
    // 3 + 1 recorded, 1 + 1 held; the other two, one of them held, at the month's fare
    (c.FareRm, c.FareSgd, c.AssumedFares).Should().Be((48.10m + 16m + 2 * 16.03m, 10.50m, 2));

    var act = () => InvoiceActualsCalculator.Completed(Gathered(5, null), recorded, []);
    act.Should().Throw<InvoiceRecordsException>().WithMessage("*wjb*");
    InvoiceActualsCalculator.Completed(Gathered(4, null), recorded, []).AssumedFares.Should().Be(0, "nothing to estimate, so no month fare is needed");
  }

  [Theory]
  [InlineData(0.004, 0.004, 0.004)]
  [InlineData(1.005, 2.005, 3.005)]
  [InlineData(10.333, 0, 5.557)]
  [InlineData(-1.234, 2.345, 0.111)]
  public void Split_parts_add_up_to_the_rounded_whole(double a, double b, double c)
  {
    decimal[] parts = [(decimal)a, (decimal)b, (decimal)c];
    var split = InvoiceRounding.Split(parts);
    split.Sum().Should().Be(InvoiceRounding.R(parts.Sum()));
    split.Zip(parts).Should().OnlyContain(x => Math.Abs(x.First - x.Second) <= 0.01m);
  }

  [Fact]
  public void The_fares_line_adds_up_the_recorded_fares_and_not_the_average()
  {
    var delivered = Delivered(Input());
    delivered["wjb"] = delivered["wjb"] with { FareRm = delivered["wjb"].FareRm + 0.37m, FareSgd = 1.11m, AssumedFares = 2 };
    var actuals = InvoiceActualsCalculator.Build(Dec, [], delivered, Rates, Funded);
    var c = InvoiceCalculator.Compute(InvoiceActualsCalculator.Apply(Input(), actuals));

    var rm = delivered.Values.Sum(d => d.FareRm);
    c.Totals.TicketFaresRm.Should().Be(rm);
    c.Totals.TicketFaresSgd.Should().Be(InvoiceRounding.R(rm * 0.31m + 1.11m));
    c.Routes.Sum(r => r.TicketFaresSgd).Should().Be(c.Totals.TicketFaresSgd);
    InvoiceHtml.Render(c, c.Result.Shares[0]).Should()
      .Contain($"added up ticket by ticket: RM {rm:N2} and SGD 1.11. <b>Estimated:</b> 2 tickets had no recorded fare")
      .And.Contain($"KTMB ticket fares &middot; RM {rm:N2} and SGD 1.11 @");
  }

  [Fact]
  public void The_tickets_revenue_fares_and_boosts_a_caller_sends_are_discarded()
  {
    var sent = Input() with
    {
      Routes = Input().Routes.Select(r => r with { Tickets = 999, Revenue = 1m, FareRm = 99m }).ToArray(),
      Priority = Input().Priority with { PerRoute = new Dictionary<string, InvoicePriorityRouteInput>() },
    };
    InvoiceActualsCalculator.Apply(sent, Build(Dec)).Should().BeEquivalentTo(InvoiceActualsCalculator.Apply(Input(), Build(Dec)));
  }

  // RM 0.50 @ 0.31 is 0.155 on each route: rounded one by one they add up to 0.32
  [Fact]
  public void Fares_lost_are_rounded_once_over_both_routes()
  {
    var t = Ticket(Sgt(2026, 12, 3), Sgt(2026, 12, 9)) with { Fare = 16m, KtmbRefund = 15.50m };
    var m = InvoiceActualsCalculator.Apply(Input(), Build(Dec, t, t with { Direction = InvoiceDirection.JbToWoodlands }));
    m.Routes.Sum(r => r.Terminated.HalfFareSgd).Should().Be(0.31m);
  }

  // 3% of 10.50 is 0.315 on the ticket and on its boost: rounded apart they add up to 0.64
  [Fact]
  public void The_card_fee_on_money_kept_is_rounded_once_with_the_boosts()
  {
    var t = Ticket(Sgt(2026, 12, 3), Sgt(2026, 12, 9)) with { Paid = 20.50m, Refunded = 10m, Boosted = true, BoostFee = 10.50m };
    InvoiceCalculator.Compute(InvoiceActualsCalculator.Apply(Input(), Build(Dec, t))).KeptFee
      .Should().Be(new InvoiceKeptFee { Kept = 21m, Fee = 0.63m });
  }

  // 3% of 10.50 is 0.315 on each route: rounded one by one they add up to 0.64
  [Fact]
  public void The_card_fee_is_rounded_once_on_everything_collected()
  {
    var delivered = Delivered(Input()).ToDictionary(
      d => d.Key, d => d.Value with { Revenue = 10.50m, BoostPaid = 1, BoostFees = 10.50m });
    var c = InvoiceCalculator.Compute(InvoiceActualsCalculator.Apply(Input(), InvoiceActualsCalculator.Build(Dec, [], delivered, Rates, Funded)));

    c.Fee.FeeRatePct.Should().Be(3m);
    c.Totals.ProcessingFee.Should().Be(0.63m);
    c.Ancillary.Priority.FeeCost.Should().Be(0.63m);
    c.Routes.Sum(r => r.ProcessingFee + r.Priority.FeeCost).Should().Be(1.26m);
  }

  [Fact]
  public void A_december_ticket_is_taken_back_at_its_own_fare_because_december_booked_that()
  {
    var t = Ticket(Sgt(2026, 12, 20), Sgt(2027, 1, 5));
    var back = Build(Jan, t with { Fare = 17.50m }, t with { Fare = 5m, FareCurrency = "SGD" }, t with { Fare = null }).TakeBacks.Single();
    (back.RecordedFaresRm, back.RecordedFaresSgd).Should().Be((33.50m, 5m), "RM 17.50, and RM 16 for the one with none recorded");

    // December had no RM fare at all: only a ticket with none recorded needs one
    var noFare = Rates.ToDictionary(r => r.Key, r => r.Value with { FareRm = new Dictionary<string, decimal>() });
    InvoiceActuals TakenBackIn(InvoiceTerminatedTicket x) => InvoiceActualsCalculator.Build(Jan, [x], Delivered(Input()), noFare, Funded);
    TakenBackIn(t with { Fare = 5m, FareCurrency = "SGD" }).TakeBacks.Single().RecordedFaresSgd.Should().Be(5m);
    var act = () => TakenBackIn(t with { Fare = null });
    act.Should().Throw<InvoiceRecordsException>().WithMessage("*wjb*");

    var nov = Build(Dec, Ticket(Sgt(2026, 11, 20), Sgt(2026, 12, 9)) with { Fare = 17.50m }).TakeBacks.Single();
    (nov.RecordedFaresRm, nov.RecordedFaresSgd, nov.FareRm).Should().Be((null, null, 16m), "November was invoiced at the average fare");
  }

  // ---- onto the invoice ----

  private static InvoiceMonthInput Input()
  {
    var m = InvoiceOldRulesFixture.Input("2026-11");
    return m with
    {
      Period = new InvoicePeriod { Label = "1–31 Dec 2026", MonthName = "December 2026", Seq = "1201" },
      Topups = [new InvoiceTopup { Date = "", Rm = 1000m, Sgd = 310m }],
      Fees = new InvoiceFeesInput { Gateway = 10m, PaymentMethod = 20m },
      GrossDeposits = 1000m,
      Routes = m.Routes.Select(r => r with { FareRm = Fares[r.Key], Revenue = r.Tickets * 10m }).ToArray(),
      PartnerRecovery = null,
    };
  }

  [Fact]
  public void What_the_caller_sent_for_the_recorded_lines_is_discarded()
  {
    var m = InvoiceActualsCalculator.Apply(Input(), Build(Dec, Ticket(Sgt(2026, 12, 3), Sgt(2026, 12, 9))));
    m.Routes.Single(r => r.Key == "wjb").Terminated
      .Should().Be(new InvoiceTerminatedInput { Count = 1, KeptRevenue = 5m, HalfFareSgd = 1.86m });
    m.Routes.Single(r => r.Key == "jbw").Terminated
      .Should().Be(new InvoiceTerminatedInput { Count = 0, KeptRevenue = 0m, HalfFareSgd = 0m });
    (m.Priority.KeptOnCancelled, m.Priority.KeptOnCancelledCount).Should().Be((0m, 0), "10.00 was typed by hand");
  }

  [Fact]
  public void The_taken_back_profit_leaves_net_profit_at_the_earlier_months_rates()
  {
    var t = Ticket(Sgt(2026, 11, 20), Sgt(2026, 12, 9)) with { Boosted = true, BoostFee = 10m };
    var with = InvoiceCalculator.Compute(InvoiceActualsCalculator.Apply(Input(), Build(Dec, t)));
    var without = InvoiceCalculator.Compute(InvoiceActualsCalculator.Apply(Input(), Build(Dec, t) with { TakeBacks = [] }));

    // 24.00 income - RM 16 @ 0.32 - 4% of 14.00 and of 10.00
    with.TakenBack!.Total.Should().Be(24m - 5.12m - 0.56m - 0.40m);
    (without.Result.NetProfit - with.Result.NetProfit).Should().Be(with.TakenBack.Total);
    with.Result.Shares.Sum(s => s.Earned).Should().Be(with.Result.MarketingSharePool);
    with.ToRes().TakenBack!.Lines.Single().Month.Should().Be("11-2026");
  }

  [Fact]
  public void The_card_fee_on_money_kept_is_its_own_cost_and_no_other_line_moves()
  {
    var actuals = Build(Dec, Ticket(Sgt(2026, 12, 3), Sgt(2026, 12, 9)) with { Boosted = true, BoostFee = 10m });
    var m = InvoiceActualsCalculator.Apply(Input(), actuals);
    var c = InvoiceCalculator.Compute(m);
    // the same figures without the December block: the old arithmetic, which charged no fee here
    var without = InvoiceCalculator.Compute(m with { Actuals = null });

    // 3% of 5.00 kept and the 10.00 boost
    c.KeptFee.Should().Be(new InvoiceKeptFee { Kept = 15m, Fee = 0.45m });
    without.KeptFee.Should().BeNull();
    (without.Result.NetProfit - c.Result.NetProfit).Should().Be(0.45m);
    c.Adjustments.Should().BeEquivalentTo(without.Adjustments);
    c.Ancillary.Should().BeEquivalentTo(without.Ancillary);
    c.Totals.Should().BeEquivalentTo(without.Totals);
    c.ToRes().KeptFee.Should().Be(new InvoiceKeptFeeRes(15m, 0.45m));
  }

  [Fact]
  public void A_missing_repeated_or_unknown_route_is_refused()
  {
    var a = Build(Dec);
    var m = Input();
    InvoiceActualsCalculator.Mismatch(m, a).Should().BeNull();
    InvoiceActualsCalculator.Mismatch(m with { Routes = m.Routes[..1] }, a).Should().Contain("wjb");
    InvoiceActualsCalculator.Mismatch(m with { Routes = [m.Routes[0], m.Routes[1], m.Routes[1]] }, a).Should().Contain("once");
    InvoiceActualsCalculator.Mismatch(m with { Routes = [.. m.Routes, m.Routes[0] with { Key = "extra" }] }, a)
      .Should().Contain("extra", "its terminated figures would be the caller's own");
  }

  // ---- the document ----

  private static string Html(params InvoiceTerminatedTicket[] tickets)
  {
    var c = InvoiceCalculator.Compute(InvoiceActualsCalculator.Apply(Input(), Build(Dec, tickets)));
    return InvoiceHtml.Render(c, c.Result.Shares[0]);
  }

  [Fact]
  public void The_december_document_describes_the_records_and_not_the_old_halves()
  {
    var html = Html(Ticket(Sgt(2026, 11, 20), Sgt(2026, 12, 9)), Ticket(Sgt(2026, 12, 3), Sgt(2026, 12, 9)));
    foreach (var old in new[] { "Assumes 50%", "you keep 50%", "RefundPercentage", "&frac12;", "KTMB refund 50% of fare", "ESTIMATED", "Estimated" })
      html.Should().NotContain(old);
    html.Should().Contain("Recorded KTMB refunds</span>")
      .And.Contain("Riders had paid SGD 28.00 and got SGD 18.00 back in their wallets, so SGD 10.00 was really kept")
      .And.Contain("KTMB was paid RM 32.00 for these tickets and gave back RM 20.00")
      .And.Contain("Taken back &middot; 1 ticket counted in November 2026, terminated since")
      .And.Contain("<li>Taken back (1).")
      .And.Contain("recorded on 2 of 2 terminated tickets")
      .And.Contain("<tr><td>Card processing fee on money kept from terminated bookings &middot; 3.0000%</td><td>&mdash;</td><td>&mdash;</td><td>0.30</td></tr>")
      .And.Contain("SGD 10.00 kept, boost fees included, costs SGD 0.30, shown as its own")
      .And.Contain("Card fee on money kept 0.30");
  }

  [Fact]
  public void An_estimate_says_so_everywhere_it_is_used()
  {
    var html = Html(Ticket(Sgt(2026, 12, 3), Sgt(2026, 12, 9)) with { KtmbRefund = null });
    html.Should().Contain("Recorded KTMB refunds, 1 estimated</span>")
      .And.Contain("1 ticket had no recorded KTMB refund, so half the fare is assumed")
      .And.Contain("KTMB refund on 1 ticket &mdash; ESTIMATED at 50% of the fare")
      .And.Contain("recorded on 0 of 1 terminated tickets")
      .And.NotContain("Taken back");
  }

  [Fact]
  public void An_unknown_completion_month_is_printed_even_when_nothing_is_taken_back()
  {
    var unknown = Ticket(null, Sgt(2026, 12, 9));
    Html(unknown).Should().Contain("<li>Not taken back. 1 ticket terminated this month had no recorded completion month and is not taken back from any earlier invoice.</li>");
    Html(unknown, unknown, Ticket(Sgt(2026, 11, 20), Sgt(2026, 12, 9))).Should().Contain("<li>Taken back (1).")
      .And.Contain("2 tickets terminated this month had no recorded completion month and are not taken back from any earlier invoice.</li>")
      .And.NotContain("Not taken back.");
  }

  [Fact]
  public void Money_in_minus_money_out_is_still_the_net_profit()
  {
    var c = InvoiceCalculator.Compute(InvoiceActualsCalculator.Apply(Input(),
      Build(Dec, Ticket(Sgt(2026, 11, 20), Sgt(2026, 12, 9)))));
    var html = InvoiceHtml.Render(c, c.Result.Shares[0]);
    decimal Total(string label) => decimal.Parse(
      System.Text.RegularExpressions.Regex.Match(html, $"<td>{label}</td>(?:<td>&mdash;</td>)+<td>([-0-9.,]+)</td>").Groups[1].Value,
      System.Globalization.CultureInfo.InvariantCulture);
    c.TakenBack!.Total.Should().BePositive();
    c.KeptFee!.Fee.Should().BePositive();
    (Total("Total in") - Total("Total out")).Should().Be(c.Result.NetProfit);
  }
}
