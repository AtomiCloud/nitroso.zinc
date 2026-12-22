using Domain;
using Domain.Booking;
using Domain.Passenger;
using Domain.Timings;
using Domain.Transaction;
using Domain.Wallet.Lots;
using Xunit.Abstractions;

namespace UnitTest.Wallets;

// The proof pass (LedgerReplay.WithProofs / LedgerProofs): only where the plain replay refuses a wallet, a
// second replay also reads the passenger in the fee rows, the stamps the bookings carry (PrioritizedAt,
// CompletedAt, LastBuyingAt) and the "Booking Restored" text. It never guesses. The ledger text comes from the
// real TransactionGenerator. Synthetic rows and names only.
public class LedgerProofTests(ITestOutputHelper output)
{
  private static readonly TransactionGenerator Texts = new();
  private static readonly DateTime Start = new(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);
  private const string Ann = "ANN TESTER", Ben = "BEN O'TEST", Cat = "CAT TESTER";

  internal static BookingRecord Train(string passenger, TrainDirection direction = TrainDirection.WToJ, int day = 20, int hour = 21) => new()
  {
    Date = new DateOnly(2026, 11, day), Time = new TimeOnly(hour, 30), Direction = direction,
    Passenger = new PassengerRecord { FullName = passenger, Gender = PassengerGender.F, PassportExpiry = new DateOnly(2030, 1, 1), PassportNumber = "synthetic" },
  };

  internal static string Key(BookingRecord r) => $"{r.Direction.ToHuman()}|{r.Date.ToHuman()}|{r.Time.ToHuman()}";

  internal sealed class Seat(Guid id, LedgerRow request, BookingRecord record)
  {
    public Guid Id { get; } = id;
    public LedgerRow Request { get; } = request;
    public LedgerRow Hold { get; set; } = request; // the request, or the restored row that took its place
    public BookingRecord Record { get; set; } = record;
    public BookStatus Status { get; set; } = BookStatus.Pending;
    public DateTime? Finished { get; set; }
    public DateTime? Buying { get; set; }
    public DateTime? Prioritized { get; set; }
    public decimal? Fee { get; set; }
    public LedgerRow? Charge { get; set; } // while it is not refunded
    public LedgerRow? FirstCharge { get; set; }
    public bool Deleted { get; set; } // its Bookings row is gone (2024)
    public BookingFacts Facts => new(this.Status, this.Finished, Key(this.Record));
    public BookingEvidence Evidence => new(this.Request.Id, this.Buying, this.Prioritized, this.Fee);
  }

