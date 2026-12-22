using System.Collections.Immutable;
using App.Modules.Transactions.Data;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;

namespace App.Modules.Wallets.Data.Lots;

// Rebuilds the reversal identities of a LotState (open bookings, collected
// bookings, priority charges, withdrawal reserves) from persisted movements.
// Nothing is re-derived by FIFO: every slice is a movement that happened, so
// live state never diverges from what was written (unlike a legacy replay,
// which lets historical withdrawals take promo pieces).
//
// Identity: explicit links first (BookingId / WithdrawalId /
// ReversesTransactionId), then the movements themselves (a settlement or
// cancel moves exactly the slices it reverses). Anything that would leave a
// reserve container unattributed throws InvalidOperationException; the caller
// treats that as "pieces broken" for the wallet. No database access.
internal static class LotStateHydrator
{
  // Live callers resolve the engine key of an existing reserve with these,
  // so hydration and later operations always agree.
  public static Guid BookingKey(TransactionData start) => start.BookingId ?? start.Id;

  public static Guid WithdrawalKey(TransactionData request) => request.WithdrawalId ?? request.Id;

  private sealed class Open(Guid key, TransactionData tx, Dictionary<Guid, decimal> remaining)
  {
    public Guid Key { get; } = key;
    public TransactionData Tx { get; } = tx;
    public Dictionary<Guid, decimal> Remaining { get; set; } = remaining;
    public Guid? SettlementId { get; set; }
  }

  private static readonly short Usable = (short)LotContainer.Usable;
  private static readonly short BookingReserve = (short)LotContainer.BookingReserve;
  private static readonly short WithdrawReserve = (short)LotContainer.WithdrawReserve;

  private static InvalidOperationException Fail(TransactionData tx, string reason) =>
    new($"Cannot hydrate lot state at transaction '{tx.Id}': {reason}");

