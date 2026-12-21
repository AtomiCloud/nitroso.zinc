using Domain.Booking;
using Domain.Transaction;
using Domain.Wallet.Lots;

namespace UnitTest.Wallets;

// D1: historical close rows carry no BookingId. The Bookings table (each request row's booking, its final
// status and when it got there) links them; interchangeable candidates (same train, amount and outcome)
// are matched FIFO. Anything still unclear keeps today's refusal. Pure replay, synthetic rows only.
public class LedgerReplayBookingFactsTests
{
  private const string KeyA = "A|01 January 2026|05:00 AM";

  private static LedgerRow Booked(LedgerReplayTests.Ledger f, LedgerRow row, Guid booking)
  {
    var i = f.Rows.IndexOf(row);
    f.Rows[i] = row with { BookingId = booking };
    return f.Rows[i];
  }

  private static LedgerRow At(LedgerReplayTests.Ledger f, LedgerRow row, int minutes)
  {
    var i = f.Rows.IndexOf(row);
    f.Rows[i] = row with { CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(minutes) };
    return f.Rows[i];
  }

  private static ReplayReport Replay(LedgerReplayTests.Ledger f, Dictionary<Guid, BookingFacts>? facts) =>
    LedgerReplay.Replay(f.WalletId, f.Rows, f.Payments, facts);

  private static bool Blocked(ReplayReport r) => !r.Succeeded || r.Issues.Any(i =>
    i.Reason.StartsWith("Ambiguous", StringComparison.Ordinal) || i.Reason.StartsWith("Amount-only", StringComparison.Ordinal));

  [Fact]
  public void Two_seats_same_train_same_price_one_cancelled_links_the_cancel_to_the_cancelled_booking()
  {
    var f = new LedgerReplayTests.Ledger(201);
    var card = f.Deposit(10, "card");
    var payNow = f.Deposit(10, "pay_now");
    Guid kept = Guid.NewGuid(), cancelled = Guid.NewGuid();
    var first = Booked(f, f.Add(TransactionType.BookingRequest, 6), kept);
    var second = Booked(f, f.Add(TransactionType.BookingRequest, 6), cancelled);
    var cancel = f.Add(TransactionType.BookingCancel, 6);

    var before = Replay(f, null);
    Blocked(before).Should().BeTrue("without the Bookings table the cancel row is ambiguous");

    var after = Replay(f, new()
    {
      [kept] = new(BookStatus.Pending, null, KeyA),
      [cancelled] = new(BookStatus.Cancelled, cancel.CreatedAt.AddMilliseconds(80), KeyA),
    });
    Blocked(after).Should().BeFalse(string.Join("; ", after.Issues.Select(i => i.Reason)));
    after.Issues.Should().ContainSingle(i => i.TransactionId == cancel.Id && i.Reason == LedgerReplay.OutcomeReason);
    LotEngine.Matches(after.State, f.Balance).Should().BeTrue();
    after.Links.Should().ContainSingle(l => l.TransactionId == cancel.Id).Which
      .Should().Be(new ReplayLink(cancel.Id, cancelled, second.Id));
    // the booking still in reserve keeps the pieces IT took (FIFO at its own time: the card)
    after.State.Bookings.Keys.Should().Equal(kept);
    after.State.Bookings[kept].Should().ContainSingle().Which.Should().Be(new LotSlice(card, 6));
    after.State.Lots.Single(l => l.Id == payNow).Usable.Should().Be(10, "the cancelled seat's 4 + 2 went back to their own pieces");
    _ = first;
  }

  [Fact]
  public void Interchangeable_bookings_same_train_amount_and_outcome_match_fifo_and_activate()
  {
    var f = new LedgerReplayTests.Ledger(202);
    f.Deposit(20, "card");
    Guid a = Guid.NewGuid(), b = Guid.NewGuid();
    Booked(f, f.Add(TransactionType.BookingRequest, 5), a);
    Booked(f, f.Add(TransactionType.BookingRequest, 5), b);
    var c1 = f.Add(TransactionType.BookingCancel, 5);
    var c2 = f.Add(TransactionType.BookingCancel, 5);
    // old rows: no end time recorded
    var after = Replay(f, new() { [a] = new(BookStatus.Cancelled, null, KeyA), [b] = new(BookStatus.Cancelled, null, KeyA) });
    Blocked(after).Should().BeFalse(string.Join("; ", after.Issues.Select(i => i.Reason)));
    after.Issues.Where(i => i.Reason == LedgerReplay.InterchangeableReason).Select(i => i.TransactionId).Should().Equal(c1.Id);
    after.Links.Single(l => l.TransactionId == c1.Id).BookingId.Should().Be(a, "FIFO: the oldest open booking first");
    after.Links.Single(l => l.TransactionId == c2.Id).BookingId.Should().Be(b);
    LotEngine.Matches(after.State, f.Balance).Should().BeTrue();
    (f.Balance.Usable, f.Balance.BookingReserve).Should().Be((20m, 0m));
  }

