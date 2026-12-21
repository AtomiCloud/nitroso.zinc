using App.StartUp.Database;
using CSharp_Result;
using Domain.Wallet.Lots;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Wallets.Data.Lots;

// D1: the classic (legacy) withdrawal stays open for a wallet whose pieces cannot be trusted:
//   - PiecesBroken (a lazy activation or a live operation refused it), or
//   - its persisted pieces do not add up to the wallet, or
//   - it has no pieces yet and the legacy replay refuses to build them (ambiguous lineage, a failed
//     replay, or a result that differs from the wallet by even a cent).
// A wallet with pieces is a fallback when EnsureLots would refuse it (see below).
// A wallet whose replay WOULD activate is not a fallback: its first money operation activates it.
// Reads only; the legacy create that follows marks a refused wallet PiecesBroken in its own
// transaction (WalletPiecesWriter.EnsureLots), which the admin pieces pages already show.
public class WalletPiecesFallback(MainDbContext db) : IWalletPiecesFallback
{
  public async Task<Result<bool>> LegacyWithdrawalAllowed(Guid walletId, CancellationToken ct = default)
  {
    var wallet = await db.Wallets.AsNoTracking().SingleOrDefaultAsync(w => w.Id == walletId, ct);
    if (wallet == null) return false;
    if (wallet.PiecesBroken) return true;
    var lots = await db.WalletLots.AsNoTracking().Where(l => l.WalletId == walletId).ToArrayAsync(ct);
    if (lots.Length > 0)
    {
      // every refusal WalletPiecesWriter.EnsureLots can make for a wallet that has pieces, read-only: a
      // pieces withdrawal is exact, so its refusal rolls back and never saves PiecesBroken by itself
      var state = new LotState(walletId) { Balance = wallet.ToRecord(), Lots = [.. lots.Select(l => l.ToDomain())] };
      if (!LotEngine.Matches(state, wallet.ToRecord())) return true;
      if (wallet.PiecesVersion == 0)
      {
        var methods = await db.Payments.AsNoTracking().Where(p => p.WalletId == walletId)
          .Select(p => new { p.Id, p.Method }).ToArrayAsync(ct);
        var sources = methods.ToDictionary(p => p.Id, p => PaymentSource.FromMethod(p.Method).Source);
        if (lots.Any(l => l.PaymentId is Guid payment && sources.TryGetValue(payment, out var source) && (LotSource)l.Source != source))
          return true;
        var legacy = await WalletPiecesReplay.Load(db, walletId, ct);
        if (!WalletPiecesReplay.CanActivate(legacy) || !LotEngine.Matches(legacy.Replay.State, wallet.ToRecord())) return true;
      }
      if (await db.Transactions.AnyAsync(t => t.WalletId == walletId && t.Amount != 0
        && !db.LotMovements.Any(m => m.TransactionId == t.Id), ct))
        return true;
      var movements = await db.LotMovements.AsNoTracking().Include(m => m.Transaction)
        .Where(m => m.Lot.WalletId == walletId).ToArrayAsync(ct);
      try
      {
        LotStateHydrator.Hydrate(walletId, wallet.ToRecord(), state.Lots, movements);
        return false;
      }
      catch (InvalidOperationException)
      {
        return true;
      }
    }
    var loaded = await WalletPiecesReplay.Load(db, walletId, ct);
    return !(WalletPiecesReplay.CanActivate(loaded) && LotEngine.Matches(loaded.Replay.State, wallet.ToRecord()));
  }
}