  internal static LotState Hydrate(
    Guid walletId,
    WalletRecord balance,
    IEnumerable<WalletLot> lots,
    IEnumerable<LotMovementData> movements
  )
  {
    var lotArray = lots.ToImmutableArray();
    // Deterministic slice order: oldest lot first, then id (matches LotEngine FIFO).
    var rank = lotArray
      .OrderBy(l => l.CreatedAt)
      .ThenBy(l => l.Id)
      .Select((l, i) => (l.Id, i))
      .ToDictionary(x => x.Id, x => x.i);
    if (rank.Count != lotArray.Length || lotArray.Any(l => l.WalletId != walletId))
      throw new InvalidOperationException("Lots are duplicated or belong to another wallet");

    var groups = movements
      .GroupBy(m => m.TransactionId)
      .Select(g =>
      {
        var tx = g.First().Transaction
          ?? throw new InvalidOperationException($"Movement transaction '{g.Key}' not loaded");
        if (g.Any(m => !rank.ContainsKey(m.LotId)))
          throw Fail(tx, "movement references a lot outside this wallet");
        return (Tx: tx, Moves: g.ToArray());
      })
      .OrderBy(g => g.Tx.CreatedAt)
      .ThenBy(g => g.Tx.Id)
      .ToArray();

    var bookings = new List<Open>();
    var collected = new List<Open>();
    var priority = new List<Open>();
    var withdrawals = new List<Open>();

    foreach (var (tx, moves) in groups)
    {
      Dictionary<Guid, decimal> Sum(Func<LotMovementData, bool> filter) =>
        moves
          .Where(filter)
          .GroupBy(m => m.LotId)
          .ToDictionary(g => g.Key, g => g.Sum(m => m.Amount));
      // Restores into existing pieces; a lot created by this very
      // transaction (an Unknown surplus credit) is not a restore.
      Dictionary<Guid, decimal> Restored() =>
        Sum(m => m.FromContainer == null && m.ToContainer == Usable && m.LotId != tx.Id);

      switch ((TransactionType)tx.TransactionType)
      {
        case TransactionType.BookingRequest:
        {
          var key = BookingKey(tx);
          if (bookings.Any(o => o.Key == key) || collected.Any(o => o.Key == key))
            throw Fail(tx, "duplicate booking key");
          bookings.Add(new(key, tx, Sum(m => m.FromContainer == Usable && m.ToContainer == BookingReserve)));
          break;
        }
        case TransactionType.BookingComplete:
        case TransactionType.BookingRefund:
        case TransactionType.BookingCancel:
        case TransactionType.BookingDuplicate:
        {
          var released = Sum(m => m.FromContainer == BookingReserve);
          if (released.Count == 0)
            break; // e.g. an unmatched legacy reversal credited as an Unknown piece
          var open =
            (bookings.FirstOrDefault(o => LinksBooking(tx, o))
            // Legacy rows without persisted lineage: the settlement released
            // exactly one booking's slices. Equal slice sets are interchangeable,
            // on the row's own train (by text) first: the replay matched such a
            // row to a booking on its train (twins: the oldest of identical
            // holds), so a live booking on another train holding the same slices
            // keeps its reserve. A match made through the Bookings train when the
            // texts differ is checked by WalletPiecesReplay.HydrationAgrees.
            ?? bookings.FirstOrDefault(o => SameTrain(tx, o.Tx) && Same(o.Remaining, released))
            ?? bookings.FirstOrDefault(o => Same(o.Remaining, released))) ?? throw Fail(tx, "booking settlement does not match any open booking reserve");
            if (!Same(open.Remaining, released))
            throw Fail(tx, "booking settlement does not release exactly its reserved slices");
          bookings.Remove(open);
          if ((TransactionType)tx.TransactionType == TransactionType.BookingComplete)
            collected.Add(
              new(open.Key, open.Tx, Sum(m => m.FromContainer == BookingReserve && m.ToContainer == null))
              {
                SettlementId = tx.Id,
              }
            );
          break;
        }
        case TransactionType.BookingTerminated:
        {
          var restored = Restored();
          if (restored.Count == 0)
            break;
          // Collected money has left the wallet, so an unattributed legacy
          // termination cannot corrupt a container. A terminated booking is
          // never terminated again, so leaving its entry stale is harmless.
          var open = collected.FirstOrDefault(o => LinksBooking(tx, o));
          if (open == null)
            break;
          open.Remaining = Subtract(tx, open.Remaining, restored);
          break;
        }
        case TransactionType.PriorityFee:
        {
          if (tx.From == Accounts.Usable.DisplayName)
          {
            priority.Add(new(tx.Id, tx, Sum(m => m.FromContainer == Usable && m.ToContainer == null)));
            break;
          }
          var restored = Restored();
          if (restored.Count == 0)
            break;
          var open =
            priority.FirstOrDefault(o => tx.ReversesTransactionId == o.Tx.Id)
            // unlinked: the same train first (as for bookings above)
            ?? (tx.ReversesTransactionId == null
              ? priority.FirstOrDefault(o => SameTrain(tx, o.Tx) && Same(o.Remaining, restored))
                ?? priority.FirstOrDefault(o => Same(o.Remaining, restored))
              : null);
          // Charged money has left the wallet: an unattributed refund cannot
          // corrupt a container, so it is not fatal.
          if (open != null)
            priority.Remove(open);
          break;
        }
        case TransactionType.WithdrawRequest:
        {
          var key = WithdrawalKey(tx);
          if (withdrawals.Any(o => o.Key == key))
            throw Fail(tx, "duplicate withdrawal key");
          withdrawals.Add(new(key, tx, Sum(m => m.FromContainer == Usable && m.ToContainer == WithdrawReserve)));
          break;
        }
        case TransactionType.WithdrawReturned:
        {
          // Part of a single-source withdrawal returned to Usable on exactly its own
          // pieces. Always explicitly linked; never more than is still reserved.
          var released = Sum(m => m.FromContainer == WithdrawReserve);
          if (released.Count == 0)
            break;
          if (moves.Any(m => m.FromContainer == WithdrawReserve && m.ToContainer != Usable))
            throw Fail(tx, "withdrawal return must move reserve to usable only");
          var open = tx.WithdrawalId == null ? null
            : withdrawals.FirstOrDefault(o => o.Key == tx.WithdrawalId || o.Tx.WithdrawalId == tx.WithdrawalId);
          if (open == null)
            throw Fail(tx, "withdrawal return does not match any open withdrawal reserve");
          open.Remaining = Subtract(tx, open.Remaining, released);
          if (open.Remaining.Count == 0)
            withdrawals.Remove(open);
          break;
        }
        case TransactionType.WithdrawComplete:
        case TransactionType.WithdrawFee:
        case TransactionType.WithdrawRejected:
        case TransactionType.WithdrawCancelled:
        {
          var released = Sum(m => m.FromContainer == WithdrawReserve);
          if (released.Count == 0)
            break;
          var cancel =
            (TransactionType)tx.TransactionType
              is TransactionType.WithdrawRejected
                or TransactionType.WithdrawCancelled;
          var explicitLink = tx.WithdrawalId != null || tx.ReversesTransactionId != null;
          var open = (explicitLink
            ? withdrawals.FirstOrDefault(o =>
              (tx.WithdrawalId != null && (o.Key == tx.WithdrawalId || o.Tx.WithdrawalId == tx.WithdrawalId))
              || (tx.ReversesTransactionId != null && o.Tx.Id == tx.ReversesTransactionId)
            )
            : withdrawals.FirstOrDefault(o => cancel ? Same(o.Remaining, released) : Covers(o.Remaining, released))) ?? throw Fail(tx, "withdrawal outcome does not match any open withdrawal reserve");
            if (cancel && !Same(open.Remaining, released))
            throw Fail(tx, "withdrawal cancel does not restore exactly its reserved slices");
          open.Remaining = Subtract(tx, open.Remaining, released);
          if (cancel || open.Remaining.Count == 0)
            withdrawals.Remove(open);
          break;
        }
      }
    }

    // Every reserved cent of every piece must belong to exactly one open
    // booking or withdrawal; otherwise reversals could restore the wrong slices.
    foreach (var lot in lotArray)
    {
      var booked = bookings.Sum(o => o.Remaining.GetValueOrDefault(lot.Id));
      var reserved = withdrawals.Sum(o => o.Remaining.GetValueOrDefault(lot.Id));
      if (booked != lot.BookingReserve || reserved != lot.WithdrawReserve)
        throw new InvalidOperationException(
          $"Lot '{lot.Id}' reserves are not attributable to open bookings/withdrawals"
        );
    }

    ImmutableArray<LotSlice> Slices(Dictionary<Guid, decimal> d) =>
      d.Where(x => x.Value > 0)
        .OrderBy(x => rank[x.Key])
        .Select(x => new LotSlice(x.Key, x.Value))
        .ToImmutableArray();
    ImmutableDictionary<Guid, ImmutableArray<LotSlice>> Map(IEnumerable<Open> opens) =>
      opens.ToImmutableDictionary(o => o.Key, o => Slices(o.Remaining));

    return new LotState(walletId)
    {
      Lots = lotArray,
      Balance = balance,
      Bookings = Map(bookings),
      CollectedBookings = Map(collected),
      PriorityFees = Map(priority),
      Withdrawals = Map(withdrawals),
    };
  }

