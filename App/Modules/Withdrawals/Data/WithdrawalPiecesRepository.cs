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
// Takes no lock and writes nothing itself (the money paths own FOR UPDATE); outside a caller's
// transaction it first lets IWalletPiecesSettler settle the wallet in its own transaction (Prepare).
public class WithdrawalPiecesRepository(MainDbContext db, ILogger<WithdrawalPiecesRepository> logger,
  IWalletPiecesSettler? settler = null)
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

  // D1 review #1/#2, before the snapshot is taken (never inside a caller's transaction):
  //   - unusable: the wallet is not broken yet, but WalletPiecesFallback (which mirrors every refusal
  //     WalletPiecesWriter.EnsureLots makes) says its pieces cannot be built exactly;
  //   - with a settler wired, in the settler's own committed transaction:
  //     - an ACTIVATED wallet EnsureLots refuses is marked PiecesBroken for good. Without this, an exact
  //       pieces withdrawal refused it and its rollback undid PiecesBroken: no form worked;
  //     - a wallet never activated whose replay converts is activated now (its first visit).
  //     A never-activated wallet the replay refuses is NOT marked from a read: that refusal can rest on
  //     booking / withdrawal state that is not final yet. It gets the classic form (the fallback agrees)
  //     and stays eligible for activation later.
  //   - a settle that commits a healthy wallet wins over the earlier read (a concurrent write fixed it).
  private async Task<bool> Prepare(string userId, CancellationToken ct)
  {
    var wallet = await db.Wallets.AsNoTracking().Where(w => w.UserId == userId)
      .Select(w => new { w.Id, w.PiecesBroken, w.PiecesVersion }).FirstOrDefaultAsync(ct);
    if (wallet == null || wallet.PiecesBroken) return false;
    var allowed = await new WalletPiecesFallback(db).LegacyWithdrawalAllowed(wallet.Id, ct);
    var unusable = allowed.IsSuccess() && allowed.Get();
    var settle = wallet.PiecesVersion == 0 ? !unusable : unusable;
    if (settler == null || !settle) return unusable;
    // a settle failure is logged by the settler; the snapshot below still answers from what is committed
    var settled = await settler.Settle(userId, ct);
    return !(settled.IsSuccess() && settled.Get() == PiecesSettled.Ready) && unusable;
  }

  public async Task<Result<PiecesSnapshot?>> Load(string userId, CancellationToken ct = default)
  {
    var ambient = db.Database.CurrentTransaction != null || global::System.Transactions.Transaction.Current != null;
    // D1 review #1/#2: outside a money transaction, settle the wallet first (see Prepare)
    var unusable = !ambient && await Prepare(userId, ct);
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
        return PiecesFallbackProblem.LegacyWithdrawal();
      return new WithdrawalPiecesException(
        PiecesProblem.PiecesUnavailable,
        409,
        "Your wallet pieces are not ready yet. Please contact support."
      );
    }
    // the sums match, but EnsureLots would refuse the wallet (ledger rows without movements, a hydration
    // failure, unsafe v0 lineage) and settling it did not commit: every pieces withdrawal would be refused,
    // so this customer is sent to the classic form, which WalletPiecesFallback accepts
    if (unusable)
      return PiecesFallbackProblem.LegacyWithdrawal();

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
