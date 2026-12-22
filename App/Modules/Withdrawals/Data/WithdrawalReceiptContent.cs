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
  // Apple Pay is stored as Method "card" (PaymentMethods.Normalise), so only Google Pay is told apart here:
  // an Apple Pay payment prints like a plain card (its last 4 are a device token's). Known gap, same as the page.
  public string? Via => Method?.Trim().ToLowerInvariant() is "googlepay" or "applepay" ? Method!.Trim().ToLowerInvariant() : null;
}

public record WithdrawalReceiptDetail(string Label, string Value);

// One place the money went (or came back from): a card refund, a PayNow payout,
// a payment made by hand, or money that went back to the wallet.
public record WithdrawalReceiptLine
{
  public const string Card = "card";
  public const string PayNow = "paynow";
  public const string Returned = "returned";
  // paid by an admin by hand: zinc does not know how, so it is never called a card refund or a transfer
  public const string Manual = "manual";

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
  public required string TotalLabel { get; init; }

  public required IReadOnlyList<string> Notes { get; init; }
}

public class WithdrawalReceiptUnavailableException(string code, string message) : Exception(message)
{
  public string Code => code;
}

// Pure builder: withdrawal (+ the funding payments of its legacy card fragments) -> content.
//
// The money lines are the ENGINE's figures, never a recomputation of them: the fee is the stored
// final fee (or the legacy payout fee), what was paid is the sum of the paid legs, and what went
// back to the wallet is the rest of the request (requested - fee - paid). Whatever the listed legs
// do not explain of that (a fee that was no longer due after a leg was refused) is shown as its own
// line, and a receipt whose parts cannot add up to the request is refused instead of printed.
public static class WithdrawalReceiptBuilder
{
  public const string NotFinal = "receipt_not_final";
  public const string NothingToReceipt = "receipt_not_available";

  public const string ReturnedWhy = "The refund to this card could not be completed, so the money is back in your wallet.";
  public const string NotSentWhy = "This part was not sent, so the money is back in your wallet.";
  public const string FeeReturnedWhy = "The withdrawal fee is charged on what was paid out. The part of the fee that was no longer due is back in your wallet.";
  public const string RestReturnedWhy = "The rest of this withdrawal was not sent, so the money is back in your wallet.";
  public const string CardNote =
    "Card refunds show on your statement as AIRWALLEX. If a card was cancelled, the bank still credits the account it belonged to. Your bank can trace each card refund with its ARN (acquirer reference number).";
  public const string PayNowNote = "PayNow payouts were sent through Airwallex.";
  public const string ReturnedNote = "Money returned to your wallet is back in your balance.";
  public const string FeeUnknownNote = "The withdrawal fee was not recorded for this older withdrawal, so the amount sent may be lower than the amount withdrawn.";
  public const string ArnPending = "pending";
  public const string ArnLabel = "Bank reference (ARN):";
  public const string FeeNotRecorded = "not recorded";
  // the neutral wording the completion email already uses for a payment an admin made by hand
  public const string PaidByHandLabel = WithdrawalCompletedEmailModel.PaidByHandLabel;
  public const string FeeReturnedTitle = "Withdrawal fee returned";
  public const string RestReturnedTitle = "Returned to your wallet";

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

  private static decimal R(decimal v) => Math.Round(v, 2, MidpointRounding.ToEven);

  private static bool IsPaid(WithdrawalReceiptLine l) =>
    l.Kind is WithdrawalReceiptLine.Card or WithdrawalReceiptLine.PayNow or WithdrawalReceiptLine.Manual;

