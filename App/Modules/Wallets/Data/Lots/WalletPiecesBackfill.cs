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
  // A wallet with no pieces that a money operation marked PiecesBroken (with pieces ON, every money
  // operation on a wallet the replay refused marks it) is skipped ("broken"), unless this is set: then it
  // is activated like any other wallet (and PiecesBroken cleared) once the replay converts it exactly and
  // none of its withdrawals is still in flight ("broken-withdrawal-open" otherwise: run it again later).
  public bool ReactivateBroken { get; init; }
}
public record WalletPiecesBackfillWallet(Guid WalletId, string Status, WalletRecord Expected,
  WalletRecord Replayed, int Lots, int Movements, int NullMethodDeposits, IReadOnlyList<ReplayIssue> Issues);
public record WalletPiecesBackfillReport(bool DryRun, IReadOnlyList<WalletPiecesBackfillWallet> Wallets);

// This runner has no gateway dependency: deposit sources come from ledger-linked
// Payment.Method, including payments whose status has regressed. It is invoked
// explicitly by an admin; it never runs on startup.
public class WalletPiecesBackfill(MainDbContext db, Domain.Audit.IAdminAuditLog? audit = null)
{
  // Completed, Rejected, Cancel: the withdrawal holds no reserve any more. (A Completed payout that fails
  // after settlement goes to RequireManualIntervention; its wallet then waits for a human to resolve it.)
  public static readonly byte[] FinalWithdrawalStatuses =
  [
    (byte)Domain.Withdrawal.WithdrawStatus.Completed, (byte)Domain.Withdrawal.WithdrawStatus.Rejected,
    (byte)Domain.Withdrawal.WithdrawStatus.Cancel,
  ];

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
      // Never activated but marked broken: its pieces were never written, so the ledger replay below is its
      // whole truth, exactly as for a wallet never marked. Writing lots while it stays broken would leave
      // them stale (broken wallets move money without pieces), so it is skipped unless asked to reactivate;
      // a withdrawal still in flight waits until it is final.
      if (wallet.PiecesBroken)
      {
        var open = request.ReactivateBroken && (wallet.WithdrawReserve != 0
          || await db.Withdrawals.AnyAsync(w => w.WalletId == id && !FinalWithdrawalStatuses.Contains(w.Status), ct));
        if (!request.ReactivateBroken || open)
        {
          reports.Add(new(id, open ? "broken-withdrawal-open" : "broken", expected,
            new WalletRecord { Usable = 0, BookingReserve = 0, WithdrawReserve = 0 }, 0, 0, 0, []));
          continue;
        }
      }
      var loaded = await WalletPiecesReplay.Load(db, id, ct);
      var (replay, ledger, bookings, nullMethodDeposits, metadataIssues) = loaded;
      var valid = WalletPiecesReplay.CanActivate(loaded) && LotEngine.Matches(replay.State, expected);
      var status = !valid ? !WalletPiecesReplay.CanActivate(loaded) ? "ambiguous" : "mismatch"
        : wallet.PiecesBroken ? request.DryRun ? "would-reactivate" : "reactivated"
        : request.DryRun ? "would-apply" : "applied";
      reports.Add(new(id, status, expected, replay.State.Balance, replay.State.Lots.Length, replay.Movements.Length, nullMethodDeposits, replay.Issues.AddRange(metadataIssues)));
      if (!valid || request.DryRun) continue;
      // A physical wallet UPDATE is required in addition to the row lock. A
      // RepeatableRead live request that took its snapshot before this bulk
      // commit must get 40001, rather than replaying an invisible set of lots.
      await db.Wallets.Where(w => w.Id == id).ExecuteUpdateAsync(
        setters => setters.SetProperty(w => w.PiecesVersion, 1).SetProperty(w => w.PiecesBroken, false), ct);
      db.WalletLots.AddRange(replay.State.Lots.Select(l => l.ToData()));
      db.LotMovements.AddRange(replay.Movements.Select(m => m.ToData()));
      var links = replay.Links.ToDictionary(l => l.TransactionId);
      foreach (var t in ledger)
      {
        db.Attach(t);
        if (t.WithdrawalId != null) db.Entry(t).Property(x => x.WithdrawalId).IsModified = true;
        if (bookings.TryGetValue(t.Id, out var bookingId)) t.BookingId ??= bookingId;
        if (!links.TryGetValue(t.Id, out var link)) continue;
        t.BookingId ??= link.BookingId;
        t.ReversesTransactionId ??= link.ReversesTransactionId;
      }
      await db.SaveChangesAsync(ct);
      // the admin activation of the wallet's pieces (lots relabel its whole balance): audited per wallet,
      // in the wallet's own transaction
      var recorded = await Domain.Audit.AdminAuditExtensions.RecordOrSkip(audit, new Domain.Audit.AdminAuditEntry
      {
        Type = Domain.Audit.AdminAuditTypes.WalletPiecesBackfill, Outcome = wallet.PiecesBroken ? "reactivated" : "applied",
        WalletId = id, UserId = wallet.UserId,
        Amount = expected.Usable + expected.BookingReserve + expected.WithdrawReserve,
        Details = new Dictionary<string, string?>
        {
          ["lots"] = replay.State.Lots.Length.ToString(), ["movements"] = replay.Movements.Length.ToString(),
          ["usable"] = Domain.Audit.AdminAuditEntry.Money(expected.Usable),
          ["bookingReserve"] = Domain.Audit.AdminAuditEntry.Money(expected.BookingReserve),
          ["withdrawReserve"] = Domain.Audit.AdminAuditEntry.Money(expected.WithdrawReserve),
        },
      });
      if (recorded.IsFailure())
      {
        db.ChangeTracker.Clear();
        return recorded.FailureOrDefault()!;
      }
      await transaction.CommitAsync(ct);
      db.ChangeTracker.Clear();
    }
    return new WalletPiecesBackfillReport(request.DryRun, reports);
  }
}
