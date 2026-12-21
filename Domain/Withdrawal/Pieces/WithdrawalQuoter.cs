using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Wallet.Lots;

namespace Domain.Withdrawal.Pieces;

// The pure core of "withdraw by pieces" (contract: docs/withdrawal-pieces-api.md,
// sections Concepts, Rail rules, Fee). No I/O, no clock, no randomness: every
// input is a parameter, so the same inputs always give the same pieces, legs
// and quoteHash. Public on purpose: Z6 (create / approve) builds on it and
// re-quotes with it.
//
//   Pieces(...)       the rail split of each piece (card / PayNow / blocked)
//   NormalisePicks    validates and orders the customer's picks
//   TotalGross        the amount the fee is computed on (sum of the picks)
//   Quote(...)        the legs, fee allocation, totals and quoteHash
//   Check(...)        verifies a quoteHash against a fresh quote (Z6)
public static class WithdrawalQuoter
{
  // ---------------------------------------------------------------- pieces

  // Rail rules, per piece (contract "Rail rules"). Ordered createdAt, then lot id.
  //
  //  Promo            -> blocked (promo)
  //  PayNow           -> PayNow  (paynow_deposit)
  //  AdminCredit      -> PayNow  (admin_credit)
  //  Unknown          -> blocked (unknown_source) while younger than
  //                      CardRailWindow: unclassified funding may be card money
  //                      that must go back to its card. Once it is at least
  //                      CardRailWindow old -> PayNow (unknown_source): at that
  //                      age a card piece would go PayNow too, so the missing
  //                      method no longer changes the rail (payments whose
  //                      gateway intent is gone can never be classified)
  //  Card             -> card for min(available, refundRoom). The card rail is
  //                      closed, and that covered part goes PayNow instead,
  //                      when, in this order of precedence, card refunds are
  //                      disabled (card_refund_disabled), it is at least
  //                      CardRefundMaxAgeDays - CardRefundSafetyDays old
  //                      (too_old), or a card refund on its intent failed
  //                      before (card_refund_failed).
  //                      Card money its intent does NOT back is never PayNow:
  //                      with a fresh verified fact it is blocked
  //                      (funding_reversed: refunded / reversed / not captured
  //                      outside zinc's books); without one (never read,
  //                      last-known, unverified) only the gateway-enforced card
  //                      rail may use what is known and the rest is blocked
  //                      (funding_unverified). Unknown room is not zero room.
  //  input.Block      -> the whole piece blocked with that reason, any source
  //                      (funding_frozen wallet, a card lot no gateway payment backs)
  //
  // Then PayNowMode = Disabled turns every PayNow part into a blocked part
  // (paynow_disabled). Lots with nothing usable are returned too (available 0);
  // the customer-facing list omits them.
  public static ImmutableArray<WithdrawablePiece> Pieces(
    IEnumerable<PieceInput> inputs,
    PieceSettings settings,
    DateTime now
  ) =>
    inputs
      .Select(i => Piece(i, settings, now))
      .OrderBy(p => p.CreatedAt)
      .ThenBy(p => p.LotId)
      .ToImmutableArray();

  // Why a Card piece is wholly off the card rail (null = the card rail is open
  // for it). The one place the precedence lives; the service uses it too, so a
  // piece that cannot use the card never claims a share of its intent's room.
  public static string? WholePieceReason(PieceSettings settings, WalletLot lot, bool priorCardLegFailed, DateTime now) =>
    !settings.CardRefundEnabled
      ? PieceReason.CardRefundDisabled
      : now >= lot.CreatedAt + settings.CardRailWindow
        ? PieceReason.TooOld
        : priorCardLegFailed
          ? PieceReason.CardRefundFailed
          : null;

  // Unknown-source money is paid out by PayNow once its card refund window would be closed: from then on
  // even card money takes PayNow, so it can no longer be card money that must go back to a card. The one
  // place the rule lives; leg execution (approve / re-drive) judges a pending PayNow slice with it too.
  public static bool UnknownSourceIsPayNow(DateTime createdAt, TimeSpan cardRailWindow, DateTime now) =>
    now >= createdAt + cardRailWindow;

