using System.Globalization;
using Domain.Withdrawal;

namespace App.Modules.Withdrawals.Data;

// How a funding payment was made, read from the payment row (card brand, last
// 4 digits and the phone-wallet method). Display only. The last 4 digits are
// printed on the PDF the customer owns and are never written to logs or audit
// rows. A phone-wallet payment shows "Visa via Google Pay" (its last 4 belong
// to a device token), exactly like the customer page and the emails.
public record ReceiptCardInfo(string? Brand, string? Last4, string? Method)
{
  public string? Via => Method?.Trim().ToLowerInvariant() is "googlepay" or "applepay" ? Method!.Trim().ToLowerInvariant() : null;
}

public record WithdrawalReceiptDetail(string Label, string Value);

// One place the money went (or came back from): a card refund, a PayNow payout,
// or a card refund that went back to the wallet.
public record WithdrawalReceiptLine
{
  public const string Card = "card";
  public const string PayNow = "paynow";
  public const string Returned = "returned";

  public required string Kind { get; init; }
  public required string Title { get; init; }
  public required string Status { get; init; }
  public required string Amount { get; init; }
  public IReadOnlyList<WithdrawalReceiptDetail> Details { get; init; } = [];
}

// Every customer-facing string on the withdrawal receipt, computed once. The PDF
// layout only places these, and the tests read them (and the extracted PDF text).
// Masks are applied here: no raw phone number or full legal name is carried on.
public record WithdrawalReceiptContent
{
  public required string Issuer { get; init; }
  public required IReadOnlyList<string> IssuerAddress { get; init; }
  public required string SupportEmail { get; init; }
  public required string Website { get; init; }
  public required string ReceiptNumber { get; init; }
  public required string WithdrawalId { get; init; }
  public required string Currency { get; init; }

  // COMPLETED | PARTLY RETURNED | RETURNED TO WALLET
  public required string Outcome { get; init; }
  public required bool AllReturned { get; init; }
  public required string HeroLabel { get; init; }
  public required string HeroAmount { get; init; }
  public required string HeroNote { get; init; }

  public required string RequestedAt { get; init; }
  public required string ClosedLabel { get; init; }
  public required string ClosedAt { get; init; }

  public required IReadOnlyList<WithdrawalReceiptLine> Lines { get; init; }

  public required string AmountRequested { get; init; }
  public required string FeeLabel { get; init; }
  public required string Fee { get; init; }
  // null when nothing went back to the wallet
  public string? Returned { get; init; }
  public required string PaidOut { get; init; }

  public required IReadOnlyList<string> Notes { get; init; }
}

public class WithdrawalReceiptUnavailableException(string code, string message) : Exception(message)
{
  public string Code => code;
}

// Pure builder: withdrawal (+ the funding payments of its legacy card fragments) -> content.
public static class WithdrawalReceiptBuilder
{
  public const string NotFinal = "receipt_not_final";
  public const string NothingToReceipt = "receipt_not_available";

  public const string ReturnedWhy = "The refund to this card could not be completed, so the money is back in your wallet.";
  public const string CardNote =
    "Card refunds show on your statement as AIRWALLEX. If a card was cancelled, the bank still credits the account it belonged to. Your bank can trace each card refund with its ARN (acquirer reference number).";
  public const string PayNowNote = "PayNow payouts were sent through Airwallex.";
  public const string ReturnedNote = "Money returned to your wallet is back in your balance.";
  public const string ArnPending = "pending";
  public const string ArnLabel = "Bank reference (ARN)";

