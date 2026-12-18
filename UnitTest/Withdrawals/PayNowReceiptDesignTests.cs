using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.Extensions.Options;
using MigraDoc.DocumentObjectModel.IO;
using PdfSharp.Pdf.IO;

namespace UnitTest.Withdrawals;

// Golden snapshots of the customer-facing payout receipt. The PDF bytes carry
// a timestamp and random document id, so the snapshot is taken one step
// earlier: the display content (JSON) and the full layout (MigraDoc DDL, the
// embedded logo bytes redacted). Regenerate after an intended design change:
//   UPDATE_RECEIPT_GOLDEN=1 dotnet test --filter PayNowReceiptDesignTests
// Write sample PDFs for review:
//   RECEIPT_SAMPLES_DIR=/abs/dir dotnet test --filter PayNowReceiptDesignTests
public class PayNowReceiptDesignTests
{
  public static Withdrawal Sample(
    decimal gross, decimal fee, string payee = "Jane Ann Tan", string phone = "+65-91234567",
    Guid? id = null, string transfer = "9b16d1d4-716c-4c4e-87ac-aafc5a352720",
    IReadOnlyList<WithdrawalLeg>? legs = null, Domain.FeeSpec? feeSpec = null)
  {
    var wid = id ?? Guid.Parse("22a4d164-ce43-47de-b54d-d64d4c648c8c");
    var (reference, remarks) = PayNowTransferFields.Build(wid, gross, fee);
    return new()
    {
      Principal = new()
      {
        Id = wid,
        CreatedAt = new DateTime(2026, 12, 17, 18, 0, 0, DateTimeKind.Utc),
        Status = new() { Status = WithdrawStatus.Completed },
        Legs = legs ?? [],
        FeeSpec = feeSpec,
        Record = new() { Amount = gross, Method = WithdrawalMethod.PayNow, PayNowNumber = phone, PayeeName = payee },
        Payout = new()
        {
          ConfirmationNumber = transfer,
          Attempt = 1,
          Fee = fee,
          GatewayStatus = "PAID",
          Reference = reference,
          Remarks = remarks,
        },
        Complete = new() { CompletedAt = new DateTime(2026, 12, 17, 18, 30, 0, DateTimeKind.Utc), CompleterId = null, Note = "Paid", Receipt = null },
      },
      User = new() { Id = "user-1", Record = new() { Username = "Jane", Email = "jane@example.com", EmailNotifications = true } },
      Wallet = new() { Id = Guid.Empty, UserId = "user-1", Record = new() { Usable = 0, BookingReserve = 0, WithdrawReserve = 0 } },
      Completer = null,
    };
  }

  public static Withdrawal MultiLegPayNow()
  {
    var wid = Guid.Parse("22a4d164-ce43-47de-b54d-d64d4c648c8c");
    WithdrawalLeg Leg(int no, WithdrawalLegRail rail, decimal gross, decimal fee) => new()
    {
      Id = Guid.Empty,
      WithdrawalId = wid,
      LegNo = no,
      Rail = rail,
      Gross = gross,
      Fee = fee,
      Net = gross - fee,
      Status = WithdrawalLegStatus.Completed,
      Attempt = 1,
    };
    return Sample(30m, 2.40m, payee: "Tan Wei Ming", phone: "+65-87654321",
      transfer: "0c3f9e21-5a7b-4c1d-9e8f-112233445566",
      legs: [Leg(1, WithdrawalLegRail.Card, 20m, 0m), Leg(2, WithdrawalLegRail.Card, 10m, 0m), Leg(3, WithdrawalLegRail.PayNow, 30m, 2.40m)],
      feeSpec: new Domain.FeeSpec { Percentage = 4m, FlatAmount = 0m });
  }

  [Fact]
  public void A_multi_leg_receipt_names_the_whole_withdrawal_rate_not_a_misleading_leg_percentage()
  {
    var c = Receipt().Content(MultiLegPayNow(), "22a4d164-ce43-47de-b54d-d64d4c648c8c-L3-1");
    c.FeeLabel.Should().Be("Withdrawal fee (4% of whole withdrawal, taken from this payout)");
    c.AmountWithdrawnLabel.Should().Be("Amount withdrawn (this payout)");
    var capped = MultiLegPayNow();
    capped = capped with { Principal = capped.Principal with { FeeSpec = new Domain.FeeSpec { Percentage = 4m, FlatAmount = 0m, Cap = 2m } } };
    Receipt().Content(capped).FeeLabel.Should().Be("Withdrawal fee (whole withdrawal, taken from this payout)",
      "a capped fee is not simply the quoted rate");
    Receipt().Content(Sample(48m, 1.92m)).AmountWithdrawnLabel.Should().Be("Amount withdrawn");
    c.AmountWithdrawn.Should().Be("30.00");
    c.Fee.Should().Be("-2.40");
    c.AmountPaidOut.Should().Be("27.60");
    c.AirwallexRequestId.Should().Be("22a4d164-ce43-47de-b54d-d64d4c648c8c-L3-1");
  }