  // A wallet as the old code left it: no row names its booking (Truth knows), every stamp where the real
  // services write it: the close row, its fee refund, then CompletedAt; the charge row, then PrioritizedAt.
  internal sealed class Wallet(int seed)
  {
    private int sequence;
    public DateTime Now { get; set; } = Start;
    public LedgerReplayTests.Ledger Ledger { get; } = new(seed);
    public List<Seat> Seats { get; } = [];
    // row -> what it really closes or restores
    public Dictionary<Guid, (Guid Row, Guid? Booking)> Truth { get; } = [];
    public LedgerRow Row(TransactionRecord record)
    {
      var i = this.Ledger.Rows.Count;
      this.Ledger.Add(record.Type, record.Amount, inflow: record.To == Accounts.Usable.DisplayName);
      this.Now = this.Now.AddMilliseconds(4);
      return this.Ledger.Rows[i] = this.Ledger.Rows[i] with
      {
        From = record.From, To = record.To, Description = record.Description, CreatedAt = this.Now,
      };
    }
    private DateTime Stamp() => this.Now = this.Now.AddMilliseconds(6);
    public Wallet Later(double seconds) { this.Now = this.Now.AddSeconds(seconds); return this; }
    public Guid Deposit(decimal amount, string method = "card")
    {
      this.Now = this.Now.AddMilliseconds(4);
      var id = this.Ledger.Deposit(amount, method);
      this.Ledger.Rows[^1] = this.Ledger.Rows[^1] with { CreatedAt = this.Now };
      return id;
    }
    public Seat Book(decimal price, BookingRecord record, bool deleted = false)
    {
      var id = new Guid(++this.sequence, 9, 0, BitConverter.GetBytes((long)seed));
      var request = this.Row(Texts.CreateBooking(price, record));
      var i = this.Ledger.Rows.IndexOf(request);
      // the request row's booking is known from Bookings.TransactionId, unless its Bookings row is gone
      if (!deleted) request = this.Ledger.Rows[i] = request with { BookingId = id };
      var seat = new Seat(id, request, record) { Deleted = deleted };
      this.Seats.Add(seat);
      return seat;
    }
    public LedgerRow Prioritize(Seat s, decimal fee, bool stamped = true)
    {
      s.Charge = s.FirstCharge = this.Row(Texts.PriorityFeeCharge(fee, s.Record));
      s.Fee = fee;
      s.Prioritized = stamped ? this.Stamp() : null;
      this.Truth[s.Charge.Id] = (s.Charge.Id, s.Deleted ? null : s.Id);
      return s.Charge;
    }
    public void Buy(Seat s) { s.Status = BookStatus.Buying; s.Buying = this.Stamp(); }
    public LedgerRow Complete(Seat s) => this.Close(s, Texts.CompleteBooking(this.Create(s), s.Record), BookStatus.Completed);
    public LedgerRow Cancel(Seat s) => this.Close(s, Texts.CancelBooking(this.Create(s), s.Record), BookStatus.Cancelled);
    public LedgerRow Refund(Seat s) => this.Close(s, Texts.RefundBooking(this.Create(s), s.Record), BookStatus.Refunded);
    public LedgerRow Duplicate(Seat s) => this.Close(s, Texts.DuplicateBooking(this.Create(s), s.Record), BookStatus.Duplicate);
    public LedgerRow? FeeBack { get; private set; }
    public LedgerRow Terminate(Seat s) => this.Close(s, Texts.TerminateBooking(s.Record, s.Request.Amount / 2, s.Request.Amount / 2), BookStatus.Terminated);
    private TransactionRecord Create(Seat s) => Texts.CreateBooking(s.Request.Amount, s.Record);
    private LedgerRow Close(Seat s, TransactionRecord record, BookStatus status)
    {
      var row = this.Row(record);
      this.Truth[row.Id] = (s.Hold.Id, s.Deleted ? null : s.Id);
      if (status is BookStatus.Cancelled or BookStatus.Refunded or BookStatus.Duplicate && s.Charge != null)
      {
        this.FeeBack = this.Row(Texts.RefundPriorityFee(s.Fee!.Value, s.Record));
        this.Truth[this.FeeBack.Id] = (s.Charge.Id, s.Deleted ? null : s.Id);
        s.Charge = null;
      }
      s.Status = status;
      s.Finished = this.Stamp();
      return row;
    }
    // BookingService.CompleteNoCollect: an admin delivers the ticket; no ledger row, the money stays held
    public void CompleteNoCollect(Seat s) { s.Status = BookStatus.Completed; s.Finished = this.Stamp(); }
    // 18 Nov 2026, by hand: the hold is taken again, the booking goes back to the queue. keepsFee: the booking
    // still says it paid a priority fee, though its charge went back with the duplicate refund
    public LedgerRow Restore(Seat s, bool keepsFee = false)
    {
      if (keepsFee) s.Charge = s.FirstCharge;
      else s.Fee = null;
      var row = this.Row(Texts.CreateBooking(s.Request.Amount, s.Record) with
      {
        Description = $"Your KTMB ticket booking on {s.Record.Date:dd/MM/yyyy} at {s.Record.Time:HH:mm} was wrongly refunded as a duplicate because of "
          + "a temporary payment problem on our side. It is back in the queue and SGD 10.00 has been placed in reserve again until it is completed or cancelled.",
      });
      s.Status = BookStatus.Pending;
      s.Finished = null;
      s.Hold = row;
      this.Truth[row.Id] = (row.Id, s.Id);
      return row;
    }

    public Dictionary<Guid, BookingFacts> Facts => this.Seats.Where(s => !s.Deleted).ToDictionary(s => s.Id, s => s.Facts);
    public Dictionary<Guid, BookingEvidence> Evidence => this.Seats.Where(s => !s.Deleted).ToDictionary(s => s.Id, s => s.Evidence);
    public ReplayReport Plain(IReadOnlyList<LedgerRow>? rows = null) =>
      LedgerReplay.Replay(this.Ledger.WalletId, rows ?? this.Ledger.Rows, this.Ledger.Payments, this.Facts);
    public ReplayReport Proven(bool newest = false, IReadOnlyList<LedgerRow>? rows = null) =>
      LedgerReplay.WithProofs(LedgerReplay.Replay(this.Ledger.WalletId, rows ?? this.Ledger.Rows, this.Ledger.Payments, this.Facts, twinsNewestFirst: newest),
        this.Ledger.WalletId, rows ?? this.Ledger.Rows, this.Ledger.Payments, this.Facts, this.Evidence, newest);
    // the same ledger with every close and refund row naming exactly what it closes, replayed by the PLAIN
    // rules without the Bookings table: the true pieces, independent of the code under test
    public ReplayReport Real() => LedgerReplay.Replay(this.Ledger.WalletId, this.Ledger.Rows.Select(r =>
      r.Type is TransactionType.BookingRequest || (r.Type == TransactionType.PriorityFee && r.From == Accounts.Usable.DisplayName) || !this.Truth.TryGetValue(r.Id, out var t)
        ? r : r with { ReversesTransactionId = t.Row }).ToArray(), this.Ledger.Payments);
    public bool Activates(ReplayReport r) => !LedgerReplay.Refused(r) && LotEngine.Matches(r.State, this.Ledger.Balance);
  }

  private static string Why(ReplayReport r) => string.Join("; ", r.Issues.Select(i => i.Reason));

  // refused before, activates now, and what an activation persists is the truth
  private static ReplayReport Converts(Wallet w, string reason)
  {
    LedgerReplay.Refused(w.Plain()).Should().BeTrue("the plain replay refuses it");
    var r = w.Proven();
    r.Proven.Should().BeTrue(Why(r));
    w.Activates(r).Should().BeTrue(Why(r));
    r.Issues.Should().Contain(i => i.Reason == reason);
    IsTrue(w, r);
    return r;
  }

