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
      var state = new LotState(walletId) { Balance = wallet.ToRecord(), Lots = [.. lots.Select(l => l.ToDomain())] };
      return !LotEngine.Matches(state, wallet.ToRecord());
    }
    var loaded = await WalletPiecesReplay.Load(db, walletId, ct);
    return !(WalletPiecesReplay.CanActivate(loaded) && LotEngine.Matches(loaded.Replay.State, wallet.ToRecord()));
  }
}