  public static WithdrawablePiece Piece(PieceInput input, PieceSettings settings, DateTime now)
  {
    var lot = input.Lot;
    // Pieces keep up to 8 decimals internally, but only whole cents can be
    // withdrawn: availability and room are ROUNDED DOWN to cents, so every
    // amount on the wire is exact (no rounding that could show more than the
    // piece holds) and a displayed amount can always be picked.
    var available = Cents(lot.Usable);
    var room = Cents(Math.Max(0m, input.RefundRoom));
    decimal card = 0m,
      payNow = 0m,
      blocked = 0m;
    string? payNowReason = null,
      blockedReason = null;
    DateTime? cardRailUntil = null;

    switch (input.Block != null ? (LotSource?)null : lot.Source)
    {
      case null:
        if (lot.Source == LotSource.Card)
          cardRailUntil = lot.CreatedAt + settings.CardRailWindow;
        blocked = available;
        blockedReason = available > 0 ? input.Block : null;
        break;
      case LotSource.Promo:
        blocked = available;
        blockedReason = PieceReason.Promo;
        break;
      case LotSource.PayNow:
        payNow = available;
        payNowReason = PieceReason.PayNowDeposit;
        break;
      case LotSource.AdminCredit:
        payNow = available;
        payNowReason = PieceReason.AdminCredit;
        break;
      case LotSource.Card:
        cardRailUntil = lot.CreatedAt + settings.CardRailWindow;
        var wholeReason = WholePieceReason(settings, lot, input.PriorCardLegFailed, now);
        // the part of this piece its card intent still backs
        var covered = Math.Min(available, room);
        if (!input.Verified)
        {
          // the funding is not proven: the card rail (where the gateway itself
          // enforces the room) may use what is known, nothing becomes PayNow
          card = wholeReason == null ? covered : 0m;
          blocked = available - card;
          blockedReason = blocked > 0 ? PieceReason.FundingUnverified : null;
        }
        else if (wholeReason != null)
        {
          payNow = covered;
          payNowReason = payNow > 0 ? wholeReason : null;
          blocked = available - covered;
          blockedReason = blocked > 0 ? PieceReason.FundingReversed : null;
        }
        else
        {
          card = covered;
          blocked = available - covered;
          blockedReason = blocked > 0 ? PieceReason.FundingReversed : null;
        }
        break;
      case LotSource.Unknown when UnknownSourceIsPayNow(lot.CreatedAt, settings.CardRailWindow, now):
        payNow = available;
        payNowReason = PieceReason.UnknownSource;
        break;
      default: // Unknown younger than the card window, and anything a future source adds: not cash until classified
        blocked = available;
        blockedReason = available > 0 ? PieceReason.UnknownSource : null;
        break;
    }

    if (settings.PayNowMode == PayNowMode.Disabled && payNow > 0)
    {
      blocked += payNow;
      blockedReason ??= PieceReason.PayNowDisabled;
      payNow = 0m;
      payNowReason = null;
    }

    return new WithdrawablePiece
    {
      LotId = lot.Id,
      Source = lot.Source,
      CreatedAt = lot.CreatedAt,
      Original = lot.Original,
      Available = available,
      CardAmount = card,
      PayNowAmount = payNow,
      BlockedAmount = blocked,
      PayNowReason = payNowReason,
      BlockedReason = blockedReason,
      Card = lot.Source == LotSource.Card ? input.Card ?? new PieceCard(null, null) : null,
      CardSourceKey = lot.Source == LotSource.Card ? input.CardSourceKey : null,
      CardRailUntil = cardRailUntil,
      Verified = input.Verified,
      PaymentId = lot.Source == LotSource.Card ? lot.PaymentId : null,
    };
  }

  // round DOWN to whole cents
  public static decimal Cents(decimal amount) => Math.Floor(amount * 100m) / 100m;

  // no wallet can hold this much (Wallets are Precision(16, 8)): bounds the sums
  public const decimal MaxPick = 99_999_999.99m;

  // ----------------------------------------------------------------- picks

