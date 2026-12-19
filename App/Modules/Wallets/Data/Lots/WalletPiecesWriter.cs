using System.Collections.Immutable;
using App.Modules.Transactions.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Wallets.Data.Lots;

// Stages pieces beside the wallet update. The caller then inserts the ledger
// with the preallocated identity, and SaveChanges flushes all three together.
internal sealed class WalletPiecesWriter(MainDbContext db, ILogger logger)
{
  public void Broken(WalletData wallet, string reason)
  {
    // strict mode (upgrade cancel): refuse instead of degrading, so the caller's transaction rolls back
    if (PiecesStrictMode.Active)
      throw new PiecesStrictViolationException($"Wallet {wallet.Id} pieces cannot be updated exactly: {reason}");
    wallet.PiecesBroken = true;
    logger.LogError("Wallet pieces disabled for wallet {WalletId}: {Reason}", wallet.Id, reason);
  }

  public async Task<LotState?> EnsureLots(WalletData wallet)
  {
    if (wallet.PiecesBroken) return null;
    var lots = await db.WalletLots.AsNoTracking().Where(l => l.WalletId == wallet.Id).ToArrayAsync();
    foreach (var lot in lots)
    {
      var tracked = db.WalletLots.Local.SingleOrDefault(l => l.Id == lot.Id);
      if (tracked == null) db.Attach(lot);
      else db.Entry(tracked).CurrentValues.SetValues(lot);
    }
    if (lots.Length == 0)
    {
      var loaded = await WalletPiecesReplay.Load(db, wallet.Id);
      var replay = loaded.Replay;
      if (!WalletPiecesReplay.CanActivate(loaded) || !LotEngine.Matches(replay.State, wallet.ToRecord()))
      {
        Broken(wallet, "Legacy ledger replay failed, has ambiguous lineage, or differs from the wallet");
        return null;
      }
      db.WalletLots.AddRange(replay.State.Lots.Select(l => l.ToData()));
      db.LotMovements.AddRange(replay.Movements.Select(m => m.ToData()));
      ApplyLinks(loaded);
      wallet.PiecesVersion = 1;
      // Even a free booking that only migrates pieces must change the tuple,
      // so competing old RepeatableRead snapshots fail with 40001.
      db.Entry(wallet).Property(w => w.PiecesVersion).IsModified = true;
      return replay.State;
    }
    var state = new LotState(wallet.Id)
    {
      Balance = wallet.ToRecord(), Lots = lots.Select(l => l.ToDomain()).ToImmutableArray(),
    };
    if (!LotEngine.Matches(state, wallet.ToRecord()))
    {
      Broken(wallet, "Persisted piece container sums differ from the wallet");
      return null;
    }
    if (wallet.PiecesVersion == 0)
    {
      var methods = await db.Payments.AsNoTracking().Where(p => p.WalletId == wallet.Id)
        .Select(p => new { p.Id, p.Method }).ToArrayAsync();
      var sources = methods.ToDictionary(p => p.Id, p => PaymentSource.FromMethod(p.Method).Source);
      if (lots.Any(l => l.PaymentId is Guid payment && sources.TryGetValue(payment, out var source) && (LotSource)l.Source != source))
      {
        Broken(wallet, "Payment method changed after the legacy piece backfill");
        return null;
      }
      var loaded = await WalletPiecesReplay.Load(db, wallet.Id);
      if (!WalletPiecesReplay.CanActivate(loaded) || !LotEngine.Matches(loaded.Replay.State, wallet.ToRecord()))
      {
        Broken(wallet, "Existing pieces have unsafe legacy lineage");
        return null;
      }
      ApplyLinks(loaded);
      wallet.PiecesVersion = 1;
    }
    var movements = await db.LotMovements.AsNoTracking().Include(m => m.Transaction)
      .Where(m => m.Lot.WalletId == wallet.Id).ToArrayAsync();
    // Newly repaired identity links may still be staged until the current
    // ledger insert flushes the ambient transaction. Hydrate those values.
    foreach (var movement in movements)
      movement.Transaction = db.Transactions.Local.SingleOrDefault(t => t.Id == movement.TransactionId) ?? movement.Transaction;
    // Net-zero legacy writes can change ownership without changing the sums.
    if (await db.Transactions.AnyAsync(t => t.WalletId == wallet.Id && t.Amount != 0
      && !db.LotMovements.Any(m => m.TransactionId == t.Id)))
    {
      Broken(wallet, "Ledger contains money movements without pieces");
      return null;
    }
    try
    {
      return LotStateHydrator.Hydrate(wallet.Id, wallet.ToRecord(), state.Lots, movements);
    }
    catch (InvalidOperationException e)
    {
      Broken(wallet, e.Message);
      return null;
    }
  }

