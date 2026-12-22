using System.Collections.Immutable;
using CSharp_Result;
using Domain.Exceptions;

namespace Domain.Withdrawal.Pieces;

// One row of GET /Withdrawal/sources (contract v2.0)
public record WithdrawalSourceRow
{
  public required string Key { get; init; }
  public required WithdrawalSourceKind Kind { get; init; }

  // card sources only
  public PieceCard? Card { get; init; }

  // floored to cents, like every piece amount
  public required decimal Available { get; init; }
  public required bool Verified { get; init; }

  // card sources: the earliest instant a part of it turns PayNow (too_old)
  public DateTime? AvailableUntil { get; init; }

  // card sources: the earliest / latest deposit (top-up) time among the card pieces that still
  // hold card money in this source (a fully spent piece is not counted); display only
  public DateTime? FirstTopUpAt { get; init; }
  public DateTime? LastTopUpAt { get; init; }

  // PayNow source: which kinds of money are in it (contract order)
  public IReadOnlyList<string> Reasons { get; init; } = [];

  // card sources: the phone wallet the payments were made with ("googlepay" / "applepay"), when
  // the source groups wallet payments (key wallet:<method>:<brand>). A wallet hands the gateway a
  // fresh device token per payment, so the real card behind them can never be proven: only the
  // brand is shown, never a token's last4. null for a plain card and for PayNow.
  public string? Via { get; init; }

  // card sources: how many top-ups (pieces) still hold card money in this source; 0 for PayNow
  public int TopUpCount { get; init; }

  // card sources: where the money of a part goes once its card refund window closes
  // (AvailableUntil, the earliest such instant in the source): always PayNow
  public string? AfterAvailableUntil { get; init; }
}

// GET /Withdrawal/sources
public record WithdrawalSourcesView
{
  public required DateTime SyncedAt { get; init; }
  public required bool Verified { get; init; }
  public required FeeSpec FeeSpec { get; init; }
  public required IReadOnlyList<WithdrawalSourceRow> Sources { get; init; }

  // "Back to card": every card source together (key "card"); kept OUT of Sources so a client
  // that lists Sources as boxes never shows it as one more card
  public WithdrawalSourceRow? AllCards { get; init; }
}

// Pure single-source rules (contract v2.0, "READ THIS FIRST"). A source is where
// the money goes back to: one card (its card-rail parts) or PayNow (every
// PayNow-rail part). Sources are built from, and allocated over, the SAME rail
// split the pieces endpoint shows (WithdrawalQuoter.Pieces), so they can never
// disagree with the engine that quotes, creates and approves.
public static class WithdrawalSources
{
  private static readonly string[] ReasonOrder =
  [
    PieceReason.PayNowDeposit, PieceReason.AdminCredit, PieceReason.UnknownSource, PieceReason.TooOld,
    PieceReason.NoRefundRoom, PieceReason.CardRefundFailed, PieceReason.CardRefundDisabled,
  ];

  // Payments.Method values of a phone wallet over a card. Each such payment carries the wallet's
  // per-payment DEVICE token (its own last4 and fingerprint), never the real card, so payments of
  // one wallet and brand are shown as ONE source. Grouping is display / selection only: every
  // card leg still refunds its own payment intent, so the money returns to whichever card funded
  // that payment.
  public static readonly IReadOnlySet<string> WalletMethods = new HashSet<string>(StringComparer.Ordinal) { "googlepay", "applepay" };

  // the phone wallet of a Payments.Method value; null for a plain card or any other method
  public static string? MethodVia(string? method) =>
    method?.Trim().ToLowerInvariant() is { } m && WalletMethods.Contains(m) ? m : null;

  // Is a funding payment a CARD payment (plain card, Google Pay or Apple Pay over a card)? "card" / "pay_now" /
  // "unknown" (no method stored, or any other method). It decides the legacy refund pool (IsCardRefundable, used
  // by WithdrawalService.ComputePool) and labels each fragment of the admin card-refund preview.
  public const string PaymentSourceCard = "card";
  public const string PaymentSourcePayNow = "pay_now";
  public const string PaymentSourceUnknown = "unknown";