  [Fact]
  public void Different_outcomes_complete_and_refund_each_find_their_own_booking()
  {
    var f = new LedgerReplayTests.Ledger(203);
    f.Deposit(30, "card");
    Guid done = Guid.NewGuid(), failed = Guid.NewGuid();
    Booked(f, f.Add(TransactionType.BookingRequest, 7), failed);
    Booked(f, f.Add(TransactionType.BookingRequest, 7), done);
    var complete = f.Add(TransactionType.BookingComplete, 7);
    var refund = f.Add(TransactionType.BookingRefund, 7);
    Blocked(Replay(f, null)).Should().BeTrue();
    var after = Replay(f, new()
    {
      [done] = new(BookStatus.Completed, null, KeyA), [failed] = new(BookStatus.Refunded, null, KeyA),
    });
    Blocked(after).Should().BeFalse(string.Join("; ", after.Issues.Select(i => i.Reason)));
    after.Links.Single(l => l.TransactionId == complete.Id).BookingId.Should().Be(done);
    after.Links.Single(l => l.TransactionId == refund.Id).BookingId.Should().Be(failed);
    after.State.CollectedBookings[done].Sum(x => x.Amount).Should().Be(7, "the completed seat was collected");
    after.State.CollectedBookings[failed].Sum(x => x.Amount).Should().Be(0, "the refunded seat went back to Usable");
    LotEngine.Matches(after.State, f.Balance).Should().BeTrue();
  }

  [Fact]
  public void Same_outcome_is_told_apart_by_the_bookings_end_time_and_a_termination_by_its_terminated_booking()
  {
    var f = new LedgerReplayTests.Ledger(204);
    f.Deposit(40, "card");
    Guid early = Guid.NewGuid(), late = Guid.NewGuid();
    At(f, Booked(f, f.Add(TransactionType.BookingRequest, 9), late), 1);
    At(f, Booked(f, f.Add(TransactionType.BookingRequest, 9), early), 2);
    var c1 = At(f, f.Add(TransactionType.BookingComplete, 9), 10);
    var c2 = At(f, f.Add(TransactionType.BookingComplete, 9), 30);
    var term = At(f, f.Add(TransactionType.BookingTerminated, 4.5m), 60);
    Blocked(Replay(f, null)).Should().BeTrue();
    var after = Replay(f, new()
    {
      // "late" was opened first but completed second (CompletedAt), then terminated
      [early] = new(BookStatus.Completed, c1.CreatedAt.AddSeconds(1), KeyA),
      [late] = new(BookStatus.Terminated, term.CreatedAt.AddSeconds(1), KeyA),
    });
    Blocked(after).Should().BeFalse(string.Join("; ", after.Issues.Select(i => i.Reason)));
    after.Links.Single(l => l.TransactionId == c1.Id).BookingId.Should().Be(early, "its end time is this row's");
    after.Links.Single(l => l.TransactionId == c2.Id).BookingId.Should().Be(late);
    after.Links.Single(l => l.TransactionId == term.Id).BookingId.Should().Be(late);
    after.State.CollectedBookings[early].Sum(x => x.Amount).Should().Be(9);
    after.State.CollectedBookings[late].Sum(x => x.Amount).Should().Be(4.5m, "the termination refunded half of the terminated seat");
    LotEngine.Matches(after.State, f.Balance).Should().BeTrue();
  }

