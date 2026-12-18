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
  TimeProvider? clock = null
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
    CancellationToken ct = default
  )
  {
    if (!config.Enabled)
      return NotEnabled<QuoteInput>();
    // shape errors are answered before anything is read
    var normalised = WithdrawalQuoter.NormalisePicks(picks);
    if (normalised.IsFailure())
      return normalised.FailureOrDefault()!;

    var ctx = await this.Build(userId, fresh, ct);
    if (ctx.IsFailure())
      return ctx.FailureOrDefault()!;
    var c = ctx.Get();

    // ONE read of the fee spec: the spec shown and the fee charged cannot differ
    var fee = c.FeeSpec.Fee(WithdrawalQuoter.TotalGross(normalised.Get()));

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

  private static Result<T> NotEnabled<T>() =>
    new WithdrawalPiecesException(PiecesProblem.NotEnabled, 400, "Withdrawal by pieces is not enabled.");

  private async Task<Result<Context>> Build(string userId, bool fresh, CancellationToken ct)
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

    var specR = await feeCalculator.Current(FeeType.Withdrawal);
    if (specR.IsFailure())
      return specR.FailureOrDefault()!;

    if (snapshot == null)
      return new Context([], this.Clock.GetUtcNow().UtcDateTime, true, specR.Get());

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
      : await sync.Sync(snapshot.WalletId, userId, intentIds, fresh, ct);

    // AFTER the reads: the age rule is judged at the moment the answer is built
    var now = this.Clock.GetUtcNow().UtcDateTime;

    // The refund room belongs to the gateway INTENT, not to a payment row nor a
    // lot: several lots (or, in bad data, several payment rows) on one intent
    // share ONE budget, the oldest lot first, and only a lot that can really
    // use the card rail draws on it.
    // every payment row on those intents counts, including ones whose own lots
    // are used up: their refund fragments still claim the intent's room
    var books = snapshot
      .Payments.Values.Where(p => p.Gateway == Airwallex && intentIds.Contains(p.IntentId, StringComparer.Ordinal))
      .GroupBy(p => p.IntentId, StringComparer.Ordinal)
      .ToDictionary(
        g => g.Key,
        g => new IntentBook(
          // only rows that really hold the captured money state it: a duplicate
          // row still at REQUIRES_PAYMENT_METHOD (captured 0) says nothing
          g.Where(p => string.Equals(p.Status, "SUCCEEDED", StringComparison.OrdinalIgnoreCase) && p.CapturedAmount > 0m)
            .Select(p => p.CapturedAmount)
            .DefaultIfEmpty(0m)
            .Min(),
          g.SelectMany(p => p.Fragments).DistinctBy(f => f.Id).ToArray()
        ),
        StringComparer.Ordinal
      );
    var roomLeft = new Dictionary<string, decimal>(StringComparer.Ordinal);
    var inputs = snapshot
      .Lots.OrderBy(l => l.CreatedAt)
      .ThenBy(l => l.Id)
      .Select(l =>
      {
        if (l.Source != LotSource.Card)
          return new PieceInput { Lot = l };
        PiecePayment? payment = l.PaymentId is Guid id && snapshot.Payments.TryGetValue(id, out var p) ? p : null;
        var card = new PieceCard(payment?.CardBrand, payment?.CardLast4);
        // No Airwallex payment behind the lot (another gateway, or the reference
        // is missing): the card rail does not exist for it, a fact no sync can
        // change, so it is simply PayNow and nothing is left to verify.
        if (l.Usable <= 0m || payment is not { Gateway: Airwallex })
          return new PieceInput { Lot = l, Card = card, RefundRoom = 0m, Verified = true };
        var book = books[payment.IntentId];
        var (room, verified, gatewayFailed) = Room(payment.IntentId, book, synced);
        var failed = gatewayFailed || book.Fragments.Any(f => f.Status == RefundFragmentStatus.Failed);
        if (!roomLeft.TryGetValue(payment.IntentId, out var left))
          left = room;
        if (WithdrawalQuoter.WholePieceReason(settings, l, failed, now) == null)
          roomLeft[payment.IntentId] = left - Math.Min(left, WithdrawalQuoter.Cents(l.Usable));
        return new PieceInput
        {
          Lot = l,
          Card = card,
          RefundRoom = left,
          Verified = verified,
          PriorCardLegFailed = failed,
        };
      })
      .ToArray();

    var pieces = WithdrawalQuoter.Pieces(inputs, settings, now);
    var verifiedAll = inputs.All(i => i.Verified);
    return new Context(pieces, synced.SyncedAt, verifiedAll, specR.Get());
  }

  // everything zinc knows about one intent: the smallest captured amount any of
  // its payment rows states, and every refund fragment on any of them
  private record IntentBook(decimal Captured, IReadOnlyList<WithdrawalRefundFragment> Fragments);

  // The refund room of ONE intent, whether it was read fresh, and whether the
  // gateway shows a FAILED refund that is one of ours (a card refund on this
  // intent has definitively failed, even if zinc has not recorded it yet).
  //   - the gateway says the money did not arrive: no room
  //   - a gateway fact (fresh or last-known): its refund list plus the active
  //     zinc fragments it does not list yet (RefundPool.Room). The captured
  //     amount is the SMALLER of the stored and the gateway's figure; when the
  //     gateway's figure is ambiguous (e.g. two attempts took money) the stored
  //     one is used and the piece is NOT verified
  //   - no fact at all (never read, e.g. the very first sync failed): NO card
  //     room. zinc's books cannot see a refund an admin issued by hand on the
  //     dashboard, so offering the card here could overstate it; the money goes
  //     to PayNow, unverified, and a later verified sync restores the card
  private static (decimal Room, bool Verified, bool GatewayFailed) Room(string intentId, IntentBook book, PiecesSyncResult synced)
  {
    if (!synced.Facts.TryGetValue(intentId, out var fact))
      return (0m, false, false);

    if (!PaymentSync.GatewayShowsMoneyArrived(fact))
      return (0m, fact.Verified, false);
    var authoritative = PaymentSync.AuthoritativeCaptured(fact);
    // The capture is the SMALLEST of zinc's stored figure and EVERY positive
    // figure the gateway states (the authoritative one, the intent's own, what
    // its paid attempts sum to), so no single figure can lift it. When the
    // gateway states no positive figure at all there is nothing to vouch for:
    // no room.
    var paid = fact.Attempts.Where(a => PaymentSync.AttemptTookMoney(a.Status) && a.CapturedAmount > 0m).Sum(a => a.CapturedAmount);
    var stated = new[] { authoritative ?? 0m, fact.CapturedAmount, paid }.Where(v => v > 0m).ToArray();
    var captured = stated.Length == 0 ? 0m : Math.Min(book.Captured, stated.Min());
    var live = fact
      .Refunds.Where(r => !IsFailed(r))
      .Select(r => new LiveRefund(r.Id, r.RequestId, r.Amount))
      .ToArray();
    var ours = book.Fragments.Select(f => f.RequestId).ToHashSet(StringComparer.Ordinal);
    var ourRefundIds = book.Fragments.Where(f => f.AirwallexRefundId != null).Select(f => f.AirwallexRefundId!).ToHashSet(StringComparer.Ordinal);
    var gatewayFailed = fact.Refunds.Any(r =>
      IsFailed(r) && ((r.RequestId != null && ours.Contains(r.RequestId)) || (r.Id != null && ourRefundIds.Contains(r.Id))));
    return (Math.Max(0m, RefundPool.Room(captured, book.Fragments, live)), fact.Verified && authoritative != null, gatewayFailed);
  }

  private static bool IsFailed(GatewayRefundFact r) =>
    string.Equals(r.Status, PaymentSync.FailedRefund, StringComparison.OrdinalIgnoreCase);
}
