using Domain.Invoice;
using FluentAssertions;
using FluentAssertions.Execution;

namespace UnitTest.Invoices;

// The gate on the backfill.
//
// June, July and August are being written into the system as issued invoices,
// carrying figures this engine did not originally produce. The inputs for them
// are hand-copied, and a copy error would not announce itself: the engine would
// compute a complete, internally consistent invoice from the wrong input and
// store it as ISSUED — the strongest claim this system makes about money, on a
// month nobody will ever re-read.
//
// So the tests below are about one question: does a wrong transcription get
// REFUSED. The three real months are used as the honest case, and each of the
// ways a transcription can go wrong is checked against them.
public class InvoiceAttestationTests
{
  // What the three issued documents actually say. Transcribed from the PDFs,
  // the same source as InvoiceCalculatorGoldenFixtureTests.
  private static InvoiceAttestation June =>
    new()
    {
      Tickets = 1940,
      Revenue = 19300m,
      NetProfit = 11753.06m,
      Amounts = new Dictionary<string, decimal> { ["A"] = 2938.26m, ["B"] = 2938.27m },
    };

  private static InvoiceAttestation July =>
    new()
    {
      Tickets = 5800,
      Revenue = 58000m,
      NetProfit = 39232.98m,
      Amounts = new Dictionary<string, decimal> { ["A"] = 9523.24m, ["B"] = 9523.25m },
    };

  private static InvoiceAttestation August =>
    new()
    {
      Tickets = 4600,
      Revenue = 46000m,
      NetProfit = 32067.98m,
      Amounts = new Dictionary<string, decimal> { ["A"] = 7836.99m, ["B"] = 7837m },
    };

  private static InvoiceComputed Computed(string month) =>
    InvoiceCalculator.Compute(InvoiceFixture.Input(month));

  [Theory]
  [InlineData("2026-06")]
  [InlineData("2026-07")]
  [InlineData("2026-08")]
  public void The_three_issued_months_transcribe_without_complaint(string month)
  {
    var attested = month switch
    {
      "2026-06" => June,
      "2026-07" => July,
      _ => August,
    };

    InvoiceAttestationCheck.Compare(attested, Computed(month)).Should().BeEmpty();
  }

  // A cent. This is the resolution the check has to have, because a cent is
  // the resolution the disagreements in this project have actually had — the
  // June wasted-fee variance was one.
  [Fact]
  public void A_single_cent_of_disagreement_is_reported()
  {
    var wrong = July with { NetProfit = 39232.99m };

    var m = InvoiceAttestationCheck.Compare(wrong, Computed("2026-07"));

    using var _ = new AssertionScope();
    m.Should().HaveCount(1);
    m[0].Field.Should().Be("netProfit");
    m[0].Attested.Should().Be(39232.99m);
    m[0].Computed.Should().Be(39232.98m);
  }

  [Fact]
  public void A_mistyped_ticket_count_is_reported()
  {
    // 4,600 for 6,400 — a transposition, and the shape of error that a
    // human copying figures actually makes.
    var wrong = August with { Tickets = 6400 };

    var m = InvoiceAttestationCheck.Compare(wrong, Computed("2026-08"));

    m.Should().ContainSingle(x => x.Field == "tickets" && x.Attested == 6400m);
  }

  // The one that matters most: what a partner was paid.
  [Fact]
  public void A_wrong_partner_amount_is_reported_against_that_partner()
  {
    var wrong = July with
    {
      Amounts = new Dictionary<string, decimal> { ["A"] = 9523.24m, ["B"] = 9613.25m },
    };

    var m = InvoiceAttestationCheck.Compare(wrong, Computed("2026-07"));

    using var _ = new AssertionScope();
    m.Should().HaveCount(1);
    m[0].Field.Should().Be("shares.B.amount");
    m[0].Attested.Should().Be(9613.25m);
    m[0].Computed.Should().Be(9523.25m);
  }

  // A partner who was paid but is missing from the attestation. This is the
  // error a total cannot catch — the remaining partners still sum to the pool,
  // so every figure the operator DID copy is correct.
  [Fact]
  public void A_partner_left_out_of_the_attestation_is_reported()
  {
    var wrong = August with
    {
      Amounts = new Dictionary<string, decimal> { ["A"] = 7836.99m },
    };

    var m = InvoiceAttestationCheck.Compare(wrong, Computed("2026-08"));

    using var _ = new AssertionScope();
    m.Should().HaveCount(1);
    m[0].Field.Should().Be("shares.B.amount");
    m[0].Attested.Should().Be(0m);
    m[0].Computed.Should().Be(7837m);
  }

  // The mirror: a partner the operator says was paid, whom the inputs do not
  // include at all. Means the partner list in the transcribed inputs is wrong.
  [Fact]
  public void A_partner_the_inputs_do_not_know_about_is_reported()
  {
    var wrong = June with
    {
      Amounts = new Dictionary<string, decimal>
      {
        ["A"] = 2938.26m,
        ["B"] = 2938.27m,
        ["X"] = 100m,
      },
    };

    var m = InvoiceAttestationCheck.Compare(wrong, Computed("2026-06"));

    using var _ = new AssertionScope();
    m.Should().HaveCount(1);
    m[0].Field.Should().Be("shares.X.amount");
    m[0].Attested.Should().Be(100m);
    m[0].Computed.Should().Be(0m);
  }

  // A suffix is one letter a human types into a form.
  [Fact]
  public void Partner_suffixes_match_regardless_of_case()
  {
    var lower = July with
    {
      Amounts = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
      {
        ["a"] = 9523.24m,
        ["b"] = 9523.25m,
      },
    };

    InvoiceAttestationCheck.Compare(lower, Computed("2026-07")).Should().BeEmpty();
  }

  // Every wrong figure at once, not just the first. An operator who has to
  // re-open the PDF should find out everything to check while it is open.
  [Fact]
  public void Every_disagreement_is_reported_not_just_the_first()
  {
    var wrong = August with
    {
      Tickets = 4610,
      Revenue = 46100m,
      NetProfit = 32068.48m,
      Amounts = new Dictionary<string, decimal> { ["A"] = 7836.98m, ["B"] = 7837m },
    };

    var m = InvoiceAttestationCheck.Compare(wrong, Computed("2026-08"));

    m.Select(x => x.Field)
      .Should()
      .BeEquivalentTo(["tickets", "revenue", "netProfit", "shares.A.amount"]);
  }
}