  private static PayNowPayoutReceipt Receipt() => new(new Options(new DomainOptions
  {
    BaseUrl = "https://bunnybooker.com",
    SupportEmail = "support@bunnybooker.com",
  }));

  public static IEnumerable<object[]> Cases() =>
  [
    ["s1", Sample(1m, 0.04m), null!],
    ["s48-fee4pct", Sample(48m, 1.92m), null!],
    // S$60 withdrawn as two card refunds (20 + 10) and this PayNow leg (30),
    // which carries the whole 4% fee (2.40)
    ["leg3-of-multi-leg", MultiLegPayNow(), "22a4d164-ce43-47de-b54d-d64d4c648c8c-L3-1"],
  ];

  [Theory]
  [MemberData(nameof(Cases))]
  public void Receipt_content_and_layout_match_the_golden_snapshot(string name, Withdrawal w, string? requestId)
  {
    var content = Receipt().Content(w, requestId);
    var json = JsonSerializer.Serialize(content, new JsonSerializerOptions { WriteIndented = true });
    Golden($"{name}.content.json", json);
    var ddl = DdlWriter.WriteToString(PayNowPayoutReceipt.Build(content, "BunnyBooker"));
    Golden($"{name}.layout.ddl", Regex.Replace(ddl, "base64:[A-Za-z0-9+/=]+", "base64:<logo>"));

    var bytes = Receipt().Render(w, "BunnyBooker", requestId);
    using var doc = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import);
    doc.PageCount.Should().Be(1, "the receipt must fit one A4 page");
    SaveSample($"receipt-{name}.pdf", bytes);
  }

  [Fact]
  public void Receipt_shows_the_required_fields()
  {
    var c = Receipt().Content(Sample(48m, 1.92m));
    c.Issuer.Should().Be("BUNNYBOOKER");
    c.IssuerAddress.Should().Equal("60 Paya Lebar Road, #07-54", "Paya Lebar Square", "Singapore 409051");
    c.Status.Should().Be("PAID");
    c.Currency.Should().Be("SGD");
    c.AmountWithdrawn.Should().Be("48.00");
    c.FeeLabel.Should().Be("Withdrawal fee (4%)");
    c.Fee.Should().Be("-1.92");
    c.AmountPaidOut.Should().Be("46.08");
    c.PaidAt.Should().Be("18 Dec 2026 02:30:00 SGT");
    c.ReceiptNumber.Should().Be("PR-20261218-9B16D1D4716C");
    c.AirwallexTransferId.Should().Be("9b16d1d4-716c-4c4e-87ac-aafc5a352720");
    c.AirwallexRequestId.Should().Be("22a4d164-ce43-47de-b54d-d64d4c648c8c-1");
    c.WithdrawalId.Should().Be("22a4d164-ce43-47de-b54d-d64d4c648c8c");
    c.SupportEmail.Should().Be("support@bunnybooker.com");
    PayoutReceiptContent.Note.Should().Be("This receipt confirms the payout was sent via PayNow through Airwallex.");
  }

  [Theory]
  [InlineData("陈伟明 .", "陈•••")]
  [InlineData("Tan .", "T•••")]
  [InlineData(". Jane , Ann Tan", "Jane A. T.")]
  [InlineData("A", "•••")]
  [InlineData("陈 伟", "陈 •")]
  [InlineData("Jane A Tan", "Jane • T.")]
  [InlineData("Jane A. Tan", "Jane • T.")]
  [InlineData("J. R. R. Tolkien", "J. • • T.")]
  [InlineData("Zoe\u0308 Tan", "Zo\u00eb T.")] // NFC-normalised
  [InlineData("Ajay अजय", "Ajay अ.")]
  [InlineData("\U00020000\U00020001", "\U00020000•••")]
  [InlineData("Jane \U00020000\U00020001", "Jane \U00020000.")]
  [InlineData("", "")]
  [InlineData(null, "")]
  public void Legal_name_mask_edge_cases(string? name, string expected)
  {
    var masked = PayNowTransferFields.MaskPayeeName(name);
    masked.Should().Be(expected);
    if (PayNowTransferFields.NormalizePayeeName(name) is { } full)
      masked.Should().NotContain(full, "the full legal name never appears");
  }

  [Theory]
  [InlineData("Jane Ann Tan", "+65-91234567", "Jane A. T.", "•••• 4567")]
  [InlineData("  Muhammad   bin Abdullah ", "91234567", "Muhammad b. A.", "•••• 4567")]
  [InlineData("Ajay अजय", "+6588887777", "Ajay अ.", "•••• 7777")]
  [InlineData("Madonna", "+65-81234567", "M•••", "•••• 4567")]
  [InlineData("陈伟明", "+65-81234567", "陈•••", "•••• 4567")]
  [InlineData("陈 伟明", "+65-81234567", "陈 伟.", "•••• 4567")]
  [InlineData("TAN,AH KOW", "+65-81234567", "TAN A. K.", "•••• 4567")]
  public void Phone_and_legal_name_are_masked_everywhere_on_the_receipt(string payee, string phone, string name, string mobile)
  {
    var w = Sample(100m, 4m, payee: payee, phone: phone);
    var c = Receipt().Content(w);
    c.PayeeName.Should().Be(name);
    c.PayNowMobile.Should().Be(mobile);
    var ddl = DdlWriter.WriteToString(PayNowPayoutReceipt.Build(c, "BunnyBooker"));
    var json = JsonSerializer.Serialize(c);
    var digits = new string(phone.Where(char.IsAsciiDigit).ToArray());
    foreach (var text in new[] { ddl, json })
    {
      text.Should().NotContain(digits[^8..]).And.NotContain(digits[^5..], "only the last 4 digits may appear");
      text.Should().NotContain(PayNowTransferFields.NormalizePayeeName(payee)!, "the full legal name never appears");
    }
    var bytes = Receipt().Render(w, "BunnyBooker");
    using var pdf = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import);
    foreach (var meta in new[] { pdf.Info.Title, pdf.Info.Subject, pdf.Info.Author, pdf.Info.Keywords })
      meta.Should().NotContain(digits[^5..]).And.NotContain(PayNowTransferFields.NormalizePayeeName(payee)!);
  }

  [Fact]
  public void Every_fixed_receipt_character_has_a_glyph_in_the_embedded_font()
  {
    var c = Receipt().Content(Sample(48m, 1.92m));
    var ddl = DdlWriter.WriteToString(PayNowPayoutReceipt.Build(c, "BunnyBooker"));
    // every label, value and DDL syntax character: all must be printable
    var text = Regex.Replace(ddl, "base64:[A-Za-z0-9+/=]+", "");
    text.Should().Contain("Withdrawal fee (4%)");
    foreach (var style in new[] { PdfSharp.Drawing.XFontStyleEx.Regular, PdfSharp.Drawing.XFontStyleEx.Bold })
    {
      var font = new PdfSharp.Drawing.XFont("Receipt Sans", 10, style);
      foreach (var rune in text.EnumerateRunes().Distinct().Where(r => !Rune.IsControl(r)))
        PdfSharp.Fonts.GlyphHelper.GlyphIndexFromCodePoint(rune.Value, font).Should().NotBe((ushort)0,
          $"U+{rune.Value:X4} '{rune}' would print as a missing-glyph box ({style})");
    }
  }

  // ---- helpers ------------------------------------------------------------

  private static void Golden(string file, string actual, [CallerFilePath] string here = "")
  {
    var path = Path.Combine(Path.GetDirectoryName(here)!, "Golden", "PayNowReceipt", file);
    actual = actual.Replace("\r\n", "\n");
    if (Environment.GetEnvironmentVariable("UPDATE_RECEIPT_GOLDEN") == "1")
    {
      Directory.CreateDirectory(Path.GetDirectoryName(path)!);
      File.WriteAllText(path, actual);
    }
    File.Exists(path).Should().BeTrue($"golden file {file} must be committed");
    actual.Should().Be(File.ReadAllText(path).Replace("\r\n", "\n"), $"receipt changed vs golden {file}; rerun with UPDATE_RECEIPT_GOLDEN=1 if intended");
  }

  private static void SaveSample(string file, byte[] bytes)
  {
    var dir = Environment.GetEnvironmentVariable("RECEIPT_SAMPLES_DIR");
    if (string.IsNullOrEmpty(dir)) return;
    Directory.CreateDirectory(dir);
    File.WriteAllBytes(Path.Combine(dir, file), bytes);
  }

  private sealed class Options(DomainOptions value) : IOptionsMonitor<DomainOptions>
  {
    public DomainOptions CurrentValue => value;
    public DomainOptions Get(string? name) => value;
    public IDisposable? OnChange(Action<DomainOptions, string?> listener) => null;
  }
}
