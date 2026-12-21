using App.Modules.Transactions.Data;
using App.StartUp.Database;
using Domain;
using Domain.Booking;
using Domain.Timings;
using Domain.Transaction;
using Domain.Wallet.Lots;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Wallets.Data.Lots;

internal record LoadedPiecesReplay(ReplayReport Replay, TransactionData[] Ledger, Dictionary<Guid, Guid> Bookings, int NullMethodDeposits, List<ReplayIssue> MetadataIssues);

// Everything the replay of one wallet reads, fetched for one wallet (Load) or a page of wallets
// (the read-only conversion count).
internal record ReplayBookingRow(Guid WalletId, Guid TransactionId, Guid Id, byte Status, DateTime? CompletedAt, int Direction,
  DateOnly Date, TimeOnly Time, bool Priority, decimal? PriorityFee, DateTime? PrioritizedAt, DateTime CreatedAt);
internal record ReplayPaymentRow(Guid WalletId, Guid Id, string? Method, string ExternalReference);
internal record ReplayWithdrawalRow(Guid WalletId, Guid Id, decimal Amount, DateTime CreatedAt, byte Status, DateTime? CompletedAt);
internal record ReplayInputs(Guid WalletId, TransactionData[] Dated, IReadOnlyDictionary<Guid, DateTime> Credits,
  ReplayBookingRow[] Bookings, ReplayPaymentRow[] Payments, ReplayWithdrawalRow[] Withdrawals);

internal static class WalletPiecesReplay
{
  public static bool CanActivate(LoadedPiecesReplay loaded) =>
    loaded.MetadataIssues.Count == 0 && loaded.Replay.Succeeded
    && !loaded.Replay.Issues.Any(i => i.Reason.StartsWith("Ambiguous", StringComparison.Ordinal)
      || i.Reason.StartsWith("Amount-only", StringComparison.Ordinal));

  public static async Task<LoadedPiecesReplay> Load(MainDbContext db, Guid id, CancellationToken ct = default) =>
    Build((await Fetch(db, [id], ct))[id]);

  public static async Task<Dictionary<Guid, ReplayInputs>> Fetch(MainDbContext db, Guid[] ids, CancellationToken ct = default)
  {
    var dated = await db.Transactions.AsNoTracking().Where(t => ids.Contains(t.WalletId))
      .OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToArrayAsync(ct);
    var paymentIds = dated.Where(t => t.PaymentId != null).Select(t => t.PaymentId!.Value).Distinct().ToArray();
    var credits = paymentIds.Length == 0 ? []
      : await db.PaymentCredits.AsNoTracking().Where(c => paymentIds.Contains(c.PaymentId))
        .ToDictionaryAsync(c => c.PaymentId, c => c.CreatedAt, ct);
    var bookings = await db.Bookings.AsNoTracking().Where(b => ids.Contains(b.Transaction.WalletId))
      .Select(b => new ReplayBookingRow(b.Transaction.WalletId, b.TransactionId, b.Id, b.Status, b.CompletedAt, b.Direction,
        b.Date, b.Time, b.Priority, b.PriorityFee, b.PrioritizedAt, b.CreatedAt)).ToArrayAsync(ct);
    var payments = await db.Payments.AsNoTracking().Where(p => ids.Contains(p.WalletId))
      .Select(p => new ReplayPaymentRow(p.WalletId, p.Id, p.Method, p.ExternalReference)).ToArrayAsync(ct);
    var withdrawals = await db.Withdrawals.AsNoTracking().Where(w => ids.Contains(w.WalletId))
      .Select(w => new ReplayWithdrawalRow(w.WalletId, w.Id, w.Amount, w.CreatedAt, w.Status, w.CompletedAt)).ToArrayAsync(ct);
    var byWallet = dated.ToLookup(t => t.WalletId);
    return ids.Distinct().ToDictionary(id => id, id => new ReplayInputs(id, byWallet[id].ToArray(), credits,
      bookings.Where(b => b.WalletId == id).ToArray(), payments.Where(p => p.WalletId == id).ToArray(),
      withdrawals.Where(w => w.WalletId == id).ToArray()));
  }

  // D1: the train key of a booking, built the way the ledger descriptions are (TransactionGenerator), so
  // it matches a close row's text even when the request row's own text was written in an older format.
  private static string? KeyOfBooking(int direction, DateOnly date, TimeOnly time) =>
    Enum.IsDefined(typeof(TrainDirection), direction)
      ? $"{((TrainDirection)direction).ToHuman()}|{date.ToHuman()}|{time.ToHuman()}" : null;