  private static void IsTrue(Wallet w, ReplayReport r, string because = "")
  {
    var real = w.Real();
    LedgerReplay.Refused(real).Should().BeFalse($"{because} the truth replays: {Why(real)}");
    real.Issues.Should().NotContain(i => i.Reason.EndsWith("credited as Unknown"), $"{because} the truth explains every row");
    r.State.Lots.Should().Equal(real.State.Lots, because);
    r.Movements.Should().Equal(real.Movements, because);
    foreach (var link in r.Links)
    {
      if (!w.Truth.TryGetValue(link.TransactionId, out var t)) continue;
      (link.BookingId ?? t.Booking).Should().Be(t.Booking, because);
      (link.ReversesTransactionId ?? t.Row).Should().Be(t.Row, because);
    }
  }

  private static void StaysRefused(Wallet w)
  {
    var plain = w.Plain();
    LedgerReplay.Refused(plain).Should().BeTrue();
    var r = w.Proven();
    r.Proven.Should().BeFalse(Why(r));
    // exactly the plain replay's refusal, untouched
    (r.State.Balance, r.Succeeded).Should().Be((plain.State.Balance, plain.Succeeded));
    r.Issues.Should().Equal(plain.Issues);
    r.Movements.Should().Equal(plain.Movements);
    r.Links.Should().Equal(plain.Links);
  }