  // A booking reversal points at the start (or, for terminations written by
  // the backfill, the start or the completion) or carries the booking id.
  private static bool LinksBooking(TransactionData tx, Open o) =>
    (tx.ReversesTransactionId != null
      && (tx.ReversesTransactionId == o.Tx.Id || tx.ReversesTransactionId == o.SettlementId))
    || (tx.BookingId != null && (tx.BookingId == o.Key || tx.BookingId == o.Tx.BookingId));

  private static bool SameTrain(TransactionData a, TransactionData b) =>
    LedgerReplay.KeyOf(a.Description) is string key && key == LedgerReplay.KeyOf(b.Description);

  private static bool Same(Dictionary<Guid, decimal> a, Dictionary<Guid, decimal> b)
  {
    var x = a.Where(e => e.Value != 0).ToArray();
    var y = b.Where(e => e.Value != 0).ToArray();
    return x.Length == y.Length && x.All(e => b.GetValueOrDefault(e.Key) == e.Value);
  }

  private static bool Covers(Dictionary<Guid, decimal> have, Dictionary<Guid, decimal> take) =>
    take.All(e => have.GetValueOrDefault(e.Key) >= e.Value);

  private static Dictionary<Guid, decimal> Subtract(
    TransactionData tx,
    Dictionary<Guid, decimal> have,
    Dictionary<Guid, decimal> take
  )
  {
    if (!Covers(have, take))
      throw Fail(tx, "movement exceeds the reserved slices it reverses");
    return have
      .Select(e => (e.Key, Value: e.Value - take.GetValueOrDefault(e.Key)))
      .Where(e => e.Value != 0)
      .ToDictionary(e => e.Key, e => e.Value);
  }
}