  // bookingFacts: false replays exactly as before D1 (no Bookings-table outcomes); only the read-only
  // conversion count uses it, to report before vs after. Writes the inferred withdrawal identity onto
  // the fetched ledger rows (the backfill persists it).
  public static LoadedPiecesReplay Build(ReplayInputs input, bool bookingFacts = true)
  {
    var id = input.WalletId;
    var dated = input.Dated;
    var credits = input.Credits;
    // Replay in the order money REALLY moved: a late-credited deposit's row is dated at its paid time
    // (PaymentService.CreditOnce) but only existed from its credit, the immutable credit marker's time
    // (PaymentCredits). Each payment-linked row is replayed at GREATEST(its date, its credit time), so it
    // never funds a spend made before it was credited; its piece is still dated at the row's own date.
    // A stable sort: rows that do not move keep the database order (historical markers carry their row's
    // own time, so nothing historical moves).
    DateTime ReplayAt(TransactionData t) =>
      t.PaymentId is Guid p && credits.TryGetValue(p, out var credited) && credited > t.CreatedAt ? credited : t.CreatedAt;
    var ledger = dated.OrderBy(ReplayAt).ToArray();
    var bookingRows = input.Bookings;
    var bookings = bookingRows.ToDictionary(b => b.TransactionId, b => b.Id);
    // D1: what each booking's row in Bookings says about how it ended
    var facts = bookingFacts
      ? bookingRows.ToDictionary(b => b.Id, b => new BookingFacts((BookStatus)b.Status, b.CompletedAt, KeyOfBooking(b.Direction, b.Date, b.Time)))
      : null;
    // A legacy priority-fee charge row names no booking. Give it one, in memory only (to read that
    // booking's outcome when its refund is replayed): a priority booking on the same train with the
    // same fee, created before the charge, not yet paired: the one whose prioritized time is nearest
    // the charge when that is unique, else the oldest (charges pair with their bookings in order).
    // A wrong pairing between two such bookings can only move which piece a fee refund returns to,
    // never an amount: the wallet must still match to the cent. A pairing made by order alone is never
    // persisted as lineage (guessedCharges).
    var chargeBookings = new Dictionary<Guid, Guid>();
    var guessedCharges = new HashSet<Guid>();
    if (facts != null)
    {
      var claimed = new HashSet<Guid>();
      foreach (var charge in ledger.Where(t => t.TransactionType == (short)TransactionType.PriorityFee
        && t.From == Accounts.Usable.DisplayName && t.BookingId == null && t.ReversesTransactionId == null))
      {
        var key = LedgerReplay.KeyOf(charge.Description);
        var candidates = bookingRows.Where(b => b.Priority && b.PriorityFee == charge.Amount && !claimed.Contains(b.Id)
            && key != null && facts[b.Id].Key == key && b.CreatedAt <= charge.CreatedAt + LedgerReplay.FinishTolerance)
          .OrderBy(b => b.CreatedAt).ThenBy(b => b.Id).ToArray();
        if (candidates.Length == 0) continue;
        TimeSpan Gap(ReplayBookingRow b) => (b.PrioritizedAt!.Value - charge.CreatedAt).Duration();
        var timed = candidates.Where(b => b.PrioritizedAt != null && Gap(b) <= LedgerReplay.FinishTolerance).OrderBy(Gap).ToArray();
        var exact = timed.Length == 1 || (timed.Length > 1 && Gap(timed[0]) < Gap(timed[1]));
        var pick = exact ? timed[0] : candidates[0];
        if (!exact && candidates.Length > 1) guessedCharges.Add(charge.Id);
        claimed.Add(pick.Id);
        chargeBookings[charge.Id] = pick.Id;
      }
    }
    var sources = input.Payments;
    var payments = sources.ToDictionary(p => p.Id, p => PaymentSource.FromMethod(p.Method, p.ExternalReference));
    var knownMethods = sources.Where(p => p.Method != null).Select(p => p.Id).ToHashSet();
    var nullMethodDeposits = ledger.Count(t => (TransactionType)t.TransactionType == TransactionType.Deposit
      && (t.PaymentId == null || !knownMethods.Contains(t.PaymentId.Value)));
    var withdrawals = input.Withdrawals;
    var explicitRequests = ledger.Where(t => t.TransactionType == (short)TransactionType.WithdrawRequest && t.WithdrawalId != null).ToArray();
    var usedWithdrawals = explicitRequests.Select(t => t.WithdrawalId!.Value).ToHashSet();
    var metadataIssues = explicitRequests.GroupBy(t => t.WithdrawalId).Where(g => g.Count() > 1)
      .SelectMany(g => g.Select(t => new ReplayIssue(t.Id, "Duplicate explicit withdrawal request identity; wallet skipped"))).ToList();
    var rows = ledger.Select(t =>
    {
      var row = t.ToLedgerRow();
      if (bookings.TryGetValue(t.Id, out var bookingId)) row = row with { BookingId = bookingId };
      else if (chargeBookings.TryGetValue(t.Id, out var chargeBooking)) row = row with { BookingId = chargeBooking };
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
    var replay = LedgerReplay.Replay(id, rows, payments, facts, guessedCharges);
    return new(replay, ledger, bookings, nullMethodDeposits, metadataIssues);
  }
}
