using Domain;
using Domain.Withdrawal.Pieces;

namespace App.Modules.Withdrawals.API.V1;

// Wire shapes of GET /Withdrawal/pieces and POST /Withdrawal/quote, exactly
// docs/withdrawal-pieces-api.md: camelCase, money rounded half-even to 2dp,
// timestamps UTC at whole seconds.

public record FeeSpecRes(decimal Percentage, decimal FlatAmount, decimal? Cap);

public record PieceCardRes(string? Brand, string? Last4);

public record PieceTotalsRes(decimal Available, decimal Card, decimal PayNow, decimal Blocked);

public record WithdrawablePieceRes(
  Guid Id,
  string Source,
  DateTime CreatedAt,
  decimal Original,
  decimal Available,
  decimal CardAmount,
  decimal PayNowAmount,
  decimal BlockedAmount,
  string? PayNowReason,
  string? BlockedReason,
  PieceCardRes? Card,
  DateTime? CardRailUntil,
  bool Verified
);

public record WithdrawablePiecesRes(
  DateTime SyncedAt,
  bool Verified,
  FeeSpecRes FeeSpec,
  PieceTotalsRes Totals,
  IReadOnlyList<WithdrawablePieceRes> Pieces
);

public record QuotePickReq(Guid LotId, decimal Amount);

public record WithdrawalQuoteReq
{
  // null = the caller; staff may name a user
  public string? UserId { get; init; }

  public List<QuotePickReq>? Picks { get; init; }
}

public record QuoteCardLegRes(
  Guid LotId,
  PieceCardRes Card,
  DateTime PieceCreatedAt,
  decimal Gross,
  decimal Fee,
  decimal Net,
  bool AbsorbedByFee,
  bool Verified
);

public record QuotePayNowPartRes(Guid LotId, decimal Amount, string Reason);

public record QuotePayNowLegRes(
  decimal Gross,
  decimal Fee,
  decimal Net,
  bool AbsorbedByFee,
  IReadOnlyList<QuotePayNowPartRes> Parts
);

public record WithdrawalQuoteRes(
  string QuoteHash,
  DateTime ExpiresAt,
  DateTime SyncedAt,
  bool Verified,
  FeeSpecRes FeeSpec,
  IReadOnlyList<QuoteCardLegRes> CardLegs,
  QuotePayNowLegRes? PayNowLeg,
  decimal TotalGross,
  decimal TotalFee,
  decimal TotalNet,
  bool NeedsPayNowDetails
);

public static class WithdrawalPiecesMapper
{
  public static decimal Money(decimal d) => decimal.Round(d, 2, MidpointRounding.ToEven);

  private static DateTime Utc(DateTime t) =>
    DateTime.SpecifyKind(new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);

  private static DateTime? Utc(DateTime? t) => t == null ? null : Utc(t.Value);

  public static FeeSpecRes ToRes(this FeeSpec s) =>
    new(s.Percentage, s.FlatAmount, s.Cap);

  private static PieceCardRes? ToRes(this PieceCard? c) => c == null ? null : new(c.Brand, c.Last4);

  public static IEnumerable<QuotePick> ToPicks(this WithdrawalQuoteReq req) =>
    (req.Picks ?? []).Select(p => new QuotePick(p.LotId, p.Amount));

  public static WithdrawablePieceRes ToRes(this WithdrawablePiece p) =>
    new(
      p.LotId,
      p.Source.ToString(),
      Utc(p.CreatedAt),
      Money(p.Original),
      Money(p.Available),
      Money(p.CardAmount),
      Money(p.PayNowAmount),
      Money(p.BlockedAmount),
      p.PayNowAmount > 0 ? p.PayNowReason : null,
      p.BlockedAmount > 0 ? p.BlockedReason : null,
      p.Card.ToRes(),
      Utc(p.CardRailUntil),
      p.Verified
    );

  public static WithdrawablePiecesRes ToRes(this PiecesView v) =>
    new(
      Utc(v.SyncedAt),
      v.Verified,
      v.FeeSpec.ToRes(),
      new(Money(v.Totals.Available), Money(v.Totals.Card), Money(v.Totals.PayNow), Money(v.Totals.Blocked)),
      v.Pieces.Select(p => p.ToRes()).ToArray()
    );

  public static WithdrawalQuoteRes ToRes(this WithdrawalQuote q) =>
    new(
      q.QuoteHash,
      Utc(q.ExpiresAt),
      Utc(q.SyncedAt),
      q.Verified,
      q.FeeSpec.ToRes(),
      q.CardLegs
        .Select(l => new QuoteCardLegRes(
          l.LotId,
          new(l.Card.Brand, l.Card.Last4),
          Utc(l.PieceCreatedAt),
          Money(l.Gross),
          Money(l.Fee),
          Money(l.Net),
          l.AbsorbedByFee,
          l.Verified
        ))
        .ToArray(),
      q.PayNowLeg == null
        ? null
        : new QuotePayNowLegRes(
          Money(q.PayNowLeg.Gross),
          Money(q.PayNowLeg.Fee),
          Money(q.PayNowLeg.Net),
          q.PayNowLeg.AbsorbedByFee,
          q.PayNowLeg.Parts.Select(x => new QuotePayNowPartRes(x.LotId, Money(x.Amount), x.Reason)).ToArray()
        ),
      Money(q.TotalGross),
      Money(q.TotalFee),
      Money(q.TotalNet),
      q.NeedsPayNowDetails
    );
}
