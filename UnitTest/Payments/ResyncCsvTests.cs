using App.Modules.Admin.API.V1;
using FluentAssertions;

namespace UnitTest.Payments;

public class ResyncCsvTests
{
  [Theory]
  [InlineData("=1+1", "\"'=1+1\"")]
  [InlineData("+cmd", "\"'+cmd\"")]
  [InlineData("-2", "\"'-2\"")]
  [InlineData("@SUM(A1)", "\"'@SUM(A1)\"")]
  [InlineData("\tx", "\"'\tx\"")]
  [InlineData("\rx", "\"'\rx\"")]
  [InlineData("\nx", "\"'\nx\"")]
  public void A_formula_leading_cell_gets_an_apostrophe_and_is_quoted(string cell, string expected)
  {
    ResyncMapper.CsvCell(cell).Should().Be(expected);
  }

  [Theory]
  [InlineData("plain", "\"plain\"")]
  [InlineData("", "\"\"")]
  [InlineData("a,b", "\"a,b\"")]
  [InlineData("say \"hi\"", "\"say \"\"hi\"\"\"")]
  [InlineData("line1\nline2", "\"line1\nline2\"")]
  public void Every_cell_is_quoted_and_inner_quotes_doubled(string cell, string expected)
  {
    ResyncMapper.CsvCell(cell).Should().Be(expected);
  }

  [Fact]
  public void Every_cell_of_a_row_is_quoted_including_ids_and_numbers()
  {
    var res = new ResyncPaymentsRes(
      "all",
      true,
      DateTime.UtcNow,
      true,
      1,
      0,
      "tok",
      null,
      100,
      [
        new ResyncRepairRes(
          "restore-succeeded",
          Guid.Parse("11111111-1111-1111-1111-111111111111"),
          "int_1",
          "REQUIRES_PAYMENT_METHOD",
          0m,
          "SUCCEEDED",
          30m,
          "=HYPERLINK(\"http://x\")",
          true
        ),
      ],
      []
    );

    var lines = res.ToCsv().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

    lines[1]
      .Should()
      .Be(
        "\"restore-succeeded\",\"11111111-1111-1111-1111-111111111111\",\"int_1\","
          + "\"REQUIRES_PAYMENT_METHOD\",\"0.00\",\"SUCCEEDED\",\"30.00\",\"true\","
          + "\"'=HYPERLINK(\"\"http://x\"\")\""
      );
  }
}
