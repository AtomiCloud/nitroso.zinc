using System.Text;
using App.StartUp.Options;
using Microsoft.Extensions.Options;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using Domain.Withdrawal;
using static App.Modules.Withdrawals.Data.PayNowPayoutReceipt;

namespace App.Modules.Withdrawals.Data;

public interface IWithdrawalReceiptPdf
{
  WithdrawalReceiptContent Content(Withdrawal withdrawal, IReadOnlyDictionary<Guid, ReceiptCardInfo> payments);
  byte[] Render(Withdrawal withdrawal, IReadOnlyDictionary<Guid, ReceiptCardInfo> payments, string senderBusinessName);
}

// ONE PDF per final withdrawal covering ALL its legs (card refunds, PayNow payouts, money that went
// back to the wallet), old-style and new-style alike. Rendered on demand from the withdrawal's
// current state, so an ARN published after the refund settled shows up the next time it is
// downloaded. Reuses the PayNow payout receipt's page layout, fonts and logo.
public class WithdrawalReceiptPdf(IOptionsMonitor<DomainOptions>? domain = null) : IWithdrawalReceiptPdf
{
  public WithdrawalReceiptContent Content(Withdrawal withdrawal, IReadOnlyDictionary<Guid, ReceiptCardInfo> payments)
  {
    var o = domain?.CurrentValue;
    return WithdrawalReceiptBuilder.Content(withdrawal, payments, o?.SupportEmail, o?.BaseUrl);
  }

  public byte[] Render(Withdrawal withdrawal, IReadOnlyDictionary<Guid, ReceiptCardInfo> payments, string senderBusinessName)
  {
    var doc = Build(Content(withdrawal, payments), senderBusinessName);
    var renderer = new PdfDocumentRenderer { Document = doc };
    renderer.RenderDocument();
    using var output = new MemoryStream();
    renderer.PdfDocument.Save(output, false);
    return output.ToArray();
  }

  private static readonly Color ReturnedInk = new(0x92, 0x40, 0x0e);
  private static readonly Color ReturnedSoft = new(0xfe, 0xf3, 0xc7);

  public static Document Build(WithdrawalReceiptContent c, string senderBusinessName)
  {
    var doc = new Document();
    doc.Info.Title = $"{senderBusinessName} withdrawal receipt {c.ReceiptNumber}";
    doc.Info.Subject = $"Withdrawal {c.WithdrawalId}";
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
    Lines(section, c);
    Amounts(section, c);
    References(section, c);
    NoteBox(section, c);
    Footer(section, c);
    return doc;
  }

  private static void Header(Section section, WithdrawalReceiptContent c, string senderBusinessName)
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
    var h = title.AddParagraph("Withdrawal receipt");
    h.Format.Font.Size = 20;
    h.Format.Font.Bold = true;
    h.Format.SpaceAfter = Unit.FromPoint(6);
    KeyLine(title, "Receipt no.", c.ReceiptNumber);
    KeyLine(title, c.ClosedLabel, c.ClosedAt);

