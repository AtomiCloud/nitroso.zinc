using System.Globalization;
using System.Text;

namespace Domain.Withdrawal;

public record CardLegLine(string Label, string Amount, string StatementNote, string? Arn = null);

// PayeeName is masked ("Jane A. T."), MaskedPhone is "•••• 4567".
public record PayNowLegLine(string PayeeName, string MaskedPhone, string Amount);

// What the completed email says, computed once and independent of the
// template engine. Display strings only; HTML escaping is the renderer's job
// (Handlebars {{ }} escapes), but free text coming from the gateway (card
// brand) is also reduced to a safe character set here.
public record WithdrawalCompletedEmailModel
{
  // exact copy from the API contract (Emails / Z7)
  public const string StatementNote =
    "shows on your statement as AIRWALLEX; if this card was cancelled, the bank still credits the account it belonged to";

  public const string PaidByHandLabel = "Refund processed by our team";

  public required IReadOnlyList<CardLegLine> CardLegs { get; init; }
  public required IReadOnlyList<PayNowLegLine> PayNowLegs { get; init; }
  public required string Fee { get; init; }
  public required string Total { get; init; }
  public required string Gross { get; init; }
  // "Withdrawal fee (4%)"; the percentage is of the amount withdrawn
  public required string FeeLabel { get; init; }

  // every leg was swallowed by the fee: nothing was paid out
  public bool FeeOnly { get; init; }

  public bool HasLegs => this.CardLegs.Count > 0 || this.PayNowLegs.Count > 0;

  // null when there is nothing to report (no completed leg and no fee-absorbed leg)
  public static WithdrawalCompletedEmailModel? From(Withdrawal withdrawal, IReadOnlyList<WithdrawalEmailLeg> legs)
  {
    var paid = legs
      .Where(l => l.Status == WithdrawalEmailLegStatus.Completed && !l.AbsorbedByFee && l.Net > 0)
      .ToArray();
    if (paid.Length == 0)
    {
      // a withdrawal whose every leg was absorbed by the fee is complete too: tell the customer
      var absorbed = legs.Where(l => l.AbsorbedByFee).ToArray();
      var open = legs.Any(l => !l.AbsorbedByFee && l.Status is WithdrawalEmailLegStatus.Pending
        or WithdrawalEmailLegStatus.Processing or WithdrawalEmailLegStatus.Failed);
      if (absorbed.Length == 0 || open) return null;
      var fee0 = withdrawal.Principal.FinalFee ?? absorbed.Sum(l => l.Fee);
      return new WithdrawalCompletedEmailModel
      {
        CardLegs = [], PayNowLegs = [], Fee = Money(fee0), Total = Money(0), Gross = Money(fee0), FeeOnly = true,
        FeeLabel = "Withdrawal fee",
      };
    }
    var cardLegs = paid
      .Where(l => l.Rail == WithdrawalEmailLegRail.Card)
      // an amount an admin paid by hand (a card withdrawal completed manually) is not a card refund of ours:
      // no card, no statement note
      .Select(l => l.ManualRemainder
        ? new CardLegLine(PaidByHandLabel, Money(l.Net), "")
        : new CardLegLine(CardLabel(l.CardBrand, l.CardLast4, l.CardVia), Money(l.Net), StatementNote,
          string.IsNullOrWhiteSpace(l.CardArn) ? null : l.CardArn.Trim()))
      .ToArray();
    var payNowLegs = paid
      .Where(l => l.Rail == WithdrawalEmailLegRail.PayNow)
      .Select(l => new PayNowLegLine(
        PayNowTransferFields.MaskPayeeName(l.PayNowFullName ?? withdrawal.Principal.Record.PayeeName),
        PayNowTransferFields.MaskMobile(l.PayNowPhone ?? withdrawal.Principal.Record.PayNowNumber),
        Money(l.Net)))
      .ToArray();
    // fee of every leg that was paid, swallowed by the fee, or switched to PayNow
    // (contract v1.3: a switched card leg keeps its audit gross/fee/net but only
    // its fee stays reserved; its money is the NEW PayNow leg, so its gross and
    // net are ignored here). Cancelled and skipped legs carry no fee. A settled pieces withdrawal
    // states the fee it actually collected (FinalFee: the fair share when a leg was returned).
    var fee = withdrawal.Principal.FinalFee ?? legs
      .Where(l => l.Status is WithdrawalEmailLegStatus.Completed or WithdrawalEmailLegStatus.SwitchedToPayNow
        || l.AbsorbedByFee)
      .Sum(l => l.Fee);
    var total = paid.Sum(l => l.Net);
    return new WithdrawalCompletedEmailModel
    {
      CardLegs = cardLegs,
      PayNowLegs = payNowLegs,
      Fee = Money(fee),
      Total = Money(total),
      Gross = Money(total + fee),
      FeeLabel = $"Withdrawal fee ({PayNowTransferFields.FeePercent(total + fee, fee)}%)",
    };
  }

