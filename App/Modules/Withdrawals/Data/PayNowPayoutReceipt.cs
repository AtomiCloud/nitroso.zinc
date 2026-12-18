using System.Globalization;
using System.Text;
using App.StartUp.Options;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Drawing;
using PdfSharp.Fonts;

namespace App.Modules.Withdrawals.Data;

public interface IPayNowPayoutReceipt
{
  // requestId: the Airwallex request id of the transfer this receipt proves
  // (legacy withdrawal "{id}-{attempt}", pieces leg "{id}-L{n}-{attempt}").
  byte[] Render(Withdrawal withdrawal, string senderBusinessName, string? requestId = null);
}

// Every customer-facing string on the receipt, computed once. The PDF layout
// only places these; the golden test pins them. Phone and legal name are
// masked here and nowhere is the raw value carried further.
public record PayoutReceiptContent
{
  public required string Issuer { get; init; }
  public required IReadOnlyList<string> IssuerAddress { get; init; }
  public required string SupportEmail { get; init; }
  public required string Website { get; init; }
  public required string ReceiptNumber { get; init; }
  public required string PaidAt { get; init; }
  public required string Status { get; init; }
  public required string Currency { get; init; }
  public required string AmountWithdrawnLabel { get; init; }
  public required string AmountWithdrawn { get; init; }
  public required string FeeLabel { get; init; }
  public required string Fee { get; init; }
  public required string AmountPaidOut { get; init; }
  public required string PayeeName { get; init; }
  public required string PayNowMobile { get; init; }
  public required string TransferReference { get; init; }
  public required string WithdrawalId { get; init; }
  public required string AirwallexTransferId { get; init; }
  public required string AirwallexRequestId { get; init; }

  public const string Note = "This receipt confirms the payout was sent via PayNow through Airwallex.";
}

public class PayNowPayoutReceipt(IOptionsMonitor<DomainOptions>? domain = null) : IPayNowPayoutReceipt
{
  // Legal entity shown on the receipt; matches the bunnybooker.com footer.
  public const string IssuerName = "BUNNYBOOKER";
  public static readonly IReadOnlyList<string> IssuerAddressLines =
    ["60 Paya Lebar Road, #07-54", "Paya Lebar Square", "Singapore 409051"];
  private const string DefaultSupportEmail = "support@bunnybooker.com";
  private const string DefaultWebsite = "https://bunnybooker.com";

  // Embedded font keeps Linux containers independent of OS font installation.
  static PayNowPayoutReceipt() => GlobalFontSettings.FontResolver ??= new ReceiptFontResolver();

  private static readonly TimeZoneInfo Sgt = TimeZoneInfo.FindSystemTimeZoneById("Asia/Singapore");

  public static string DateSgt(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(
    DateTime.SpecifyKind(utc, DateTimeKind.Utc), Sgt)
    .ToString("dd MMM yyyy HH:mm:ss 'SGT'", CultureInfo.InvariantCulture);

  // Stable per transfer, so a regenerated receipt keeps its number:
  // "PR-" + SGT pay date + first 12 characters of the Airwallex transfer id.
  public static string ReceiptNumber(Withdrawal withdrawal)
  {
    var w = withdrawal.Principal;
    var day = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(w.Complete!.CompletedAt, DateTimeKind.Utc), Sgt);
    var source = w.Payout?.ConfirmationNumber is { Length: > 0 } transfer ? transfer : w.Id.ToString("N");
    var tail = new string(source.Where(char.IsAsciiLetterOrDigit).Take(12).ToArray()).ToUpperInvariant();
    return FormattableString.Invariant($"PR-{day:yyyyMMdd}-{tail}");
  }

  public static string Money(decimal v) =>
    Math.Round(v, 2, MidpointRounding.ToEven).ToString("#,##0.00", CultureInfo.InvariantCulture);

