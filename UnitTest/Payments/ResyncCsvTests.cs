using App.Modules.Admin.API.V1;
using Domain.Payment;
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
          true,
          "planned"
        ),
      ],
      []
    );

    var lines = res.ToCsv().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

    lines[0]
      .Should()
      .Be(
        "\"kind\",\"paymentId\",\"intentId\",\"oldStatus\",\"oldCaptured\",\"newStatus\","
          + "\"newCaptured\",\"verified\",\"evidence\",\"disposition\""
      );
    lines[1]
      .Should()
      .Be(
        "\"restore-succeeded\",\"11111111-1111-1111-1111-111111111111\",\"int_1\","
          + "\"REQUIRES_PAYMENT_METHOD\",\"0.00\",\"SUCCEEDED\",\"30.00\",\"true\","
          + "\"'=HYPERLINK(\"\"http://x\"\")\",\"planned\""
      );
  }

  [Fact]
  public void Each_repair_reports_what_actually_happened_to_it()
  {
    PaymentRepair Repair(PaymentRepairKind kind) =>
      new()
      {
        Kind = kind,
        PaymentId = Guid.NewGuid(),
        IntentId = "int",
        OldStatus = "REQUIRES_PAYMENT_METHOD",
        OldCaptured = 0m,
        NewStatus = "SUCCEEDED",
        NewCaptured = 30m,
        Evidence = "e",
        Verified = true,
      };
    var restored = Repair(PaymentRepairKind.RestoreSucceeded);
    var moved = Repair(PaymentRepairKind.RestoreSucceeded);
    var reportOnly = Repair(PaymentRepairKind.MissedCredit);
    DateTime now = DateTime.UtcNow;

    ResyncReport Report(bool dryRun, IReadOnlyList<SkippedRepair> skipped) =>
      new()
      {
        Scope = "all",
        DryRun = dryRun,
        SyncedAt = now,
        Verified = true,
        WalletsScanned = 1,
        Repairs = [restored, moved, reportOnly],
        Applied = 1,
        Skipped = skipped,
        ConfirmToken = "t",
      };

    Report(true, []).ToRes().Repairs.Select(x => x.Disposition)
      .Should().Equal("planned", "planned", "report-only");
    Report(
        false,
        [new SkippedRepair { PaymentId = moved.PaymentId, IntentId = "int", Reason = "changed since plan" }]
      )
      .ToRes()
      .Repairs.Select(x => x.Disposition)
      .Should()
      .Equal("applied", "skipped: changed since plan", "report-only");
  }
}
