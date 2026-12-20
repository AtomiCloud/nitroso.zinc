using System.Collections.Immutable;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Wallet.Lots;

namespace Domain.Withdrawal.Pieces;

// Orchestrates the pure WithdrawalQuoter: loads the user's pieces, runs the
// per-user Airwallex sync for the payments behind the Card pieces, derives the
// per-intent refund room, reads the withdrawal settings and the fee, and
// answers the pieces view / the quote. Read-only: it moves no money and
// writes nothing.
public class WithdrawalPiecesService(
  IWithdrawalPiecesRepository piecesRepo,
  IWithdrawalPiecesSync sync,
  IWithdrawalSettingsRepository settingsRepo,
  IFeeCalculator feeCalculator,
  IWithdrawalPiecesConfig config,
  TimeProvider? clock = null,
  IFundingLossRepository? fundingLoss = null
) : IWithdrawalPiecesService
{
  private const string Airwallex = "Airwallex";

  private TimeProvider Clock => clock ?? TimeProvider.System;

  private record Context(
    ImmutableArray<WithdrawablePiece> Pieces,
    DateTime SyncedAt,
    bool Verified,
    FeeSpec FeeSpec
  );

  public async Task<Result<PiecesView>> Pieces(string userId, bool fresh = false, CancellationToken ct = default)
  {
    var ctx = await this.Build(userId, fresh, ct);
    if (ctx.IsFailure())
      return ctx.FailureOrDefault()!;
    var c = ctx.Get();
    var shown = c.Pieces.Where(p => p.Available > 0m).ToArray();
    return new PiecesView
    {
      SyncedAt = c.SyncedAt,
      Verified = c.Verified,
      FeeSpec = c.FeeSpec,
      Totals = new PieceTotals(
        shown.Sum(p => p.Available),
        shown.Sum(p => p.CardAmount),
        shown.Sum(p => p.PayNowAmount),
        shown.Sum(p => p.BlockedAmount)
      ),
      Pieces = shown,
    };
  }

  public async Task<Result<WithdrawalQuote>> Quote(
    string userId,
    IEnumerable<QuotePick> picks,
    bool fresh = false,
    CancellationToken ct = default
  )
  {
    var input = await this.BuildQuoteInput(userId, picks, fresh, ct);
    if (input.IsFailure())
      return input.FailureOrDefault()!;
    return WithdrawalQuoter.Quote(input.Get());
  }

  public async Task<Result<QuoteInput>> BuildQuoteInput(
    string userId,
    IEnumerable<QuotePick> picks,
    bool fresh = false,
    CancellationToken ct = default,
    bool exhaustive = false
  )
  {
    if (!config.Enabled)
      return NotEnabled<QuoteInput>();
    // shape errors are answered before anything is read
    var normalised = WithdrawalQuoter.NormalisePicks(picks);
    if (normalised.IsFailure())
      return normalised.FailureOrDefault()!;
    var total = WithdrawalQuoter.TotalGross(normalised.Get());

    var ctx = await this.Build(userId, fresh, ct, exhaustive);
    if (ctx.IsFailure())
      return ctx.FailureOrDefault()!;
    var c = ctx.Get();

    // the minimum applies to the withdrawal as a whole (the picks' total), so a withdrawal
    // cannot be sliced under it by spreading it over many tiny picks. The one exception: a
    // total that is EVERYTHING withdrawable in the wallet (a leftover under the minimum can be
    // withdrawn in full, so nobody's money is stranded)
    var everything = c.Pieces.Sum(p => p.CardAmount + p.PayNowAmount);
    var min = WithdrawalSources.CheckAmount(total, config.MinWithdrawalAmount, everything);
    if (min.IsFailure())
      return min.FailureOrDefault()!;

    // ONE read of the fee spec: the spec shown and the fee charged cannot differ
    var fee = c.FeeSpec.Fee(total);

    return new QuoteInput
    {
      UserId = userId,
      Pieces = c.Pieces,
      Picks = normalised.Get(),
      FeeSpec = c.FeeSpec,
      Fee = fee,
      SyncedAt = c.SyncedAt,
      IssuedAt = this.Clock.GetUtcNow().UtcDateTime,
      Key = config.QuoteKey,
    };
  }

  public async Task<Result<WithdrawalSourcesView>> Sources(string userId, bool fresh = false, CancellationToken ct = default)
  {
    var ctx = await this.Build(userId, fresh, ct);
    if (ctx.IsFailure())
      return ctx.FailureOrDefault()!;
    var c = ctx.Get();
    var rows = WithdrawalSources.Rows(c.Pieces);
    return new WithdrawalSourcesView
    {
      SyncedAt = c.SyncedAt,
      Verified = rows.All(r => r.Verified),
      FeeSpec = c.FeeSpec,
      Sources = rows,
      AllCards = WithdrawalSources.AllCardsRow(c.Pieces),
    };
  }

  public async Task<Result<WithdrawalQuote>> QuoteSource(
    string userId,
    string? source,
    decimal amount,
    bool fresh = false,
    CancellationToken ct = default
  )
  {
    var input = await this.BuildSourceQuoteInput(userId, source, amount, fresh, ct);
    if (input.IsFailure())
      return input.FailureOrDefault()!;
    return WithdrawalQuoter.Quote(input.Get());
  }

  public async Task<Result<QuoteInput>> BuildSourceQuoteInput(
    string userId,
    string? source,
    decimal amount,
    bool fresh = false,
    CancellationToken ct = default,
    bool exhaustive = false
  )
  {
    if (!config.Enabled)
      return NotEnabled<QuoteInput>();
    // shape errors are answered before anything is read
    var shape = WithdrawalSources.CheckAmount(amount);
    if (shape.IsFailure())
      return shape.FailureOrDefault()!;
    if (string.IsNullOrWhiteSpace(source))
      return new WithdrawalPiecesException(PiecesProblem.SourceNotFound, 400, "Choose where the money should go.");

    var ctx = await this.Build(userId, fresh, ct, exhaustive);
    if (ctx.IsFailure())
      return ctx.FailureOrDefault()!;
    var c = ctx.Get();
    var allocated = WithdrawalSources.Allocate(c.Pieces, source, amount, config.MinWithdrawalAmount);
    if (allocated.IsFailure())
      return allocated.FailureOrDefault()!;
    var (chosen, picks) = allocated.Get();
    var normalised = WithdrawalQuoter.NormalisePicks(picks);
    if (normalised.IsFailure())
      return normalised.FailureOrDefault()!;

    return new QuoteInput
    {
      UserId = userId,
      Pieces = c.Pieces,
      Picks = normalised.Get(),
      FeeSpec = c.FeeSpec,
      // ONE read of the fee spec, on the withdrawal amount (contract v2.0: per withdrawal)
      Fee = c.FeeSpec.Fee(amount),
      SyncedAt = c.SyncedAt,
      IssuedAt = this.Clock.GetUtcNow().UtcDateTime,
      Key = config.QuoteKey,
      Source = chosen,
    };
  }

  private static Result<T> NotEnabled<T>() =>
    new WithdrawalPiecesException(PiecesProblem.NotEnabled, 400, "Withdrawal by pieces is not enabled.");

  private async Task<Result<Context>> Build(string userId, bool fresh, CancellationToken ct, bool exhaustive = false)
  {
    if (!config.Enabled)
      return NotEnabled<Context>();
    var snapshotR = await piecesRepo.Load(userId, ct);
    if (snapshotR.IsFailure())
      return snapshotR.FailureOrDefault()!;
    var snapshot = snapshotR.Get();

    var settingsR = await settingsRepo.GetCurrent();
    if (settingsR.IsFailure())
      return settingsR.FailureOrDefault()!;
    var wsettings = settingsR.Get()?.Record ?? WithdrawalSettingsRecord.Default;
    var settings = new PieceSettings
    {
      CardRefundEnabled = wsettings.CardRefundEnabled,
      PayNowMode = wsettings.PayNowMode,
      CardRefundMaxAgeDays = config.CardRefundMaxAgeDays,
      CardRefundSafetyDays = config.CardRefundSafetyDays,
    };

    if (snapshot == null)
    {
      var emptySpec = await feeCalculator.Current(FeeType.Withdrawal);
      if (emptySpec.IsFailure())
        return emptySpec.FailureOrDefault()!;
      return new Context([], this.Clock.GetUtcNow().UtcDateTime, true, emptySpec.Get());
    }

    // A wallet with an unresolved refund / dispute zinc did not make is frozen:
    // nothing of it is offered on any rail until an admin resolves the loss
    if (fundingLoss != null)
    {
      var frozenR = await fundingLoss.IsWalletFrozen(snapshot.WalletId, ct);
      if (frozenR.IsFailure())
        return frozenR.FailureOrDefault()!;
      if (frozenR.Get())
      {
        var frozenSpec = await feeCalculator.Current(FeeType.Withdrawal);
        if (frozenSpec.IsFailure())
          return frozenSpec.FailureOrDefault()!;
        var at = this.Clock.GetUtcNow().UtcDateTime;
        var frozen = WithdrawalQuoter.Pieces(
          snapshot.Lots.Select(l => new PieceInput { Lot = l, Block = PieceReason.FundingFrozen }), settings, at);
        return new Context(frozen, at, true, frozenSpec.Get());
      }
    }

    // Only the payments behind Card pieces that still hold usable money are
    // synced and given a refund room
    var cardLots = snapshot
      .Lots.Where(l => l.Source == LotSource.Card && l.Usable > 0m)
      .ToArray();
    var payments = cardLots
      .Select(l => l.PaymentId is Guid id && snapshot.Payments.TryGetValue(id, out var p) ? p : null)
      .Where(p => p is { Gateway: Airwallex })
      .Select(p => p!)
      .DistinctBy(p => p.PaymentId)
      .ToArray();
    var intentIds = payments.Select(p => p.IntentId).Distinct(StringComparer.Ordinal).ToArray();

    var synced = intentIds.Length == 0
      ? new PiecesSyncResult { SyncedAt = this.Clock.GetUtcNow().UtcDateTime, Verified = true, Facts = new Dictionary<string, GatewayIntentFact>() }
      : await sync.Sync(snapshot.WalletId, userId, intentIds, fresh, ct, exhaustive);

    // AFTER the reads: the fee in force and the age rule are judged at the moment
    // the answer is built, not before a slow gateway sync
    var specR = await feeCalculator.Current(FeeType.Withdrawal);
    if (specR.IsFailure())
      return specR.FailureOrDefault()!;
    var now = this.Clock.GetUtcNow().UtcDateTime;

    // The refund room belongs to the gateway INTENT, not to a payment row nor a
    // lot: several lots (or, in bad data, several payment rows) on one intent
    // share ONE budget, the oldest lot first. The budget is what the intent still
    // BACKS: every card piece on it draws on it, whether its covered part then
    // goes to the card or (card rail closed) to PayNow, so the same card money
    // can never be vouched for twice. Money a booking holds on those pieces may
    // still come back to the wallet, so it is set aside first.
    // every payment row on those intents counts, including ones whose own lots
    // are used up: their refund fragments still claim the intent's room
    var rowsByIntent = snapshot
      .Payments.Values.Where(p => p.Gateway == Airwallex && intentIds.Contains(p.IntentId, StringComparer.Ordinal))
      .GroupBy(p => p.IntentId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => (IReadOnlyList<PiecePayment>)g.ToArray(), StringComparer.Ordinal);
    var bookedByIntent = snapshot
      .Lots.Where(l => l.Source == LotSource.Card && l.BookingReserve > 0m)
      .Select(l => (Lot: l, Payment: l.PaymentId is Guid id && snapshot.Payments.TryGetValue(id, out var p) ? p : null))
      .Where(x => x.Payment is { Gateway: Airwallex })
      .GroupBy(x => x.Payment!.IntentId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.Sum(x => x.Lot.BookingReserve), StringComparer.Ordinal);
    var drafts = snapshot
      .Lots.OrderBy(l => l.CreatedAt)
      .ThenBy(l => l.Id)
      .Select(l =>
      {
        if (l.Source != LotSource.Card)
          return new PieceInput { Lot = l };
        PiecePayment? payment = l.PaymentId is Guid id && snapshot.Payments.TryGetValue(id, out var p) ? p : null;
        var card = new PieceCard(payment?.CardBrand, payment?.CardLast4);
        var sourceKey = payment is { Gateway: Airwallex }
          ? WithdrawalSources.CardKey(payment.CardFingerprint, payment.CardBrand, payment.CardLast4, payment.IntentId, payment.Method)
          : null;
        if (l.Usable <= 0m)
          return new PieceInput { Lot = l, Card = card, RefundRoom = 0m, Verified = true, CardSourceKey = sourceKey };
        // A card lot no Airwallex payment backs (the reference is missing): its
        // funding can never be proven, so it is not cash either
        if (payment is not { Gateway: Airwallex })
          return new PieceInput { Lot = l, Card = card, RefundRoom = 0m, Verified = true, CardSourceKey = sourceKey, Block = PieceReason.FundingUnverified };
        var eval = IntentRoom.Evaluate(payment.IntentId, rowsByIntent[payment.IntentId], synced);
        return new PieceInput
        {
          Lot = l,
          Card = card,
          RefundRoom = eval.Room,
          Verified = eval.Verified,
          PriorCardLegFailed = eval.CardRefundFailed,
          CardSourceKey = sourceKey,
          // money left this intent outside zinc (refund / short capture): its pieces are quarantined
          Block = eval.ForeignLoss > 0m ? PieceReason.FundingReversed : null,
        };
      })
      .ToArray();

    // Share each intent's budget: pieces that can still use the card rail draw
    // first (the gateway-enforced rail), then the ones whose card rail is closed;
    // oldest first within each.
    var roomLeft = new Dictionary<string, decimal>(StringComparer.Ordinal);
    var shared = new Dictionary<Guid, decimal>();
    foreach (var d in drafts
      .Where(d => d.Lot.Source == LotSource.Card && d.Lot.Usable > 0m && d.Block == null)
      .OrderBy(d => WithdrawalQuoter.WholePieceReason(settings, d.Lot, d.PriorCardLegFailed, now) == null ? 0 : 1)
      .ThenBy(d => d.Lot.CreatedAt)
      .ThenBy(d => d.Lot.Id))
    {
      var intent = snapshot.Payments[d.Lot.PaymentId!.Value].IntentId;
      if (!roomLeft.TryGetValue(intent, out var left))
        left = Math.Max(0m, d.RefundRoom - bookedByIntent.GetValueOrDefault(intent));
      shared[d.Lot.Id] = left;
      roomLeft[intent] = left - Math.Min(left, WithdrawalQuoter.Cents(d.Lot.Usable));
    }
    var inputs = drafts.Select(d => shared.TryGetValue(d.Lot.Id, out var room) ? d with { RefundRoom = room } : d).ToArray();

    var pieces = WithdrawalQuoter.Pieces(inputs, settings, now);
    var verifiedAll = inputs.All(i => i.Verified);
    return new Context(pieces, synced.SyncedAt, verifiedAll, specR.Get());
  }
}