  public PayoutReceiptContent Content(Withdrawal withdrawal, string? requestId = null)
  {
    var w = withdrawal.Principal;
    var p = w.Payout ?? throw new InvalidOperationException("Payout bookkeeping missing");
    var complete = w.Complete ?? throw new InvalidOperationException("Payout completion missing");
    var o = domain?.CurrentValue;
    return new PayoutReceiptContent
    {
      Issuer = IssuerName,
      IssuerAddress = IssuerAddressLines,
      SupportEmail = string.IsNullOrWhiteSpace(o?.SupportEmail) ? DefaultSupportEmail : o.SupportEmail,
      Website = (string.IsNullOrWhiteSpace(o?.BaseUrl) ? DefaultWebsite : o.BaseUrl)
        .Replace("https://", "").Replace("http://", "").TrimEnd('/'),
      ReceiptNumber = ReceiptNumber(withdrawal),
      PaidAt = DateSgt(complete.CompletedAt),
      Status = "PAID",
      Currency = "SGD",
      AmountWithdrawnLabel = w.Legs.Count > 1 ? "Amount withdrawn (this payout)" : "Amount withdrawn",
      AmountWithdrawn = Money(w.Record.Amount),
      FeeLabel = FeeLabel(w, p.Fee),
      Fee = p.Fee == 0 ? Money(0) : "-" + Money(p.Fee),
      AmountPaidOut = Money(w.Record.Amount - p.Fee),
      PayeeName = PayNowTransferFields.MaskPayeeName(w.Record.PayeeName),
      PayNowMobile = PayNowTransferFields.MaskMobile(w.Record.PayNowNumber),
      TransferReference = p.Reference ?? "—",
      WithdrawalId = w.Id.ToString(),
      AirwallexTransferId = p.ConfirmationNumber ?? "—",
      AirwallexRequestId = requestId ?? FormattableString.Invariant($"{w.Id}-{p.Attempt}"),
    };
  }

  // A single-transfer withdrawal states its fee as a share of this amount.
  // A pieces withdrawal with several legs takes the whole withdrawal's fee off
  // one PayNow leg, so a per-leg percentage would mislead ("8%"). It says the
  // fee belongs to the whole withdrawal and was taken from this payout, and
  // names the quoted rate only when the rate alone defines the fee (no flat
  // part, no cap).
  public static string FeeLabel(WithdrawalPrincipal w, decimal fee)
  {
    if (w.Legs.Count <= 1) return $"Withdrawal fee ({PayNowTransferFields.FeePercent(w.Record.Amount, fee)}%)";
    if (fee == 0) return "Withdrawal fee";
    return w.FeeSpec is { FlatAmount: 0, Percentage: > 0, Cap: null } spec
      ? FormattableString.Invariant($"Withdrawal fee ({spec.Percentage:0.##}% of whole withdrawal, taken from this payout)")
      : "Withdrawal fee (whole withdrawal, taken from this payout)";
  }

  public byte[] Render(Withdrawal withdrawal, string senderBusinessName, string? requestId = null)
  {
    var doc = Build(Content(withdrawal, requestId), senderBusinessName);
    var renderer = new PdfDocumentRenderer { Document = doc };
    renderer.RenderDocument();
    using var output = new MemoryStream();
    renderer.PdfDocument.Save(output, false);
    return output.ToArray();
  }

  // ---- layout ------------------------------------------------------------

  private static readonly Color Ink = new(0x11, 0x18, 0x27);
  private static readonly Color Muted = new(0x6b, 0x72, 0x80);
  private static readonly Color Line = new(0xe5, 0xe7, 0xeb);
  private static readonly Color Soft = new(0xf9, 0xfa, 0xfb);
  private static readonly Color Brand = new(0xff, 0x6b, 0x35);
  private static readonly Color BrandSoft = new(0xff, 0xf4, 0xed);
  private static readonly Color PaidInk = new(0x04, 0x78, 0x57);
  private static readonly Color PaidSoft = new(0xd1, 0xfa, 0xe5);
  private static readonly Color White = new(0xff, 0xff, 0xff);

