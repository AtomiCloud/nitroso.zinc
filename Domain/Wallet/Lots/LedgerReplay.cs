using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using CSharp_Result;
using Domain.Booking;
using Domain.Transaction;

namespace Domain.Wallet.Lots;

public record LedgerRow(Guid Id, TransactionType Type, decimal Amount, string From, string To,
  string Description, Guid? PaymentId, DateTime CreatedAt, Guid? BookingId = null,
  Guid? ReversesTransactionId = null, Guid? WithdrawalId = null, byte? WithdrawalStatus = null,
  DateTime? WithdrawalCompletedAt = null);
public record PaymentSource(LotSource Source, string? CardIntent = null)
{
  public static PaymentSource FromMethod(string? method, string? intent = null) => new(method?.ToLowerInvariant() switch
  {
    "card" or "googlepay" or "airi" => LotSource.Card,
    "pay_now" => LotSource.PayNow,
    _ => LotSource.Unknown,
  }, intent);
}
public record ReplayIssue(Guid TransactionId, string Reason);
// What the Bookings table says about one booking (D1): its final status, when it reached it
// (Bookings.CompletedAt: stamped by every end state, cleared by a revert) and its train key in the
// same "direction|date|time" shape as LedgerReplay.KeyOf. Lets the replay tell apart historical close
// rows that carry no BookingId.
public record BookingFacts(BookStatus Status, DateTime? FinishedAt, string? Key);
public record ReplayLink(Guid TransactionId, Guid? BookingId, Guid? ReversesTransactionId);
public record ReplayReport(LotState State, ImmutableArray<LotMovement> Movements,
  ImmutableArray<ReplayIssue> Issues, ImmutableArray<ReplayLink> Links, bool Succeeded)
{
  // settled by the proof pass (LedgerReplay.WithProofs), not by the plain replay
  public bool Proven { get; init; }
}