  // amount_invalid (400): no picks, a pick <= 0, more than 2 decimals, or the
  // same lot twice. Returns the picks ordered by lot id.
  public static Result<ImmutableArray<QuotePick>> NormalisePicks(IEnumerable<QuotePick>? picks)
  {
    var list = picks?.ToArray() ?? [];
    if (list.Length == 0)
      return Problem<ImmutableArray<QuotePick>>(PiecesProblem.AmountInvalid, 400, "At least one pick is required.");
    foreach (var p in list)
      if (p.Amount <= 0m || decimal.Round(p.Amount, 2, MidpointRounding.ToEven) != p.Amount)
        return Problem<ImmutableArray<QuotePick>>(
          PiecesProblem.AmountInvalid,
          400,
          $"Pick amount for piece {p.LotId} must be greater than 0 with at most 2 decimal places."
        );
    var huge = list.FirstOrDefault(p => p.Amount > MaxPick);
    if (huge != null)
      return Problem<ImmutableArray<QuotePick>>(
        PiecesProblem.AmountExceedsAvailable,
        400,
        $"Pick {huge.Amount} exceeds the {huge.LotId} piece's available money."
      );
    var dup = list.GroupBy(p => p.LotId).FirstOrDefault(g => g.Count() > 1);
    if (dup != null)
      return Problem<ImmutableArray<QuotePick>>(
        PiecesProblem.AmountInvalid,
        400,
        $"Piece {dup.Key} is picked more than once."
      );
    return list.OrderBy(p => p.LotId).ToImmutableArray();
  }

  // The amount the withdrawal fee is computed on: the picks are the gross
  public static decimal TotalGross(IEnumerable<QuotePick> picks) => picks.Sum(p => p.Amount);

  // ----------------------------------------------------------------- quote