  [Fact]
  public void A_completion_goes_to_the_booking_it_really_closed_even_when_a_neighbour_completed_seconds_later()
  {
    // review: R1 completes B (later terminated), R2 completes A 90 s later; A's end time is within 2 min of R1
    var f = new LedgerReplayTests.Ledger(210);
    f.Deposit(40, "card");
    Guid a = Guid.NewGuid(), b = Guid.NewGuid();
    At(f, Booked(f, f.Add(TransactionType.BookingRequest, 9), a), 1);
    At(f, Booked(f, f.Add(TransactionType.BookingRequest, 9), b), 2);
    var r1 = At(f, f.Add(TransactionType.BookingComplete, 9), 10);
    var i = f.Rows.IndexOf(f.Add(TransactionType.BookingComplete, 9));
    var r2 = f.Rows[i] = f.Rows[i] with { CreatedAt = r1.CreatedAt.AddSeconds(90) };
    var term = At(f, f.Add(TransactionType.BookingTerminated, 4.5m), 60);
    var after = Replay(f, new()
    {
      [a] = new(BookStatus.Completed, r2.CreatedAt.AddMilliseconds(50), KeyA),
      [b] = new(BookStatus.Terminated, term.CreatedAt.AddMilliseconds(50), KeyA),
    });
    Blocked(after).Should().BeFalse(string.Join("; ", after.Issues.Select(x => x.Reason)));
    after.Links.Single(l => l.TransactionId == r1.Id).BookingId.Should().Be(b, "A's own completion row is R2");
    after.Links.Single(l => l.TransactionId == r2.Id).BookingId.Should().Be(a);
    after.Links.Single(l => l.TransactionId == term.Id).BookingId.Should().Be(b);
  }

  [Fact]
  public void Same_outcome_bookings_holding_different_kinds_of_money_are_not_interchangeable()
  {
    // review: seat A paid with promo credit, seat B by card; both cancelled, no end times. Returning B's
    // card piece for A's cancel could turn promo into withdrawable cash: refused, not FIFO.
    var f = new LedgerReplayTests.Ledger(211);
    f.Add(TransactionType.Promotional, 5);
    f.Deposit(5, "card");
    Guid a = Guid.NewGuid(), b = Guid.NewGuid();
    Booked(f, f.Add(TransactionType.BookingRequest, 5), a);
    Booked(f, f.Add(TransactionType.BookingRequest, 5), b);
    f.Add(TransactionType.BookingCancel, 5);
    f.Add(TransactionType.BookingCancel, 5);
    Blocked(Replay(f, new() { [a] = new(BookStatus.Cancelled, null, KeyA), [b] = new(BookStatus.Cancelled, null, KeyA) }))
      .Should().BeTrue();
  }

  [Fact]
  public void A_priority_fee_refund_with_an_order_paired_charge_replays_but_persists_no_link()
  {
    var f = new LedgerReplayTests.Ledger(212);
    f.Deposit(20, "card");
    Guid a = Guid.NewGuid(), b = Guid.NewGuid();
    Booked(f, f.Add(TransactionType.BookingRequest, 5), a);
    var chargeA = f.Add(TransactionType.PriorityFee, 1);
    Booked(f, f.Add(TransactionType.BookingRequest, 5), b);
    var chargeB = f.Add(TransactionType.PriorityFee, 1);
    f.Add(TransactionType.BookingRefund, 5);
    var feeBack = f.Add(TransactionType.PriorityFee, 1, inflow: true);
    // the App layer pairs charge -> booking (here by order) and says which pairings are guesses
    var ia = f.Rows.IndexOf(chargeA); f.Rows[ia] = chargeA with { BookingId = a };
    var ib = f.Rows.IndexOf(chargeB); f.Rows[ib] = chargeB with { BookingId = b };
    var facts = new Dictionary<Guid, BookingFacts> { [a] = new(BookStatus.Refunded, null, KeyA), [b] = new(BookStatus.Pending, null, KeyA) };
    Blocked(Replay(f, null)).Should().BeTrue();
    var guessed = LedgerReplay.Replay(f.WalletId, f.Rows, f.Payments, facts, new HashSet<Guid> { chargeA.Id, chargeB.Id });
    Blocked(guessed).Should().BeFalse(string.Join("; ", guessed.Issues.Select(x => x.Reason)));
    LotEngine.Matches(guessed.State, f.Balance).Should().BeTrue();
    guessed.Links.Should().NotContain(l => l.TransactionId == feeBack.Id, "an order-only pairing is never persisted");
    var exact = LedgerReplay.Replay(f.WalletId, f.Rows, f.Payments, facts);
    exact.Links.Single(l => l.TransactionId == feeBack.Id).ReversesTransactionId.Should().Be(chargeA.Id);
  }