  public static string PaymentSourceOf(string? method)
  {
    if (MethodVia(method) != null) return PaymentSourceCard;
    return Domain.Wallet.Lots.PaymentSource.FromMethod(method?.Trim()).Source switch
    {
      Domain.Wallet.Lots.LotSource.Card => PaymentSourceCard,
      Domain.Wallet.Lots.LotSource.PayNow => PaymentSourcePayNow,
      _ => PaymentSourceUnknown,
    };
  }

  // THE rule for the legacy (old-style, Flow=Legacy, Method=CardRefund) refund pool: only a CARD payment
  // (card / googlepay / applepay, via PaymentSourceOf) may be refunded back to a card. PayNow (the gateway
  // refunds it only within 90 days, to the payer's bank account) and a payment with no / an unrecognised
  // method are not. Used by WithdrawalService.ComputePool, so create (pool size, PayNowMode FallbackOnly),
  // approve (planner) and the admin card-refund preview all agree. Pieces withdrawals do not read it.
  public static bool IsCardRefundable(string? method) => PaymentSourceOf(method) == PaymentSourceCard;

  public const string WalletKeyPrefix = "wallet:";

  // "Back to card" (additive, after contract v2.0): ONE choice over the card part of EVERY card
  // source. The amount is split oldest piece first (a piece's refund window closes
  // CardRailWindow after its top-up, so oldest first is also earliest-expiring first), one card
  // leg per piece, and each leg refunds ONLY its own payment's intent: nothing is ever merged
  // across payments. Can never collide with a per-card key (card:<...> / wallet:<...> / intent:<...>).
  public const string AllCardsKey = "card";

  // wallet:<method>:<brand> for a wallet payment (Payments.Method googlepay / applepay);
  // else card:<fingerprint>; else card:<brand>-<last4>; else intent:<payment intent id>.
  // Plain cards are NEVER merged across fingerprints.
  public static string CardKey(string? fingerprint, string? brand, string? last4, string intentId, string? method = null)
  {
    if (MethodVia(method) is { } m)
      return string.IsNullOrWhiteSpace(brand) ? $"{WalletKeyPrefix}{m}" : $"{WalletKeyPrefix}{m}:{brand.Trim().ToLowerInvariant()}";
    if (!string.IsNullOrWhiteSpace(fingerprint)) return $"card:{fingerprint.Trim()}";
    if (!string.IsNullOrWhiteSpace(brand) && !string.IsNullOrWhiteSpace(last4))
      return $"card:{brand.Trim().ToLowerInvariant()}-{last4.Trim()}";
    return $"intent:{intentId}";
  }

  // the wallet method of a wallet:<method>[:<brand>] key; null for any other key
  public static string? WalletVia(string key)
  {
    if (!key.StartsWith(WalletKeyPrefix, StringComparison.Ordinal)) return null;
    var rest = key[WalletKeyPrefix.Length..];
    var colon = rest.IndexOf(':');
    return colon < 0 ? rest : rest[..colon];
  }

  // The card a source is labelled with: a wallet source shows the brand only (each payment's
  // last4 is a different device token, so no single last4 is true for the source)
  private static PieceCard SourceCard(string key, PieceCard? first) =>
    WalletVia(key) != null ? new PieceCard(first?.Brand, null) : first ?? new PieceCard(null, null);

  private static IEnumerable<WithdrawablePiece> Oldest(IEnumerable<WithdrawablePiece> pieces) =>
    pieces.OrderBy(p => p.CreatedAt).ThenBy(p => p.LotId);

  // every piece with money on the card rail, oldest first
  private static IEnumerable<WithdrawablePiece> CardPieces(IEnumerable<WithdrawablePiece> pieces) =>
    Oldest(pieces.Where(p => p.CardAmount > 0m && p.CardSourceKey != null));

