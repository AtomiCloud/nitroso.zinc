using System.Globalization;
using System.Text.RegularExpressions;
using Domain.Booking;
using Domain.Transaction;

namespace Domain.Wallet.Lots;

// What else the Bookings table records about one booking, read only by the proof pass
// (LedgerReplay.WithProofs): its request row, when it last entered Buying (stamped by every
// Pending -> Buying transition), when its priority fee was charged (null before the column existed) and
// the fee itself (null = not prioritized).
public record BookingEvidence(Guid RequestId, DateTime? LastBuyingAt, DateTime? PrioritizedAt, decimal? PriorityFee);

// Facts the first replay does not read, each from normal columns and the ledger's own text:
//   1. a priority fee's charge and refund rows name the PASSENGER, and each is written by one request
//      together with a stamp on its booking: the charge with PrioritizedAt, the refund with CompletedAt.
//      So a refund belongs to the booking of that passenger, train and fee that closed in that same
//      request, and to the charge written when THAT booking was prioritized;
//   2. a completed booking never enters Buying again (BookingService.Buying: Pending and no ticket), so a
//      booking whose purchase started after a completion row was written was not completed by it;
//   3. a "Booking Restored" row (18 Nov 2026: bookings wrongly refunded as duplicates were put back by
//      hand) names its train as "on 19/11/2026 at 21:30", without a direction, and no booking: it
//      restores the one booking on that train and price that an earlier duplicate refund closed;
//   4. a hold whose booking was deleted from the table (2024) has no facts of its own, but a close row
//      belongs to it when the table rules out every other hold on the row's train (LedgerReplay.Settle).
//      Its request text is taken as its train, as the plain replay does for every hold.
// A fact that is missing, or fits more than one booking, proves nothing: the row stays refused.
public sealed class LedgerProofs
{
  // One request writes the ledger row and stamps its booking: measured on prod, at most 36 ms apart for a
  // fee row and 0.9 s for a close row.
  public static readonly TimeSpan RequestTolerance = TimeSpan.FromSeconds(5);

  private static readonly Regex FeePassenger = new(@"booking for '(.+)' in the direction '", RegexOptions.CultureInvariant);
  private static readonly Regex RequestPassenger = new(@" for '(.+)'\. The", RegexOptions.CultureInvariant);
  private static readonly Regex Restored = new(@"ticket booking on (\d{2}/\d{2}/\d{4}) at (\d{2}:\d{2}) was wrongly refunded as a duplicate",
    RegexOptions.CultureInvariant);

  private readonly IReadOnlyDictionary<Guid, BookingEvidence> evidence;
  private readonly Dictionary<Guid, Guid> refundCharge = [];
  private readonly Dictionary<Guid, Guid> refundBooking = [];

  // the ledger with every proven priority charge carrying its booking, and those charge -> booking pairs
  public IReadOnlyList<LedgerRow> Rows { get; }
  public IReadOnlyDictionary<Guid, Guid> Charges { get; }
  // a booking is not on the train its request row names (never seen on prod: 0 of 59,284 bookings)
  public bool Moved { get; }

