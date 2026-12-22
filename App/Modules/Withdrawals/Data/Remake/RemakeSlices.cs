using App.Modules.Wallets.Data;
using App.Modules.Wallets.Data.Lots;
using App.StartUp.Database;
using Domain.Transaction;
using Domain.Wallet.Lots;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

// Which pieces a legacy withdrawal's money sits on. Read-only.
internal static class RemakeSlices
{
  // A still-open withdrawal: the slices its reserve holds, from the persisted movements (the same hydration
  // every money operation uses, so the answer is exactly what its cancel would give back). Throws
  // InvalidOperationException when the wallet's reserves cannot be attributed.
  public static async Task<IReadOnlyList<LotSlice>> Open(MainDbContext db, Guid walletId, Guid withdrawalId, CancellationToken ct)
  {
    var wallet = await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == walletId, ct);
    var lots = await db.WalletLots.AsNoTracking().Where(l => l.WalletId == walletId).ToArrayAsync(ct);
    var movements = await db.LotMovements.AsNoTracking().Include(m => m.Transaction)
      .Where(m => m.Lot.WalletId == walletId).ToArrayAsync(ct);
    var state = LotStateHydrator.Hydrate(walletId, wallet.ToRecord(), lots.Select(l => l.ToDomain()), movements);
    return state.Withdrawals.TryGetValue(withdrawalId, out var slices)
      ? slices
      : throw new InvalidOperationException($"No open reserve of withdrawal {withdrawalId} was found on the wallet's pieces");
  }

  // An already cancelled withdrawal: what its cancel gave back to usable, per piece.
  public static async Task<IReadOnlyList<LotSlice>> Released(MainDbContext db, Guid walletId, Guid withdrawalId, CancellationToken ct)
  {
    var reserve = (short)LotContainer.WithdrawReserve;
    var usable = (short)LotContainer.Usable;
    var cancelled = (short)TransactionType.WithdrawCancelled;
    var rows = await db.LotMovements.AsNoTracking()
      .Where(m => m.Lot.WalletId == walletId && m.Transaction.WithdrawalId == withdrawalId
        && m.Transaction.TransactionType == cancelled && m.FromContainer == reserve && m.ToContainer == usable)
      .GroupBy(m => m.LotId).Select(g => new { Lot = g.Key, Amount = g.Sum(m => m.Amount) }).ToArrayAsync(ct);
    return rows.OrderBy(r => r.Lot).Select(r => new LotSlice(r.Lot, r.Amount)).ToArray();
  }
}