public static class LedgerReplay
{
  private record Open(LedgerRow Row, string? Key, Guid Id, Guid? SettlementId = null, bool LineageKnown = true);
  // A booking's own close row and its CompletedAt are written by one request: seconds apart at most.
  public static readonly TimeSpan FinishTolerance = TimeSpan.FromMinutes(2);
  public const string InterchangeableReason = "Interchangeable legacy bookings (same train, amount and outcome); FIFO match";
  public const string OutcomeReason = "Legacy close row linked by its booking's recorded outcome";
  // Twins: see Twin() in Replay. Never starts with "Ambiguous" or "Amount-only", so it does not block activation.
  public const string IdenticalReason = "Identical legacy holdings (same train, amount, booking facts and pieces); FIFO match, lineage not persisted";
  // The proof pass (LedgerProofs). None of these blocks an activation.
  public const string FeeProofReason = "Legacy fee refund proven: same passenger, and its booking was closed by the same request";
  public const string PurchaseProofReason = "Legacy completion proven: every other candidate's purchase started after it";
  public const string EliminationProofReason = "Legacy close row proven: every other candidate's booking ended in another way, and this one has no Bookings row";
  public const string RestoredProofReason = "Restored booking proven: the only booking on that train an earlier duplicate refund closed";
  public static readonly ImmutableArray<string> ProofReasons = [FeeProofReason, PurchaseProofReason, EliminationProofReason, RestoredProofReason];
  private static readonly TransactionType[] FinalRows = [TransactionType.BookingComplete, TransactionType.BookingRefund,
    TransactionType.BookingCancel, TransactionType.BookingDuplicate, TransactionType.BookingTerminated];
  private const string ContradictionReason = "Ambiguous: the ledger contradicts what the bookings record";
  // diagnostic only (never blocks, never persisted): why a legacy close row stayed ambiguous, as counts
  // and enum words, no ids or amounts. The read-only conversion count groups refused wallets by it.
  public const string ShapePrefix = "Shape: ";
  private static readonly Regex BookingKey = new(@"direction '([^']+)' on (.+?) at (\d{1,2}:\d{2}(?: [AP]M)?)", RegexOptions.CultureInvariant);
  private static readonly Regex WithdrawalAmount = new(@"withdrawal request of SGD ([0-9]+(?:\.[0-9]+)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
  public static string? KeyOf(string description)
  {
    var m = BookingKey.Match(description);
    return m.Success ? $"{m.Groups[1].Value}|{m.Groups[2].Value}|{m.Groups[3].Value}" : null;
  }

  // a row the replay could only guess, or a replay that stopped: the wallet stays on the classic form
  public static bool Refuses(ReplayIssue issue) => issue.Reason.StartsWith("Ambiguous", StringComparison.Ordinal)
    || issue.Reason.StartsWith("Amount-only", StringComparison.Ordinal);
  public static bool Refused(ReplayReport report) => !report.Succeeded || report.Issues.Any(Refuses);
  // the type of the last ledger row of a booking with this status; null while it is still open
  private static TransactionType? FinalRow(BookStatus status) => status switch
  {
    BookStatus.Completed => TransactionType.BookingComplete,
    BookStatus.Refunded => TransactionType.BookingRefund,
    BookStatus.Cancelled => TransactionType.BookingCancel,
    BookStatus.Duplicate => TransactionType.BookingDuplicate,
    BookStatus.Terminated => TransactionType.BookingTerminated,
    _ => null,
  };
  // money the replay could not attribute and credited as an Unknown piece
  private static bool Unexplained(ReplayIssue issue) => issue.Reason.EndsWith("credited as Unknown", StringComparison.Ordinal);

  // The proof pass: only where the plain replay REFUSES the wallet, replay it again with LedgerProofs. So no
  // wallet the plain replay accepts can change, by construction. The second replay counts only when it
  // explains everything: no row guessed, contradicted or credited as Unknown; otherwise the plain replay's
  // refusal stands as it was. A wallet with a booking that was moved to another train is left refused: its
  // rows name two trains. rows: the ledger with only the booking ids the database holds.
  public static ReplayReport WithProofs(ReplayReport plain, Guid walletId, IReadOnlyList<LedgerRow> rows, IReadOnlyDictionary<Guid, PaymentSource> payments,
    IReadOnlyDictionary<Guid, BookingFacts> facts, IReadOnlyDictionary<Guid, BookingEvidence> evidence, bool twinsNewestFirst = false)
  {
    if (!Refused(plain)) return plain;
    var proofs = new LedgerProofs(rows, facts, evidence);
    if (proofs.Moved) return plain;
    var proven = Replay(walletId, proofs.Rows, payments, facts, twinsNewestFirst: twinsNewestFirst, proofs: proofs);
    return Refused(proven) || proven.Issues.Any(Unexplained) ? plain : proven with { Proven = true };
  }

  // Callers supply ledger order (CreatedAt, Id for the database backfill).
  // Explicit identities win; legacy descriptions match key + amount, then amount.
  // identicalHoldings: false replays exactly as before the twins rule (the read-only conversion count's
  // "before" column). twinsNewestFirst: verification only (tests and the count): settle twins with the
  // NEWEST candidate instead of the oldest; the persisted result (lots, movements, links) must not change.
  // proofs: only WithProofs passes them.
  public static ReplayReport Replay(Guid walletId, IEnumerable<LedgerRow> rows, IReadOnlyDictionary<Guid, PaymentSource> payments,
    IReadOnlyDictionary<Guid, BookingFacts>? facts = null, IReadOnlySet<Guid>? inferredBookingRows = null,
    bool identicalHoldings = true, bool twinsNewestFirst = false, LedgerProofs? proofs = null)
  {
    var all = rows.ToArray();
    var state = new LotState(walletId);
    var movements = ImmutableArray.CreateBuilder<LotMovement>();
    var issues = ImmutableArray.CreateBuilder<ReplayIssue>();
    var links = ImmutableArray.CreateBuilder<ReplayLink>();
    var bookings = new List<Open>();
    var collected = new List<Open>();
    var priority = new List<Open>();
    var withdrawals = new List<Open>();
    // proof pass: the bookings a duplicate refund closed, until a "Booking Restored" row puts them back
    var duplicated = new List<Open>();
    // proof pass: the last row the replay gave to each booking (null: that row names the booking itself)
    var lastRow = new Dictionary<Guid, TransactionType?>();
    var withdrawalParts = new Dictionary<Guid, TransactionType>();
    var authoritative = true;
    void Taint(List<Open> list, IEnumerable<Open> affected)
    {
      var ids = affected.Select(o => o.Id).ToHashSet();
      for (var i = 0; i < list.Count; i++)
        if (ids.Contains(list[i].Id)) list[i] = list[i] with { LineageKnown = false };
    }
    BookingFacts? FactsOf(Open o) =>
      facts != null && o.Row.BookingId is Guid b && facts.TryGetValue(b, out var f) ? f : null;
    // D1: each booking's OWN final row. A booking's final close row (Complete for Completed, Refund for
    // Refunded, Cancel, Duplicate, Terminated) and its Bookings.CompletedAt are written by one request:
    // the legacy row of that type, same train and amount, nearest its end time (within the tolerance). The
    // row is written first, so the proof pass never takes one from after the end time: that is the next
    // booking's.
    var ownRow = new Dictionary<Guid, Guid>();
    var claims = new Dictionary<Guid, int>();
    if (facts != null)
    {
      var requests = all.Where(r => r.Type == TransactionType.BookingRequest && r.BookingId != null)
        .GroupBy(r => r.BookingId!.Value).ToDictionary(g => g.Key, g => g.First());
      foreach (var (booking, f) in facts)
      {
        var type = FinalRow(f.Status);
        if (type == null || f.FinishedAt is not DateTime at || !requests.TryGetValue(booking, out var request)) continue;
        var requestKey = KeyOf(request.Description);
        var own = all.Where(r => r.Type == type && r.BookingId == null && r.ReversesTransactionId == null
            && (type == TransactionType.BookingTerminated || r.Amount == request.Amount)
            && KeyOf(r.Description) is string k && (k == requestKey || k == f.Key)
            && (r.CreatedAt - at).Duration() <= (proofs == null ? FinishTolerance : LedgerProofs.RequestTolerance)
            && (proofs == null || r.CreatedAt <= at))
          .OrderBy(r => (r.CreatedAt - at).Duration()).FirstOrDefault();
        if (own == null) continue;
        ownRow[booking] = own.Id;
        claims[own.Id] = claims.GetValueOrDefault(own.Id) + 1;
      }
    }
    // what a candidate holds, by piece source: two candidates are only interchangeable when returning
    // either one's pieces would give the same kinds of money back
    string Holding(Open o)
    {
      var slices = state.Bookings.TryGetValue(o.Id, out var b) ? b
        : state.PriorityFees.TryGetValue(o.Id, out var p) ? p
        : state.CollectedBookings.TryGetValue(o.Id, out var c) ? c : [];
      return string.Join(",", slices.GroupBy(x => state.Lots.FirstOrDefault(l => l.Id == x.LotId)?.Source)
        .OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Sum(x => x.Amount)}"));
    }
    // what a candidate holds, piece by piece (lot id and amount): stricter than Holding
    string Pieces(Open o)
    {
      var slices = state.Bookings.TryGetValue(o.Id, out var b) ? b
        : state.PriorityFees.TryGetValue(o.Id, out var p) ? p
        : state.CollectedBookings.TryGetValue(o.Id, out var c) ? c : [];
      return string.Join(",", slices.GroupBy(x => x.LotId).OrderBy(g => g.Key)
        .Select(g => $"{g.Key}:{g.Sum(x => x.Amount).ToString(CultureInfo.InvariantCulture)}"));
    }
    // every identity a close or refund row names explicitly (BookingId, ReversesTransactionId)
    var named = all.Where(r => r.Type is TransactionType.BookingComplete or TransactionType.BookingRefund
        or TransactionType.BookingCancel or TransactionType.BookingDuplicate or TransactionType.BookingTerminated
        || (r.Type == TransactionType.PriorityFee && r.From != Accounts.Usable.DisplayName))
      .SelectMany(r => new[] { r.BookingId, r.ReversesTransactionId }).OfType<Guid>().ToHashSet();
    // Twins: an unlinked legacy row whose candidates are indistinguishable. Every candidate has the same
    // train key, the same amount, the same Bookings facts (all absent, or equal: status, end time, train)
    // and holds EXACTLY the same pieces (same lot, same amount). Whichever one the row closes, the same
    // slices move between the same containers of the same lots, so the pieces cannot differ now; and as
    // the survivors stay indistinguishable (equal facts, key, amount and pieces), no later decision can
    // tell which one is left, so they cannot differ later either (see LedgerReplayTwinTests). Refused
    // (null) when any candidate:
    //   - is named explicitly by some close or refund row (it is not interchangeable: that row needs IT);
    //   - has a booking that can still move live (Pending, Buying, or Completed and so still terminable):
    //     a later live operation would name it by its booking id.
    // The match is FIFO, every candidate's lineage becomes unknown (no link is persisted for any of
    // them) and a survivor is never FIFO-matched by kind alone later (Settle).
    Open? Twin(Open[] candidates)
    {
      if (!identicalHoldings || facts == null || candidates.Length < 2) return null;
      var first = candidates[0];
      var firstFacts = FactsOf(first);
      var pieces = Pieces(first);
      if (first.Key == null || !candidates.All(o => o.Key == first.Key && o.Row.Amount == first.Row.Amount
          && Equals(FactsOf(o), firstFacts) && Pieces(o) == pieces))
        return null;
      if (firstFacts != null && firstFacts.Status is not (BookStatus.Cancelled or BookStatus.Refunded
          or BookStatus.Duplicate or BookStatus.Terminated))
        return null;
      if (candidates.Any(o => named.Contains(o.Row.Id) || (o.Row.BookingId is Guid b && named.Contains(b))
          || (o.SettlementId is Guid s && named.Contains(s))))
        return null;
      return twinsNewestFirst ? candidates[^1] : first;
    }
    void Shape(Open[] candidates, LedgerRow row, BookStatus[]? outcomes)
    {
      if (facts == null) return;
      var n = candidates.Length > 4 ? "5+" : candidates.Length.ToString(CultureInfo.InvariantCulture);
      var statuses = string.Join("+", candidates.Select(o => FactsOf(o)?.Status.ToString() ?? "NoBooking").Distinct().Order(StringComparer.Ordinal));
      var ended = candidates.All(o => FactsOf(o)?.FinishedAt != null) ? "all" : candidates.Any(o => FactsOf(o)?.FinishedAt != null) ? "some" : "none";
      var compatible = outcomes == null ? "-" : Math.Min(candidates.Count(o => FactsOf(o) is { } f && outcomes.Contains(f.Status)), 5).ToString(CultureInfo.InvariantCulture);
      var owners = Math.Min(candidates.Count(o => o.Row.BookingId is Guid b && ownRow.TryGetValue(b, out var own) && own == row.Id), 5);
      var holdings = candidates.Select(Holding).Distinct().Count() == 1 ? "same" : "different";
      // the twins rule's own test: the same kind of money can still sit on different pieces (lots)
      var pieces = candidates.Select(Pieces).Distinct().Count() == 1 ? "same" : "different";
      issues.Add(new(row.Id, $"{ShapePrefix}{row.Type}; candidates {n}; statuses {statuses}; ended {ended}; compatible {compatible}; own row {owners}; holdings {holdings}; pieces {pieces}"));
    }
    // D1: settle a legacy close row (no BookingId, no ReversesTransactionId) among open candidates with
    // the Bookings table. Only when EVERY candidate's booking is known:
    //   1. keep the bookings whose final status can follow this row (outcomes). A booking whose final
    //      status IS this kind of row (final) and whose end time is known must have ended with THIS row
    //      (its own row, above). Any other booking that ended well before this row cannot be closed by it;
    //   2. the one candidate whose own row this is, or the only one left;
    //   3. several, all on the same train with the same amount, final status and kinds of pieces held:
    //      interchangeable, FIFO.
    // Anything else returns null and the caller keeps today's refusal. The proof pass stops at 2: it never
    // guesses. Amounts are equal by construction and the wallet must still match to the cent afterwards:
    // this only decides labels.
    (Open Match, string Reason)? Settle(Open[] candidates, LedgerRow row, BookStatus[] outcomes, BookStatus[] final)
    {
      if (facts == null || candidates.Length == 0) return null;
      // Proof pass: a hold whose booking was deleted (2024) stays a candidate, so it is matched only once
      // every booking the table still knows is ruled out. Not for a duplicate refund: a restored booking
      // ends in another way afterwards.
      if (candidates.Any(o => FactsOf(o) == null) && (proofs == null || row.Type == TransactionType.BookingDuplicate)) return null;
      var compatible = candidates.Where(o =>
      {
        if (FactsOf(o) is not { } f) return true;
        if (!outcomes.Contains(f.Status)) return false;
        if (final.Contains(f.Status) && f.FinishedAt != null)
          return ownRow.TryGetValue(o.Row.BookingId!.Value, out var own) && own == row.Id;
        return f.FinishedAt is not DateTime at || at >= row.CreatedAt - FinishTolerance;
      }).ToArray();
      if (compatible.Length == 0) return null;
      // Proof pass: a completed booking never enters Buying again, so one whose purchase started after this
      // completion was written was not closed by it. Only when the one left had started by then.
      if (proofs != null && row.Type == TransactionType.BookingComplete && compatible.Length > 1)
      {
        var started = compatible.Where(o => !proofs.PurchaseStartedAfter(o.Row.BookingId, row.CreatedAt)).ToArray();
        if (started.Length == 1 && proofs.PurchaseStart(started[0].Row.BookingId) != null) return (started[0], PurchaseProofReason);
        if (started.Length < 2) return null;
        compatible = started;
      }
      var owners = compatible.Where(o => o.Row.BookingId is Guid b && ownRow.TryGetValue(b, out var own) && own == row.Id).ToArray();
      if (owners.Length == 1 && claims.GetValueOrDefault(row.Id) == 1) return (owners[0], OutcomeReason);
      if (compatible.Length == 1) return (compatible[0], FactsOf(compatible[0]) == null ? EliminationProofReason : OutcomeReason);
      if (proofs != null) return null; // (3) is a guess
      var first = compatible[0];
      var firstFacts = FactsOf(first)!;
      var firstHolding = Holding(first);
      // a twin left by an identical-holdings match (lineage unknown) is never matched by kind alone
      if (compatible.All(o => o.LineageKnown && FactsOf(o)!.Status == firstFacts.Status && o.Row.Amount == first.Row.Amount
          && (FactsOf(o)!.Key ?? o.Key) == (firstFacts.Key ?? first.Key) && (FactsOf(o)!.Key ?? o.Key) != null
          && Holding(o) == firstHolding))
        return (first, InterchangeableReason);
      return null;
    }
    Open? Find(List<Open> list, LedgerRow row, bool amount = true, BookStatus[]? outcomes = null, BookStatus[]? final = null)
    {
      if (row.ReversesTransactionId != null)
        return list.FirstOrDefault(o => (o.Row.Id == row.ReversesTransactionId || o.SettlementId == row.ReversesTransactionId)
          && (!amount || o.Row.Amount == row.Amount));
      if (row.BookingId != null)
        return list.FirstOrDefault(o => o.Row.BookingId == row.BookingId && (!amount || o.Row.Amount == row.Amount));
      var key = KeyOf(row.Description);
      var candidates = list.Where(o => key != null && o.Key == key && (!amount || o.Row.Amount == row.Amount)).ToArray();
      if (proofs?.ChargeOf(row) is Guid charge)
      {
        var charged = candidates.FirstOrDefault(o => o.Id == charge);
        if (charged == null) issues.Add(new(row.Id, ContradictionReason));
        else
        {
          if (candidates.Length > 1) issues.Add(new(row.Id, FeeProofReason));
          return charged;
        }
      }
      if (proofs != null && candidates.Length == 1)
      {
        // the only hold on the row's train: still refused when what its booking records contradicts the row.
        // (A duplicate refund may since have been restored; a fee is compared by passenger and booking.)
        var only = candidates[0];
        if (proofs.Contradicts(row, only.Row)
          || (outcomes != null && row.Type != TransactionType.BookingDuplicate && FactsOf(only) != null && Settle(candidates, row, outcomes, final ?? outcomes) == null)
          || (row.Type == TransactionType.BookingComplete && proofs.PurchaseStartedAfter(only.Row.BookingId, row.CreatedAt)))
          issues.Add(new(row.Id, ContradictionReason));
      }
      if (candidates.Length > 1 && outcomes != null && Settle(candidates, row, outcomes, final ?? outcomes) is var (settled, why))
      {
        issues.Add(new(row.Id, why));
        return settled;
      }
      if (candidates.Length > 1 && Twin(candidates) is { } twin)
      {
        authoritative = false;
        Taint(list, candidates);
        issues.Add(new(row.Id, IdenticalReason));
        return list.First(o => o.Id == twin.Id);
      }
      if (candidates.Length > 1)
      {
        Shape(candidates, row, outcomes);
        authoritative = false;
        Taint(list, candidates);
        issues.Add(new(row.Id, "Ambiguous booking key and amount; audit FIFO match used without persisting lineage"));
      }
      if (candidates.Length > 0) return list.First(o => o.Id == candidates[0].Id);
      // no request row's text matches: the booking's own train (Bookings table) may, e.g. a request written
      // in an older text format. Only an exact settle is accepted here (never the FIFO tie-break).
      var byBooking = list.Where(o => key != null && FactsOf(o)?.Key == key && (!amount || o.Row.Amount == row.Amount)).ToArray();
      if (byBooking.Length > 0 && outcomes != null && Settle(byBooking, row, outcomes, final ?? outcomes) is (var booked, OutcomeReason))
      {
        issues.Add(new(row.Id, OutcomeReason));
        return booked;
      }
      // an amount-only match (no train agrees) is never settled by outcome: it could name a booking on
      // another train. It stays the refused "Amount-only" case below.
      var fallbacks = amount ? list.Where(o => o.Row.Amount == row.Amount).ToArray() : [];
      var fallback = fallbacks.FirstOrDefault();
      if (fallback != null)
      {
        Shape(fallbacks, row, outcomes);
        authoritative = false;
        Taint(list, fallbacks);
        issues.Add(new(row.Id, "Amount-only legacy match; transaction lineage not persisted"));
      }
      return fallback == null ? null : list.First(o => o.Id == fallback.Id);
    }
    Result<LotChange> Unknown(LedgerRow row, string reason)
    {
      issues.Add(new(row.Id, reason));
      return LotEngine.Deposit(state, row.Id, row.CreatedAt, row.Amount, LotSource.Unknown);
    }
    foreach (var row in all)
    {
      // PostgreSQL stores eight decimal places. Historical positive requests
      // below that precision can be zero rows with no movement to replay.
      if (row.Amount == 0) continue;
      Result<LotChange> change;
      var key = KeyOf(row.Description);
      authoritative = true;
      Open? matched = null;
      switch (row.Type)
      {
        case TransactionType.Deposit:
          var source = row.PaymentId is Guid p && payments.TryGetValue(p, out var info) ? info.Source : LotSource.Unknown;
          change = LotEngine.Deposit(state, row.Id, row.CreatedAt, row.Amount, source, row.PaymentId);
          break;
        case TransactionType.DepositFee:
          change = LotEngine.Collect(state, row.Id, row.Amount);
          break;
        case TransactionType.Promotional:
          change = LotEngine.Deposit(state, row.Id, row.CreatedAt, row.Amount, LotSource.Promo);
          break;
        case TransactionType.Transfer:
          change = row.To == Accounts.Usable.DisplayName
            ? LotEngine.Deposit(state, row.Id, row.CreatedAt, row.Amount, LotSource.AdminCredit)
            : LotEngine.Collect(state, row.Id, row.Amount);
          break;
        case TransactionType.BookingRequest:
          var booking = new Open(row, key, row.BookingId ?? row.Id);
          if (proofs != null && LedgerProofs.RestoredTrain(row) is string train)
          {
            // it restores the one booking on its train and price that a duplicate refund closed and that did
            // not end there. An explicit BookingId must be that kind of booking too.
            var restorable = duplicated.Where(o => o.Key?.EndsWith(train, StringComparison.Ordinal) == true && o.Row.Amount == row.Amount
              && (row.BookingId == null || o.Row.BookingId == row.BookingId)
              && !(FactsOf(o) is { Status: BookStatus.Duplicate, FinishedAt: DateTime ended } && ended <= row.CreatedAt)).ToArray();
            if (restorable.Length == 1 && restorable[0].LineageKnown)
            {
              var restored = restorable[0].Row.BookingId!.Value;
              booking = new Open(row with { BookingId = restored }, restorable[0].Key, restored);
              duplicated.Remove(restorable[0]);
              lastRow.Remove(restored);
              state = state with { CollectedBookings = state.CollectedBookings.Remove(restored) };
              issues.Add(new(row.Id, RestoredProofReason));
              if (row.BookingId == null) links.Add(new(row.Id, restored, null));
            }
            else issues.Add(new(row.Id, "Ambiguous restored booking"));
          }
          // proof pass: a hold without a readable train is never a candidate, so a later row of its booking
          // would be given to another hold
          if (proofs != null && booking.Key == null) issues.Add(new(row.Id, "Ambiguous request without a train"));
          change = LotEngine.BookStart(state, row.Id, booking.Id, row.Amount);
          bookings.Add(booking);
          break;
        case TransactionType.BookingComplete:
        case TransactionType.BookingRefund:
        case TransactionType.BookingCancel:
        case TransactionType.BookingDuplicate:
          matched = row.Type switch
          {
            TransactionType.BookingComplete => Find(bookings, row, outcomes: [BookStatus.Completed, BookStatus.Terminated], final: [BookStatus.Completed]),
            TransactionType.BookingRefund => Find(bookings, row, outcomes: [BookStatus.Refunded]),
            TransactionType.BookingCancel => Find(bookings, row, outcomes: [BookStatus.Cancelled]),
            _ => Find(bookings, row, outcomes: [BookStatus.Duplicate]),
          };
          if (matched == null)
          {
            if (row.Type == TransactionType.BookingComplete)
            {
              issues.Add(new(row.Id, "Unmatched booking completion"));
              return new(state, movements.ToImmutable(), issues.ToImmutable(), links.ToImmutable(), false);
            }
            change = Unknown(row, "Unmatched booking reversal credited as Unknown");
          }
          else
          {
            var complete = row.Type == TransactionType.BookingComplete;
            change = LotEngine.BookEnd(state, row.Id, matched.Id, complete ? 0 : row.Amount, complete ? row.Amount : 0);
            bookings.Remove(matched);
            if (complete) collected.Add(matched with { SettlementId = row.Id, LineageKnown = matched.LineageKnown && authoritative });
            if (proofs != null && row.Type == TransactionType.BookingDuplicate && matched.Row.BookingId != null)
              duplicated.Add(matched with { LineageKnown = matched.LineageKnown && authoritative });
          }
          break;
        case TransactionType.BookingTerminated:
          matched = row.ReversesTransactionId != null || row.BookingId != null
            ? Find(collected, row, false)
            : collected.LastOrDefault(o => key != null && o.Key == key);
          var terminable = collected.Where(o => key != null && o.Key == key).ToArray();
          if (row.ReversesTransactionId == null && row.BookingId == null && terminable.Length > 1
            && Settle(terminable, row, [BookStatus.Terminated], [BookStatus.Terminated]) is var (ended, endedWhy))
          {
            matched = ended;
            issues.Add(new(row.Id, endedWhy));
          }
          else if (row.ReversesTransactionId == null && row.BookingId == null && terminable.Length > 1
            && Twin(terminable) is { } twin)
          {
            authoritative = false;
            Taint(collected, terminable);
            matched = collected.First(o => o.Id == twin.Id);
            issues.Add(new(row.Id, IdenticalReason));
          }
          else if (row.ReversesTransactionId == null && row.BookingId == null
            && terminable.Length > 1)
          {
            Shape(terminable, row, [BookStatus.Terminated]);
            authoritative = false;
            Taint(collected, terminable);
            matched = matched! with { LineageKnown = false };
            issues.Add(new(row.Id, "Ambiguous termination; audit newest booking match used without persisting lineage"));
          }
          if (matched == null) change = Unknown(row, "Unmatched termination credited as Unknown");
          else
          {
            var available = state.CollectedBookings[matched.Id].Sum(s => s.Amount);
            var refund = Math.Min(available, row.Amount);
            change = LotEngine.Terminate(state, row.Id, matched.Id, refund);
            if (row.Amount > available)
            {
              issues.Add(new(row.Id, "Termination surplus credited as Unknown"));
              change = change.Then(c => LotEngine.Deposit(c.State, row.Id, row.CreatedAt, row.Amount - available, LotSource.Unknown)
                .Then(d => new LotChange(d.State, c.Movements.AddRange(d.Movements)), Errors.MapAll), Errors.MapAll);
            }
            collected.Remove(matched);
          }
          break;
        case TransactionType.PriorityFee:
          if (row.From == Accounts.Usable.DisplayName)
          {
            change = LotEngine.ChargePriorityFee(state, row.Id, row.Id, row.Amount);
            priority.Add(new(row, key, row.Id));
            // proof pass: a proven charge keeps its booking, so a later live cancel of it finds its fee
            if (proofs?.Charges.TryGetValue(row.Id, out var prioritized) == true) links.Add(new(row.Id, prioritized, null));
          }
          else
          {
            // a priority fee goes back only with its booking's refund, cancel or duplicate
            // (proof pass: the charge must be proven, or be the only one; its booking's outcome is not enough)
            matched = Find(priority, row, outcomes: proofs != null ? null : [BookStatus.Refunded, BookStatus.Cancelled, BookStatus.Duplicate], final: []);
            // a charge whose booking was only paired by order (no prioritized time): replay it, but do not
            // persist that guess as lineage (the movements still say which pieces came back)
            if (matched != null && inferredBookingRows?.Contains(matched.Row.Id) == true) authoritative = false;
            change = matched == null ? Unknown(row, "Unmatched priority reversal credited as Unknown") : LotEngine.RefundPriorityFee(state, row.Id, matched.Id);
            if (matched != null) priority.Remove(matched);
          }
          break;
        case TransactionType.WithdrawRequest:
          var withdrawal = new Open(row, null, row.WithdrawalId ?? row.Id);
          change = LotEngine.PrepareWithdrawFifo(state, row.Id, withdrawal.Id, row.Amount, legacy: true);
          withdrawals.Add(withdrawal);
          break;
        case TransactionType.WithdrawReturned:
          // Single-source: part of a withdrawal returned to Usable (a card leg whose refund
          // failed). Always carries its withdrawal id; never more than is still reserved.
          matched = row.WithdrawalId == null ? null : withdrawals.FirstOrDefault(o => o.Id == row.WithdrawalId
            && state.Withdrawals.TryGetValue(o.Id, out var held) && held.Sum(s => s.Amount) >= row.Amount);
          change = matched == null
            ? Unknown(row, "Unmatched withdrawal return credited as Unknown")
            : LotEngine.ReturnWithdraw(state, row.Id, matched.Id, row.Amount);
          break;
        case TransactionType.WithdrawRejected:
        case TransactionType.WithdrawCancelled:
        case TransactionType.WithdrawComplete:
        case TransactionType.WithdrawFee:
          var cancel = row.Type is TransactionType.WithdrawRejected or TransactionType.WithdrawCancelled;
          var grossMatch = WithdrawalAmount.Match(row.Description);
          var gross = grossMatch.Success && decimal.TryParse(grossMatch.Groups[1].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var g) ? g : (decimal?)null;
          int StatusRank(Open o) => cancel ? o.Row.WithdrawalStatus is 2 or 3 ? 0 : 1 : o.Row.WithdrawalStatus == 1 ? 0 : 1;
          int PairRank(Open o) => !cancel && withdrawalParts.TryGetValue(o.Id, out var part) && part != row.Type ? 0 : 1;
          TimeSpan Distance(Open o) => o.Row.WithdrawalCompletedAt is DateTime completed ? (completed - row.CreatedAt).Duration() : TimeSpan.MaxValue;
          var candidates = withdrawals.Where(o => state.Withdrawals.TryGetValue(o.Id, out var sl)
              && (cancel ? sl.Sum(s => s.Amount) == row.Amount : sl.Sum(s => s.Amount) >= row.Amount)
              && (row.WithdrawalId != null ? o.Id == row.WithdrawalId
                : row.ReversesTransactionId != null ? o.Row.Id == row.ReversesTransactionId
                // Descriptions display cents, whereas the ledger stores eight
                // decimal places. Never compare a rounded display to exact gross.
                : gross == null || decimal.Round(o.Row.Amount, 2, MidpointRounding.AwayFromZero) == gross))
            .OrderBy(StatusRank).ThenBy(PairRank).ThenBy(Distance).ToArray();
          matched = candidates.FirstOrDefault();
          if (matched != null && candidates.Length > 1 && StatusRank(candidates[1]) == StatusRank(matched)
            && PairRank(candidates[1]) == PairRank(matched)
            && Distance(candidates[1]) == Distance(matched))
          {
            issues.Add(new(row.Id, "Ambiguous withdrawal outcome; wallet skipped rather than guessing reserve slices"));
            return new(state, movements.ToImmutable(), issues.ToImmutable(), links.ToImmutable(), false);
          }
          change = matched == null
            ? cancel ? Unknown(row, "Unmatched withdrawal reversal credited as Unknown") : new InvalidOperationException("Unmatched withdrawal debit")
            : cancel ? LotEngine.CancelWithdraw(state, row.Id, matched.Id) : LotEngine.Withdraw(state, row.Id, matched.Id, row.Amount);
          break;
        default:
          change = new InvalidOperationException("Unsupported ledger transaction type");
          break;
      }
      if (!change.IsSuccess())
      {
        issues.Add(new(row.Id, change.FailureOrDefault()?.Message ?? "Replay failed"));
        return new(state, movements.ToImmutable(), issues.ToImmutable(), links.ToImmutable(), false);
      }
      var applied = change.SuccessOrDefault();
      state = applied.State;
      if (matched != null && row.Type is TransactionType.WithdrawComplete or TransactionType.WithdrawFee)
        withdrawalParts[matched.Id] = row.Type;
      withdrawals.RemoveAll(o => !state.Withdrawals.ContainsKey(o.Id));
      movements.AddRange(applied.Movements);
      if (matched?.Row.BookingId is Guid closed && FinalRows.Contains(row.Type)) lastRow[closed] = row.BookingId == null ? row.Type : null;
      if (matched != null && authoritative && matched.LineageKnown) links.Add(new(row.Id, matched.Row.BookingId,
        row.Type == TransactionType.BookingComplete ? null : row.ReversesTransactionId ?? matched.Row.Id));
    }
    // Proof pass, at the end: every booking must have ended the way its status says, with its own last row, or
    // still hold its money when it is open. This finds a row given to the wrong booking when the right one
    // was hidden, e.g. an admin's complete-without-collect (Completed, but no ledger row and the money still
    // held). An open booking that paid a priority fee must also have that charge open under its own name: the
    // live refund finds it by the booking.
    if (proofs != null && facts != null)
      foreach (var (booking, f) in facts)
      {
        var final = FinalRow(f.Status);
        var agrees = lastRow.TryGetValue(booking, out var last) ? last == null || last == final : final == null;
        var feeOpen = final != null || !proofs.PaidFee(booking) || priority.Any(o => o.Row.BookingId == booking);
        if (!agrees || !feeOpen) issues.Add(new(proofs.RequestOf(booking), ContradictionReason));
      }
    return new(state, movements.ToImmutable(), issues.ToImmutable(), links.ToImmutable(), true);
  }
}