  public LedgerProofs(IReadOnlyList<LedgerRow> rows, IReadOnlyDictionary<Guid, BookingFacts> facts,
    IReadOnlyDictionary<Guid, BookingEvidence> evidence)
  {
    this.evidence = evidence;
    var byId = rows.ToDictionary(r => r.Id);
    this.Moved = evidence.Any(e => !byId.TryGetValue(e.Value.RequestId, out var request) || !facts.TryGetValue(e.Key, out var now)
      || now.Key == null || now.Key != LedgerReplay.KeyOf(request.Description));
    string? PassengerOf(Guid booking) =>
      evidence.TryGetValue(booking, out var e) && byId.TryGetValue(e.RequestId, out var request) ? Name(RequestPassenger, request) : null;
    bool Same(LedgerRow fee, Guid booking) =>
      evidence[booking].PriorityFee == fee.Amount && facts.TryGetValue(booking, out var f)
      && f.Key != null && f.Key == LedgerReplay.KeyOf(fee.Description)
      && Name(FeePassenger, fee) is string who && who == PassengerOf(booking);
    static bool SameRequest(DateTime row, DateTime? stamp) => stamp is DateTime at && (at - row).Duration() <= RequestTolerance;

    // charge -> booking
    var charges = rows.Where(r => r.Type == TransactionType.PriorityFee && r.From == Accounts.Usable.DisplayName).ToArray();
    var legacy = charges.Where(r => r.BookingId == null).ToArray();
    var chargeOf = charges.Where(r => r.BookingId != null).GroupBy(r => r.BookingId!.Value).ToDictionary(g => g.Key, g => g.First().Id);
    var bookings = evidence.Keys.Where(b => !chargeOf.ContainsKey(b)).ToArray();
    // exactly one booking fits the charge and exactly one charge fits the booking: first by the request
    // that wrote both, then (bookings without that stamp, charges left over) by the passenger alone
    var proven = Unique(legacy.ToDictionary(c => c.Id, c => bookings.Where(b => Same(c, b) && SameRequest(c.CreatedAt, evidence[b].PrioritizedAt)).ToArray()));
    foreach (var (charge, booking) in Unique(legacy.Where(c => !proven.ContainsKey(c.Id)).ToDictionary(c => c.Id,
      c => bookings.Where(b => evidence[b].PrioritizedAt == null && Same(c, b)).ToArray())))
      proven[charge] = booking;
    this.Charges = proven;
    this.Rows = rows.Select(r => proven.TryGetValue(r.Id, out var b) ? r with { BookingId = b } : r).ToArray();

    // refund -> booking -> charge
    foreach (var (charge, booking) in proven) chargeOf[booking] = charge;
    var refunds = rows.Where(r => r.Type == TransactionType.PriorityFee && r.From != Accounts.Usable.DisplayName
      && r.BookingId == null && r.ReversesTransactionId == null);
    foreach (var (refund, booking) in Unique(refunds.ToDictionary(r => r.Id, r => evidence.Keys.Where(b => Same(r, b)
      && facts[b].Status is BookStatus.Refunded or BookStatus.Cancelled or BookStatus.Duplicate
      && SameRequest(r.CreatedAt, facts[b].FinishedAt)).ToArray())))
    {
      this.refundBooking[refund] = booking;
      if (chargeOf.TryGetValue(booking, out var charge)) this.refundCharge[refund] = charge;
    }
  }

  // the pairs where the row fits one booking only and no other row fits that booking
  private static Dictionary<Guid, Guid> Unique(Dictionary<Guid, Guid[]> fits)
  {
    var rows = fits.Values.SelectMany(b => b).GroupBy(b => b).ToDictionary(g => g.Key, g => g.Count());
    return fits.Where(f => f.Value.Length == 1 && rows[f.Value[0]] == 1).ToDictionary(f => f.Key, f => f.Value[0]);
  }

  // the charge this fee refund gives back, when proven
  public Guid? ChargeOf(LedgerRow refund) => this.refundCharge.TryGetValue(refund.Id, out var charge) ? charge : null;

  // a fee refund that is not this charge's: another passenger, or proven to be a booking's that this charge
  // is not proven to be
  public bool Contradicts(LedgerRow refund, LedgerRow charge) => refund.Type == TransactionType.PriorityFee
    && (Name(FeePassenger, refund) != Name(FeePassenger, charge)
      || (this.refundBooking.TryGetValue(refund.Id, out var booking) && charge.BookingId != booking));

  public Guid RequestOf(Guid booking) => this.evidence[booking].RequestId;
  public bool PaidFee(Guid booking) => this.evidence[booking].PriorityFee > 0;

  // the booking entered Buying after this moment
  public bool PurchaseStartedAfter(Guid? booking, DateTime at) => this.PurchaseStart(booking) is DateTime start && start > at;
  public DateTime? PurchaseStart(Guid? booking) =>
    booking is Guid b && this.evidence.TryGetValue(b, out var e) ? e.LastBuyingAt : null;

  // The train a "Booking Restored" row names, in the shape of LedgerReplay.KeyOf without its direction
  // ("|date|time"); null for any other row.
  public static string? RestoredTrain(LedgerRow row)
  {
    if (row.Type != TransactionType.BookingRequest) return null;
    var m = Restored.Match(row.Description);
    return m.Success
      && DateOnly.TryParseExact(m.Groups[1].Value, "dd/MM/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
      && TimeOnly.TryParseExact(m.Groups[2].Value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
        ? $"|{date.ToHuman()}|{time.ToHuman()}" : null;
  }

  private static string? Name(Regex text, LedgerRow row) => text.Match(row.Description) is { Success: true } m ? m.Groups[1].Value : null;
}