  private static IEnumerable<IGrouping<string, WithdrawablePiece>> CardGroups(IEnumerable<WithdrawablePiece> pieces) =>
    CardPieces(pieces).GroupBy(p => p.CardSourceKey!, StringComparer.Ordinal);

  // The "Back to card" row: every card piece with card money, summed. Always answered (available
  // may be 0) so a client can tell a server that supports it from one that does not.
  public static WithdrawalSourceRow AllCardsRow(IEnumerable<WithdrawablePiece> all)
  {
    var cards = CardPieces(all.Where(p => p.Available > 0m)).ToArray();
    return new WithdrawalSourceRow
    {
      Key = AllCardsKey,
      Kind = WithdrawalSourceKind.Card,
      Card = new PieceCard(null, null),
      TopUpCount = cards.Length,
      AfterAvailableUntil = PieceReason.PayNowRail,
      Available = cards.Sum(p => p.CardAmount),
      Verified = cards.All(p => p.Verified),
      AvailableUntil = cards.Where(p => p.CardRailUntil != null).Select(p => p.CardRailUntil).Min(),
      FirstTopUpAt = cards.Length == 0 ? null : cards.Min(p => p.CreatedAt),
      LastTopUpAt = cards.Length == 0 ? null : cards.Max(p => p.CreatedAt),
    };
  }

  // Card sources ordered by their oldest piece (only those with money), then the
  // PayNow row, which is always present (available may be 0).
  public static ImmutableArray<WithdrawalSourceRow> Rows(IEnumerable<WithdrawablePiece> all)
  {
    var pieces = all.Where(p => p.Available > 0m).ToArray();
    var rows = CardGroups(pieces).Select(g => new WithdrawalSourceRow
    {
      Key = g.Key,
      Kind = WithdrawalSourceKind.Card,
      Card = SourceCard(g.Key, g.First().Card),
      Via = WalletVia(g.Key),
      TopUpCount = g.Count(),
      AfterAvailableUntil = PieceReason.PayNowRail,
      Available = g.Sum(p => p.CardAmount),
      Verified = g.All(p => p.Verified),
      AvailableUntil = g.Where(p => p.CardRailUntil != null).Select(p => p.CardRailUntil).Min(),
      FirstTopUpAt = g.Min(p => p.CreatedAt),
      LastTopUpAt = g.Max(p => p.CreatedAt),
    }).ToList();
    var payNow = pieces.Where(p => p.PayNowAmount > 0m).ToArray();
    rows.Add(new WithdrawalSourceRow
    {
      Key = WithdrawalSource.PayNowKey,
      Kind = WithdrawalSourceKind.PayNow,
      Available = payNow.Sum(p => p.PayNowAmount),
      Verified = payNow.All(p => p.Verified),
      Reasons = ReasonOrder.Where(r => payNow.Any(p => p.PayNowReason == r))
        .Concat(payNow.Select(p => p.PayNowReason ?? PieceReason.UnknownSource).Where(r => !ReasonOrder.Contains(r)).Distinct())
        .ToArray(),
    });
    return [.. rows];
  }

