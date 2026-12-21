using System.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace App.Modules.Wallets.Data.Lots;

// D1 review #1 and #2: settles ONE wallet's pieces in its own committed transaction, on its own
// DbContext (never the caller's, which may hold a rolled-back money operation), the way a money
// operation's EnsureLots does:
//   - a wallet not activated yet whose legacy replay converts exactly is activated now (lots, movements,
//     lineage links, PiecesVersion 1), so the pieces form works on the customer's first visit;
//   - a wallet EnsureLots refuses (replay refused, sums off, stale method, ledger rows without
//     movements, a hydration failure) is marked PiecesBroken for good, so WalletPiecesFallback lets it
//     withdraw the classic way;
//   - a healthy wallet is read and left untouched (nothing is written).
// The wallet row is locked FOR UPDATE, like every money path, and any wallet change is a physical
// UPDATE, so a RepeatableRead money operation that read the wallet before this commit gets 40001.
public class WalletPiecesSettler(Func<MainDbContext> open, IOptions<AppOption> options, ILogger<WalletPiecesSettler> logger)
  : IWalletPiecesSettler
{
  public async Task<Result<PiecesSettled>> Settle(string userId, CancellationToken ct = default)
  {
    if (!options.Value.WalletPiecesEnabled) return PiecesSettled.Off;
    try
    {
      await using var db = open();
      await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
      var wallet = await db.Wallets
        .FromSqlInterpolated($"SELECT * FROM \"Wallets\" WHERE \"UserId\" = {userId} FOR UPDATE")
        .FirstOrDefaultAsync(ct);
      if (wallet == null) return PiecesSettled.NoWallet;
      if (wallet.PiecesBroken) return PiecesSettled.Broken;
      var version = wallet.PiecesVersion;
      await new WalletPiecesWriter(db, logger).EnsureLots(wallet);
      await db.SaveChangesAsync(ct);
      await tx.CommitAsync(ct);
      if (wallet.PiecesBroken)
        logger.LogWarning("Wallet {WalletId} pieces settled as broken: it keeps the classic withdrawal form", wallet.Id);
      else if (version == 0 && wallet.PiecesVersion != 0)
        logger.LogInformation("Wallet {WalletId} pieces activated on first use", wallet.Id);
      return wallet.PiecesBroken ? PiecesSettled.Broken : PiecesSettled.Ready;
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      // best effort: the caller keeps its previous answer (a later money operation settles it again)
      logger.LogError(e, "Settling the pieces of the wallet of user {UserId} failed", userId);
      return e;
    }
  }
}
