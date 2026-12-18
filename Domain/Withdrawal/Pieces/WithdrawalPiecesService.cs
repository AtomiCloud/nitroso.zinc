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
    var now = this.Clock.GetUtcNow().UtcDateTime;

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
      return new Context([], now, true, specR.Get());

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
      ? new PiecesSyncResult { SyncedAt = now, Verified = true, Facts = new Dictionary<string, GatewayIntentFact>() }
      : await sync.Sync(snapshot.WalletId, userId, intentIds, fresh, ct);

    // One intent's refund room is ONE budget: when several lots hang off the
    // same payment they share it (oldest lot first), never one budget each.
    var roomLeft = new Dictionary<Guid, decimal>();
    var inputs = snapshot
      .Lots.OrderBy(l => l.CreatedAt)
      .ThenBy(l => l.Id)
      .Select(l =>
      {
        if (l.Source != LotSource.Card)
          return new PieceInput { Lot = l };
        PiecePayment? payment = l.PaymentId is Guid id && snapshot.Payments.TryGetValue(id, out var p) ? p : null;
        var card = new PieceCard(payment?.CardBrand, payment?.CardLast4);
        if (l.Usable <= 0m || payment is not { Gateway: Airwallex })
          return new PieceInput { Lot = l, Card = card, RefundRoom = 0m, Verified = true };
        var (room, verified, gatewayFailed) = Room(payment, synced);
        if (!roomLeft.TryGetValue(payment.PaymentId, out var left))
          left = room;
        var mine = Math.Min(left, WithdrawalQuoter.Cents(l.Usable));
        roomLeft[payment.PaymentId] = left - mine;
        return new PieceInput
        {
          Lot = l,
          Card = card,
          RefundRoom = left,
          Verified = verified,
          PriorCardLegFailed = gatewayFailed || payment.Fragments.Any(f => f.Status == RefundFragmentStatus.Failed),
        };
      })
      .ToArray();

    var pieces = WithdrawalQuoter.Pieces(inputs, settings, now);
    var verifiedAll = inputs.All(i => i.Verified);
    return new Context(pieces, synced.SyncedAt, verifiedAll, specR.Get());
  }

  // The refund room of ONE intent, whether it was read fresh, and whether the
  // gateway shows a FAILED refund that is one of ours (a card refund on this
  // intent has definitively failed, even if zinc has not recorded it yet).
  //   - the gateway says the money did not arrive: no room
  //   - a gateway fact (fresh or last-known): its refund list plus the active
  //     zinc fragments it does not list yet (RefundPool.Room). The captured
  //     amount is the SMALLER of the stored and the gateway's figure; when the
  //     gateway's figure is ambiguous (e.g. two attempts took money) the stored
  //     one is used and the piece is NOT verified
  //   - no fact at all (never read): zinc's own books only, captured minus the
  //     active fragments, flagged unverified. A refund an admin issued by hand
  //     on the dashboard is invisible here, which is why Approve refuses an
  //     unverified quote.
  private static (decimal Room, bool Verified, bool GatewayFailed) Room(PiecePayment payment, PiecesSyncResult synced)
  {
    if (!synced.Facts.TryGetValue(payment.IntentId, out var fact))
      return (Math.Max(0m, RefundPool.Room(payment.CapturedAmount, payment.Fragments, [])), false, false);

    if (!PaymentSync.GatewayShowsMoneyArrived(fact))
      return (0m, fact.Verified, false);
    var authoritative = PaymentSync.AuthoritativeCaptured(fact);
    var captured = authoritative == null ? payment.CapturedAmount : Math.Min(payment.CapturedAmount, authoritative.Value);
    var live = fact
      .Refunds.Where(r => !IsFailed(r))
      .Select(r => new LiveRefund(r.Id, r.RequestId, r.Amount))
      .ToArray();
    var ours = payment.Fragments.Select(f => f.RequestId).ToHashSet(StringComparer.Ordinal);
    var ourRefundIds = payment.Fragments.Where(f => f.AirwallexRefundId != null).Select(f => f.AirwallexRefundId!).ToHashSet(StringComparer.Ordinal);
    var gatewayFailed = fact.Refunds.Any(r =>
      IsFailed(r) && ((r.RequestId != null && ours.Contains(r.RequestId)) || (r.Id != null && ourRefundIds.Contains(r.Id))));
    return (Math.Max(0m, RefundPool.Room(captured, payment.Fragments, live)), fact.Verified && authoritative != null, gatewayFailed);
  }

  private static bool IsFailed(GatewayRefundFact r) =>
    string.Equals(r.Status, PaymentSync.FailedRefund, StringComparison.OrdinalIgnoreCase);
}