  // Converts (source, amount) into rail-specific picks: inside the chosen source,
  // oldest piece first (createdAt, then lot id). Source "card" (AllCardsKey) is every card
  // source together. Problems:
  //   amount_invalid           amount <= 0, more than 2 decimals, or absurdly large
  //   source_not_found         no card source with that key holds money
  //   amount_exceeds_available amount > what the source holds (data.available)
  //   amount_below_minimum     amount < `minimum`, unless it is the source's whole withdrawable
  //                            amount (a leftover under the minimum may be withdrawn in full)
  public static Result<(WithdrawalSource Source, ImmutableArray<QuotePick> Picks)> Allocate(
    IEnumerable<WithdrawablePiece> all,
    string? sourceKey,
    decimal amount,
    decimal minimum = 0m
  )
  {
    var shape = CheckAmount(amount);
    if (shape.IsFailure()) return shape.FailureOrDefault()!;
    var key = sourceKey?.Trim();
    if (string.IsNullOrEmpty(key))
      return Problem(PiecesProblem.SourceNotFound, 400, "Choose where the money should go.");
    var pieces = all.Where(p => p.Available > 0m).ToArray();

    WithdrawalSource source;
    (WithdrawablePiece Piece, decimal Room)[] eligible;
    PickRail rail;
    if (key == WithdrawalSource.PayNowKey)
    {
      source = new WithdrawalSource(WithdrawalSource.PayNowKey, WithdrawalSourceKind.PayNow);
      eligible = Oldest(pieces.Where(p => p.PayNowAmount > 0m)).Select(p => (p, p.PayNowAmount)).ToArray();
      rail = PickRail.PayNow;
    }
    else if (key == AllCardsKey)
    {
      var cards = CardPieces(pieces).ToArray();
      if (cards.Length == 0)
        return Problem(PiecesProblem.SourceNotFound, 400, "There is no money to send back to a card.");
      source = new WithdrawalSource(AllCardsKey, WithdrawalSourceKind.Card, new PieceCard(null, null));
      eligible = cards.Select(p => (p, p.CardAmount)).ToArray();
      rail = PickRail.Card;
    }
    else
    {
      var group = CardGroups(pieces).FirstOrDefault(g => g.Key == key);
      if (group == null)
        return Problem(PiecesProblem.SourceNotFound, 400, $"There is no money to withdraw to '{key}'.");
      source = new WithdrawalSource(group.Key, WithdrawalSourceKind.Card, SourceCard(group.Key, group.First().Card));
      eligible = group.Select(p => (p, p.CardAmount)).ToArray();
      rail = PickRail.Card;
    }

    var available = eligible.Sum(e => e.Room);
    if (amount > available)
      return new WithdrawalPiecesException(PiecesProblem.AmountExceedsAvailable, 400,
        $"{amount:0.00} exceeds the {available:0.00} available in this source.", available: available);
    var min = CheckAmount(amount, minimum, available);
    if (min.IsFailure()) return min.FailureOrDefault()!;

    var picks = ImmutableArray.CreateBuilder<QuotePick>();
    var left = amount;
    foreach (var (piece, room) in eligible)
    {
      if (left <= 0m) break;
      var take = Math.Min(left, room);
      picks.Add(new QuotePick(piece.LotId, take, rail));
      left -= take;
    }
    return (source, picks.ToImmutable());
  }

  // the minimum when nothing is configured (Withdrawal:MinWithdrawalAmount)
  public const decimal DefaultMinimum = 1.00m;

  // The one amount guard of every withdrawal create path (legacy PayNow / CardRefund,
  // single-source and picks) and of the stored amount at approve / manual complete:
  //   amount_invalid           <= 0 or more than 2 decimals
  //   amount_exceeds_available more than MaxPick (no wallet can hold it)
  //   amount_below_minimum     below `minimum` (pass 0 to skip: stored historic rows), UNLESS
  //                            `amount` is exactly `available` - the WHOLE remaining balance of
  //                            what this withdrawal can draw on (a source / everything withdrawable
  //                            / the wallet's usable balance, per path). A leftover under the
  //                            minimum can always be withdrawn in full, so nobody's money is
  //                            stranded; any partial amount below it stays refused (no splitting)
  public static Result<decimal> CheckAmount(decimal amount, decimal minimum = 0m, decimal? available = null)
  {
    if (amount <= 0m || decimal.Round(amount, 2, MidpointRounding.ToEven) != amount)
      return Problem(PiecesProblem.AmountInvalid, 400, "The amount must be greater than 0 with at most 2 decimal places.");
    if (amount > WithdrawalQuoter.MaxPick)
      return Problem(PiecesProblem.AmountExceedsAvailable, 400, $"{amount} exceeds the money available.");
    if (amount < minimum && amount != available)
      return Problem(PiecesProblem.AmountBelowMinimum, 400, $"The minimum withdrawal is S${minimum:0.00}.");
    return amount;
  }

  private static WithdrawalPiecesException Problem(string code, int status, string message) => new(code, status, message);
}