  [Fact]
  public void A_duplicate_passport_refund_links_to_the_duplicate_booking()
  {
    var f = new LedgerReplayTests.Ledger(205);
    f.Deposit(12, "card");
    Guid open = Guid.NewGuid(), dup = Guid.NewGuid();
    Booked(f, f.Add(TransactionType.BookingRequest, 6), open);
    Booked(f, f.Add(TransactionType.BookingRequest, 6), dup);
    var d = f.Add(TransactionType.BookingDuplicate, 6);
    var after = Replay(f, new() { [open] = new(BookStatus.Pending, null, KeyA), [dup] = new(BookStatus.Duplicate, null, KeyA) });
    Blocked(after).Should().BeFalse();
    after.Links.Single(l => l.TransactionId == d.Id).BookingId.Should().Be(dup);
    after.State.Bookings.Keys.Should().Equal(open);
  }

  [Fact]
  public void A_close_row_in_another_text_format_is_matched_by_the_booking_key()
  {
    var f = new LedgerReplayTests.Ledger(206);
    f.Deposit(10, "card");
    Guid a = Guid.NewGuid(), b = Guid.NewGuid();
    Booked(f, f.Add(TransactionType.BookingRequest, 4), a);
    Booked(f, f.Add(TransactionType.BookingRequest, 3), b);
    // the request rows read "A", the close row (a newer text) "Z": no description match at all
    var cancel = f.Add(TransactionType.BookingCancel, 4, key: "Z");
    var zKey = "Z|01 January 2026|05:00 AM";
    Blocked(Replay(f, null)).Should().BeTrue("an amount-only legacy match");
    var after = Replay(f, new() { [a] = new(BookStatus.Cancelled, null, zKey), [b] = new(BookStatus.Pending, null, zKey) });
    Blocked(after).Should().BeFalse(string.Join("; ", after.Issues.Select(i => i.Reason)));
    after.Links.Single(l => l.TransactionId == cancel.Id).BookingId.Should().Be(a);
  }

  [Fact]
  public void A_cancel_on_another_train_is_never_linked_by_outcome_and_amount_alone()
  {
    // review: the cancel names train Z; the only same-amount open booking is on train A and Cancelled
    var f = new LedgerReplayTests.Ledger(213);
    f.Deposit(10, "card");
    var a = Guid.NewGuid();
    Booked(f, f.Add(TransactionType.BookingRequest, 4), a);
    f.Add(TransactionType.BookingCancel, 4, key: "Z");
    var r = Replay(f, new() { [a] = new(BookStatus.Cancelled, null, KeyA) });
    Blocked(r).Should().BeTrue("an amount-only match stays refused");
    r.Links.Should().BeEmpty();
  }

  [Fact]
  public void Unclear_cases_are_still_refused()
  {
    var f = new LedgerReplayTests.Ledger(207);
    f.Deposit(20, "card");
    Guid a = Guid.NewGuid(), b = Guid.NewGuid();
    Booked(f, f.Add(TransactionType.BookingRequest, 5), a);
    Booked(f, f.Add(TransactionType.BookingRequest, 5), b);
    f.Add(TransactionType.BookingCancel, 5);
    // the Bookings table contradicts the ledger (nobody ended Cancelled)
    Blocked(Replay(f, new() { [a] = new(BookStatus.Pending, null, KeyA), [b] = new(BookStatus.Pending, null, KeyA) })).Should().BeTrue();
    // one candidate has no booking row: never guessed
    Blocked(Replay(f, new() { [a] = new(BookStatus.Cancelled, null, KeyA) })).Should().BeTrue();
    // both could have been closed by it, but they ended differently and no end time tells them apart
    var g = new LedgerReplayTests.Ledger(208);
    g.Deposit(20, "card");
    Booked(g, g.Add(TransactionType.BookingRequest, 5), a);
    Booked(g, g.Add(TransactionType.BookingRequest, 5), b);
    g.Add(TransactionType.BookingComplete, 5);
    Blocked(Replay(g, new() { [a] = new(BookStatus.Completed, null, KeyA), [b] = new(BookStatus.Terminated, null, KeyA) })).Should().BeTrue();
    // a booking that ended long before the row cannot be closed by it
    var h = new LedgerReplayTests.Ledger(209);
    h.Deposit(20, "card");
    At(h, Booked(h, h.Add(TransactionType.BookingRequest, 5), a), 1);
    At(h, Booked(h, h.Add(TransactionType.BookingRequest, 5), b), 2);
    var late = At(h, h.Add(TransactionType.BookingCancel, 5), 600);
    var r = Replay(h, new()
    {
      [a] = new(BookStatus.Cancelled, late.CreatedAt.AddMinutes(-300), KeyA), [b] = new(BookStatus.Pending, null, KeyA),
    });
    Blocked(r).Should().BeTrue("the only Cancelled booking ended 5 hours before this cancel row");
  }
}
