using System.Collections.Immutable;
using App.StartUp.Database;
using CSharp_Result;
using Microsoft.EntityFrameworkCore;
using Domain.Wallet.Lots;
using Domain.Withdrawal.Pieces;

namespace App.Modules.Withdrawals.Data;

// The wallet's pieces as they WOULD be if one open legacy withdrawal were cancelled: its reserved slices
// are moved from the withdraw reserve back to usable, in memory only. It is a read-only view over the
// real repository (built without the settler, so even a read writes nothing), taken in ONE RepeatableRead
// snapshot together with the movements the slices come from.
// A cancel of a withdrawal returns exactly its own slices to the same pieces (LotEngine.CancelWithdraw), so
// what this view quotes is what the real wallet will quote right after the real cancel.
public sealed class AsIfCancelledPiecesRepository(MainDbContext db, IWithdrawalPiecesRepository inner, Guid withdrawalId)
  : IWithdrawalPiecesRepository
{
  // the slices that were put back (set by Load)
  public IReadOnlyList<LotSlice> Slices { get; private set; } = [];

  public async Task<Result<PiecesSnapshot?>> Load(string userId, CancellationToken ct = default)
  {
    var ambient = db.Database.CurrentTransaction != null || global::System.Transactions.Transaction.Current != null;
    await using var tx = ambient
      ? null
      : await db.Database.BeginTransactionAsync(global::System.Data.IsolationLevel.RepeatableRead, ct);
    var loaded = await inner.Load(userId, ct);
    if (loaded.IsFailure() || loaded.Get() is not { } snapshot) return loaded;
    IReadOnlyList<LotSlice> slices;
    try { slices = await RemakeSlices.Open(db, snapshot.WalletId, withdrawalId, ct); }
    catch (InvalidOperationException e) { return e; }
    if (tx != null) await tx.CommitAsync(ct);

    var back = slices.ToDictionary(s => s.LotId, s => s.Amount);
    var lots = ImmutableArray.CreateBuilder<WalletLot>(snapshot.Lots.Count);
    foreach (var lot in snapshot.Lots)
    {
      if (!back.Remove(lot.Id, out var amount)) { lots.Add(lot); continue; }
      if (lot.WithdrawReserve < amount)
        return new InvalidOperationException($"Piece {lot.Id} reserves less than the withdrawal's slice of it");
      lots.Add(lot with { Usable = lot.Usable + amount, WithdrawReserve = lot.WithdrawReserve - amount });
    }
    if (back.Count > 0) return new InvalidOperationException("A slice of the withdrawal belongs to a piece outside the wallet");
    this.Slices = slices;
    return (PiecesSnapshot?)(snapshot with { Lots = lots.MoveToImmutable() });
  }
}
