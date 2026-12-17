using System.Text;
using PdfSharp.Drawing;
using Domain.Withdrawal;
using MigraDoc.DocumentObjectModel;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace App.Modules.Withdrawals.Data;

public interface IPayNowPayoutReceipt
{
  byte[] Render(Withdrawal withdrawal, string senderBusinessName);
}

public class PayNowPayoutReceipt : IPayNowPayoutReceipt
{
  // Embedded font keeps Linux containers independent of OS font installation.
  static PayNowPayoutReceipt() => GlobalFontSettings.FontResolver ??= new ReceiptFontResolver();
  public static string DateSgt(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(
    DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById("Asia/Singapore"))
    .ToString("dd MMM yyyy HH:mm:ss 'SGT'", global::System.Globalization.CultureInfo.InvariantCulture);

  public byte[] Render(Withdrawal withdrawal, string senderBusinessName)
  {
    var w = withdrawal.Principal;
    var p = w.Payout ?? throw new InvalidOperationException("Payout bookkeeping missing");
    var doc = new Document();
    doc.Info.Title = "BunnyBooker PayNow payout receipt";
    doc.Info.Subject = $"Withdrawal {w.Id}; transfer {p.ConfirmationNumber}";
    doc.Styles[StyleNames.Normal]!.Font.Name = "Receipt Sans";
    doc.Styles[StyleNames.Normal]!.Font.Size = 11;
    var section = doc.AddSection();
    section.PageSetup.TopMargin = Unit.FromCentimeter(2);
    section.AddParagraph(senderBusinessName).Format.Font.Size = 20;
    section.AddParagraph("PAYNOW PAYOUT RECEIPT").Format.SpaceAfter = Unit.FromCentimeter(0.7);
    var rows = new[] {
      ("Status", "PAID"),
      ("Amount paid", FormattableString.Invariant($"SGD {w.Record.Amount - p.Fee:0.00}")),
      ("Gross withdrawal", FormattableString.Invariant($"SGD {w.Record.Amount:0.00}")),
      ("Fee", FormattableString.Invariant($"SGD {p.Fee:0.00}")),
      ("Paid at", DateSgt(w.Complete!.CompletedAt)),
      ("Payee legal name", w.Record.PayeeName ?? ""),
      ("PayNow number", PayNowTransferFields.Mask(w.Record.PayNowNumber)),
      ("Reference", p.Reference ?? ""),
      ("Remarks", p.Remarks ?? ""),
      ("Withdrawal ID", w.Id.ToString()),
      ("Airwallex transfer ID", p.ConfirmationNumber ?? ""),
    };
    foreach (var (label, value) in rows)
    {
      var paragraph = section.AddParagraph();
      paragraph.Format.SpaceAfter = Unit.FromPoint(10);
      paragraph.AddFormattedText(label + ": ", TextFormat.Bold);
      // Reject missing glyphs instead of silently issuing a receipt with a
      // corrupted legal name. Font runs also support mixed-script names.
      foreach (var rune in value.EnumerateRunes())
      {
        var family = FontFamilyFor(rune.Value);
        var font = new XFont(family, 11);
        if (GlyphHelper.GlyphIndexFromCodePoint(rune.Value, font) == 0)
          throw new NotSupportedException($"Receipt font has no glyph for U+{rune.Value:X4}; configure font coverage before regenerating this receipt.");
        paragraph.AddFormattedText(rune.ToString()).Font.Name = family;
      }
    }
    var renderer = new PdfDocumentRenderer { Document = doc };
    renderer.RenderDocument();
    using var output = new MemoryStream();
    renderer.PdfDocument.Save(output, false);
    return output.ToArray();
  }

  public static string FontFamilyFor(int codepoint) => codepoint switch {
    >= 0x0900 and <= 0x097f => "Receipt Devanagari",
    >= 0x0b80 and <= 0x0bff => "Receipt Tamil",
    >= 0x2e80 and <= 0xfaff => "Receipt CJK",
    _ => "Receipt Sans",
  };

  private sealed class ReceiptFontResolver : IFontResolver
  {
    public FontResolverInfo ResolveTypeface(string familyName, bool bold, bool italic) =>
      new(familyName switch
      {
        "Receipt CJK" => "ReceiptCjk",
        "Receipt Devanagari" => "ReceiptDevanagari",
        "Receipt Tamil" => "ReceiptTamil",
        _ => "ReceiptSans"
      }, bold, italic);
    private static readonly Lazy<byte[]> Latin = new(() => Load("NotoSans-Regular.ttf"));
    private static readonly Lazy<byte[]> Cjk = new(() => Load("NotoSansSC.ttf"));
    private static readonly Lazy<byte[]> Devanagari = new(() => Load("NotoSansDevanagari-Regular.ttf"));
    private static readonly Lazy<byte[]> Tamil = new(() => Load("NotoSansTamil-Regular.ttf"));
    public byte[] GetFont(string faceName) => faceName switch
    {
      "ReceiptCjk" => Cjk.Value,
      "ReceiptDevanagari" => Devanagari.Value,
      "ReceiptTamil" => Tamil.Value,
      _ => Latin.Value,
    };
    private static byte[] Load(string name)
    {
      using var input = typeof(PayNowPayoutReceipt).Assembly.GetManifestResourceStream(
        "App.Modules.Withdrawals.Fonts." + name)!;
      using var output = new MemoryStream();
      input.CopyTo(output);
      return output.ToArray();
    }
  }
}