  // Within one pick the card part is used first, then the PayNow part.
  //   piece_not_found          (404) a pick's lot is not one of the user's pieces
  //   amount_exceeds_available (400) pick > the piece's available money
  //   piece_not_withdrawable   (400) the pick reaches a blocked part
  //
  // Fee (contract "Fee"): input.Fee is allocated off the PayNow leg first, the
  // remainder off card legs newest piece first (createdAt desc, then lot id).
  // A leg whose net becomes 0 is absorbedByFee and is never executed.
  public static Result<WithdrawalQuote> Quote(QuoteInput input)
  {
    var normalised = NormalisePicks(input.Picks);
    if (normalised.IsFailure())
      return normalised.FailureOrDefault()!;
    var picks = normalised.Get();
    var totalGross = TotalGross(picks);
    if (input.Key.Length < 16)
      return new InvalidOperationException("The quote signing key is missing or too short.");
    if (input.Fee < 0m || input.Fee > totalGross)
      return Problem<WithdrawalQuote>(PiecesProblem.AmountInvalid, 400, "The fee cannot be negative or exceed the amount.");

    var byId = input.Pieces.ToDictionary(p => p.LotId);
    var cardLegs = new List<(WithdrawablePiece Piece, decimal Gross)>();
    var payNowParts = new List<(WithdrawablePiece Piece, decimal Amount)>();
    foreach (var pick in picks)
    {
      if (!byId.TryGetValue(pick.LotId, out var piece))
        return Problem<WithdrawalQuote>(PiecesProblem.PieceNotFound, 404, $"Piece {pick.LotId} was not found.");
      if (pick.Amount > piece.Available)
        return Problem<WithdrawalQuote>(
          PiecesProblem.AmountExceedsAvailable,
          400,
          $"Pick {pick.Amount} exceeds the {piece.Available} available on piece {pick.LotId}."
        );
      // a single-source pick names its rail and never spills into the other one
      if (pick.Rail == PickRail.Card && pick.Amount > piece.CardAmount
        || pick.Rail == PickRail.PayNow && pick.Amount > piece.PayNowAmount)
        return Problem<WithdrawalQuote>(
          PiecesProblem.AmountExceedsAvailable,
          400,
          $"Pick {pick.Amount} exceeds the {pick.Rail} part of piece {pick.LotId}."
        );
      var card = pick.Rail switch { PickRail.Card => pick.Amount, PickRail.PayNow => 0m, _ => Math.Min(pick.Amount, piece.CardAmount) };
      var payNow = pick.Amount - card;
      if (payNow > piece.PayNowAmount)
        return Problem<WithdrawalQuote>(
          PiecesProblem.PieceNotWithdrawable,
          400,
          $"Piece {pick.LotId} cannot pay out {pick.Amount}: the rest is blocked ({piece.BlockedReason ?? PieceReason.Promo})."
        );
      if (card > 0m)
        cardLegs.Add((piece, card));
      if (payNow > 0m)
        payNowParts.Add((piece, payNow));
    }

    // fee: PayNow leg first, then card legs newest piece first
    var remaining = input.Fee;
    var payNowGross = payNowParts.Sum(x => x.Amount);
    var payNowFee = Math.Min(remaining, payNowGross);
    remaining -= payNowFee;
    var cardFee = new Dictionary<Guid, decimal>();
    foreach (var (piece, gross) in cardLegs.OrderByDescending(x => x.Piece.CreatedAt).ThenBy(x => x.Piece.LotId))
    {
      var f = Math.Min(remaining, gross);
      cardFee[piece.LotId] = f;
      remaining -= f;
    }

    var legs = cardLegs
      .OrderBy(x => x.Piece.CreatedAt)
      .ThenBy(x => x.Piece.LotId)
      .Select(x => new QuoteCardLeg
      {
        LotId = x.Piece.LotId,
        Card = x.Piece.Card ?? new PieceCard(null, null),
        PieceCreatedAt = x.Piece.CreatedAt,
        Gross = x.Gross,
        Fee = cardFee[x.Piece.LotId],
        Net = x.Gross - cardFee[x.Piece.LotId],
        AbsorbedByFee = x.Gross - cardFee[x.Piece.LotId] == 0m,
        Verified = x.Piece.Verified,
        Via = x.Piece.Via,
        RefundUntil = x.Piece.CardRailUntil,
        PaymentId = x.Piece.PaymentId,
      })
      .ToImmutableArray();

    QuotePayNowLeg? payNowLeg = payNowParts.Count == 0
      ? null
      : new QuotePayNowLeg
      {
        Gross = payNowGross,
        Fee = payNowFee,
        Net = payNowGross - payNowFee,
        AbsorbedByFee = payNowGross - payNowFee == 0m,
        Parts = payNowParts
          .OrderBy(x => x.Piece.CreatedAt)
          .ThenBy(x => x.Piece.LotId)
          .Select(x => new QuotePayNowPart(x.Piece.LotId, x.Amount, x.Piece.PayNowReason ?? PieceReason.UnknownSource))
          .ToImmutableArray(),
        Verified = payNowParts.All(x => x.Piece.Verified),
      };

    if (totalGross - legs.Sum(l => l.Fee) - (payNowLeg?.Fee ?? 0m) <= 0m)
      return Problem<WithdrawalQuote>(
        PiecesProblem.AmountBelowFee,
        400,
        $"The fee of {input.Fee} leaves nothing of {totalGross}."
      );

    var issuedAt = Truncate(input.IssuedAt);
    var verified = legs.All(l => l.Verified) && (payNowLeg?.Verified ?? true);
    var totalFee = legs.Sum(l => l.Fee) + (payNowLeg?.Fee ?? 0m);
    var quote = new WithdrawalQuote
    {
      QuoteHash = string.Empty,
      IssuedAt = issuedAt,
      ExpiresAt = issuedAt + QuoteToken.Lifetime,
      SyncedAt = input.SyncedAt,
      Verified = verified,
      FeeSpec = input.FeeSpec,
      CardLegs = legs,
      PayNowLeg = payNowLeg,
      TotalGross = totalGross,
      TotalFee = totalFee,
      TotalNet = totalGross - totalFee,
      NeedsPayNowDetails = payNowLeg is { AbsorbedByFee: false },
      Source = input.Source,
    };
    var pickedPieces = picks.Select(p => byId[p.LotId]).ToArray();
    var hash = Hash(input.Key, input.UserId, picks, pickedPieces, quote, input.Source);
    return quote with { QuoteHash = QuoteToken.Encode(issuedAt, hash) };
  }