  private void ApplyLinks(LoadedPiecesReplay loaded)
  {
    var links = loaded.Replay.Links.ToDictionary(l => l.TransactionId);
    foreach (var row in loaded.Ledger)
    {
      var tracked = db.Transactions.Local.SingleOrDefault(t => t.Id == row.Id);
      if (tracked == null) { db.Attach(row); tracked = row; }
      if (loaded.Bookings.TryGetValue(row.Id, out var booking)) tracked.BookingId ??= booking;
      tracked.WithdrawalId ??= row.WithdrawalId;
      if (row.WithdrawalId != null) db.Entry(tracked).Property(x => x.WithdrawalId).IsModified = true;
      if (!links.TryGetValue(row.Id, out var link)) continue;
      tracked.BookingId ??= link.BookingId;
      tracked.ReversesTransactionId ??= link.ReversesTransactionId;
    }
  }

  // An explicit exact operation must abort the enclosing money transaction when it
  // cannot be honoured; it never falls back to FIFO or disables the wallet's pieces.
  private static void Require(bool ok, string reason)
  {
    if (!ok) throw new WithdrawalPiecesException("pieces_unavailable", 409, reason);
  }
  private static bool ExactOperationMatches(WalletMutation m, string operation) =>
    (m.Picks == null || operation == nameof(WalletRepository.PrepareWithdraw))
    && (m.Slices == null || operation == nameof(WalletRepository.Withdraw)
      || (operation == nameof(WalletRepository.CancelWithdraw) && m.Ledger.Type == TransactionType.WithdrawReturned))
    && (m.Ledger.Type != TransactionType.WithdrawReturned || (operation == nameof(WalletRepository.CancelWithdraw) && m.Slices != null))
    && (m.Picks == null || m.Slices == null);
  private static Result<LotChange> PrepareExact(LotState state, Guid tx, Guid withdrawal, decimal amount, IReadOnlyList<LotPick> picks) =>
    picks.Sum(p => p.Amount) == amount
      ? LotEngine.PrepareWithdraw(state, tx, withdrawal, picks)
      : new InvalidOperationException("Withdrawal picks do not sum to the withdrawal amount");
  private static Result<LotChange> WithdrawExact(LotState state, Guid tx, Guid withdrawal, decimal amount, IReadOnlyList<LotSlice> slices) =>
    slices.Sum(s => s.Amount) == amount
      ? LotEngine.WithdrawSlices(state, tx, withdrawal, slices)
      : new InvalidOperationException("Withdrawal slices do not sum to the withdrawal amount");

  private static Result<LotChange> ReturnExact(LotState state, Guid tx, Guid withdrawal, decimal amount, IReadOnlyList<LotSlice> slices) =>
    slices.Sum(s => s.Amount) == amount
      ? LotEngine.ReturnWithdrawSlices(state, tx, withdrawal, slices)
      : new InvalidOperationException("Withdrawal return slices do not sum to the returned amount");

