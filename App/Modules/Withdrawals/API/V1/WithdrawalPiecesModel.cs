using Domain;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using FeeSpecRes = App.Modules.Fees.API.V1.FeeSpecRes;

namespace App.Modules.Withdrawals.API.V1;

// Wire shapes of GET /Withdrawal/pieces and POST /Withdrawal/quote, exactly
// docs/withdrawal-pieces-api.md: camelCase, money rounded half-even to 2dp,
// timestamps UTC at whole seconds.

// Same wire shape as the Fees module's FeeSpecRes; reuse it so Swagger has one "FeeSpecRes" schema
// (two records with the same name made /swagger/v1/swagger.json fail with a schemaId clash).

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

  // v1 only: rejected with use_sources (contract v2.0)
  public List<QuotePickReq>? Picks { get; init; }

  // contract v2.0: one source and an amount; the server allocates the pieces
  public string? Source { get; init; }
  public decimal? Amount { get; init; }
}

// contract v2.0: source echo on quotes and withdrawals
// via (additive): the phone wallet a wallet:<method>:<brand> source groups ("googlepay" / "applepay"), else null
public record WithdrawalSourceRes(string Key, string Kind, PieceCardRes? Card, string? Via = null);

public record WithdrawalSourceRowRes(
  string Key,
  string Kind,
  PieceCardRes? Card,
  decimal Available,
  bool Verified,
  DateTime? AvailableUntil,
  IReadOnlyList<string>? Reasons,
  // card sources only (null for PayNow): earliest / latest top-up among the pieces still holding money
  DateTime? FirstTopUpAt = null,
  DateTime? LastTopUpAt = null,
  // card sources only (additive): the phone wallet the source groups ("googlepay" / "applepay"; null
  // for a plain card), how many top-ups hold its money, and where money goes after availableUntil
  string? Via = null,
  int? TopUpCount = null,
  string? AfterAvailableUntil = null
);

public record WithdrawalSourcesRes(
  DateTime SyncedAt,
  bool Verified,
  FeeSpecRes FeeSpec,
  IReadOnlyList<WithdrawalSourceRowRes> Sources,
  // Withdrawal:MinWithdrawalAmount (SGD): the smallest withdrawal request the server accepts
  decimal? MinWithdrawalAmount = null,
  // additive: "Back to card", every card source together (key "card", card brand/last4 null).
  // Quote / create with source "card" split the amount over the card pieces oldest first (one
  // refund per payment, each to its own payment). Absent on servers without it.
  WithdrawalSourceRowRes? AllCards = null
);

public record QuoteCardLegRes(
  Guid LotId,
  PieceCardRes Card,
  DateTime PieceCreatedAt,
  decimal Gross,
  decimal Fee,
  decimal Net,
  bool AbsorbedByFee,
  bool Verified,
  // additive, display only: the phone wallet the payment was made with ("googlepay" / "applepay",
  // card.last4 is then null: it would be a device token's), the last instant this payment can
  // still be refunded to its card, and a short reference of the payment this leg refunds
  string? Via = null,
  DateTime? RefundUntil = null,
  string? PaymentRef = null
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
  bool NeedsPayNowDetails,
  WithdrawalSourceRes? Source = null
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

  public static string ToRes(this WithdrawalSourceKind kind) => kind == WithdrawalSourceKind.Card ? "card" : "paynow";

  public static WithdrawalSourceRes? ToRes(this WithdrawalSource? s) =>
    s == null ? null : new(s.Key, s.Kind.ToRes(), s.Kind == WithdrawalSourceKind.Card ? (s.Card ?? new PieceCard(null, null)).ToRes() : null,
      s.Kind == WithdrawalSourceKind.Card ? WithdrawalSources.WalletVia(s.Key) : null);

  public static WithdrawalSourcesRes ToRes(this WithdrawalSourcesView v) =>
    new(
      Utc(v.SyncedAt),
      v.Verified,
      v.FeeSpec.ToRes(),
      v.Sources.Select(r => new WithdrawalSourceRowRes(
        r.Key,
        r.Kind.ToRes(),
        r.Kind == WithdrawalSourceKind.Card ? (r.Card ?? new PieceCard(null, null)).ToRes() : null,
        Money(r.Available),
        r.Verified,
        r.Kind == WithdrawalSourceKind.Card ? Utc(r.AvailableUntil) : null,
        r.Kind == WithdrawalSourceKind.PayNow ? r.Reasons : null,
        r.Kind == WithdrawalSourceKind.Card ? Utc(r.FirstTopUpAt) : null,
        r.Kind == WithdrawalSourceKind.Card ? Utc(r.LastTopUpAt) : null,
        r.Kind == WithdrawalSourceKind.Card ? r.Via : null,
        r.Kind == WithdrawalSourceKind.Card ? r.TopUpCount : null,
        r.Kind == WithdrawalSourceKind.Card ? r.AfterAvailableUntil : null
      )).ToArray(),
      AllCards: v.AllCards is { } all ? all.ToRowRes() : null
    );

  private static WithdrawalSourceRowRes ToRowRes(this WithdrawalSourceRow r) =>
    new(r.Key, r.Kind.ToRes(), (r.Card ?? new PieceCard(null, null)).ToRes(), Money(r.Available), r.Verified, Utc(r.AvailableUntil), null,
      Utc(r.FirstTopUpAt), Utc(r.LastTopUpAt), r.Via, r.TopUpCount, r.AfterAvailableUntil);

  // short display reference of a payment (first 8 hex digits of its id); never the gateway intent id
  public static string? PaymentRef(Guid? paymentId) => paymentId is Guid id ? id.ToString("N")[..8].ToUpperInvariant() : null;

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
          new(l.Card.Brand, l.Via == null ? l.Card.Last4 : null),
          Utc(l.PieceCreatedAt),
          Money(l.Gross),
          Money(l.Fee),
          Money(l.Net),
          l.AbsorbedByFee,
          l.Verified,
          l.Via,
          Utc(l.RefundUntil),
          PaymentRef(l.PaymentId)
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
      q.NeedsPayNowDetails,
      q.Source.ToRes()
    );
}