  // Z6: is `token` (the quoteHash the customer sends back) still the quote the
  // CURRENT state produces? `input` is a fresh quote request for the same picks
  // (its IssuedAt is ignored: the token's own issue time is used, so the hash
  // is comparable). Valid / Malformed / Expired / Changed.
  //
  // `fresh`: the quote to answer with. For Valid it is the same quote. For
  // Changed (and Expired) it is the quote the CURRENT state produces, issued NOW
  // (never with the old token's time, so its life is a full ten minutes and no
  // longer); null when the picks cannot be quoted at all or the token is malformed.
  public static QuoteTokenCheck Check(string? token, QuoteInput input, DateTime now, out WithdrawalQuote? fresh)
  {
    fresh = null;
    if (!QuoteToken.TryParse(token, out var issuedAt, out _))
      return QuoteTokenCheck.Malformed;
    var replacement = Quote(input with { IssuedAt = now });
    if (replacement.IsSuccess())
      fresh = replacement.Get();
    if (!QuoteToken.IsFresh(issuedAt, now))
      return QuoteTokenCheck.Expired;
    var q = Quote(input with { IssuedAt = issuedAt });
    if (q.IsFailure())
      return QuoteTokenCheck.Changed;
    if (string.Equals(q.Get().QuoteHash, Truncated(token), StringComparison.Ordinal))
    {
      fresh = q.Get();
      return QuoteTokenCheck.Valid;
    }
    return QuoteTokenCheck.Changed;
  }

  private static string? Truncated(string? token) => token?.Trim();

  // ------------------------------------------------------------------ hash

  // HMAC-SHA-256 (server key) over a canonical, culture-free text form of: the user, the issue
  // time, the normalised picks (by lot id), each picked piece's available /
  // rails / reasons / verified flag, every computed leg and the totals, and the
  // fee spec. NOT in it: syncedAt (a re-sync of identical data must not change
  // the quote) and the response's rounding.
  private static string Hash(
    byte[] key,
    string userId,
    ImmutableArray<QuotePick> picks,
    IEnumerable<WithdrawablePiece> pieces,
    WithdrawalQuote q,
    WithdrawalSource? source = null
  )
  {
    var sb = new StringBuilder();
    void Line(params object?[] parts) =>
      sb.Append(string.Join('|', parts.Select(Canon))).Append('\n');

    Line("wq1", userId, QuoteToken.UnixSeconds(q.IssuedAt));
    Line("fee", q.FeeSpec.Percentage, q.FeeSpec.FlatAmount, q.FeeSpec.Cap);
    // v1 (rail-less) picks hash exactly as before; single-source quotes add the
    // source, each pick's rail and each picked piece's card source key
    if (source != null)
      Line("source", source.Key, source.Kind, source.Card?.Brand, source.Card?.Last4);
    foreach (var p in picks)
      if (p.Rail == null) Line("pick", p.LotId, p.Amount);
      else Line("pick", p.LotId, p.Amount, p.Rail);
    if (source != null)
      foreach (var p in pieces.OrderBy(p => p.LotId))
        Line("piecesource", p.LotId, p.CardSourceKey);
    foreach (var p in pieces.OrderBy(p => p.LotId))
      Line("piece", p.LotId, p.Source, p.CreatedAt, p.Original, p.Available, p.CardAmount, p.PayNowAmount, p.BlockedAmount,
        p.PayNowReason, p.BlockedReason, p.Card?.Brand, p.Card?.Last4, p.CardRailUntil, p.Verified);
    foreach (var l in q.CardLegs)
      Line("cardleg", l.LotId, l.Card.Brand, l.Card.Last4, l.PieceCreatedAt, l.Gross, l.Fee, l.Net, l.AbsorbedByFee, l.Verified);
    if (q.PayNowLeg is { } n)
    {
      Line("paynowleg", n.Gross, n.Fee, n.Net, n.AbsorbedByFee, n.Verified);
      foreach (var part in n.Parts)
        Line("part", part.LotId, part.Amount, part.Reason);
    }
    Line("total", q.TotalGross, q.TotalFee, q.TotalNet, q.NeedsPayNowDetails);

    return Base64UrlOf(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(sb.ToString())));
  }

  private static string Canon(object? v) =>
    v switch
    {
      null => "~",
      decimal d => d.ToString("0.########", CultureInfo.InvariantCulture),
      DateTime t => DateTime.SpecifyKind(t, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture),
      bool b => b ? "1" : "0",
      Guid g => g.ToString("D"),
      IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
      _ => v.ToString() ?? "~",
    };

  private static string Base64UrlOf(byte[] bytes) =>
    Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

  private static DateTime Truncate(DateTime t) =>
    DateTime.SpecifyKind(new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);

  private static Result<T> Problem<T>(string code, int status, string message) =>
    new WithdrawalPiecesException(code, status, message);
}
