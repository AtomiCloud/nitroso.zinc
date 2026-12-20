using System.Collections.Immutable;
using Domain.Wallet.Lots;

namespace Domain.Withdrawal.Pieces;

// Problem codes of the withdrawal-by-pieces contract
// (docs/withdrawal-pieces-api.md, "Problem codes") that Z5 can raise
public static class PiecesProblem
{
  public const string NotEnabled = "pieces_not_enabled"; // 400: WalletPiecesEnabled is false
  public const string PieceNotFound = "piece_not_found"; // 404
  public const string PieceNotWithdrawable = "piece_not_withdrawable"; // 400
  public const string AmountInvalid = "amount_invalid"; // 400
  public const string AmountExceedsAvailable = "amount_exceeds_available"; // 400

  // 400: below the minimum withdrawal (Withdrawal:MinWithdrawalAmount, default 1.00). A tiny
  // withdrawal costs a gateway call and rounds a percentage fee to 0, so splitting is capped here
  public const string AmountBelowMinimum = "amount_below_minimum";

  // 400: the fee eats the whole withdrawal (totalNet <= 0): such a withdrawal is never created
  public const string AmountBelowFee = "amount_below_fee";

  // 409: the wallet's pieces are broken or missing (not backfilled): nothing
  // can be offered safely until an admin repairs them
  public const string PiecesUnavailable = "pieces_unavailable";

  // contract v2.0 (single-source withdrawals)
  public const string SourceNotFound = "source_not_found"; // 400: no such source with money in it
  public const string UseSources = "use_sources"; // 400: a picks body for a new withdrawal
  public const string NotSupportedForSingleSource = "not_supported_for_single_source"; // 400
}

// Why a part is not on the card rail / is blocked (contract: payNowReason, blockedReason)
public static class PieceReason
{
  public const string PayNowDeposit = "paynow_deposit";
  public const string AdminCredit = "admin_credit";
  public const string UnknownSource = "unknown_source";
  public const string TooOld = "too_old";
  public const string NoRefundRoom = "no_refund_room";
  public const string CardRefundFailed = "card_refund_failed";
  public const string CardRefundDisabled = "card_refund_disabled";
  public const string Promo = "promo";
  public const string PayNowDisabled = "paynow_disabled";

  // the rail a card part moves to once its card refund window closes (sources: afterAvailableUntil)
  public const string PayNowRail = "paynow";

  // Funding eligibility (blocked reasons). Card money only ever leaves by PayNow
  // when the card intent behind it is PROVEN to still hold it.
  //   funding_unverified  the gateway fact that would prove the card funding is
  //                       missing or not fresh (or no gateway payment backs the lot)
  //   funding_reversed    fresh gateway figures show the card money was refunded,
  //                       reversed or never captured outside zinc's books
  //   funding_frozen      a refund / dispute zinc did not make was recorded on the
  //                       wallet's funding: nothing leaves until an admin resolves it
  public const string FundingUnverified = "funding_unverified";
  public const string FundingReversed = "funding_reversed";
  public const string FundingFrozen = "funding_frozen";

  // (approve) a card-funded PayNow slice whose card rail is open again: re-quote
  public const string CardRailAvailable = "card_rail_available";
}

public record PieceCard(string? Brand, string? Last4);

// Rail policy knobs (config + admin withdrawal settings), already resolved
public record PieceSettings
{
  public bool CardRefundEnabled { get; init; } = true;

  // Disabled blocks every PayNow-rail part; Enabled and FallbackOnly behave alike
  public PayNowMode PayNowMode { get; init; } = PayNowMode.Enabled;

  // the card networks' refund window (days), and the margin kept before it
  public int CardRefundMaxAgeDays { get; init; } = 180;
  public int CardRefundSafetyDays { get; init; } = 3;

  // a card piece is on the card rail only while it is younger than this
  public TimeSpan CardRailWindow => TimeSpan.FromDays(this.CardRefundMaxAgeDays - this.CardRefundSafetyDays);
}

// Everything the pure rail rules need about ONE piece
public record PieceInput
{
  public required WalletLot Lot { get; init; }

  // brand / last4 of the card behind a Card piece
  public PieceCard? Card { get; init; }

  // what is still refundable on THIS piece's payment intent (never pooled
  // across intents); only read for Card pieces
  public decimal RefundRoom { get; init; }

  // a card refund on this intent has definitively failed before
  public bool PriorCardLegFailed { get; init; }

  // the single-source key of the card behind a Card piece (WithdrawalSources.CardKey);
  // null when no gateway payment backs it
  public string? CardSourceKey { get; init; }

  // the refund room was read fresh from the gateway (always true for pieces
  // that need no gateway read)
  public bool Verified { get; init; } = true;

  // non-null: the whole piece is blocked with this reason, whatever its source
  // (funding_frozen: the wallet has an unresolved refund / dispute zinc did not
  // make; funding_unverified: a card lot no gateway payment backs)
  public string? Block { get; init; }
}