  // two seats on one train, each with a priority fee paid from its own top-up
  private static (Wallet W, Seat A, Seat B) TwoFees(int seed, string a = Ann, string b = Ben, bool stamped = true, double apart = 60)
  {
    var w = new Wallet(seed);
    w.Deposit(12);
    var s1 = w.Book(10, Train(a));
    w.Prioritize(s1, 2, stamped);
    w.Later(3).Deposit(12, "pay_now");
    var s2 = w.Later(apart).Book(10, Train(b));
    w.Prioritize(s2, 2, stamped);
    w.Later(600);
    return (w, s1, s2);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public void A_fee_refund_goes_back_to_the_passengers_own_charge(bool stamped)
  {
    // the prod shape (type A): the SECOND passenger's booking is cancelled; both fees are on one train
    var (w, _, b) = TwoFees(701, stamped: stamped);
    var paid = b.Charge!;
    w.Cancel(b);
    var r = Converts(w, LedgerReplay.FeeProofReason);
    r.Links.Single(l => l.TransactionId == w.FeeBack!.Id).Should().Be(new ReplayLink(w.FeeBack!.Id, b.Id, paid.Id));
    // the live code finds a fee by its booking: the charge still open keeps its booking too
    r.Links.Should().Contain(new ReplayLink(w.Seats[0].Charge!.Id, w.Seats[0].Id, null));
    // the S$2 is back on the PayNow piece, not on the card one
    r.State.Lots.Single(l => l.Source == LotSource.PayNow).Usable.Should().Be(12);
  }

  [Fact]
  public void Two_fees_of_one_passenger_are_told_apart_by_the_booking_that_closed_in_the_same_request()
  {
    // 15 seconds apart, as on prod: the passenger alone proves nothing, the stamps do
    var (w, _, b) = TwoFees(702, Ann, Ann, apart: 15);
    w.Cancel(b);
    Converts(w, LedgerReplay.FeeProofReason);

    // both cancelled, the second first: each refund belongs to the booking that ended at that moment
    var (v, first, second) = TwoFees(707, Ann, Ann, apart: 15);
    v.Cancel(second);
    v.Later(600).Cancel(first);
    Converts(v, LedgerReplay.FeeProofReason);

    // without the prioritized stamps the same history stays refused
    var (u, _, d) = TwoFees(703, Ann, Ann, stamped: false, apart: 15);
    u.Cancel(d);
    StaysRefused(u);
  }

  [Fact]
  public void The_passenger_alone_or_the_moment_alone_never_settles_a_fee_refund()
  {
    // the name fits Ben's charge, but no booking of Ben's closed at that moment (its end time is another)
    var (w, _, b) = TwoFees(704);
    w.Cancel(b);
    b.Finished = b.Finished!.Value.AddMinutes(-30);
    StaysRefused(w);
    // the moment fits, but the refund names somebody else (a renamed passenger)
    var (u, _, d) = TwoFees(705);
    d.Record = Train(Cat);
    u.Cancel(d);
    StaysRefused(u);
  }

  [Fact]
  public void Two_refunds_of_one_passenger_within_seconds_stay_refused()
  {
    // both of Ann's bookings close within the tolerance: either refund could be either's
    var (w, a, b) = TwoFees(706, Ann, Ann);
    w.Cancel(b);
    w.Later(1).Cancel(a);
    StaysRefused(w);
  }

  // two seats on one train paid from different top-ups; both completed, both cancelled later, so the end
  // times only say when they were cancelled
  private static (Wallet W, LedgerRow First) BothCompletedBothTerminated(int seed, bool stamps = true, bool parallel = false)
  {
    var w = new Wallet(seed);
    w.Deposit(10);
    var a = w.Book(10, Train(Ann));
    w.Later(5).Deposit(10, "pay_now");
    var b = w.Book(10, Train(Ben));
    w.Later(3600).Buy(b);
    if (parallel) w.Later(1).Buy(a);
    var first = w.Later(8).Complete(b);
    if (!parallel) w.Later(2).Buy(a);
    w.Later(8).Complete(a);
    if (!stamps) (a.Buying, b.Buying) = (null, null);
    w.Later(86400).Terminate(a);
    w.Later(60).Terminate(b);
    return (w, first);
  }

  [Fact]
  public void A_completion_is_not_of_a_booking_whose_purchase_started_later()
  {
    var (w, first) = BothCompletedBothTerminated(711);
    var r = Converts(w, LedgerReplay.PurchaseProofReason);
    r.Links.Single(l => l.TransactionId == first.Id).BookingId.Should().Be(w.Seats[1].Id);
  }

  [Fact]
  public void Purchases_that_overlap_or_were_never_stamped_stay_refused()
  {
    StaysRefused(BothCompletedBothTerminated(712, parallel: true).W);
    StaysRefused(BothCompletedBothTerminated(713, stamps: false).W);
    // one stamp is missing: the other booking is ruled out, but nothing says this one had started
    var (w, _) = BothCompletedBothTerminated(714);
    w.Seats[1].Buying = null;
    StaysRefused(w);
  }

  // a duplicate refund that was put back by hand, then bought; another seat of the same price is open on
  // another train, paid from another top-up
  private static (Wallet W, Seat S, LedgerRow Restored) Restored(int seed)
  {
    var w = new Wallet(seed);
    w.Deposit(10, "pay_now");
    var s = w.Book(10, Train(Ann));
    w.Later(9).Deposit(10);
    w.Book(10, Train(Ben, TrainDirection.JToW, day: 25));
    w.Later(3600).Duplicate(s);
    var row = w.Later(3600).Restore(s);
    return (w, s, row);
  }

  [Fact]
  public void A_restored_booking_is_the_one_its_duplicate_refund_closed()
  {
    var (w, s, row) = Restored(721);
    w.Later(60).Buy(s);
    var done = w.Later(8).Complete(s);
    var r = Converts(w, LedgerReplay.RestoredProofReason);
    r.Links.Should().Contain(new ReplayLink(row.Id, s.Id, null));
    r.Links.Should().Contain(new ReplayLink(done.Id, s.Id, null));
    r.State.CollectedBookings[s.Id].Sum(x => x.Amount).Should().Be(10);
    r.State.Bookings.Keys.Should().Equal(w.Seats[1].Id);

    // refunded as a duplicate a second time
    var (u, t, again) = Restored(722);
    var second = u.Later(3600).Duplicate(t);
    var q = Converts(u, LedgerReplay.RestoredProofReason);
    q.Links.Should().Contain(new ReplayLink(second.Id, t.Id, again.Id));
  }

  [Fact]
  public void A_booking_that_stayed_a_duplicate_was_not_the_restored_one()
  {
    var w = new Wallet(725);
    w.Deposit(10);
    var a = w.Book(10, Train(Ann));
    w.Deposit(10, "pay_now");
    var b = w.Book(10, Train(Ben));
    w.Later(60).Duplicate(a);
    w.Later(60).Duplicate(b);
    w.Later(3600).Restore(b);
    w.Later(60).Buy(b);
    w.Later(8).Complete(b);
    Converts(w, LedgerReplay.RestoredProofReason);
  }

  [Fact]
  public void A_restored_booking_named_by_hand_replays_again()
  {
    // once activated (or linked by hand) the restored row carries its booking: same result
    var (w, s, row) = Restored(723);
    w.Later(60).Buy(s);
    w.Later(8).Complete(s);
    var named = w.Ledger.Rows.Select(r => r.Id == row.Id ? r with { BookingId = s.Id } : r).ToArray();
    LedgerReplay.Refused(w.Plain(named)).Should().BeTrue("the plain replay cannot start one booking twice");
    var r = w.Proven(rows: named);
    r.Proven.Should().BeTrue(Why(r));
    r.Movements.Should().Equal(w.Proven().Movements);
    // a wrong name is refused, not followed
    var wrong = w.Ledger.Rows.Select(r => r.Id == row.Id ? r with { BookingId = w.Seats[1].Id } : r).ToArray();
    w.Proven(rows: wrong).Proven.Should().BeFalse();
  }

  [Fact]
  public void A_restored_booking_with_two_possible_owners_stays_refused()
  {
    // two seats of one train, both refunded as duplicates, both restored: which row is whose is not proven
    var w = new Wallet(724);
    w.Deposit(10);
    var a = w.Book(10, Train(Ann));
    w.Deposit(10, "pay_now");
    var b = w.Book(10, Train(Ben));
    w.Later(60).Duplicate(a);
    w.Later(60).Duplicate(b);
    w.Later(60).Restore(a);
    w.Later(2).Restore(b);
    foreach (var s in new[] { a, b }) { w.Later(60).Buy(s); w.Later(8).Complete(s); }
    StaysRefused(w);
    // knowing which refund was whose is not enough: the restored rows still fit both
    var refunds = w.Ledger.Rows.Select(r => r.Type == TransactionType.BookingDuplicate ? r with { ReversesTransactionId = w.Truth[r.Id].Row } : r).ToArray();
    LedgerReplay.Refused(w.Proven(rows: refunds)).Should().BeTrue();
    // naming one refund and one restored row by hand settles the rest (the links SQL)
    var (refund, restored) = (w.Truth.First(t => t.Value.Row == a.Request.Id).Key, a.Hold.Id);
    var named = w.Ledger.Rows.Select(r => r.Id == refund || r.Id == restored ? r with { BookingId = a.Id } : r).ToArray();
    var r = w.Proven(rows: named);
    r.Proven.Should().BeTrue(Why(r));
    IsTrue(w, r);
  }

  [Fact]
  public void A_hold_whose_booking_was_deleted_is_matched_when_every_other_booking_is_ruled_out()
  {
    // the 2024 shape: seats later completed, and one cancelled seconds after it was made whose Bookings row is gone
    var w = new Wallet(731);
    w.Deposit(10);
    var a = w.Book(10, Train(Ann));
    w.Deposit(10, "pay_now");
    var gone = w.Later(3600).Book(10, Train(Ann), deleted: true);
    var cancel = w.Later(12).Cancel(gone);
    w.Later(3600).Complete(a);
    var r = Converts(w, LedgerReplay.EliminationProofReason);
    r.Links.Should().Contain(new ReplayLink(cancel.Id, null, gone.Request.Id));

    // two deleted bookings from different top-ups: nothing rules either out
    var u = new Wallet(732);
    u.Deposit(10);
    u.Book(10, Train(Ann), deleted: true);
    u.Deposit(10, "pay_now");
    var second = u.Book(10, Train(Ben), deleted: true);
    u.Later(12).Cancel(second);
    StaysRefused(u);

    // two duplicate refunds: the first one's booking completed only because it was restored, so its outcome
    // does not rule it out, and that refund is not the deleted booking's
    var v = new Wallet(733);
    v.Deposit(10);
    var other = v.Book(10, Train(Ann), deleted: true);
    v.Deposit(10, "pay_now");
    var back = v.Book(10, Train(Ben));
    v.Later(60).Duplicate(back);
    v.Later(60).Duplicate(other);
    v.Later(3600).Restore(back);
    v.Later(60).Buy(back);
    v.Later(8).Complete(back);
    StaysRefused(v);
  }

  [Fact]
  public void The_only_hold_on_a_train_is_refused_when_its_booking_contradicts_the_row()
  {
    // a completion with one hold on its train, in a wallet the proof pass otherwise settles
    var (w, _) = BothCompletedBothTerminated(715);
    var lone = w.Later(60).Book(5, Train(Cat, day: 23));
    w.Later(60).Buy(lone);
    w.Later(8).Complete(lone);
    Converts(w, LedgerReplay.PurchaseProofReason);
    // the same ledger, but its booking says it was bought only later, or that it is still waiting
    lone.Buying = lone.Finished!.Value.AddMinutes(5);
    StaysRefused(w);
    lone.Buying = null;
    (lone.Status, lone.Finished) = (BookStatus.Pending, null);
    StaysRefused(w);
  }

  [Fact]
  public void A_wallet_with_a_booking_moved_to_another_train_stays_refused()
  {
    // Cat's booking was moved onto Ann and Ben's train after it was made; the completion is Cat's. By text only
    // Ann and Ben are on that train and only Ben's purchase had started: Ben must not be "proven"
    var w = new Wallet(741);
    w.Deposit(10);
    var a = w.Book(10, Train(Ann));
    w.Deposit(10, "pay_now");
    var b = w.Book(10, Train(Ben));
    w.Deposit(10);
    var c = w.Book(10, Train(Cat, day: 21));
    c.Record = Train(Cat);
    w.Later(60).Buy(b);
    w.Later(1).Buy(c);
    w.Later(8).Complete(c);
    w.Later(8).Complete(b);
    w.Later(60).Buy(a);
    w.Later(8).Complete(a);
    foreach (var s in new[] { a, b, c }) w.Later(3600).Terminate(s);
    StaysRefused(w);

    // the same through a deleted booking: the moved booking's cancel names the train of a hold nothing is
    // known about, so nothing contradicts that hold
    var (u, _, prioritized) = TwoFees(742);
    u.Cancel(prioritized);
    u.Deposit(5);
    u.Book(5, Train(Ann, day: 24), deleted: true);
    u.Deposit(5, "pay_now");
    var moved = u.Book(5, Train(Cat, day: 25));
    moved.Record = Train(Cat, day: 24);
    u.Later(60).Cancel(moved);
    StaysRefused(u);

    // moved, refunded as a duplicate and put back on its new train: another open hold there fits both rows
    var v = new Wallet(743);
    v.Deposit(10);
    moved = v.Book(10, Train(Cat, day: 24));
    v.Deposit(10, "pay_now");
    v.Book(10, Train(Ben));
    moved.Record = Train(Cat);
    v.Later(60).Duplicate(moved);
    v.Later(3600).Restore(moved);
    StaysRefused(AndFees(v));
  }

  // another train whose fee refund only the proof pass settles, so that the wallet is not refused for that
  private static Wallet AndFees(Wallet w)
  {
    w.Later(60).Deposit(12);
    w.Prioritize(w.Book(10, Train(Ann, day: 25)), 2);
    w.Later(60).Deposit(12, "pay_now");
    var b = w.Later(60).Book(10, Train(Ben, day: 25));
    w.Prioritize(b, 2);
    w.Later(600).Cancel(b);
    return w;
  }

  [Fact]
  public void A_completion_without_a_ledger_row_never_takes_another_bookings_row()
  {
    // review F1: an admin completes A by hand (complete-without-collect: no row, its money stays held) a minute
    // before B completes; B is terminated later, so only A's end time claims B's completion row
    var w = new Wallet(771);
    w.Deposit(10);
    var a = w.Book(10, Train(Ann));
    w.Later(5).Deposit(10, "pay_now");
    var b = w.Book(10, Train(Ben));
    w.Later(3600).Buy(a);
    w.Later(1).Buy(b);
    w.Later(600).CompleteNoCollect(a);
    w.Later(60).Complete(b);
    w.Later(86400).Terminate(b);
    StaysRefused(AndFees(w));

    // the other way round: A is terminated without ever having been collected
    var u = new Wallet(772);
    u.Deposit(10);
    a = u.Book(10, Train(Ann));
    u.Later(5).Deposit(10, "pay_now");
    b = u.Book(10, Train(Ben));
    u.Later(3600).Buy(a);
    u.Later(1).Buy(b);
    u.Later(20).Complete(b);
    u.Later(6000).CompleteNoCollect(a);
    u.Later(86400).Terminate(a);
    StaysRefused(AndFees(u));
  }

  [Fact]
  public void A_booking_never_claims_the_completion_written_after_its_own_end_time()
  {
    // B's end time lands 0.9 s after its row, and A's row 0.3 s after that: A's row is nearer, but a row is
    // always written before its booking's end time, so it is not B's
    var w = new Wallet(779);
    w.Deposit(10);
    var a = w.Book(10, Train(Ann));
    w.Later(5).Deposit(10, "pay_now");
    var b = w.Book(10, Train(Ben));
    w.Later(3600).Buy(a);
    w.Later(1).Buy(b);
    var first = w.Later(20).Complete(b);
    b.Finished = first.CreatedAt.AddSeconds(0.9);
    w.Now = b.Finished.Value;
    var second = w.Later(0.3).Complete(a);
    w.Later(86400).Terminate(a);
    var r = Converts(AndFees(w), LedgerReplay.OutcomeReason);
    r.Links.Single(l => l.TransactionId == first.Id).BookingId.Should().Be(b.Id);
    r.Links.Single(l => l.TransactionId == second.Id).BookingId.Should().Be(a.Id);
  }

  [Fact]
  public void A_hold_without_a_readable_train_keeps_the_wallet_refused()
  {
    // a "Booking Restored" row in other words: nothing says which train its hold is on, so the booking's second
    // duplicate refund would take the only hold left on the train, a deleted booking's
    var w = new Wallet(780);
    w.Deposit(10);
    var c = w.Book(10, Train(Cat));
    w.Later(60).Duplicate(c);
    w.Later(5).Deposit(10, "pay_now");
    w.Book(10, Train(Ann), deleted: true);
    var restored = w.Later(3600).Restore(c);
    w.Ledger.Rows[w.Ledger.Rows.IndexOf(restored)] = restored with { Description = "Your ticket booking is back in the queue." };
    w.Later(60).Duplicate(c);
    StaysRefused(AndFees(w));
  }

  [Fact]
  public void A_row_named_by_hand_is_not_judged_by_its_bookings_status()
  {
    // a completed ticket was refunded once more, out of the money held for a ticket completed by hand: no rule
    // can prove that, so the row stays refused until somebody names its booking (the links SQL)
    var w = new Wallet(776);
    w.Deposit(20);
    var a = w.Book(10, Train(Ann));
    var b = w.Book(10, Train(Ben, day: 22));
    w.Later(60).Buy(a);
    w.Later(8).Complete(a);
    var again = w.Later(3600).Row(Texts.RefundBooking(Texts.CreateBooking(10, a.Record), a.Record));
    w.Later(3600).CompleteNoCollect(b);
    w.Truth[again.Id] = (b.Request.Id, b.Id);
    AndFees(w);
    StaysRefused(w);
    var r = w.Proven(rows: w.Ledger.Rows.Select(x => x.Id == again.Id ? x with { BookingId = b.Id } : x).ToArray());
    r.Proven.Should().BeTrue(Why(r));
    IsTrue(w, r);
  }

  [Fact]
  public void A_fee_refund_never_takes_the_only_charge_left_when_it_is_another_passengers()
  {
    // review F2: a restored booking still says it paid a fee, so its cancel refunds that fee a second time; the
    // only charge left on the train is Ann's
    var w = new Wallet(773);
    w.Deposit(24);
    var a = w.Book(10, Train(Ann));
    w.Prioritize(a, 2);
    w.Later(5).Deposit(12, "pay_now");
    var c = w.Later(60).Book(10, Train(Cat));
    w.Prioritize(c, 2);
    w.Later(600).Duplicate(c);
    w.Later(3600).Restore(c, keepsFee: true);
    w.Later(60).Cancel(c);
    w.Later(60).Complete(a); // her fee is kept, so no later live refund would miss it
    StaysRefused(w);

    // the second refund is a second duplicate refund: no booking ended at that moment, only the name tells
    var u = new Wallet(777);
    u.Deposit(12);
    c = u.Book(10, Train(Cat));
    u.Prioritize(c, 2);
    u.Later(600).Duplicate(c);
    u.Later(3600).Restore(c, keepsFee: true);
    u.Later(5).Deposit(12, "pay_now");
    a = u.Book(9, Train(Ann));
    u.Prioritize(a, 2);
    u.Later(600).Duplicate(c);
    u.Later(3600).Restore(c, keepsFee: true);
    u.Later(60).Complete(c);
    u.Later(60).Complete(a);
    StaysRefused(AndFees(u));

    // one passenger twice, both fees within seconds: neither charge is proven, and the second refund of the
    // restored booking would take its sibling's
    var v = new Wallet(778);
    v.Deposit(24);
    a = v.Book(10, Train(Ann));
    c = v.Later(1).Book(10, Train(Ann));
    v.Prioritize(a, 2);
    v.Later(2).Prioritize(c, 2);
    v.Later(60).Complete(a);
    v.Later(600).Duplicate(c);
    v.Later(3600).Restore(c, keepsFee: true);
    v.Later(60).Cancel(c);
    StaysRefused(AndFees(v));
  }

  [Fact]
  public void An_open_booking_whose_fee_could_not_be_refunded_live_keeps_the_wallet_refused()
  {
    // review F3: the live refund finds the charge by its booking. One passenger twice, both fees within
    // seconds: which charge is whose is not proven, and one of the two bookings is still open
    var w = new Wallet(774);
    w.Deposit(24);
    var a = w.Book(10, Train(Ann));
    var b = w.Later(1).Book(10, Train(Ann));
    w.Prioritize(a, 2);
    w.Later(2).Prioritize(b, 2);
    w.Later(600).Cancel(a);
    StaysRefused(AndFees(w));

    // a restored booking that still says it paid a fee, though that charge was refunded
    var u = new Wallet(775);
    u.Deposit(24);
    var s = u.Book(10, Train(Ann));
    u.Prioritize(s, 2);
    u.Later(600).Duplicate(s);
    u.Later(3600).Restore(s, keepsFee: true);
    StaysRefused(AndFees(u));
    s.Fee = null;
    Converts(u, LedgerReplay.RestoredProofReason);
  }

  [Fact]
  public void A_wallet_the_plain_replay_accepts_is_returned_untouched()
  {
    var w = new Wallet(751);
    w.Deposit(20);
    var a = w.Book(10, Train(Ann));
    w.Later(60).Cancel(a);
    var plain = w.Plain();
    LedgerReplay.WithProofs(plain, w.Ledger.WalletId, w.Ledger.Rows, w.Ledger.Payments, w.Facts, w.Evidence).Should().BeSameAs(plain);
  }

  [Fact]
  public void The_restored_train_is_read_only_from_a_restored_row()
  {
    var (_, _, row) = Restored(761);
    LedgerProofs.RestoredTrain(row).Should().Be("|20 November 2026|9:30 PM");
    Key(Train(Ann)).Should().EndWith("|20 November 2026|9:30 PM");
    LedgerProofs.RestoredTrain(row with { Type = TransactionType.BookingComplete }).Should().BeNull();
    LedgerProofs.RestoredTrain(row with { Description = row.Description.Replace("20/11/2026", "31/02/2026") }).Should().BeNull();
    LedgerProofs.RestoredTrain(row with { Description = Texts.CreateBooking(10, Train(Ann)).Description }).Should().BeNull();
  }

  [Fact]
  public void Random_histories_a_proven_wallet_has_exactly_the_true_pieces_and_no_accepted_wallet_changes()
  {
    // Simulated customers: top-ups, seats of three passengers on trains that share a date and time in both
    // directions, priority fees (some without their stamp), purchases that overlap, are put back or skip Buying,
    // every way a seat ends, terminations, duplicates restored by hand, bookings moved to another train, renamed
    // passengers and deleted Bookings rows; operations often only seconds apart. Some rows name what they close.
    var (activated, proven) = (0, 0);
    var by = LedgerReplay.ProofReasons.ToDictionary(r => r, _ => 0);
    var plainRefused = 0;
    const int histories = 12000;
    for (var seed = 1; seed <= histories; seed++)
    {
      var rng = new Random(seed);
      var w = new Wallet(200_000 + seed);
      var trains = new[] { (TrainDirection.WToJ, 20), (TrainDirection.JToW, 20), (TrainDirection.WToJ, 21) };
      var names = new[] { Ann, Ben, Cat };
      BookingRecord Any() { var (d, day) = trains[rng.Next(8) switch { 0 => 1, 1 => 2, _ => 0 }]; return Train(names[rng.Next(3)], d, day); }
      Seat? Pick(params BookStatus[] status) { var s = w.Seats.Where(x => status.Contains(x.Status)).ToArray(); return s.Length == 0 ? null : s[rng.Next(s.Length)]; }
      var deletes = rng.Next(4) == 0;
      // an admin sometimes completes without collecting (possible since Jul 2026; every deleted booking had
      // ended by 2024, so never both)
      var byHand = !deletes && rng.Next(4) == 0;
      var steps = rng.Next(15, 50);
      for (var step = 0; step < steps; step++)
      {
        w.Later(rng.Next(4) switch { 0 => 0.3 + rng.NextDouble() * 3, 1 => 5 + rng.Next(20), _ => 200 + rng.Next(100_000) });
        var usable = w.Ledger.Balance.Usable;
        switch (rng.Next(14))
        {
          case 0 or 1:
            w.Deposit(new[] { 4m, 5m, 9m }[rng.Next(3)], rng.Next(2) == 0 ? "card" : "pay_now");
            break;
          case 2 or 3 or 4 or 11:
            var price = rng.Next(8) == 0 ? 6m : 4m;
            if (usable < price) break;
            var seat = w.Book(price, Any(), deletes && rng.Next(3) == 0);
            if (rng.Next(2) == 0 && usable - price >= 1) w.Prioritize(seat, 1, stamped: rng.Next(5) != 0);
            break;
          case 5 or 6:
            if (Pick(BookStatus.Pending) is { } start) w.Buy(start);
            break;
          case 7 or 8:
            // completed from Buying; sometimes by hand without ever entering it
            if ((rng.Next(6) == 0 ? Pick(BookStatus.Pending) : Pick(BookStatus.Buying)) is not { } bought) break;
            if (byHand && rng.Next(4) == 0) w.CompleteNoCollect(bought);
            else w.Complete(bought);
            break;
          case 9 or 12:
            if (rng.Next(6) == 0 && Pick(BookStatus.Buying) is { } stuck) { stuck.Status = BookStatus.Pending; break; }
            if (Pick(BookStatus.Completed) is { } ended && w.Truth.Values.Any(t => t.Row == ended.Hold.Id)) w.Terminate(ended);
            break;
          case 10:
            if (rng.Next(3) == 0 && Pick(BookStatus.Buying) is { Deleted: false } dup) w.Duplicate(dup);
            else if (Pick(BookStatus.Pending) is { } open) _ = rng.Next(3) == 0 ? w.Refund(open) : w.Cancel(open);
            break;
          default:
            if (rng.Next(2) == 0 && w.Seats.FirstOrDefault(s => s.Status == BookStatus.Duplicate) is { } wronged && usable >= wronged.Request.Amount)
              w.Restore(wronged, keepsFee: rng.Next(2) == 0);
            else if (rng.Next(12) == 0 && Pick(BookStatus.Pending) is { Deleted: false } moved)
              moved.Record = rng.Next(3) == 0 ? moved.Record with { Passenger = Any().Passenger } : Any() with { Passenger = moved.Record.Passenger };
            break;
        }
      }
      // sometimes a close row names what it closes (newer rows do)
      for (var i = 0; i < w.Ledger.Rows.Count; i++)
        if (w.Ledger.Rows[i] is { Type: not TransactionType.BookingRequest } row && w.Truth.TryGetValue(row.Id, out var target) && target.Row != row.Id && rng.Next(8) == 0)
          w.Ledger.Rows[i] = row with { ReversesTransactionId = target.Row };

      var plain = w.Plain();
      var now = w.Proven();
      if (!LedgerReplay.Refused(plain))
      {
        now.Proven.Should().BeFalse($"seed {seed}");
        now.State.Lots.Should().Equal(plain.State.Lots, $"seed {seed}");
        now.Movements.Should().Equal(plain.Movements, $"seed {seed}");
        now.Links.Should().Equal(plain.Links, $"seed {seed}");
        activated++;
        continue;
      }
      plainRefused++;
      if (!now.Proven) continue;
      proven++;
      foreach (var reason in now.Issues.Select(i => i.Reason).Distinct().Where(by.ContainsKey)) by[reason]++;
      LotEngine.Matches(now.State, w.Ledger.Balance).Should().BeTrue($"seed {seed}: to the cent");
      now.Issues.Should().NotContain(i => i.Reason == LedgerReplay.InterchangeableReason, $"seed {seed}: never a guess");
      IsTrue(w, now, $"seed {seed}");
      var newest = w.Proven(newest: true);
      newest.State.Lots.Should().Equal(now.State.Lots, $"seed {seed}");
      newest.Movements.Should().Equal(now.Movements, $"seed {seed}");
      newest.Links.Should().Equal(now.Links, $"seed {seed}");
    }
    output.WriteLine($"{histories} histories: {activated} accepted as before, {plainRefused} refused before, {proven} of them proven now");
    foreach (var (reason, n) in by) output.WriteLine($"  {n}: {reason}");
    activated.Should().BeGreaterThan(1000);
    proven.Should().BeGreaterThan(500, "the simulation must exercise the proof pass");
    by.Values.Should().OnlyContain(n => n > 30, "and each of its rules");
  }
}
