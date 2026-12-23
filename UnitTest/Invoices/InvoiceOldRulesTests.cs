using System.Text.Json;
using App.Modules.Invoices.API.V1;
using App.Modules.Invoices.Data;
using Domain.Invoice;

namespace UnitTest.Invoices;

// A period before December 2026 must come out exactly as it did before the December rules existed:
// every figure, every stored byte, every word of the document. The golden files were written by the
// previous code (see InvoiceOldRulesFixture).
public class InvoiceOldRulesTests
{
  public static IEnumerable<object[]> Months() => InvoiceOldRulesFixture.Months.Select(m => new object[] { m });

  private static string Golden(string name) =>
    File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Invoices", "Fixtures", name));

  private static string Json<T>(T value) => JsonSerializer.Serialize(value, InvoiceDocumentDataMapper.Frozen);

  [Theory]
  [MemberData(nameof(Months))]
  public void A_settled_month_computes_stores_and_answers_byte_for_byte_as_before(string month)
  {
    var input = InvoiceOldRulesFixture.Input(month);
    var computed = InvoiceCalculator.Compute(input);

    Json(input).Should().Be(Golden($"old-rules-{month}-inputs.json"));
    Json(computed).Should().Be(Golden($"old-rules-{month}-computed.json"));
    Json(computed.ToRes()).Should().Be(Golden($"old-rules-{month}-response.json"));
  }

  [Theory]
  [MemberData(nameof(Months))]
  public void A_settled_month_prints_byte_for_byte_as_before(string month)
  {
    var computed = InvoiceCalculator.Compute(InvoiceOldRulesFixture.Input(month));
    InvoiceHtml.Render(computed, computed.Result.Shares[1]).Should().Be(Golden($"old-rules-{month}.html"));
  }

  [Theory]
  [MemberData(nameof(Months))]
  public void An_invoice_stored_by_the_previous_code_still_reads_prints_and_shows_no_drift(string month)
  {
    var inputs = JsonSerializer.Deserialize<InvoiceMonthInput>(
      Golden($"old-rules-{month}-inputs.json"), InvoiceDocumentDataMapper.Frozen)!;
    var stored = JsonSerializer.Deserialize<InvoiceComputed>(
      Golden($"old-rules-{month}-computed.json"), InvoiceDocumentDataMapper.Frozen)!;

    inputs.Actuals.Should().BeNull();
    stored.TakenBack.Should().BeNull();
    stored.KeptFee.Should().BeNull();
    InvoiceHtml.Render(stored, stored.Result.Shares[1]).Should().Be(Golden($"old-rules-{month}.html"));
    InvoiceDriftCheck.Compare(Guid.NewGuid(), 1, InvoiceFigures.Of(stored), inputs).HasDrift.Should().BeFalse();
  }
}