// One piece as the customer sees it: its available money split by rail.
// CardAmount + PayNowAmount + BlockedAmount == Available (full precision).
public record WithdrawablePiece
{
  public required Guid LotId { get; init; }
  public required LotSource Source { get; init; }
  public required DateTime CreatedAt { get; init; }
  public required decimal Original { get; init; }
  public required decimal Available { get; init; }
  public required decimal CardAmount { get; init; }
  public required decimal PayNowAmount { get; init; }
  public required decimal BlockedAmount { get; init; }
  public string? PayNowReason { get; init; }
  public string? BlockedReason { get; init; }
  public PieceCard? Card { get; init; }

  // the card source the CARD part belongs to (contract v2.0); null unless a Card piece
  public string? CardSourceKey { get; init; }

  // after this instant the card part turns PayNow; null unless a Card piece
  public DateTime? CardRailUntil { get; init; }
  public required bool Verified { get; init; }

  // the funding payment behind a Card piece (lot.PaymentId); display only, null otherwise
  public Guid? PaymentId { get; init; }

  // the phone wallet ("googlepay" / "applepay") a Card piece was paid with, from its card source
  // key; null for a plain card and any other piece
  public string? Via => this.CardSourceKey == null ? null : WithdrawalSources.WalletVia(this.CardSourceKey);
}

// Which rail of the piece a pick draws on. null (v1 picks): the card part first,
// then the PayNow part. Single-source picks always name their rail.
public enum PickRail { Card = 0, PayNow = 1 }

public record QuotePick(Guid LotId, decimal Amount, PickRail? Rail = null);

// Input of WithdrawalQuoter.Quote. Pure: the fee is computed by the caller
// (FeeCalculator.Compute(FeeType.Withdrawal, WithdrawalQuoter.TotalGross(picks)))
public record QuoteInput
{
  public required string UserId { get; init; }

  // ALL the user's pieces (including available = 0 ones)
  public required IReadOnlyList<WithdrawablePiece> Pieces { get; init; }
  public required IReadOnlyList<QuotePick> Picks { get; init; }
  public required FeeSpec FeeSpec { get; init; }

  // FeeCalculator.Compute(FeeType.Withdrawal, TotalGross(Picks))
  public required decimal Fee { get; init; }
  public required DateTime SyncedAt { get; init; }
  public required DateTime IssuedAt { get; init; }

  // server secret the quoteHash is signed with (HMAC-SHA-256, >= 16 bytes):
  // without it nobody can mint a token, so a client cannot re-date an expired
  // quote or forge one. Derived from the app's encryption secret, so every
  // replica signs and verifies alike.
  public required byte[] Key { get; init; }

  // single-source quote (contract v2.0): the source the picks were allocated from
  public WithdrawalSource? Source { get; init; }
}

public record QuoteCardLeg
{
  public required Guid LotId { get; init; }
  public required PieceCard Card { get; init; }
  public required DateTime PieceCreatedAt { get; init; }
  public required decimal Gross { get; init; }
  public required decimal Fee { get; init; }
  public required decimal Net { get; init; }

  // net is 0: the leg is never executed
  public required bool AbsorbedByFee { get; init; }
  public required bool Verified { get; init; }

  // display only (not in the quote hash): the phone wallet the piece was paid with (null for a
  // plain card), the last instant its card refund window is open, and the funding payment the
  // leg refunds (each card leg refunds ONLY this payment's own intent)
  public string? Via { get; init; }
  public DateTime? RefundUntil { get; init; }
  public Guid? PaymentId { get; init; }
}

public record QuotePayNowPart(Guid LotId, decimal Amount, string Reason);

public record QuotePayNowLeg
{
  public required decimal Gross { get; init; }
  public required decimal Fee { get; init; }
  public required decimal Net { get; init; }
  public required bool AbsorbedByFee { get; init; }
  public required ImmutableArray<QuotePayNowPart> Parts { get; init; }
  public required bool Verified { get; init; }
}

public record WithdrawalQuote
{
  // opaque token: see QuoteToken. Carries the issue time and the hash.
  public required string QuoteHash { get; init; }
  public required DateTime IssuedAt { get; init; }
  public required DateTime ExpiresAt { get; init; }
  public required DateTime SyncedAt { get; init; }
  public required bool Verified { get; init; }
  public required FeeSpec FeeSpec { get; init; }
  public required ImmutableArray<QuoteCardLeg> CardLegs { get; init; }
  public QuotePayNowLeg? PayNowLeg { get; init; }
  public required decimal TotalGross { get; init; }
  public required decimal TotalFee { get; init; }
  public required decimal TotalNet { get; init; }

  // a PayNow leg exists and is not absorbed by the fee
  public required bool NeedsPayNowDetails { get; init; }

  // single-source quote: echoed source (contract v2.0); null for v1 picks
  public WithdrawalSource? Source { get; init; }
}

public record PieceTotals(decimal Available, decimal Card, decimal PayNow, decimal Blocked);

// GET /Withdrawal/pieces
public record PiecesView
{
  public required DateTime SyncedAt { get; init; }
  public required bool Verified { get; init; }
  public required FeeSpec FeeSpec { get; init; }
  public required PieceTotals Totals { get; init; }

  // available > 0 only, createdAt ascending
  public required IReadOnlyList<WithdrawablePiece> Pieces { get; init; }
}