  public static string? ReceiptNumber(Withdrawal withdrawal)
  {
    var p = withdrawal.Principal;
    var day = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(ClosedAtUtc(withdrawal) ?? p.CreatedAt, DateTimeKind.Utc), PayNowPayoutReceipt.Sgt);
    var tail = p.Id.ToString("N")[..12].ToUpperInvariant();
    return FormattableString.Invariant($"WR-{day:yyyyMMdd}-{tail}");
  }

  // When the money finished moving: the completion stamp, else (a withdrawal that only
  // went back to the wallet) the latest leg / refund timestamp. Null = unknown.
  private static DateTime? ClosedAtUtc(Withdrawal w)
  {
    var p = w.Principal;
    if (p.Complete?.CompletedAt is { } done) return done;
    var times = p.Legs.Select(l => l.ReturnedAt ?? l.CompletedAt)
      .Concat(p.Legs.Select(l => l.Refund?.SettledAt))
      .Concat(w.Refunds.Select(r => r.SettledAt))
      .Where(t => t != null).Select(t => t!.Value).ToList();
    return times.Count == 0 ? null : times.Max();
  }

  // null = a receipt can be issued; otherwise the problem code
  public static string? Unavailable(Withdrawal withdrawal)
  {
    var p = withdrawal.Principal;
    switch (p.Status.Status)
    {
      case WithdrawStatus.Pending or WithdrawStatus.Processing or WithdrawStatus.RequireManualIntervention:
        return NotFinal;
      case WithdrawStatus.Completed:
        if (p.Payout?.PostSettlementFailure == true || p.Legs.Any(l => l.PostSettlementFailure || l.Payout?.PostSettlementFailure == true))
          return NothingToReceipt;
        if (p.Legs.Any(l => l.Status is WithdrawalLegStatus.Pending or WithdrawalLegStatus.Processing)) return NotFinal;
        return null;
      default:
        // a rejected / cancelled withdrawal only has a receipt when money came back from a card that refused it
        return null;
    }
  }

  public static WithdrawalReceiptContent Content(
    Withdrawal withdrawal,
    IReadOnlyDictionary<Guid, ReceiptCardInfo> payments,
    string? supportEmail = null,
    string? baseUrl = null)
  {
    if (Unavailable(withdrawal) is { } problem)
      throw new WithdrawalReceiptUnavailableException(problem, "A receipt can only be issued once the withdrawal is final.");
    var p = withdrawal.Principal;
    var lines = p.Flow == WithdrawalFlow.Pieces ? PiecesLines(p) : LegacyLines(withdrawal, payments);
    if (lines.Count == 0)
      throw new WithdrawalReceiptUnavailableException(NothingToReceipt, "No money moved for this withdrawal, so there is no receipt.");

    var paid = lines.Where(l => l.Kind is WithdrawalReceiptLine.Card or WithdrawalReceiptLine.PayNow).Sum(l => Parse(l.Amount));
    var returned = lines.Where(l => l.Kind == WithdrawalReceiptLine.Returned).Sum(l => Parse(l.Amount));
    var requested = p.Record.Amount;
    var fee = Fee(p);
    var allReturned = paid == 0 && returned > 0;
    var anyReturned = returned > 0;
    var closed = ClosedAtUtc(withdrawal);
    var dash = "—";
    var plural = lines.Count(l => l.Kind is WithdrawalReceiptLine.Card or WithdrawalReceiptLine.PayNow) > 1;

    return new WithdrawalReceiptContent
    {
      Issuer = PayNowPayoutReceipt.IssuerName,
      IssuerAddress = PayNowPayoutReceipt.IssuerAddressLines,
      SupportEmail = string.IsNullOrWhiteSpace(supportEmail) ? "support@bunnybooker.com" : supportEmail,
      Website = (string.IsNullOrWhiteSpace(baseUrl) ? "https://bunnybooker.com" : baseUrl)
        .Replace("https://", "").Replace("http://", "").TrimEnd('/'),
      ReceiptNumber = ReceiptNumber(withdrawal)!,
      WithdrawalId = p.Id.ToString(),
      Currency = "SGD",
      Outcome = allReturned ? "RETURNED TO WALLET" : anyReturned ? "PARTLY RETURNED" : "COMPLETED",
      AllReturned = allReturned,
      HeroLabel = allReturned ? "Returned to your wallet" : "Total paid out",
      HeroAmount = PayNowPayoutReceipt.Money(allReturned ? returned : paid),
      HeroNote = allReturned
        ? "No money left BunnyBooker for this withdrawal."
        : anyReturned
          ? $"{PayNowPayoutReceipt.Money(returned)} was returned to your wallet."
          : plural ? "Sent in several parts, listed below." : "Sent in one part, listed below.",
      RequestedAt = PayNowPayoutReceipt.DateSgt(p.CreatedAt),
      ClosedLabel = allReturned ? "Returned on" : "Completed on",
      ClosedAt = closed is { } c ? PayNowPayoutReceipt.DateSgt(c) : dash,
      Lines = lines,
      AmountRequested = PayNowPayoutReceipt.Money(requested),
      FeeLabel = fee == 0 ? "Withdrawal fee" : $"Withdrawal fee ({PayNowTransferFields.FeePercent(requested, fee)}%)",
      Fee = fee == 0 ? PayNowPayoutReceipt.Money(0) : "-" + PayNowPayoutReceipt.Money(fee),
      Returned = anyReturned ? "-" + PayNowPayoutReceipt.Money(returned) : null,
      PaidOut = PayNowPayoutReceipt.Money(paid),
      Notes = Notes(lines),
    };
  }

  private static IReadOnlyList<string> Notes(IReadOnlyList<WithdrawalReceiptLine> lines)
  {
    var notes = new List<string>();
    if (lines.Any(l => l.Kind == WithdrawalReceiptLine.Card)) notes.Add(CardNote);
    if (lines.Any(l => l.Kind == WithdrawalReceiptLine.PayNow)) notes.Add(PayNowNote);
    if (lines.Any(l => l.Kind == WithdrawalReceiptLine.Returned)) notes.Add(ReturnedNote);
    return notes;
  }

  private static decimal Parse(string money) =>
    decimal.Parse(money.Replace(",", ""), CultureInfo.InvariantCulture);

  // What the withdrawal cost: the fee collected at settlement when there is one, else the fees
  // of every leg that was paid, swallowed by the fee or switched to PayNow, plus what returned
  // legs left in the reserve.
  private static decimal Fee(WithdrawalPrincipal p)
  {
    if (p.Flow != WithdrawalFlow.Pieces) return p.Status.Status == WithdrawStatus.Completed ? p.Payout?.Fee ?? 0m : 0m;
    if (p.FinalFee is { } final) return final;
    return p.Legs.Where(l => l.Status is WithdrawalLegStatus.Completed or WithdrawalLegStatus.SwitchedToPayNow || l.AbsorbedByFee)
      .Sum(l => l.Fee) + p.Legs.Where(l => l.Status == WithdrawalLegStatus.ReturnedToWallet).Sum(l => l.FeeRetained);
  }

  // ---- old-style (classic) withdrawals -------------------------------------------------------

  private static IReadOnlyList<WithdrawalReceiptLine> LegacyLines(Withdrawal w, IReadOnlyDictionary<Guid, ReceiptCardInfo> payments)
  {
    var p = w.Principal;
    if (p.Record.Method != WithdrawalMethod.CardRefund) return LegacyPayNow(p);
    return LegacyCard(w, payments);
  }

  private static IReadOnlyList<WithdrawalReceiptLine> LegacyPayNow(WithdrawalPrincipal p)
  {
    if (p.Status.Status != WithdrawStatus.Completed) return [];
    var fee = p.Payout?.Fee ?? 0m;
    var details = new List<WithdrawalReceiptDetail>
    {
      new("Paid to", PayNowTransferFields.MaskPayeeName(p.Record.PayeeName)),
      new("PayNow mobile", "ending " + PayNowTransferFields.MaskMobile(p.Record.PayNowNumber)),
      new("Paid on", p.Complete is { } done ? PayNowPayoutReceipt.DateSgt(done.CompletedAt) : "—"),
    };
    AddTransfer(details, p.Payout?.ConfirmationNumber,
      p.Payout is { Attempt: > 0 } po ? FormattableString.Invariant($"{p.Id}-{po.Attempt}") : null, p.Payout?.Reference);
    return
    [
      new WithdrawalReceiptLine
      {
        Kind = WithdrawalReceiptLine.PayNow,
        Title = "PayNow payout",
        Status = "Paid out",
        Amount = PayNowPayoutReceipt.Money(p.Record.Amount - fee),
        Details = details,
      },
    ];
  }

  private static void AddTransfer(List<WithdrawalReceiptDetail> details, string? transferId, string? requestId, string? reference)
  {
    if (transferId == null)
    {
      details.Add(new("Transfer", "Sent by our team (not through the automatic payout)"));
      return;
    }
    details.Add(new("Airwallex transfer ID", transferId));
    if (requestId != null) details.Add(new("Airwallex request ID", requestId));
    if (!string.IsNullOrWhiteSpace(reference)) details.Add(new("Bank reference (as sent)", reference));
  }

  private static IReadOnlyList<WithdrawalReceiptLine> LegacyCard(Withdrawal w, IReadOnlyDictionary<Guid, ReceiptCardInfo> payments)
  {
    var p = w.Principal;
    // the refunds of the CURRENT payout attempt (request id "{withdrawalId}-{attempt}-{index}");
    // evidence attached by an older reconciliation may not follow that shape: then every fragment counts
    var prefix = FormattableString.Invariant($"{p.Id}-{p.Payout?.Attempt ?? 0}-");
    var current = w.Refunds.Where(r => r.RequestId.StartsWith(prefix, StringComparison.Ordinal)).ToList();
    if (current.Count == 0) current = w.Refunds.ToList();
    current = current.OrderBy(r => r.RequestId, StringComparer.Ordinal).ToList();

    if (p.Status.Status == WithdrawStatus.Completed)
    {
      var lines = current.Where(r => r.Status == RefundFragmentStatus.Settled)
        .Select(r => CardLine(r, payments, r.Amount, p.Complete?.CompletedAt)).ToList();
      // An admin who completed the withdrawal BY HAND attests the whole net reached the customer: what the
      // settled refunds do not cover is one extra line (zinc cannot know the card of a hand payment).
      var net = Math.Round(p.Record.Amount - (p.Payout?.Fee ?? 0m), 2);
      var remainder = net - Math.Round(lines.Sum(l => Parse(l.Amount)), 2);
      if (p.Complete?.CompleterId != null && remainder > 0)
        lines.Add(new WithdrawalReceiptLine
        {
          Kind = WithdrawalReceiptLine.Card,
          Title = "Card refund",
          Status = "Paid by our team",
          Amount = PayNowPayoutReceipt.Money(remainder),
          Details = [new("Refund", "Processed by our team"), new("Date", PayNowPayoutReceipt.DateSgt(p.Complete.CompletedAt))],
        });
      return lines;
    }

    // rejected / cancelled: only when every refund of the attempt was refused (nothing settled, nothing in flight)
    if (current.Count == 0 || current.Any(r => r.Status != RefundFragmentStatus.Failed)) return [];
    var total = p.Record.Amount;
    var sumFragments = current.Sum(r => r.Amount);
    var left = total;
    var result = new List<WithdrawalReceiptLine>();
    for (var i = 0; i < current.Count; i++)
    {
      var r = current[i];
      // the fee share that was never charged goes back with each refused refund; shares add up to the whole
      var share = i == current.Count - 1 ? left : sumFragments == 0 ? 0m : Math.Round(total * r.Amount / sumFragments, 2, MidpointRounding.ToEven);
      left -= share;
      result.Add(ReturnedLine(CardTitle(r.PaymentId, payments), share, p.Complete?.CompletedAt ?? r.SettledAt, r.AirwallexRefundId, 0m));
    }
    return result;
  }

  private static string CardTitle(Guid paymentId, IReadOnlyDictionary<Guid, ReceiptCardInfo> payments) =>
    payments.TryGetValue(paymentId, out var c) ? WithdrawalCompletedEmailModel.CardLabel(c.Brand, c.Last4, c.Via) : "Card";

  private static WithdrawalReceiptLine CardLine(WithdrawalRefundFragment r, IReadOnlyDictionary<Guid, ReceiptCardInfo> payments, decimal amount, DateTime? fallbackDate) =>
    CardLine(CardTitle(r.PaymentId, payments), amount, r.SettledAt ?? fallbackDate, r.AcquirerReferenceNumber, r.AirwallexRefundId, byHand: false);

  private static WithdrawalReceiptLine CardLine(string title, decimal amount, DateTime? settled, string? arn, string? refundId, bool byHand)
  {
    var details = new List<WithdrawalReceiptDetail>
    {
      new("Refund settled", settled is { } at ? PayNowPayoutReceipt.DateSgt(at) : "—"),
    };
    if (!byHand)
    {
      details.Add(new(ArnLabel, string.IsNullOrWhiteSpace(arn) ? ArnPending : arn.Trim()));
      if (!string.IsNullOrWhiteSpace(refundId)) details.Add(new("Airwallex refund ID", refundId));
    }
    else details.Add(new("Refund", "Processed by our team"));
    return new WithdrawalReceiptLine
    {
      Kind = WithdrawalReceiptLine.Card,
      Title = title,
      Status = byHand ? "Paid by our team" : "Refunded",
      Amount = PayNowPayoutReceipt.Money(amount),
      Details = details,
    };
  }

  private static WithdrawalReceiptLine ReturnedLine(string title, decimal amount, DateTime? at, string? refundId, decimal feeKept)
  {
    var details = new List<WithdrawalReceiptDetail>
    {
      new("What happened", ReturnedWhy),
      new("Returned on", at is { } t ? PayNowPayoutReceipt.DateSgt(t) : "—"),
    };
    if (feeKept > 0) details.Add(new("Kept as withdrawal fee", PayNowPayoutReceipt.Money(feeKept)));
    if (!string.IsNullOrWhiteSpace(refundId)) details.Add(new("Airwallex refund ID", refundId));
    return new WithdrawalReceiptLine
    {
      Kind = WithdrawalReceiptLine.Returned,
      Title = title,
      Status = "Returned to wallet",
      Amount = PayNowPayoutReceipt.Money(amount),
      Details = details,
    };
  }

  // ---- new-style (pieces) withdrawals ---------------------------------------------------------

  private static IReadOnlyList<WithdrawalReceiptLine> PiecesLines(WithdrawalPrincipal p)
  {
    var lines = new List<WithdrawalReceiptLine>();
    foreach (var leg in p.Legs.OrderBy(l => l.LegNo))
    {
      if (leg.AbsorbedByFee) continue; // the fee swallowed it: nothing was paid, the fee line says so
      switch (leg.Status)
      {
        case WithdrawalLegStatus.Completed when leg.Net > 0 && leg.Rail == WithdrawalLegRail.Card:
          lines.Add(CardLine(
            WithdrawalCompletedEmailModel.CardLabel(leg.Card?.Brand, leg.Card?.Last4, leg.ViaFor(p.Source)),
            leg.Net, leg.Refund?.SettledAt ?? leg.CompletedAt, leg.Refund?.AcquirerReferenceNumber, leg.Refund?.AirwallexRefundId,
            byHand: leg.Receipt != null));
          break;
        case WithdrawalLegStatus.Completed when leg.Net > 0 && leg.Rail == WithdrawalLegRail.PayNow:
          lines.Add(PayNowLeg(p, leg));
          break;
        case WithdrawalLegStatus.ReturnedToWallet:
          lines.Add(ReturnedLine(
            leg.Rail == WithdrawalLegRail.Card
              ? WithdrawalCompletedEmailModel.CardLabel(leg.Card?.Brand, leg.Card?.Last4, leg.ViaFor(p.Source))
              : "PayNow payout",
            leg.Gross - leg.FeeRetained, leg.ReturnedAt, leg.Refund?.AirwallexRefundId, leg.FeeRetained));
          break;
      }
    }
    return lines;
  }

  private static WithdrawalReceiptLine PayNowLeg(WithdrawalPrincipal p, WithdrawalLeg leg)
  {
    var details = new List<WithdrawalReceiptDetail>
    {
      new("Paid to", PayNowTransferFields.MaskPayeeName(leg.PayNowFullName ?? p.Record.PayeeName)),
      new("PayNow mobile", "ending " + PayNowTransferFields.MaskMobile(leg.PayNowPhone ?? p.Record.PayNowNumber)),
      new("Paid on", leg.CompletedAt is { } at ? PayNowPayoutReceipt.DateSgt(at) : "—"),
    };
    AddTransfer(details, leg.Receipt != null ? null : leg.Payout?.ConfirmationNumber, leg.RequestId, leg.Payout?.Reference);
    return new WithdrawalReceiptLine
    {
      Kind = WithdrawalReceiptLine.PayNow,
      Title = "PayNow payout",
      Status = leg.Receipt != null ? "Paid by our team" : "Paid out",
      Amount = PayNowPayoutReceipt.Money(leg.Net),
      Details = details,
    };
  }
}