  private static readonly Unit ContentWidth = Unit.FromCentimeter(17);

  // Pure document model: deterministic for the same content, which is what
  // the golden test snapshots (as MigraDoc DDL).
  public static Document Build(PayoutReceiptContent c, string senderBusinessName)
  {
    var doc = new Document();
    doc.Info.Title = $"{senderBusinessName} payout receipt {c.ReceiptNumber}";
    doc.Info.Subject = $"Withdrawal {c.WithdrawalId}; transfer {c.AirwallexTransferId}";
    doc.Info.Author = senderBusinessName;
    var normal = doc.Styles[StyleNames.Normal]!;
    normal.Font.Name = "Receipt Sans";
    normal.Font.Size = 9.5;
    normal.Font.Color = Ink;
    normal.ParagraphFormat.LineSpacingRule = MigraDoc.DocumentObjectModel.LineSpacingRule.Multiple;
    normal.ParagraphFormat.LineSpacing = 1.15;

    var section = doc.AddSection();
    var page = section.PageSetup;
    page.PageFormat = PageFormat.A4;
    page.TopMargin = Unit.FromCentimeter(1.8);
    page.BottomMargin = Unit.FromCentimeter(2.2);
    page.LeftMargin = Unit.FromCentimeter(2);
    page.RightMargin = Unit.FromCentimeter(2);
    page.FooterDistance = Unit.FromCentimeter(1);

    Header(section, c, senderBusinessName);
    Hero(section, c);
    Parties(section, c);
    Amounts(section, c);
    References(section, c);
    NoteBox(section);
    Footer(section, c);
    return doc;
  }

  private static void Header(Section section, PayoutReceiptContent c, string senderBusinessName)
  {
    var t = Grid(section, 1.9, 8.1, 7.0);
    var row = t.AddRow();
    row.VerticalAlignment = VerticalAlignment.Top;
    var logo = row.Cells[0].AddImage("base64:" + Convert.ToBase64String(Logo.Value));
    logo.Width = Unit.FromCentimeter(1.5);
    logo.LockAspectRatio = true;

    var brand = row.Cells[1];
    var name = brand.AddParagraph(senderBusinessName);
    name.Format.Font.Size = 16;
    name.Format.Font.Bold = true;
    name.Format.SpaceAfter = Unit.FromPoint(2);
    var legal = brand.AddParagraph(c.Issuer);
    legal.Format.Font.Size = 8;
    legal.Format.Font.Bold = true;
    legal.Format.Font.Color = Muted;
    foreach (var line in c.IssuerAddress) Small(brand.AddParagraph(line));

    var title = row.Cells[2];
    title.Format.Alignment = ParagraphAlignment.Right;
    var h = title.AddParagraph("Payout receipt");
    h.Format.Font.Size = 20;
    h.Format.Font.Bold = true;
    h.Format.SpaceAfter = Unit.FromPoint(6);
    KeyLine(title, "Receipt no.", c.ReceiptNumber);
    KeyLine(title, "Paid on", c.PaidAt);

    var rule = section.AddParagraph();
    rule.Format.SpaceBefore = Unit.FromPoint(14);
    rule.Format.SpaceAfter = Unit.FromPoint(18);
    rule.Format.Borders.Bottom.Width = Unit.FromPoint(2);
    rule.Format.Borders.Bottom.Color = Brand;
    rule.Format.Font.Size = 1;
  }