  // amount-table fee cell: a deduction shows a minus, a zero fee does not
  public static string FeeLine(string fee) => fee == "0.00" ? "SGD 0.00" : "-SGD " + fee;

  public static string ReceiptsNote(int count) => count <= 1
    ? "Your PayNow payout receipt (PDF) is attached. Keep it for your records."
    : $"Your {count} PayNow payout receipts (PDFs) are attached, one per transfer. Keep them for your records.";

  // the withdrawal receipt (one PDF, every leg). The ARN of a card refund the network has not published yet reads "pending" on it
  public static string ReceiptPdfNote(bool cardRefund) => cardRefund
    ? "Your withdrawal receipt (PDF) is attached. The bank reference (ARN) of a card refund is added to it once your bank's network publishes it: download the receipt again from your withdrawal page to see it."
    : "Your withdrawal receipt (PDF) is attached. Keep it for your records.";

  public static string Money(decimal v) =>
    Math.Round(v, 2, MidpointRounding.ToEven).ToString("0.00", CultureInfo.InvariantCulture);

  // "visa" + "4242" -> "Visa •••• 4242". Brand is gateway text: only letters,
  // digits, space and '-' survive; last4 must be exactly 4 digits. A phone-wallet
  // payment ("googlepay" / "applepay") is "Visa via Google Pay": its last4 is a
  // device token's and is never shown.
  public static string CardLabel(string? brand, string? last4, string? via = null)
  {
    var b = DisplayBrand(brand);
    var wallet = via?.Trim().ToLowerInvariant() switch { "googlepay" => "Google Pay", "applepay" => "Apple Pay", _ => null };
    if (wallet != null) return b == null ? wallet : $"{b} via {wallet}";
    var l4 = last4 is { Length: 4 } && last4.All(char.IsAsciiDigit) ? last4 : null;
    return (b, l4) switch
    {
      (not null, not null) => $"{b} •••• {l4}",
      (not null, null) => $"{b} card",
      (null, not null) => $"Card •••• {l4}",
      _ => "Card",
    };
  }

  private static string? DisplayBrand(string? brand)
  {
    if (string.IsNullOrWhiteSpace(brand)) return null;
    var sb = new StringBuilder();
    foreach (var c in brand.Trim())
      if (char.IsAsciiLetterOrDigit(c) || c is ' ' or '-') sb.Append(c);
    var clean = sb.ToString().Trim();
    if (clean.Length == 0) return null;
    if (clean.Length > 24) clean = clean[..24];
    return clean.ToLowerInvariant() switch
    {
      "visa" => "Visa",
      "mastercard" or "master" => "Mastercard",
      "amex" or "americanexpress" or "american express" => "American Express",
      "unionpay" => "UnionPay",
      "jcb" => "JCB",
      "discover" => "Discover",
      "diners" or "dinersclub" => "Diners Club",
      _ => char.ToUpperInvariant(clean[0]) + clean[1..].ToLowerInvariant(),
    };
  }
}
