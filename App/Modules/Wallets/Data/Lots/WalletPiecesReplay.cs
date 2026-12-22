using System.Collections.Immutable;
using System.Globalization;
using App.Modules.Timings.Data;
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
  DateOnly Date, TimeOnly Time, bool Priority, decimal? PriorityFee, DateTime? PrioritizedAt, DateTime CreatedAt, DateTime? LastBuyingAt);
internal record ReplayPaymentRow(Guid WalletId, Guid Id, string? Method, string ExternalReference);
internal record ReplayWithdrawalRow(Guid WalletId, Guid Id, decimal Amount, DateTime CreatedAt, byte Status, DateTime? CompletedAt);
internal record ReplayInputs(Guid WalletId, TransactionData[] Dated, IReadOnlyDictionary<Guid, DateTime> Credits,
  ReplayBookingRow[] Bookings, ReplayPaymentRow[] Payments, ReplayWithdrawalRow[] Withdrawals);

// The replay's rules by release: the Bookings links (#133), the twins rule (#137), the proof pass.
public enum ReplayRules { Bookings, Twins, Proofs }

internal static class WalletPiecesReplay
{
  public static bool CanActivate(LoadedPiecesReplay loaded) =>
    loaded.MetadataIssues.Count == 0 && !LedgerReplay.Refused(loaded.Replay) && HydrationAgrees(loaded);