  public static WithdrawalReceiptContent Content(
    Withdrawal withdrawal,
    IReadOnlyDictionary<Guid, ReceiptCardInfo> payments,
    string? supportEmail = null,
    string? baseUrl = null)
  {
    if (Unavailable(withdrawal) is { } problem)
      throw new WithdrawalReceiptUnavailableException(problem, "A receipt can only be issued once the withdrawal is final.");
    var p = withdrawal.Principal;
    var pieces = p.Flow == WithdrawalFlow.Pieces;
    var completed = p.Status.Status == WithdrawStatus.Completed;
    var lines = (pieces ? PiecesLines(p) : LegacyLines(withdrawal, payments)).ToList();
    if (lines.Count == 0)
      throw new WithdrawalReceiptUnavailableException(NothingToReceipt, "No money moved for this withdrawal, so there is no receipt.");

    var requested = R(p.Record.Amount);
    var paid = R(lines.Where(IsPaid).Sum(l => Parse(l.Amount)));
    // null = the fee was never recorded (an old classic row paid by hand)
    decimal? fee = !completed ? 0m : pieces ? R(PiecesFee(p)) : p.Payout is { } po ? R(po.Fee) : null;
    // what went back to the wallet: the rest of the request. Classic completed rows pay everything out.
    var returned = !completed ? requested : pieces ? R(requested - (fee ?? 0m) - paid) : 0m;
    if (returned < 0)
      throw new WithdrawalReceiptUnavailableException(NothingToReceipt, "The legs of this withdrawal do not add up to its amount.");
    var explained = R(lines.Where(l => l.Kind == WithdrawalReceiptLine.Returned).Sum(l => Parse(l.Amount)));
    var gap = returned - explained;
    if (gap < 0)
      throw new WithdrawalReceiptUnavailableException(NothingToReceipt, "The legs of this withdrawal do not add up to its amount.");
    if (gap > 0)
      lines.Add(new WithdrawalReceiptLine
      {
        Kind = WithdrawalReceiptLine.Returned,
        Title = completed ? FeeReturnedTitle : RestReturnedTitle,
        Status = "Returned to wallet",
        Amount = PayNowPayoutReceipt.Money(gap),
        Details = [new("What happened", completed ? FeeReturnedWhy : RestReturnedWhy)],
      });

    var feeKnown = fee != null;
    var allReturned = paid == 0 && returned > 0;
    var anyReturned = returned > 0;
    var closed = ClosedAtUtc(withdrawal);
    var plural = lines.Count(IsPaid) > 1;
    var notes = Notes(lines);
    if (!feeKnown) notes.Add(FeeUnknownNote);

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
      HeroLabel = allReturned ? "Returned to your wallet" : feeKnown ? "Total paid out" : "Amount withdrawn",
      HeroAmount = PayNowPayoutReceipt.Money(allReturned ? returned : paid),
      HeroNote = allReturned
        ? "No money left BunnyBooker for this withdrawal."
        : anyReturned
          ? $"{PayNowPayoutReceipt.Money(returned)} was returned to your wallet."
          : plural ? "Sent in several parts, listed below." : "Sent in one part, listed below.",
      RequestedAt = PayNowPayoutReceipt.DateSgt(p.CreatedAt),
      ClosedLabel = allReturned ? "Returned on" : "Completed on",
      ClosedAt = closed is { } c ? PayNowPayoutReceipt.DateSgt(c) : "—",
      Lines = lines,
      AmountRequested = PayNowPayoutReceipt.Money(requested),
      // the rate of what was paid out: paid + fee (the email says the same)
      FeeLabel = fee is > 0 && paid + fee > 0 ? $"Withdrawal fee ({PayNowTransferFields.FeePercent(paid + fee.Value, fee.Value)}%)" : "Withdrawal fee",
      Fee = fee == null ? FeeNotRecorded : fee == 0 ? PayNowPayoutReceipt.Money(0) : "-" + PayNowPayoutReceipt.Money(fee.Value),
      Returned = anyReturned ? "-" + PayNowPayoutReceipt.Money(returned) : null,
      PaidOut = PayNowPayoutReceipt.Money(paid),
      TotalLabel = feeKnown ? "Total paid out" : "Total (fee not recorded)",
      Notes = notes,
    };
  }

  private static List<string> Notes(IReadOnlyList<WithdrawalReceiptLine> lines)
  {
    var notes = new List<string>();
    if (lines.Any(l => l.Kind == WithdrawalReceiptLine.Card)) notes.Add(CardNote);
    if (lines.Any(l => l.Kind == WithdrawalReceiptLine.PayNow)) notes.Add(PayNowNote);
    if (lines.Any(l => l.Kind == WithdrawalReceiptLine.Returned)) notes.Add(ReturnedNote);
    return notes;
  }

  private static decimal Parse(string money) =>
    decimal.Parse(money.Replace(",", ""), CultureInfo.InvariantCulture);

  // The fee the settlement charged: the stored final fee, else (a row settled before the fair-share
  // fee) the fees of the legs that were paid, swallowed by the fee or switched to PayNow, plus what
  // returned legs held back.
  private static decimal PiecesFee(WithdrawalPrincipal p)
  {
    if (p.FinalFee is { } final) return final;
    return p.Legs.Where(l => l.Status is WithdrawalLegStatus.Completed or WithdrawalLegStatus.SwitchedToPayNow
        || l is { AbsorbedByFee: true, Status: not WithdrawalLegStatus.ReturnedToWallet })
      .Sum(l => l.Fee) + p.Legs.Where(l => l.Status == WithdrawalLegStatus.ReturnedToWallet).Sum(l => l.FeeRetained);
  }

  // ---- old-style (classic) withdrawals -------------------------------------------------------

  private static bool IsRecon(WithdrawalRefundFragment r) => r.RequestId.Contains("-recon-", StringComparison.Ordinal);

  private static IReadOnlyList<WithdrawalReceiptLine> LegacyLines(Withdrawal w, IReadOnlyDictionary<Guid, ReceiptCardInfo> payments)
  {
    var p = w.Principal;
    // card refunds attached by the refund reconciliation ("{id}-recon-{refund}") are card refunds whatever
    // the Method of the row says (most were stored as PayNow)
    var recon = w.Refunds.Where(r => IsRecon(r) && r.Status == RefundFragmentStatus.Settled)
      .OrderBy(r => r.RequestId, StringComparer.Ordinal)
      .Select(r => CardLine(CardTitle(r.PaymentId, payments), r.Amount, r.SettledAt ?? p.Complete?.CompletedAt, r.AcquirerReferenceNumber, r.AirwallexRefundId)).ToList();
    if (p.Record.Method != WithdrawalMethod.CardRefund) return LegacyPayNow(p, recon);
    return LegacyCard(w, payments);
  }

  private static IReadOnlyList<WithdrawalReceiptLine> LegacyPayNow(WithdrawalPrincipal p, List<WithdrawalReceiptLine> recon)
  {
    if (p.Status.Status != WithdrawStatus.Completed) return [];
    var net = R(p.Record.Amount - (p.Payout?.Fee ?? 0m));
    var left = R(net - recon.Sum(l => Parse(l.Amount)));
    var lines = new List<WithdrawalReceiptLine>(recon);
    if (left > 0)
      lines.Add(PayNowLine(p.Record.PayeeName, p.Record.PayNowNumber, left, p.Complete?.CompletedAt,
        byHand: p.Complete?.Receipt != null || p.Payout?.ConfirmationNumber == null,
        transferId: p.Payout?.ConfirmationNumber,
        requestId: p.Payout is { Attempt: > 0 } po ? FormattableString.Invariant($"{p.Id}-{po.Attempt}") : null,
        reference: p.Payout?.Reference));
    return lines;
  }

  private static WithdrawalReceiptLine PayNowLine(string? payee, string? phone, decimal amount, DateTime? at, bool byHand,
    string? transferId, string? requestId, string? reference)
  {
    var details = new List<WithdrawalReceiptDetail>
    {
      new("Paid to", PayNowTransferFields.MaskPayeeName(payee)),
      new("PayNow mobile", "ending " + PayNowTransferFields.MaskMobile(phone)),
      new(byHand ? "Paid by hand on" : "Paid on", at is { } t ? PayNowPayoutReceipt.DateSgt(t) : "—"),
    };
    // a payment an admin made by hand never shows a transfer id: the one on the row can be a FAILED transfer
    if (byHand) details.Add(new("Payment", "Sent by our team (not through the automatic payout)"));
    else
    {
      if (transferId != null) details.Add(new("Airwallex transfer ID", transferId));
      if (requestId != null) details.Add(new("Airwallex request ID", requestId));
      if (!string.IsNullOrWhiteSpace(reference)) details.Add(new("Bank reference (as sent)", reference));
    }
    return new WithdrawalReceiptLine
    {
      Kind = byHand ? WithdrawalReceiptLine.Manual : WithdrawalReceiptLine.PayNow,
      Title = "PayNow payout",
      Status = byHand ? "Paid by hand" : "Paid out",
      Amount = PayNowPayoutReceipt.Money(amount),
      Details = details,
    };
  }

  // A payment an admin made by hand whose way zinc does not know (it was often PayNow): never a "card refund".
  private static WithdrawalReceiptLine ManualLine(decimal amount, DateTime? at) => new()
  {
    Kind = WithdrawalReceiptLine.Manual,
    Title = PaidByHandLabel,
    Status = "Paid by hand",
    Amount = PayNowPayoutReceipt.Money(amount),
    Details = [new("Paid by hand on", at is { } t ? PayNowPayoutReceipt.DateSgt(t) : "—")],
  };

  private static IReadOnlyList<WithdrawalReceiptLine> LegacyCard(Withdrawal w, IReadOnlyDictionary<Guid, ReceiptCardInfo> payments)
  {
    var p = w.Principal;
    // the refunds of the CURRENT payout attempt (request id "{withdrawalId}-{attempt}-{index}") plus the ones
    // the reconciliation attached; when neither exists every fragment counts
    var prefix = FormattableString.Invariant($"{p.Id}-{p.Payout?.Attempt ?? 0}-");
    var current = w.Refunds.Where(r => r.RequestId.StartsWith(prefix, StringComparison.Ordinal) || IsRecon(r)).ToList();
    if (current.Count == 0) current = w.Refunds.ToList();
    current = current.OrderBy(r => r.RequestId, StringComparer.Ordinal).ToList();

    if (p.Status.Status == WithdrawStatus.Completed)
    {
      var lines = current.Where(r => r.Status == RefundFragmentStatus.Settled)
        .Select(r => CardLine(CardTitle(r.PaymentId, payments), r.Amount, r.SettledAt ?? p.Complete?.CompletedAt, r.AcquirerReferenceNumber, r.AirwallexRefundId)).ToList();
      // An admin who completed the withdrawal BY HAND attests the whole net reached the customer: what the
      // settled refunds do not cover is one neutral line (zinc cannot know how a hand payment was made).
      var net = R(p.Record.Amount - (p.Payout?.Fee ?? 0m));
      var remainder = net - R(lines.Sum(l => Parse(l.Amount)));
      if (p.Complete?.CompleterId != null && remainder > 0)
        lines.Add(ManualLine(remainder, p.Complete.CompletedAt));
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

  private static WithdrawalReceiptLine CardLine(string title, decimal amount, DateTime? settled, string? arn, string? refundId)
  {
    var details = new List<WithdrawalReceiptDetail>
    {
      new("Refund settled", settled is { } at ? PayNowPayoutReceipt.DateSgt(at) : "—"),
      new(ArnLabel, string.IsNullOrWhiteSpace(arn) ? ArnPending : arn.Trim()),
    };
    if (!string.IsNullOrWhiteSpace(refundId)) details.Add(new("Airwallex refund ID", refundId));
    return new WithdrawalReceiptLine
    {
      Kind = WithdrawalReceiptLine.Card,
      Title = title,
      Status = "Refunded",
      Amount = PayNowPayoutReceipt.Money(amount),
      Details = details,
    };
  }

  private static WithdrawalReceiptLine ReturnedLine(string title, decimal amount, DateTime? at, string? refundId, decimal feeKept, string why = ReturnedWhy, string status = "Returned to wallet")
  {
    var details = new List<WithdrawalReceiptDetail>
    {
      new("What happened", why),
      new("Returned on", at is { } t ? PayNowPayoutReceipt.DateSgt(t) : "—"),
    };
    if (feeKept > 0) details.Add(new("Kept as withdrawal fee", PayNowPayoutReceipt.Money(feeKept)));
    if (!string.IsNullOrWhiteSpace(refundId)) details.Add(new("Airwallex refund ID", refundId));
    return new WithdrawalReceiptLine
    {
      Kind = WithdrawalReceiptLine.Returned,
      Title = title,
      Status = status,
      Amount = PayNowPayoutReceipt.Money(amount),
      Details = details,
    };
  }

  // ---- new-style (pieces) withdrawals ---------------------------------------------------------

  private static IReadOnlyList<WithdrawalReceiptLine> PiecesLines(WithdrawalPrincipal p)
  {
    var lines = new List<WithdrawalReceiptLine>();
    var rejected = p.Status.Status is WithdrawStatus.Rejected or WithdrawStatus.Cancel;
    string Title(WithdrawalLeg leg) => leg.Rail == WithdrawalLegRail.Card
      ? WithdrawalCompletedEmailModel.CardLabel(leg.Card?.Brand, leg.Card?.Last4, leg.ViaFor(p.Source))
      : "PayNow payout";
    foreach (var leg in p.Legs.OrderBy(l => l.LegNo))
    {
      // a switched leg's money is its replacement PayNow leg: never counted twice
      if (leg.Status == WithdrawalLegStatus.SwitchedToPayNow) continue;
      // a returned leg is listed whatever else it was (a fee-absorbed leg can be returned too)
      if (leg.Status == WithdrawalLegStatus.ReturnedToWallet)
      {
        lines.Add(ReturnedLine(Title(leg), leg.Gross - leg.FeeRetained, leg.ReturnedAt, leg.Refund?.AirwallexRefundId, leg.FeeRetained));
        continue;
      }
      if (rejected)
      {
        // rejecting / cancelling puts every leg that was not sent back in the wallet
        if (leg.Status == WithdrawalLegStatus.Cancelled)
          lines.Add(ReturnedLine(Title(leg), leg.Gross, p.Complete?.CompletedAt, null, 0m, NotSentWhy, "Not sent"));
        continue;
      }
      if (leg.AbsorbedByFee) continue; // the fee swallowed it: nothing was paid, the fee line says so
      if (leg.Status != WithdrawalLegStatus.Completed || leg.Net <= 0) continue;
      if (leg.Rail == WithdrawalLegRail.Card)
        lines.Add(leg.Receipt != null
          ? ManualLine(leg.Net, leg.CompletedAt)
          : CardLine(Title(leg), leg.Net, leg.Refund?.SettledAt ?? leg.CompletedAt, leg.Refund?.AcquirerReferenceNumber, leg.Refund?.AirwallexRefundId));
      else
        lines.Add(PayNowLine(leg.PayNowFullName ?? p.Record.PayeeName, leg.PayNowPhone ?? p.Record.PayNowNumber, leg.Net, leg.CompletedAt,
          byHand: leg.Receipt != null || leg.Payout?.ConfirmationNumber == null,
          transferId: leg.Payout?.ConfirmationNumber, requestId: leg.RequestId, reference: leg.Payout?.Reference));
    }
    return lines;
  }
}
