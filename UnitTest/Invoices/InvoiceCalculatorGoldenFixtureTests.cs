using Domain.Invoice;
using FluentAssertions;
using FluentAssertions.Execution;

namespace UnitTest.Invoices;

// The figures PRINTED ON THE ISSUED PDFs, asserted directly. Ported from
// invoices/verify.ts.
//
// This is the test that outlives the differential gate. The differential test
// proves C# matches the TypeScript; this one proves both match the documents
// that were actually sent to the partners and paid against. When invoices/ is
// deleted, this is what still says "June 2026 paid ALEX 2,938.26".
//
// Every number below is transcribed from a document, not computed here.
public class InvoiceCalculatorGoldenFixtureTests
{
  private static InvoiceComputed June => InvoiceCalculator.Compute(InvoiceFixture.Input("2026-06"));

  private static InvoiceComputed July => InvoiceCalculator.Compute(InvoiceFixture.Input("2026-07"));

  private static InvoiceComputed August => InvoiceCalculator.Compute(InvoiceFixture.Input("2026-08"));

  // ---- June 2026: BB-2026-9601-A / -B -------------------------------------

  [Fact]
  public void June_reproduces_the_issued_fx_and_fee_rate()
  {
    var c = June;
    using var _ = new AssertionScope();
    c.Fx.TotalFundedRm.Should().Be(20774m);
    c.Fx.TotalFundedSgd.Should().Be(6694m);
    c.Fx.FxRatePrinted.Should().Be(0.32223m);
    c.Fee.TotalPaymentFees.Should().Be(1390m);
    // pinned by FeeRateOverride: the issued rate (5.3%) is applied as printed,
    // not the true ratio of fees to deposits
    c.Fee.FeeRatePct.Should().Be(5.3m);
  }

  [Fact]
  public void June_reproduces_the_issued_per_route_column()
  {
    var c = June;
    using var _ = new AssertionScope();

    var jbw = c.Routes.Single(x => x.Key == "jbw");
    jbw.TicketFaresRm.Should().Be(5500m);
    // the proof that FX is applied at FULL precision: a rounded flat rate gives a different figure
    jbw.TicketFaresSgd.Should().Be(1772.26m);
    // the proof that the fee rate is applied at the PRINTED 4dp value
    jbw.ProcessingFee.Should().Be(583m);
    jbw.DirectCost.Should().Be(2355.26m);
    jbw.Contribution.Should().Be(8644.74m);
    jbw.MarginPct.Should().Be(78.6m);

    var wjb = c.Routes.Single(x => x.Key == "wjb");
    wjb.TicketFaresRm.Should().Be(14700m);
    wjb.TicketFaresSgd.Should().Be(4736.78m);
    wjb.ProcessingFee.Should().Be(439.9m);
    wjb.DirectCost.Should().Be(5176.68m);
    wjb.Contribution.Should().Be(3123.32m);
    wjb.MarginPct.Should().Be(37.6m);
  }

  [Fact]
  public void June_reproduces_the_issued_totals()
  {
    var c = June;
    using var _ = new AssertionScope();
    c.Totals.Tickets.Should().Be(1940);
    c.Totals.Revenue.Should().Be(19300m);
    c.Totals.PricePerTicket.Should().Be(9.95m);
    c.Totals.TicketFaresRm.Should().Be(20200m);
    // the sum of the ROUNDED route figures
    c.Totals.TicketFaresSgd.Should().Be(6509.04m);
    c.Totals.ProcessingFee.Should().Be(1022.9m);
    c.Totals.DirectCost.Should().Be(7531.94m);
    c.Totals.Contribution.Should().Be(11768.06m);
  }

  [Fact]
  public void June_reproduces_the_issued_adjustments()
  {
    var c = June;
    using var _ = new AssertionScope();
    c.Adjustments.TerminatedNet.Should().Be(398m);
    c.Adjustments.TerminatedCount.Should().Be(127);
    c.Adjustments.Infrastructure.Should().Be(370m);
    // The one irreducible discrepancy. The printed wasted fee is 43; the formula
    // gives 42.40. The issued document is honoured via WastedFeeOverride and
    // the variance stays visible in WastedFeeComputed rather than
    // being silently absorbed.
    c.Adjustments.WastedFee.Should().Be(43m);
    c.Adjustments.WastedFeeComputed.Should().Be(42.4m);
  }

  [Fact]
  public void June_reproduces_the_issued_payout()
  {
    var c = June;
    using var _ = new AssertionScope();
    c.Result.NetProfit.Should().Be(11753.06m);
    c.Result.NetMarginPct.Should().Be(60.9m);
    c.Result.MarketingSharePool.Should().Be(5876.53m);

    // The half-cent. 5,876.53 / 2 = 2,938.265, and the leftover cent goes to
    // BEA because her rounding preference is "up" — exactly as the issued
    // PDFs resolved it.
    c.Result.Shares.Single(x => x.Suffix == "A").Amount.Should().Be(2938.26m);
    c.Result.Shares.Single(x => x.Suffix == "B").Amount.Should().Be(2938.27m);

    // June predates the out-of-system recovery, so nothing is withheld.
    c.Recovery.Applies.Should().BeFalse();
    c.Result.Shares.Should().AllSatisfy(s => s.Advance.Should().Be(0m));
  }

  // ---- July 2026 -----------------------------------------------------------

  [Fact]
  public void July_reproduces_the_issued_payout()
  {
    var c = July;
    using var _ = new AssertionScope();
    c.Totals.Tickets.Should().Be(5800);
    c.Totals.Revenue.Should().Be(58000m);
    c.Totals.PricePerTicket.Should().Be(10m);
    c.Result.NetProfit.Should().Be(39232.98m);
    c.Result.MarketingSharePool.Should().Be(19616.49m);

    // 190 partner tickets x $3, no free boosts (waived for July and August)
    c.Recovery.Tickets.Should().Be(190);
    c.Recovery.FreeBoosts.Should().Be(0);
    c.Recovery.Total.Should().Be(570m);

    c.Result.Shares.Single(x => x.Suffix == "A").Amount.Should().Be(9523.24m);
    c.Result.Shares.Single(x => x.Suffix == "B").Amount.Should().Be(9523.25m);
  }

  // ---- August 2026 ---------------------------------------------------------

  [Fact]
  public void August_reproduces_the_issued_payout()
  {
    var c = August;
    using var _ = new AssertionScope();
    c.Totals.Tickets.Should().Be(4600);
    c.Totals.Revenue.Should().Be(46000m);
    c.Totals.PricePerTicket.Should().Be(10m);
    c.Result.NetProfit.Should().Be(32067.98m);
    c.Result.MarketingSharePool.Should().Be(16033.99m);

    c.Recovery.Tickets.Should().Be(120);
    c.Recovery.Total.Should().Be(360m);

    c.Result.Shares.Single(x => x.Suffix == "A").Amount.Should().Be(7836.99m);
    c.Result.Shares.Single(x => x.Suffix == "B").Amount.Should().Be(7837m);
  }

  [Fact]
  public void August_splits_the_pool_without_losing_a_cent()
  {
    // The case that forced largest-remainder allocation: the pool is
    // 16,033.99 and half of it is 8,016.995, so the SHARE BASE half
    // (32,067.98 / 4 = 8,016.995) rounds the same way for both partners.
    // Rounding each share independently loses a cent against the pool.
    var c = August;
    var sum = c.Result.Shares.Sum(x => x.Earned);
    sum.Should().Be(c.Result.MarketingSharePool);
  }
}