  private static void Hero(Section section, PayoutReceiptContent c)
  {
    var t = Grid(section, 12.6, 1.8, 2.6);
    t.Shading.Color = BrandSoft;
    t.TopPadding = t.BottomPadding = Unit.FromPoint(12);
    Inset(t, 14);
    var row = t.AddRow();
    row.VerticalAlignment = VerticalAlignment.Center;
    var label = row.Cells[0].AddParagraph("Amount paid out");
    label.Format.Font.Color = Muted;
    label.Format.SpaceAfter = Unit.FromPoint(2);
    var amount = row.Cells[0].AddParagraph();
    amount.AddFormattedText($"{c.Currency} ", new Font { Size = 13, Bold = true, Color = Muted });
    amount.AddFormattedText(c.AmountPaidOut, new Font { Size = 24, Bold = true, Color = Ink });
    var sent = row.Cells[0].AddParagraph($"Sent via PayNow on {c.PaidAt}");
    Small(sent);
    sent.Format.SpaceBefore = Unit.FromPoint(2);

    // status pill: a shaded paragraph whose same-colour border is its padding
    var badge = row.Cells[2].AddParagraph(c.Status);
    badge.Format.Alignment = ParagraphAlignment.Center;
    badge.Format.Font.Bold = true;
    badge.Format.Font.Size = 10;
    badge.Format.Font.Color = PaidInk;
    badge.Format.Shading.Color = PaidSoft;
    badge.Format.Borders.Width = Unit.FromPoint(0.5);
    badge.Format.Borders.Color = PaidSoft;
    badge.Format.Borders.Distance = Unit.FromPoint(4);
  }

  private static void Parties(Section section, PayoutReceiptContent c)
  {
    Gap(section, 16);
    var t = Grid(section, 8.5, 8.5);
    var head = t.AddRow();
    Eyebrow(head.Cells[0].AddParagraph("PAID TO"));
    Eyebrow(head.Cells[1].AddParagraph("PAYMENT METHOD"));
    var row = t.AddRow();
    var payee = row.Cells[0].AddParagraph();
    payee.Format.Font.Size = 11;
    payee.Format.Font.Bold = true;
    Runs(payee, c.PayeeName);
    var method = row.Cells[1].AddParagraph("PayNow");
    method.Format.Font.Size = 11;
    method.Format.Font.Bold = true;
    Small(row.Cells[0].AddParagraph("Name on the PayNow account (masked)"));
    Small(row.Cells[1].AddParagraph($"Mobile number ending {c.PayNowMobile}"));
  }

  private static void Amounts(Section section, PayoutReceiptContent c)
  {
    Gap(section, 18);
    var t = Grid(section, 12.0, 5.0);
    t.TopPadding = t.BottomPadding = Unit.FromPoint(7);
    Inset(t, 10);

    var head = t.AddRow();
    head.Shading.Color = Soft;
    head.Borders.Bottom.Width = Unit.FromPoint(0.75);
    head.Borders.Bottom.Color = Line;
    Eyebrow(head.Cells[0].AddParagraph("DESCRIPTION"));
    var amountHead = head.Cells[1].AddParagraph($"AMOUNT ({c.Currency})");
    Eyebrow(amountHead);
    amountHead.Format.Alignment = ParagraphAlignment.Right;

    MoneyRow(t, c.AmountWithdrawnLabel, c.AmountWithdrawn, bold: false);
    MoneyRow(t, c.FeeLabel, c.Fee, bold: false);
    var total = MoneyRow(t, "Amount paid out", c.AmountPaidOut, bold: true);
    total.Shading.Color = BrandSoft;
    total.Borders.Top.Width = Unit.FromPoint(1);
    total.Borders.Top.Color = Ink;
    total.Borders.Bottom.Width = 0;
    total.Cells[0].Format.Font.Size = total.Cells[1].Format.Font.Size = 11;
  }

  private static Row MoneyRow(Table t, string label, string value, bool bold)
  {
    var row = t.AddRow();
    row.Borders.Bottom.Width = Unit.FromPoint(0.5);
    row.Borders.Bottom.Color = Line;
    var l = row.Cells[0].AddParagraph(label);
    l.Format.Font.Bold = bold;
    var v = row.Cells[1].AddParagraph(value);
    v.Format.Alignment = ParagraphAlignment.Right;
    v.Format.Font.Bold = bold;
    return row;
  }

