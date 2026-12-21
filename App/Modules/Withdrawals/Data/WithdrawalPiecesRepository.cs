using System.Collections.Immutable;
using App.Modules.Wallets.Data;
using App.Modules.Wallets.Data.Lots;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Wallet.Lots;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

// Read-only snapshot of a user's pieces and the payments behind them. One
// RepeatableRead transaction, so the wallet numbers, the pieces and the refund
// fragments are coherent while a customer operation commits elsewhere. When the
// caller already runs inside a transaction (Z6 create holds the wallet lock in
// one) that transaction's snapshot is reused: no nested transaction is started,
// and none is committed here.
// Takes no lock and writes nothing (the money paths own FOR UPDATE).
public class WithdrawalPiecesRepository(MainDbContext db, ILogger<WithdrawalPiecesRepository> logger)
  : IWithdrawalPiecesRepository
{
  // Review #6: a lot's classification follows its deposit payment's CURRENT method. A lot credited while
  // the method was unknown (Unknown) takes the method once it is known (backfill), even for wallets whose
  // pieces were activated before the backfill wrote it; a lot whose stored class CONTRADICTS the known
  // method is untrusted and treated as Unknown (not cash). Read-only: the money paths re-read it.
  internal static LotSource EffectiveSource(WalletLot lot, IReadOnlyDictionary<Guid, string?> methods)
  {
    if (lot.PaymentId is not Guid id || !methods.TryGetValue(id, out var method))
      return lot.Source;
    var known = PaymentSource.FromMethod(method).Source;
    if (known == LotSource.Unknown)
      return lot.Source;
    return lot.Source == LotSource.Unknown || lot.Source == known ? known
      : lot.Source is LotSource.Card or LotSource.PayNow ? LotSource.Unknown
      : lot.Source;
  }

  public async Task<Result<PiecesSnapshot?>> Load(string userId, CancellationToken ct = default)
  {
    var ambient = db.Database.CurrentTransaction != null || global::System.Transactions.Transaction.Current != null;
    await using var tx = ambient
      ? null
      : await db.Database.BeginTransactionAsync(global::System.Data.IsolationLevel.RepeatableRead, ct);
    var wallet = await db.Wallets.AsNoTracking().SingleOrDefaultAsync(w => w.UserId == userId, ct);
    if (wallet == null)
      return (PiecesSnapshot?)null;

    var lots = await db.WalletLots.AsNoTracking().Where(l => l.WalletId == wallet.Id)
      .OrderBy(l => l.CreatedAt).ThenBy(l => l.Id).ToArrayAsync(ct);
    var domainLots = lots.Select(l => l.ToDomain()).ToImmutableArray();
    var state = new LotState(wallet.Id) { Balance = wallet.ToRecord(), Lots = domainLots };
    if (wallet.PiecesBroken || !LotEngine.Matches(state, wallet.ToRecord()))
    {
      logger.LogWarning("Pieces of wallet {WalletId} are broken or do not match the wallet numbers", wallet.Id);
      // D1: a wallet whose pieces cannot be built exactly keeps the classic withdrawal form
      var fallback = await new WalletPiecesFallback(db).LegacyWithdrawalAllowed(wallet.Id, ct);
      if (fallback.IsSuccess() && fallback.Get())
        return new WithdrawalPiecesException(
          PiecesProblem.PiecesUnavailable,
          409,
          "Your wallet uses the classic withdrawal form for now: choose a card refund or PayNow and an amount.",
          legacyWithdrawal: true
        );
      return new WithdrawalPiecesException(
        PiecesProblem.PiecesUnavailable,
        409,
        "Your wallet pieces are not ready yet. Please contact support."
      );
    }

    var paymentIds = lots.Where(l => l.PaymentId != null).Select(l => l.PaymentId!.Value).Distinct().ToArray();
    // only THIS wallet's payments: a lot pointing at someone else's payment
    // must never borrow that payment's card details or refund room
    var linked = await db.Payments.AsNoTracking().Where(p => p.WalletId == wallet.Id && paymentIds.Contains(p.Id))
      .Select(p => p.ExternalReference).Distinct().ToArrayAsync(ct);
    // every payment row of THIS wallet on those gateway intents, with or without
    // a lot of its own: their refund fragments claim the same intent's room
    var payments = await db.Payments.AsNoTracking().Where(p => p.WalletId == wallet.Id && linked.Contains(p.ExternalReference))
      .Select(p => new
      {
        p.Id, p.ExternalReference, p.Gateway, p.Status, p.CapturedAmount, p.CardBrand, p.CardLast4, p.CardFingerprint, p.Method,
      }).ToArrayAsync(ct);
    var allPaymentIds = payments.Select(p => p.Id).ToArray();
    var fragments = await db.WithdrawalRefunds.AsNoTracking().Where(f => allPaymentIds.Contains(f.PaymentId))
      .ToArrayAsync(ct);
    if (tx != null)
      await tx.CommitAsync(ct);

    var fragmentsByPayment = fragments.Select(f => f.ToDomain()).ToLookup(f => f.PaymentId);
    var methods = payments.ToDictionary(p => p.Id, p => p.Method);
    return new PiecesSnapshot
    {
      WalletId = wallet.Id,
      Lots = domainLots.Select(l => l with { Source = EffectiveSource(l, methods) }).ToImmutableArray(),
      Payments = payments.ToDictionary(p => p.Id, p => new PiecePayment
      {
        PaymentId = p.Id,
        IntentId = p.ExternalReference,
        Gateway = p.Gateway,
        Status = p.Status,
        CapturedAmount = p.CapturedAmount,
        CardBrand = p.CardBrand,
        CardLast4 = p.CardLast4,
        CardFingerprint = p.CardFingerprint,
        Method = p.Method,
        Fragments = fragmentsByPayment[p.Id].ToArray(),
      }),
    };
  }
}