  // Twins (LedgerReplay.Twin) persist no link, so after activation the live code finds which hold an
  // unlinked close released from the persisted movements alone (LotStateHydrator). A wallet settled by
  // the twins rule or by the proof pass (whose "Booking Restored" holds the hydrator reads as a second
  // start of one booking) activates only if that read-back gives the same open booking reserves (ids and
  // pieces), the same completed bookings (ids only: an unlinked termination is not read back) and the
  // same live-refundable fee charges (those that name their booking) as the replay; otherwise a later
  // live operation on one of them would find the wrong hold. Other wallets are not checked (unchanged).
  public static bool HydrationAgrees(LoadedPiecesReplay loaded)
  {
    var replay = loaded.Replay;
    if (!replay.Succeeded || !(replay.Proven || replay.Issues.Any(i => i.Reason == LedgerReplay.IdenticalReason))) return true;
    // the ledger as the activation leaves it (WalletPiecesWriter.ApplyLinks / WalletPiecesBackfill), on copies
    var links = replay.Links.ToDictionary(l => l.TransactionId);
    var rows = loaded.Ledger.ToDictionary(t => t.Id, t =>
    {
      var copy = new TransactionData
      {
        Id = t.Id, WalletId = t.WalletId, CreatedAt = t.CreatedAt, Name = t.Name, Description = t.Description,
        TransactionType = t.TransactionType, Amount = t.Amount, From = t.From, To = t.To, PaymentId = t.PaymentId,
        BookingId = t.BookingId, ReversesTransactionId = t.ReversesTransactionId, WithdrawalId = t.WithdrawalId,
      };
      if (loaded.Bookings.TryGetValue(t.Id, out var booking)) copy.BookingId ??= booking;
      if (links.TryGetValue(t.Id, out var link))
      {
        copy.BookingId ??= link.BookingId;
        copy.ReversesTransactionId ??= link.ReversesTransactionId;
      }
      return copy;
    });
    var movements = replay.Movements.Select(m =>
    {
      var data = m.ToData();
      data.Transaction = rows[m.TransactionId];
      return data;
    }).ToArray();
    LotState read;
    try
    {
      read = LotStateHydrator.Hydrate(replay.State.WalletId, replay.State.Balance, replay.State.Lots, movements);
    }
    catch (InvalidOperationException)
    {
      return false;
    }
    static string Pieces(ImmutableArray<LotSlice> slices) => string.Join(",", slices.GroupBy(s => s.LotId).OrderBy(g => g.Key)
      .Select(g => $"{g.Key}:{g.Sum(s => s.Amount).ToString(CultureInfo.InvariantCulture)}"));
    static bool Same(IReadOnlyDictionary<Guid, ImmutableArray<LotSlice>> a, IReadOnlyDictionary<Guid, ImmutableArray<LotSlice>> b) =>
      a.Count == b.Count && a.All(e => b.TryGetValue(e.Key, out var other) && Pieces(e.Value) == Pieces(other));
    var refundable = rows.Values.Where(t => t.TransactionType == (short)TransactionType.PriorityFee && t.BookingId != null)
      .Select(t => t.Id).ToHashSet();
    // the engine keeps every ENDED booking in CollectedBookings (a cancelled one with no slices); the
    // hydrator keeps the completed ones. Every hydrated completion must be an ended booking of the replay,
    // and every replay booking still holding collected money must be hydrated as completed.
    var completed = read.CollectedBookings.Keys.ToHashSet();
    return Same(read.Bookings, replay.State.Bookings)
      && completed.All(replay.State.CollectedBookings.ContainsKey)
      && replay.State.CollectedBookings.Where(e => !e.Value.IsEmpty).All(e => completed.Contains(e.Key))
      && Same(read.PriorityFees.Where(e => refundable.Contains(e.Key)).ToDictionary(),
        replay.State.PriorityFees.Where(e => refundable.Contains(e.Key)).ToDictionary());
  }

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
        b.Date, b.Time, b.Priority, b.PriorityFee, b.PrioritizedAt, b.CreatedAt, b.LastBuyingAt)).ToArrayAsync(ct);
    var payments = await db.Payments.AsNoTracking().Where(p => ids.Contains(p.WalletId))
      .Select(p => new ReplayPaymentRow(p.WalletId, p.Id, p.Method, p.ExternalReference)).ToArrayAsync(ct);
    var withdrawals = await db.Withdrawals.AsNoTracking().Where(w => ids.Contains(w.WalletId))
      .Select(w => new ReplayWithdrawalRow(w.WalletId, w.Id, w.Amount, w.CreatedAt, w.Status, w.CompletedAt)).ToArrayAsync(ct);
    var byWallet = dated.ToLookup(t => t.WalletId);
    return ids.Distinct().ToDictionary(id => id, id => new ReplayInputs(id, byWallet[id].ToArray(), credits,
      bookings.Where(b => b.WalletId == id).ToArray(), payments.Where(p => p.WalletId == id).ToArray(),
      withdrawals.Where(w => w.WalletId == id).ToArray()));
  }

  // The train key of a booking, built the way the ledger descriptions are (TransactionGenerator), so it
  // matches a close row's text even when the request row's own text was written in an older format.
  private static string? TrainOfBooking(int direction, DateOnly date, TimeOnly time) =>
    Enum.GetValues<TrainDirection>().Where(d => d.ToData() == direction).Select(d => $"{d.ToHuman()}|{date.ToHuman()}|{time.ToHuman()}").FirstOrDefault();

  // The plain replay's key (D1), kept exactly as released: it reads the stored direction (1, 2) as the
  // enum (0, 1), so it names the other direction for 1 and no train for 2, and hardly ever matches a row.
  // Correcting it here could change how a wallet the plain replay accepts is settled; only the proof pass,
  // which runs where the plain replay refuses, reads the right train (TrainOfBooking).
  private static string? KeyOfBooking(int direction, DateOnly date, TimeOnly time) =>
    Enum.IsDefined(typeof(TrainDirection), direction)
      ? $"{((TrainDirection)direction).ToHuman()}|{date.ToHuman()}|{time.ToHuman()}" : null;

  // rules: replay exactly as an earlier release did; twinsNewestFirst settles twins with the newest
  // candidate (verification only). Only the read-only conversion count sets either. Writes the inferred
  // withdrawal identity onto the fetched ledger rows (the backfill persists it).
  public static LoadedPiecesReplay Build(ReplayInputs input, ReplayRules rules = ReplayRules.Proofs, bool twinsNewestFirst = false)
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
    var facts = bookingRows.ToDictionary(b => b.Id, b => new BookingFacts((BookStatus)b.Status, b.CompletedAt, KeyOfBooking(b.Direction, b.Date, b.Time)));
    // A legacy priority-fee charge row names no booking. Give it one, in memory only (to read that
    // booking's outcome when its refund is replayed): a priority booking on the same train with the
    // same fee, created before the charge, not yet paired: the one whose prioritized time is nearest
    // the charge when that is unique, else the oldest (charges pair with their bookings in order).
    // A wrong pairing between two such bookings can only move which piece a fee refund returns to,
    // never an amount: the wallet must still match to the cent. A pairing made by order alone is never
    // persisted as lineage (guessedCharges).
    var chargeBookings = new Dictionary<Guid, Guid>();
    var guessedCharges = new HashSet<Guid>();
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
    var paired = rows.Select(r => chargeBookings.TryGetValue(r.Id, out var booking) ? r with { BookingId = booking } : r).ToArray();
    var replay = LedgerReplay.Replay(id, paired, payments, facts, guessedCharges, rules != ReplayRules.Bookings, twinsNewestFirst);
    if (rules == ReplayRules.Proofs)
      replay = LedgerReplay.WithProofs(replay, id, rows, payments,
        bookingRows.ToDictionary(b => b.Id, b => new BookingFacts((BookStatus)b.Status, b.CompletedAt, TrainOfBooking(b.Direction, b.Date, b.Time))),
        bookingRows.ToDictionary(b => b.Id, b => new BookingEvidence(b.TransactionId, b.LastBuyingAt, b.PrioritizedAt, b.Priority ? b.PriorityFee : null)),
        twinsNewestFirst);
    return new(replay, ledger, bookings, nullMethodDeposits, metadataIssues);
  }
}