    var rule = section.AddParagraph();
    rule.Format.SpaceBefore = Unit.FromPoint(14);
    rule.Format.SpaceAfter = Unit.FromPoint(18);
    rule.Format.Borders.Bottom.Width = Unit.FromPoint(2);
    rule.Format.Borders.Bottom.Color = Brand;
    rule.Format.Font.Size = 1;
  }

  private static void Hero(Section section, WithdrawalReceiptContent c)
  {
    var t = Grid(section, 11.4, 0.8, 4.8);
    t.Shading.Color = BrandSoft;
    t.TopPadding = t.BottomPadding = Unit.FromPoint(9);
    Inset(t, 14);
    var row = t.AddRow();
    row.VerticalAlignment = VerticalAlignment.Center;
    var label = row.Cells[0].AddParagraph(c.HeroLabel);
    label.Format.Font.Color = Muted;
    label.Format.SpaceAfter = Unit.FromPoint(2);
    var amount = row.Cells[0].AddParagraph();
    amount.AddFormattedText($"{c.Currency} ", new Font { Size = 13, Bold = true, Color = Muted });
    amount.AddFormattedText(c.HeroAmount, new Font { Size = 24, Bold = true, Color = Ink });
    var note = row.Cells[0].AddParagraph(c.HeroNote);
    Small(note);
    note.Format.SpaceBefore = Unit.FromPoint(2);

    var returned = c.Outcome != "COMPLETED";
    var badge = row.Cells[2].AddParagraph(c.Outcome);
    badge.Format.Alignment = ParagraphAlignment.Center;
    badge.Format.Font.Bold = true;
    badge.Format.Font.Size = 8.5;
    badge.Format.Font.Color = returned ? ReturnedInk : PaidInk;
    badge.Format.Shading.Color = returned ? ReturnedSoft : PaidSoft;
    badge.Format.Borders.Width = Unit.FromPoint(0.5);
    badge.Format.Borders.Color = returned ? ReturnedSoft : PaidSoft;
    badge.Format.Borders.Distance = Unit.FromPoint(4);
  }

  // A masked name in a script none of the embedded fonts covers (Korean, Thai, Arabic...) prints as dots:
  // a receipt must never be impossible to download because of one letter.
  public static string Printable(string value) =>
    value.EnumerateRunes().All(r => Rune.IsWhiteSpace(r) || Covered(r.Value, FontFamilyFor(r.Value))) ? value : "•••";

  private static void Lines(Section section, WithdrawalReceiptContent c)
  {
    Gap(section, 12);
    var heading = Eyebrow(section.AddParagraph(c.AllReturned ? "WHERE THE MONEY WENT BACK" : "WHERE THE MONEY WENT"));
    heading.Format.SpaceAfter = Unit.FromPoint(4);
    heading.Format.KeepWithNext = true;
    foreach (var line in c.Lines)
    {
      // ONE table per leg (header row + detail rows), kept on one page
      var t = Grid(section, 4.6, 4.6, 4.6, 3.2);
      t.TopPadding = t.BottomPadding = Unit.FromPoint(3);
      Inset(t, 8);
      var row = t.AddRow();
      row.TopPadding = row.BottomPadding = Unit.FromPoint(6);
      row.KeepWith = line.Details.Count;
      row.Shading.Color = Soft;
      row.Borders.Bottom.Width = Unit.FromPoint(0.75);
      row.Borders.Bottom.Color = Line;
      row.Cells[0].MergeRight = 1;
      var title = row.Cells[0].AddParagraph(line.Title);
      title.Format.Font.Bold = true;
      title.Format.Font.Size = 10.5;
      var status = row.Cells[2].AddParagraph(line.Status);
      status.Format.Font.Size = 8.5;
      status.Format.Font.Bold = true;
      status.Format.Font.Color = line.Kind == WithdrawalReceiptLine.Returned ? ReturnedInk : PaidInk;
      var amount = row.Cells[3].AddParagraph($"{c.Currency} {line.Amount}");
      amount.Format.Alignment = ParagraphAlignment.Right;
      amount.Format.Font.Bold = true;
      amount.Format.Font.Size = 10.5;
      for (var i = 0; i < line.Details.Count; i++)
      {
        var d = line.Details[i];
        var r = t.AddRow();
        r.KeepWith = line.Details.Count - 1 - i;
        r.Borders.Bottom.Width = Unit.FromPoint(0.5);
        r.Borders.Bottom.Color = Line;
        r.Cells[1].MergeRight = 2;
        Small(r.Cells[0].AddParagraph(d.Label));
        var v = r.Cells[1].AddParagraph();
        Runs(v, Printable(d.Value));
        v.Format.Font.Size = 9;
      }
      Gap(section, 6);
    }
  }

  private static void Amounts(Section section, WithdrawalReceiptContent c)
  {
    Gap(section, 4);
    var t = Grid(section, 12.0, 5.0);
    t.TopPadding = t.BottomPadding = Unit.FromPoint(5);
    Inset(t, 10);

    var head = t.AddRow();
    head.KeepWith = c.Returned != null ? 4 : 3;
    head.Shading.Color = Soft;
    head.Borders.Bottom.Width = Unit.FromPoint(0.75);
    head.Borders.Bottom.Color = Line;
    Eyebrow(head.Cells[0].AddParagraph("SUMMARY"));
    var amountHead = head.Cells[1].AddParagraph($"AMOUNT ({c.Currency})");
    Eyebrow(amountHead);
    amountHead.Format.Alignment = ParagraphAlignment.Right;

    SummaryRow(t, "Amount withdrawn", c.AmountRequested, bold: false);
    SummaryRow(t, c.FeeLabel, c.Fee, bold: false);
    if (c.Returned != null) SummaryRow(t, "Returned to your wallet", c.Returned, bold: false);
    var total = SummaryRow(t, c.TotalLabel, c.PaidOut, bold: true);
    total.Shading.Color = BrandSoft;
    total.Borders.Top.Width = Unit.FromPoint(1);
    total.Borders.Top.Color = Ink;
    total.Borders.Bottom.Width = 0;
    total.Cells[0].Format.Font.Size = total.Cells[1].Format.Font.Size = 11;
  }

  private static Row SummaryRow(Table t, string label, string value, bool bold)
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

  private static void References(Section section, WithdrawalReceiptContent c)
  {
    Gap(section, 12);
    var details = Eyebrow(section.AddParagraph("DETAILS"));
    details.Format.SpaceAfter = Unit.FromPoint(4);
    details.Format.KeepWithNext = true;
    var t = Grid(section, 5.0, 12.0);
    t.TopPadding = t.BottomPadding = Unit.FromPoint(3);
    foreach (var (label, value) in new[]
    {
      ("Withdrawal ID", c.WithdrawalId),
      ("Requested on", c.RequestedAt),
      (c.ClosedLabel, c.ClosedAt),
    })
    {
      var row = t.AddRow();
      row.Borders.Bottom.Width = Unit.FromPoint(0.5);
      row.Borders.Bottom.Color = Line;
      var l = row.Cells[0].AddParagraph(label);
      l.Format.Font.Color = Muted;
      row.Cells[1].AddParagraph(value);
    }
  }

  private static void NoteBox(Section section, WithdrawalReceiptContent c)
  {
    if (c.Notes.Count == 0) return;
    Gap(section, 12);
    var t = Grid(section, 17.0);
    t.TopPadding = t.BottomPadding = Unit.FromPoint(7);
    Inset(t, 12);
    var cell = t.AddRow().Cells[0];
    cell.Shading.Color = Soft;
    cell.Borders.Left.Width = Unit.FromPoint(3);
    cell.Borders.Left.Color = Brand;
    var first = true;
    foreach (var note in c.Notes)
    {
      var p = cell.AddParagraph(note);
      if (!first) p.Format.SpaceBefore = Unit.FromPoint(4);
      first = false;
    }
  }

  private static void Footer(Section section, WithdrawalReceiptContent c)
  {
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
}