  public async Task Apply(WalletData wallet, LotState? state, WalletMutation? mutation,
    string operation, decimal amount, decimal collect = 0)
  {
    // a withdrawal return is always exact: it can never fall back to a whole cancel
    var exact = mutation?.Strict == true || mutation?.Picks != null || mutation?.Slices != null
      || mutation?.Ledger.Type == TransactionType.WithdrawReturned;
    if (exact)
    {
      Require(ExactOperationMatches(mutation!, operation), "Exact pieces were supplied for an unsupported operation");
      Require(state != null && !wallet.PiecesBroken && amount > 0, "Wallet pieces are unavailable for a strict wallet operation");
    }
    if (state == null || wallet.PiecesBroken || (amount == 0 && collect == 0)) return;
    if (mutation == null)
    {
      Broken(wallet, "Money operation has no explicit ledger context");
      return;
    }
    var row = mutation.Ledger;
    var booking = row.BookingId ?? row.ReversesTransactionId ?? row.Id;
    // An explicit reversal can reference the request even when it predates
    // BookingId. Hydration preserves the request identity for those ledgers.
    if (!state.Bookings.ContainsKey(booking) && !state.CollectedBookings.ContainsKey(booking)
      && row.ReversesTransactionId is Guid reversal)
    {
      var start = await db.Transactions.AsNoTracking().SingleOrDefaultAsync(t => t.Id == reversal && t.WalletId == wallet.Id);
      booking = start?.BookingId ?? reversal;
    }
    var withdrawal = row.WithdrawalId ?? row.ReversesTransactionId ?? row.Id;
    if (row.WithdrawalId == null && row.ReversesTransactionId is Guid requestId)
    {
      var request = await db.Transactions.AsNoTracking().SingleOrDefaultAsync(t => t.Id == requestId && t.WalletId == wallet.Id);
      if (request != null) withdrawal = LotStateHydrator.WithdrawalKey(request);
    }

    var result = operation switch
    {
      nameof(WalletRepository.Deposit) when row.Type == TransactionType.BookingTerminated => LotEngine.Terminate(state, row.Id, booking, amount),
      nameof(WalletRepository.Deposit) when row.Type == TransactionType.PriorityFee => row.ReversesTransactionId is Guid charge ? LotEngine.RefundPriorityFee(state, row.Id, charge)
                : new InvalidOperationException("Priority fee charge could not be identified exactly"),
      // the piece is dated like its ledger row (a late-credited deposit: the payment's paid time)
      nameof(WalletRepository.Deposit) => LotEngine.Deposit(state, row.Id, row.OccurredAt ?? DateTime.UtcNow, amount, mutation.Source, mutation.PaymentId),
      nameof(WalletRepository.Collect) when row.Type == TransactionType.PriorityFee => LotEngine.ChargePriorityFee(state, row.Id, row.Id, amount),
      nameof(WalletRepository.Collect) => LotEngine.Collect(state, row.Id, amount),
      nameof(WalletRepository.BookStart) => LotEngine.BookStart(state, row.Id, booking, amount),
      nameof(WalletRepository.BookEnd) => LotEngine.BookEnd(state, row.Id, booking, amount, collect),
      nameof(WalletRepository.PrepareWithdraw) when mutation.Picks != null => PrepareExact(state, row.Id, withdrawal, amount, mutation.Picks),
      nameof(WalletRepository.PrepareWithdraw) => LotEngine.PrepareWithdrawFifo(state, row.Id, withdrawal, amount),
      nameof(WalletRepository.Withdraw) when mutation.Slices != null => WithdrawExact(state, row.Id, withdrawal, amount, mutation.Slices),
      nameof(WalletRepository.Withdraw) => LotEngine.Withdraw(state, row.Id, withdrawal, amount),
      nameof(WalletRepository.CancelWithdraw) when mutation.Slices != null => ReturnExact(state, row.Id, withdrawal, amount, mutation.Slices),
      nameof(WalletRepository.CancelWithdraw) => LotEngine.CancelWithdraw(state, row.Id, withdrawal),
      _ => (Result<LotChange>)new InvalidOperationException("Unsupported piece operation"),
    };
    if (result.IsFailure())
    {
      var reason = result.FailureOrDefault()?.Message ?? "Piece engine failed";
      Require(!exact, reason);
      Broken(wallet, reason);
      return;
    }
    var change = result.SuccessOrDefault();
    if (!LotEngine.Matches(change.State, wallet.ToRecord()))
    {
      Require(!exact, "Post-operation piece container sums differ from the wallet");
      Broken(wallet, "Post-operation piece container sums differ from the wallet");
      return;
    }
    foreach (var lot in change.State.Lots)
    {
      var data = db.WalletLots.Local.SingleOrDefault(l => l.Id == lot.Id);
      if (data == null) db.WalletLots.Add(lot.ToData());
      else { data.Usable = lot.Usable; data.BookingReserve = lot.BookingReserve; data.WithdrawReserve = lot.WithdrawReserve; }
    }
    db.LotMovements.AddRange(change.Movements.Select(m => m.ToData()));
  }
}