  private static void References(Section section, PayoutReceiptContent c)
  {
    Gap(section, 20);
    Eyebrow(section.AddParagraph("TRANSFER DETAILS")).Format.SpaceAfter = Unit.FromPoint(4);
    var t = Grid(section, 5.0, 12.0);
    t.TopPadding = t.BottomPadding = Unit.FromPoint(4);
    foreach (var (label, value) in new[]
    {
      ("Receipt number", c.ReceiptNumber),
      ("Withdrawal ID", c.WithdrawalId),
      ("Airwallex transfer ID", c.AirwallexTransferId),
      ("Airwallex request ID", c.AirwallexRequestId),
      ("Bank reference (as sent)", c.TransferReference),
      ("Currency", c.Currency == "SGD" ? "SGD (Singapore dollar)" : c.Currency),
    })
    {
      var row = t.AddRow();
      row.Borders.Bottom.Width = Unit.FromPoint(0.5);
      row.Borders.Bottom.Color = Line;
      var l = row.Cells[0].AddParagraph(label);
      l.Format.Font.Color = Muted;
      Runs(row.Cells[1].AddParagraph(), value);
    }
  }

  private static void NoteBox(Section section)
  {
    Gap(section, 20);
    var t = Grid(section, 17.0);
    t.TopPadding = t.BottomPadding = Unit.FromPoint(9);
    Inset(t, 12);
    var cell = t.AddRow().Cells[0];
    cell.Shading.Color = Soft;
    cell.Borders.Left.Width = Unit.FromPoint(3);
    cell.Borders.Left.Color = Brand;
    cell.AddParagraph(PayoutReceiptContent.Note);
  }

  private static void Footer(Section section, PayoutReceiptContent c)
  {
    var support = section.AddParagraph();
    support.Format.SpaceBefore = Unit.FromPoint(16);
    support.AddFormattedText("Questions about this payout? ", TextFormat.Bold);
    support.AddText($"Email {c.SupportEmail} with your receipt number.");

    var footer = section.Footers.Primary;
    var p = footer.AddParagraph();
    p.Format.Borders.Top.Width = Unit.FromPoint(0.5);
    p.Format.Borders.Top.Color = Line;
    p.Format.Borders.DistanceFromTop = Unit.FromPoint(6);
    p.Format.Alignment = ParagraphAlignment.Center;
    p.Format.Font.Size = 7.5;
    p.Format.Font.Color = Muted;
    p.AddText($"{c.Issuer} · {string.Join(", ", c.IssuerAddress)} · {c.Website} · {c.SupportEmail}");
    var q = footer.AddParagraph("This is a computer-generated receipt and needs no signature.");
    q.Format.Alignment = ParagraphAlignment.Center;
    q.Format.Font.Size = 7.5;
    q.Format.Font.Color = Muted;
  }

  // ---- helpers ------------------------------------------------------------

  // MigraDoc shifts a padded table left by its padding by default; pin the
  // indent to 0 so a shaded box lines up with the page margins.
  private static void Inset(Table t, double points)
  {
    t.LeftPadding = t.RightPadding = Unit.FromPoint(points);
    t.Rows.LeftIndent = 0;
  }

  private static Table Grid(Section section, params double[] cm)
  {
    var t = section.AddTable();
    return Grid(t, cm);
  }

  private static Table Grid(Table t, params double[] cm)
  {
    t.Borders.Width = 0;
    t.TopPadding = t.BottomPadding = 0;
    t.LeftPadding = t.RightPadding = 0;
    foreach (var w in cm) t.AddColumn(Unit.FromCentimeter(w));
    return t;
  }

  private static void KeyLine(Cell cell, string key, string value)
  {
    var p = cell.AddParagraph();
    p.Format.SpaceAfter = Unit.FromPoint(1);
    p.AddFormattedText(key + "  ", new Font { Color = Muted, Size = 8.5 });
    p.AddFormattedText(value, new Font { Bold = true, Size = 8.5 });
  }

  private static Paragraph Small(Paragraph p)
  {
    p.Format.Font.Size = 8.5;
    p.Format.Font.Color = Muted;
    return p;
  }

