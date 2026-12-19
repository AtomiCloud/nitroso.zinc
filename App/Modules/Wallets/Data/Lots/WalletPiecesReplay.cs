using App.Modules.Transactions.Data;
using App.StartUp.Database;
using Domain.Transaction;
using Domain.Wallet.Lots;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Wallets.Data.Lots;

internal record LoadedPiecesReplay(ReplayReport Replay, TransactionData[] Ledger, Dictionary<Guid, Guid> Bookings, int NullMethodDeposits, List<ReplayIssue> MetadataIssues);

internal static class WalletPiecesReplay
{
  public static bool CanActivate(LoadedPiecesReplay loaded) =>
    loaded.MetadataIssues.Count == 0 && loaded.Replay.Succeeded
    && !loaded.Replay.Issues.Any(i => i.Reason.StartsWith("Ambiguous", StringComparison.Ordinal)
      || i.Reason.StartsWith("Amount-only", StringComparison.Ordinal));

  public static async Task<LoadedPiecesReplay> Load(MainDbContext db, Guid id, CancellationToken ct = default)
  {
    var dated = await db.Transactions.AsNoTracking().Where(t => t.WalletId == id).OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToArrayAsync(ct);
    // Replay in the order money REALLY moved: a late-credited deposit's row is dated at its paid time
    // (PaymentService.CreditOnce) but only existed from its credit, the immutable credit marker's time
    // (PaymentCredits). Each payment-linked row is replayed at GREATEST(its date, its credit time), so it
    // never funds a spend made before it was credited; its piece is still dated at the row's own date.
    // A stable sort: rows that do not move keep the database order (historical markers carry their row's
    // own time, so nothing historical moves).
    var paymentIds = dated.Where(t => t.PaymentId != null).Select(t => t.PaymentId!.Value).ToArray();
    var credits = paymentIds.Length == 0 ? new Dictionary<Guid, DateTime>()
      : await db.PaymentCredits.AsNoTracking().Where(c => paymentIds.Contains(c.PaymentId))
        .ToDictionaryAsync(c => c.PaymentId, c => c.CreatedAt, ct);
    DateTime ReplayAt(TransactionData t) =>
      t.PaymentId is Guid p && credits.TryGetValue(p, out var credited) && credited > t.CreatedAt ? credited : t.CreatedAt;
    var ledger = dated.OrderBy(ReplayAt).ToArray();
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
    var explicitRequests = ledger.Where(t => t.TransactionType == (short)TransactionType.WithdrawRequest && t.WithdrawalId != null).ToArray();
    var usedWithdrawals = explicitRequests.Select(t => t.WithdrawalId!.Value).ToHashSet();
    var metadataIssues = explicitRequests.GroupBy(t => t.WithdrawalId).Where(g => g.Count() > 1)
      .SelectMany(g => g.Select(t => new ReplayIssue(t.Id, "Duplicate explicit withdrawal request identity; wallet skipped"))).ToList();
    var rows = ledger.Select(t =>
    {
      var row = t.ToLedgerRow();
      if (bookings.TryGetValue(t.Id, out var bookingId)) row = row with { BookingId = bookingId };
      if (row.Type == TransactionType.WithdrawRequest && row.WithdrawalId == null)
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
      t.WithdrawalId = row.WithdrawalId;
      return row;
    }).ToArray();
    var replay = LedgerReplay.Replay(id, rows, payments);
    return new(replay, ledger, bookings, nullMethodDeposits, metadataIssues);
  }
}
