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

  private static ResyncReport CreditedReport()
  {
    static PaymentRepair R(PaymentRepairKind kind, string? reason) =>
      new()
      {
        Kind = kind,
        PaymentId = Guid.Parse(kind == PaymentRepairKind.RestoreSucceeded
          ? "11111111-1111-1111-1111-111111111111"
          : "22222222-2222-2222-2222-222222222222"),
        IntentId = "int",
        OldStatus = "REQUIRES_PAYMENT_METHOD",
        OldCaptured = 0m,
        NewStatus = kind == PaymentRepairKind.RestoreSucceeded ? "SUCCEEDED" : "REQUIRES_PAYMENT_METHOD",
        NewCaptured = kind == PaymentRepairKind.RestoreSucceeded ? 30m : 0m,
        Evidence = "e",
        Verified = true,
        HumanLookReason = reason,
      };
    return new()
    {
      Scope = "credited",
      DryRun = true,
      SyncedAt = DateTime.UtcNow,
      Verified = true,
      WalletsScanned = 1,
      Repairs = [R(PaymentRepairKind.RestoreSucceeded, null), R(PaymentRepairKind.GatewayNotFound, "gateway_not_found")],
      Applied = 0,
      ConfirmToken = "t",
      PageSize = 200,
    };
  }

  [Fact]
  public void Credited_rows_carry_needs_human_look_and_its_reason()
  {
    var res = CreditedReport().ToRes();

    res.Repairs[0].NeedsHumanLook.Should().BeFalse();
    res.Repairs[0].NeedsHumanLookReason.Should().BeNull();
    res.Repairs[0].Disposition.Should().Be("planned");
    res.Repairs[1].NeedsHumanLook.Should().BeTrue();
    res.Repairs[1].NeedsHumanLookReason.Should().Be("gateway_not_found");
    res.Repairs[1].Kind.Should().Be("gateway-not-found");
    res.Repairs[1].Disposition.Should().Be("report-only");
  }

  [Fact]
  public void Credited_csv_appends_the_two_human_look_columns()
  {
    var lines = CreditedReport().ToRes().ToCsv().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

    lines[0].Should().EndWith(",\"disposition\",\"needsHumanLook\",\"needsHumanLookReason\"");
    lines[1].Should().EndWith(",\"planned\",\"false\",\"\"");
    lines[2].Should().EndWith(",\"report-only\",\"true\",\"gateway_not_found\"");
  }

  [Fact]
  public void The_wire_names_are_camel_case()
  {
    var json = System.Text.Json.JsonSerializer.Serialize(
      CreditedReport().ToRes(),
      new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
    );
    json.Should().Contain("\"needsHumanLook\":true").And.Contain("\"needsHumanLookReason\":\"gateway_not_found\"");
    System.Text.Json.JsonSerializer.Serialize(
        new ResyncCreditedCountRes(137),
        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
      )
      .Should()
      .Be("{\"count\":137}");
  }

  [Fact]
  public void The_credited_count_endpoint_is_an_admin_only_GET()
  {
    var action = typeof(AdminController).GetMethod(nameof(AdminController.CountCreditedResync))!;
    action.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), false)
      .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
      .Single()
      .Policy.Should()
      .Be(App.StartUp.Registry.AuthPolicies.OnlyAdmin);
    action.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.HttpGetAttribute), false)
      .Cast<Microsoft.AspNetCore.Mvc.HttpGetAttribute>()
      .Single()
      .Template.Should()
      .Be("payments/resync/credited/count");
  }
}
