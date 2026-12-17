using App.StartUp.Database;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Wallets.Data.Lots;

public record WalletPieceMovement(Guid Id, Guid LotId, Guid TransactionId, LotContainer? From,
  LotContainer? To, decimal Amount, DateTime CreatedAt);
public record WalletPiecesDetails(Guid WalletId, bool PiecesBroken, WalletRecord Balance,
  IReadOnlyList<WalletLot> Pieces, IReadOnlyList<WalletPieceMovement> Movements, int? NextMovementSkip);
public record WalletPiecesVerifyRequest
{
  public int Skip { get; init; }
  public int Limit { get; init; } = 100;
}
public record WalletPiecesMismatch(Guid WalletId, bool PiecesBroken, WalletRecord Expected, WalletRecord Actual, bool MissingMovements = false);
public record WalletPiecesVerifyReport(int Scanned, int? NextSkip, IReadOnlyList<WalletPiecesMismatch> Wallets);

public sealed class WalletPiecesReader(MainDbContext db)
{
  public async Task<WalletPiecesDetails?> Get(Guid id, int skip, int limit, CancellationToken ct)
  {
    // A repeatable read keeps the wallet, pieces and movement pages coherent
    // even while a customer operation commits in another request.
    await using var tx = await db.Database.BeginTransactionAsync(global::System.Data.IsolationLevel.RepeatableRead, ct);
    var wallet = await db.Wallets.AsNoTracking().SingleOrDefaultAsync(w => w.Id == id, ct);
    if (wallet == null) return null;
    var lots = await db.WalletLots.AsNoTracking().Where(l => l.WalletId == id)
      .OrderBy(l => l.CreatedAt).ThenBy(l => l.Id).ToArrayAsync(ct);
    var movements = await db.LotMovements.AsNoTracking().Where(m => m.Lot.WalletId == id)
      .OrderBy(m => m.Transaction.CreatedAt).ThenBy(m => m.TransactionId).ThenBy(m => m.Id)
      .Skip(skip).Take(limit + 1)
      .Select(m => new WalletPieceMovement(m.Id, m.LotId, m.TransactionId, (LotContainer?)m.FromContainer,
        (LotContainer?)m.ToContainer, m.Amount, m.Transaction.CreatedAt)).ToArrayAsync(ct);
    await tx.CommitAsync(ct);
    return new(id, wallet.PiecesBroken, wallet.ToRecord(), lots.Select(l => l.ToDomain()).ToArray(),
      movements.Take(limit).ToArray(), movements.Length > limit ? skip + limit : null);
  }

  public async Task<WalletPiecesVerifyReport> Verify(WalletPiecesVerifyRequest request, CancellationToken ct)
  {
    // All sums and wallet values come from one statement/snapshot. Pagination
    // applies to scanned wallets, including those whose pieces are healthy.
    var rows = await db.Wallets.AsNoTracking().OrderBy(w => w.Id).Skip(request.Skip).Take(request.Limit + 1)
      .Select(w => new
      {
        w.Id, w.PiecesBroken, w.Usable, w.BookingReserve, w.WithdrawReserve,
        Missing = db.Transactions.Any(t => t.WalletId == w.Id && t.Amount != 0
          && !db.LotMovements.Any(m => m.TransactionId == t.Id)),
        LotUsable = db.WalletLots.Where(l => l.WalletId == w.Id).Sum(l => (decimal?)l.Usable) ?? 0,
        LotBooking = db.WalletLots.Where(l => l.WalletId == w.Id).Sum(l => (decimal?)l.BookingReserve) ?? 0,
        LotWithdraw = db.WalletLots.Where(l => l.WalletId == w.Id).Sum(l => (decimal?)l.WithdrawReserve) ?? 0,
      }).ToArrayAsync(ct);
    var page = rows.Take(request.Limit).ToArray();
    var mismatches = page.Where(w => w.PiecesBroken || w.Missing || w.Usable != w.LotUsable
        || w.BookingReserve != w.LotBooking || w.WithdrawReserve != w.LotWithdraw)
      .Select(w => new WalletPiecesMismatch(w.Id, w.PiecesBroken,
        new() { Usable = w.Usable, BookingReserve = w.BookingReserve, WithdrawReserve = w.WithdrawReserve },
        new() { Usable = w.LotUsable, BookingReserve = w.LotBooking, WithdrawReserve = w.LotWithdraw }, w.Missing)).ToArray();
    return new(page.Length, rows.Length > request.Limit ? request.Skip + request.Limit : null, mismatches);
  }
}