  private static Paragraph Eyebrow(Paragraph p)
  {
    p.Format.Font.Size = 7.5;
    p.Format.Font.Bold = true;
    p.Format.Font.Color = Muted;
    return p;
  }

  private static void Gap(Section section, double points)
  {
    var p = section.AddParagraph();
    p.Format.Font.Size = 1;
    p.Format.SpaceAfter = Unit.FromPoint(points);
  }

  // Splits a value into runs of the font that covers each script. A value
  // with a code point no embedded font covers is rejected instead of
  // silently issuing a receipt with a corrupted legal name.
  private static void Runs(Paragraph paragraph, string value)
  {
    var run = new StringBuilder();
    string? family = null;
    foreach (var rune in value.EnumerateRunes())
    {
      var f = FontFamilyFor(rune.Value);
      if (!Covered(rune.Value, f))
        throw new NotSupportedException($"Receipt font has no glyph for U+{rune.Value:X4}; configure font coverage before regenerating this receipt.");
      if (family != null && f != family) Flush();
      family = f;
      run.Append(rune.ToString());
    }
    Flush();
    void Flush()
    {
      if (run.Length == 0 || family == null) return;
      var text = paragraph.AddFormattedText(run.ToString());
      if (family != "Receipt Sans") text.Font.Name = family;
      run.Clear();
    }
  }

  private static bool Covered(int codepoint, string family) =>
    GlyphHelper.GlyphIndexFromCodePoint(codepoint, new XFont(family, 10)) != 0;

  public static string FontFamilyFor(int codepoint) => codepoint switch
  {
    >= 0x0900 and <= 0x097f => "Receipt Devanagari",
    >= 0x0b80 and <= 0x0bff => "Receipt Tamil",
    >= 0x2e80 and <= 0xfaff => "Receipt CJK",
    _ => "Receipt Sans",
  };

  private static readonly Lazy<byte[]> Logo = new(() => Resource("App.Modules.Withdrawals.Assets.bunnybooker-logo.png"));

  private static byte[] Resource(string name)
  {
    using var input = typeof(PayNowPayoutReceipt).Assembly.GetManifestResourceStream(name)
      ?? throw new InvalidOperationException($"Embedded receipt resource missing: {name}");
    using var output = new MemoryStream();
    input.CopyTo(output);
    return output.ToArray();
  }

  private sealed class ReceiptFontResolver : IFontResolver
  {
    // Latin bold uses the real Noto Sans Bold face; other scripts only ship a
    // regular face, so their bold is simulated.
    public FontResolverInfo ResolveTypeface(string familyName, bool bold, bool italic) => familyName switch
    {
      "Receipt CJK" => new("ReceiptCjk", bold, false),
      "Receipt Devanagari" => new("ReceiptDevanagari", bold, false),
      "Receipt Tamil" => new("ReceiptTamil", bold, false),
      _ => bold ? new FontResolverInfo("ReceiptSansBold") : new FontResolverInfo("ReceiptSans"),
    };
    private static readonly Lazy<byte[]> Latin = new(() => Load("NotoSans-Regular.ttf"));
    private static readonly Lazy<byte[]> LatinBold = new(() => Load("NotoSans-Bold.ttf"));
    private static readonly Lazy<byte[]> Cjk = new(() => Load("NotoSansSC.ttf"));
    private static readonly Lazy<byte[]> Devanagari = new(() => Load("NotoSansDevanagari-Regular.ttf"));
    private static readonly Lazy<byte[]> Tamil = new(() => Load("NotoSansTamil-Regular.ttf"));
    public byte[] GetFont(string faceName) => faceName switch
    {
      "ReceiptSansBold" => LatinBold.Value,
      "ReceiptCjk" => Cjk.Value,
      "ReceiptDevanagari" => Devanagari.Value,
      "ReceiptTamil" => Tamil.Value,
      _ => Latin.Value,
    };
    private static byte[] Load(string name) => Resource("App.Modules.Withdrawals.Fonts." + name);
  }
}
