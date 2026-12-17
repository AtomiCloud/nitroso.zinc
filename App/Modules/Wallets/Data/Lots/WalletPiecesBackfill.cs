using System.Data;
using App.Modules.Wallets.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Wallets.Data.Lots;

public record WalletPiecesBackfillRequest
{
  public bool DryRun { get; init; } = true;
  public Guid[]? WalletIds { get; init; }
}
public record WalletPiecesBackfillWallet(Guid WalletId, string Status, WalletRecord Expected,
  WalletRecord Replayed, int Lots, int Movements, int NullMethodDeposits, IReadOnlyList<ReplayIssue> Issues);
public record WalletPiecesBackfillReport(bool DryRun, IReadOnlyList<WalletPiecesBackfillWallet> Wallets);

// This runner has no gateway dependency: deposit sources come from ledger-linked
// Payment.Method, including payments whose status has regressed. It is invoked
// explicitly by an admin; it never runs on startup.
public class WalletPiecesBackfill(MainDbContext db)
{
  public async Task<Result<WalletPiecesBackfillReport>> Run(WalletPiecesBackfillRequest request, CancellationToken ct = default)
  {
    var query = db.Wallets.AsNoTracking().AsQueryable();
    if (request.WalletIds != null) query = query.Where(w => request.WalletIds.Contains(w.Id));
    var ids = await query.OrderBy(w => w.Id).Select(w => w.Id).ToArrayAsync(ct);
    var reports = new List<WalletPiecesBackfillWallet>();
    foreach (var id in ids)
    {
      // Dry runs use a snapshot. Apply locks the wallet before reading its
      // ledger; ReadCommitted lets a concurrent backfill see newly committed
      // lots after waiting for that lock (a prior snapshot would miss them).
      await using var transaction = await db.Database.BeginTransactionAsync(
        request.DryRun ? IsolationLevel.RepeatableRead : IsolationLevel.ReadCommitted, ct);
      var wallet = request.DryRun
        ? await db.Wallets.AsNoTracking().SingleAsync(w => w.Id == id, ct)
        : await db.Wallets.FromSqlInterpolated($"SELECT * FROM \"Wallets\" WHERE \"Id\" = {id} FOR UPDATE").AsNoTracking().SingleAsync(ct);
      var expected = wallet.ToRecord();
      if (await db.WalletLots.AnyAsync(l => l.WalletId == id, ct))
      {
        var existing = await db.WalletLots.AsNoTracking().Where(l => l.WalletId == id).ToArrayAsync(ct);
        var actual = new WalletRecord
        {
          Usable = existing.Sum(l => l.Usable),
          BookingReserve = existing.Sum(l => l.BookingReserve),
          WithdrawReserve = existing.Sum(l => l.WithdrawReserve),
        };
        var nullMethods = await db.Transactions.CountAsync(t => t.WalletId == id
          && t.TransactionType == (short)TransactionType.Deposit && (t.Payment == null || t.Payment.Method == null), ct);
        var missing = await db.Transactions.Where(t => t.WalletId == id && t.Amount != 0
            && !db.LotMovements.Any(m => m.TransactionId == t.Id && m.Lot.WalletId == id))
          .Select(t => t.Id).ToArrayAsync(ct);
        var currentMethods = await db.Payments.AsNoTracking().Where(p => p.WalletId == id)
          .Select(p => new { p.Id, p.Method }).ToDictionaryAsync(p => p.Id, p => PaymentSource.FromMethod(p.Method).Source, ct);
        var staleSources = existing.Where(l => l.PaymentId is Guid p
          && currentMethods.TryGetValue(p, out var source) && (LotSource)l.Source != source).ToArray();
        var existingIssues = missing.Select(t => new ReplayIssue(t, "Ledger row is not represented in persisted lot movements"))
          .Concat(staleSources.Select(l => new ReplayIssue(l.Id, "Payment method changed after backfill; persisted lot source is stale"))).ToArray();
        var existingStatus = actual != expected ? "existing-lots-mismatch"
          : existingIssues.Length > 0 ? "existing-lots-stale" : "already-has-lots";
        reports.Add(new(id, existingStatus, expected, actual, existing.Length, 0, nullMethods, existingIssues));
        continue;
      }
      var ledger = await db.Transactions.AsNoTracking().Where(t => t.WalletId == id).OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToArrayAsync(ct);
      var bookingIds = await db.Bookings.AsNoTracking().Where(b => b.Transaction.WalletId == id)
        .Select(b => new { b.TransactionId, b.Id }).ToArrayAsync(ct);
      var bookings = bookingIds.ToDictionary(b => b.TransactionId, b => b.Id);
      var sources = await db.Payments.AsNoTracking().Where(p => p.WalletId == id)
        .Select(p => new { p.Id, p.Method, p.ExternalReference }).ToArrayAsync(ct);
      var payments = sources.ToDictionary(p => p.Id, p => PaymentSource.FromMethod(p.Method, p.ExternalReference));
      var knownMethods = sources.Where(p => p.Method != null).Select(p => p.Id).ToHashSet();
      var nullMethodDeposits = ledger.Count(t => (TransactionType)t.TransactionType == TransactionType.Deposit
        && (t.PaymentId == null || !knownMethods.Contains(t.PaymentId.Value)));
      var withdrawals = await db.Withdrawals.AsNoTracking().Where(w => w.WalletId == id)
        .Select(w => new { w.Id, w.Amount, w.CreatedAt, w.Status, w.CompletedAt }).ToArrayAsync(ct);
      var usedWithdrawals = new HashSet<Guid>();
      var metadataIssues = new List<ReplayIssue>();
      var rows = ledger.Select(t =>
      {
        var row = t.ToLedgerRow();
        if (bookings.TryGetValue(t.Id, out var bookingId)) row = row with { BookingId = bookingId };
        if (row.Type == TransactionType.WithdrawRequest)
        {
          var candidates = withdrawals.Where(w => !usedWithdrawals.Contains(w.Id) && w.Amount == row.Amount
              && (w.CreatedAt - row.CreatedAt).Duration() < TimeSpan.FromDays(1))
            .OrderBy(w => (w.CreatedAt - row.CreatedAt).Duration()).ThenBy(w => w.Id).ToArray();
          var withdrawal = candidates.FirstOrDefault();
          if (candidates.Length > 1 && (candidates[0].CreatedAt - row.CreatedAt).Duration() == (candidates[1].CreatedAt - row.CreatedAt).Duration())
            metadataIssues.Add(new(row.Id, "Ambiguous withdrawal request identity; wallet skipped"));
          if (withdrawal != null)
          {
            usedWithdrawals.Add(withdrawal.Id);
            row = row with { WithdrawalId = withdrawal.Id, WithdrawalStatus = withdrawal.Status, WithdrawalCompletedAt = withdrawal.CompletedAt };
          }
        }
        return row;
      }).ToArray();
      var replay = LedgerReplay.Replay(id, rows, payments);
      var valid = metadataIssues.Count == 0 && replay.Succeeded && LotEngine.Matches(replay.State, expected);
      var status = valid ? request.DryRun ? "would-apply" : "applied" : metadataIssues.Count > 0 ? "ambiguous" : "mismatch";
      reports.Add(new(id, status, expected, replay.State.Balance, replay.State.Lots.Length, replay.Movements.Length, nullMethodDeposits, replay.Issues.AddRange(metadataIssues)));
      if (!valid || request.DryRun) continue;
      db.WalletLots.AddRange(replay.State.Lots.Select(l => l.ToData()));
      db.LotMovements.AddRange(replay.Movements.Select(m => m.ToData()));
      var links = replay.Links.ToDictionary(l => l.TransactionId);
      foreach (var t in ledger)
      {
        db.Attach(t);
        if (bookings.TryGetValue(t.Id, out var bookingId)) t.BookingId ??= bookingId;
        if (!links.TryGetValue(t.Id, out var link)) continue;
        t.BookingId ??= link.BookingId;
        t.ReversesTransactionId ??= link.ReversesTransactionId;
      }
      await db.SaveChangesAsync(ct);
      await transaction.CommitAsync(ct);
      db.ChangeTracker.Clear();
    }
    return new WalletPiecesBackfillReport(request.DryRun, reports);
  }
}
