using Domain.Booking;
using Domain.Transaction;
using Domain.Wallet.Lots;
using Xunit.Abstractions;

namespace UnitTest.Wallets;

// Twins rule: an unlinked legacy row whose candidates are indistinguishable (same train key, amount and
// Bookings facts, EXACTLY the same pieces, not named by any row, not able to move live) is settled FIFO
// without a persisted link, because the choice cannot change any piece now or later. Everything else
// keeps today's refusal. Pure replay, synthetic rows only.
public class LedgerReplayTwinTests(ITestOutputHelper output)
{
  private const string KeyA = "A|01 January 2026|05:00 AM";
  private static readonly Dictionary<Guid, BookingFacts> NoBookings = [];

  private static ReplayReport Replay(IEnumerable<LedgerRow> rows, LedgerReplayTests.Ledger f, IReadOnlyDictionary<Guid, BookingFacts>? facts,
    bool twins = true, bool newest = false) =>
    LedgerReplay.Replay(f.WalletId, rows, f.Payments, facts, null, twins, newest);

  private static ReplayReport Replay(LedgerReplayTests.Ledger f, IReadOnlyDictionary<Guid, BookingFacts>? facts, bool twins = true, bool newest = false) =>
    Replay(f.Rows, f, facts, twins, newest);

  internal static bool Blocked(ReplayReport r) => !r.Succeeded || r.Issues.Any(i =>
    i.Reason.StartsWith("Ambiguous", StringComparison.Ordinal) || i.Reason.StartsWith("Amount-only", StringComparison.Ordinal));

  private static string Why(ReplayReport r) => string.Join("; ", r.Issues.Select(i => i.Reason));

  // what an activation persists
  private static void SamePersisted(ReplayReport a, ReplayReport b)
  {
    a.State.Lots.Should().Equal(b.State.Lots);
    a.Movements.Should().Equal(b.Movements);
    a.Links.Should().Equal(b.Links);
  }

  private static LedgerRow Booked(LedgerReplayTests.Ledger f, LedgerRow row, Guid booking)
  {
    var i = f.Rows.IndexOf(row);
    return f.Rows[i] = row with { BookingId = booking };
  }

  [Fact]
  public void Prod_shape_two_identical_fee_charges_without_bookings_rows_settle_fifo_and_persist_no_link()
  {
    // 2024 history: two seats on one train at different prices, each with a S$2 priority fee taken from
    // the same top-up; one seat refunded with its fee. No Bookings rows, so nothing says which fee came back.
    var f = new LedgerReplayTests.Ledger(501);
    var card = f.Deposit(20, "card");
    f.Add(TransactionType.BookingRequest, 5);
    var charge1 = f.Add(TransactionType.PriorityFee, 2);
    f.Add(TransactionType.BookingRequest, 7);
    var charge2 = f.Add(TransactionType.PriorityFee, 2);
    var refund = f.Add(TransactionType.BookingRefund, 5);
    var feeBack = f.Add(TransactionType.PriorityFee, 2, inflow: true);
    f.Add(TransactionType.BookingComplete, 7);

    var before = Replay(f, NoBookings, twins: false);
    Blocked(before).Should().BeTrue("the previous replay refuses it");
    before.Issues.Should().Contain(i => i.Reason.StartsWith(LedgerReplay.ShapePrefix + "PriorityFee; candidates 2; statuses NoBooking", StringComparison.Ordinal));

    var after = Replay(f, NoBookings);
    Blocked(after).Should().BeFalse(Why(after));
    after.Issues.Should().ContainSingle(i => i.Reason == LedgerReplay.IdenticalReason).Which.TransactionId.Should().Be(feeBack.Id);
    LotEngine.Matches(after.State, f.Balance).Should().BeTrue();
    (f.Balance.Usable, f.Balance.BookingReserve).Should().Be((11m, 0m));
    after.Links.Should().NotContain(l => l.TransactionId == feeBack.Id, "a twin's lineage is unknown: never persisted");
    after.Links.Should().ContainSingle(l => l.TransactionId == refund.Id, "the unique matches still persist");
    // the S$2 went back to the card piece both charges took it from; one charge is still kept
    after.State.Lots.Single(l => l.Id == card).Usable.Should().Be(11);
    after.State.PriorityFees.Should().ContainSingle().Which.Value.Should().Equal(new LotSlice(card, 2));
    // whichever charge the refund closed, the same is persisted
    SamePersisted(after, Replay(f, NoBookings, newest: true));
    after.State.PriorityFees.Keys.Should().Equal(charge2.Id);
    Replay(f, NoBookings, newest: true).State.PriorityFees.Keys.Should().Equal(charge1.Id);
  }

  [Fact]
  public void Identical_seats_without_bookings_rows_one_cancelled_one_open_convert_with_the_same_pieces_either_way()
  {
    var f = new LedgerReplayTests.Ledger(502);
    var card = f.Deposit(12, "card");
    f.Deposit(5, "pay_now");
    var r1 = f.Add(TransactionType.BookingRequest, 4);
    var r2 = f.Add(TransactionType.BookingRequest, 4);
    var cancel = f.Add(TransactionType.BookingCancel, 4);
    Blocked(Replay(f, NoBookings, twins: false)).Should().BeTrue();
    var after = Replay(f, NoBookings);
    Blocked(after).Should().BeFalse(Why(after));
    LotEngine.Matches(after.State, f.Balance).Should().BeTrue();
    after.Links.Should().BeEmpty();
    after.State.Bookings.Should().ContainSingle().Which.Value.Should().Equal(new LotSlice(card, 4));
    after.State.Bookings.Keys.Should().Equal(r2.Id);
    var newest = Replay(f, NoBookings, newest: true);
    SamePersisted(after, newest);
    newest.State.Bookings.Keys.Should().Equal(r1.Id);
    _ = cancel;
  }

  [Fact]
  public void Identical_completed_seats_one_terminated_by_an_unlinked_row_convert()
  {
    var f = new LedgerReplayTests.Ledger(503);
    var card = f.Deposit(20, "card");
    f.Add(TransactionType.BookingRequest, 6);
    f.Add(TransactionType.BookingRequest, 6);
    f.Add(TransactionType.BookingComplete, 6);
    f.Add(TransactionType.BookingComplete, 6);
    var term = f.Add(TransactionType.BookingTerminated, 3);
    Blocked(Replay(f, NoBookings, twins: false)).Should().BeTrue();
    var after = Replay(f, NoBookings);
    Blocked(after).Should().BeFalse(Why(after));
    after.Issues.Where(i => i.Reason == LedgerReplay.IdenticalReason).Select(i => i.TransactionId).Should().Contain(term.Id);
    LotEngine.Matches(after.State, f.Balance).Should().BeTrue();
    after.State.Lots.Single(l => l.Id == card).Usable.Should().Be(11);
    after.Links.Should().BeEmpty("both completions and the termination matched twins");
    SamePersisted(after, Replay(f, NoBookings, newest: true));
  }

  [Fact]
  public void Final_equal_booking_facts_that_contradict_the_row_still_settle_twins()
  {
    // both rows say Cancelled (no end time), yet a duplicate-passport row closed one: the facts cannot
    // pick, but the two seats are indistinguishable and can never move again
    var f = new LedgerReplayTests.Ledger(504);
    f.Deposit(10, "card");
    Guid a = Guid.NewGuid(), b = Guid.NewGuid();
    Booked(f, f.Add(TransactionType.BookingRequest, 4), a);
    Booked(f, f.Add(TransactionType.BookingRequest, 4), b);
    f.Add(TransactionType.BookingDuplicate, 4);
    var facts = new Dictionary<Guid, BookingFacts> { [a] = new(BookStatus.Cancelled, null, KeyA), [b] = new(BookStatus.Cancelled, null, KeyA) };
    Blocked(Replay(f, facts, twins: false)).Should().BeTrue();
    var after = Replay(f, facts);
    Blocked(after).Should().BeFalse(Why(after));
    after.Links.Should().BeEmpty();
    SamePersisted(after, Replay(f, facts, newest: true));
  }

  [Fact]
  public void Same_kind_of_money_on_different_pieces_is_not_a_twin()
  {
    // both seats were paid by card, but from two different top-ups: which one is still booked decides
    // which card payment the money can be refunded to, so it stays refused
    var f = new LedgerReplayTests.Ledger(505);
    f.Deposit(4, "card");
    f.Add(TransactionType.BookingRequest, 4);
    f.Deposit(4, "card");
    f.Add(TransactionType.BookingRequest, 4);
    f.Add(TransactionType.BookingCancel, 4);
    var r = Replay(f, NoBookings);
    Blocked(r).Should().BeTrue();
    r.Issues.Should().Contain(i => i.Reason == LedgerReplay.ShapePrefix
      + "BookingCancel; candidates 2; statuses NoBooking; ended none; compatible 0; own row 0; holdings same; pieces different");
    r.Issues.Should().NotContain(i => i.Reason == LedgerReplay.IdenticalReason);
  }

  [Fact]
  public void Different_facts_live_bookings_and_the_previous_replay_are_never_twins()
  {
    static LedgerReplayTests.Ledger Two(int seed, out Guid a, out Guid b)
    {
      var f = new LedgerReplayTests.Ledger(seed);
      f.Deposit(10, "card");
      a = Guid.NewGuid();
      b = Guid.NewGuid();
      Booked(f, f.Add(TransactionType.BookingRequest, 4), a);
      Booked(f, f.Add(TransactionType.BookingRequest, 4), b);
      f.Add(TransactionType.BookingDuplicate, 4);
      return f;
    }
    // one has a Bookings row, the other none
    var f1 = Two(506, out var a1, out _);
    Blocked(Replay(f1, new Dictionary<Guid, BookingFacts> { [a1] = new(BookStatus.Cancelled, null, KeyA) })).Should().BeTrue();
    // both Cancelled, but at different end times
    var f2 = Two(507, out var a2, out var b2);
    var at = f2.Rows[^1].CreatedAt;
    Blocked(Replay(f2, new Dictionary<Guid, BookingFacts>
    {
      [a2] = new(BookStatus.Cancelled, at.AddMinutes(-30), KeyA), [b2] = new(BookStatus.Cancelled, at.AddMinutes(-40), KeyA),
    })).Should().BeTrue();
    // equal facts, but the bookings can still move live (a later live operation names one by its id)
    foreach (var live in new[] { BookStatus.Pending, BookStatus.Buying, BookStatus.Completed })
    {
      var f3 = Two(508, out var a3, out var b3);
      Blocked(Replay(f3, new Dictionary<Guid, BookingFacts> { [a3] = new(live, null, KeyA), [b3] = new(live, null, KeyA) }))
        .Should().BeTrue($"{live} can still move");
    }
    // without the Bookings table (facts null) nothing changes
    Blocked(Replay(Two(509, out _, out _), null)).Should().BeTrue();
  }

  [Fact]
  public void A_twin_named_by_any_later_row_is_not_interchangeable()
  {
    // the second fee refund names its charge explicitly: had the first (unlinked) refund taken that
    // charge, the named refund would find nothing. Refused rather than guessed.
    var f = new LedgerReplayTests.Ledger(510);
    f.Deposit(20, "card");
    f.Add(TransactionType.PriorityFee, 2);
    var charge2 = f.Add(TransactionType.PriorityFee, 2);
    f.Add(TransactionType.PriorityFee, 2, inflow: true);
    var named = f.Add(TransactionType.PriorityFee, 2, inflow: true);
    f.Rows[f.Rows.IndexOf(named)] = named with { ReversesTransactionId = charge2.Id };
    var r = Replay(f, NoBookings);
    Blocked(r).Should().BeTrue(Why(r));
    r.Issues.Should().NotContain(i => i.Reason == LedgerReplay.IdenticalReason);

    // the same for a booking named by its id
    var g = new LedgerReplayTests.Ledger(511);
    g.Deposit(10, "card");
    Guid a = Guid.NewGuid(), b = Guid.NewGuid();
    Booked(g, g.Add(TransactionType.BookingRequest, 4), a);
    Booked(g, g.Add(TransactionType.BookingRequest, 4), b);
    g.Add(TransactionType.BookingDuplicate, 4);
    var explicitRow = g.Add(TransactionType.BookingDuplicate, 4);
    g.Rows[g.Rows.IndexOf(explicitRow)] = explicitRow with { BookingId = a };
    var facts = new Dictionary<Guid, BookingFacts> { [a] = new(BookStatus.Cancelled, null, KeyA), [b] = new(BookStatus.Cancelled, null, KeyA) };
    Blocked(Replay(g, facts)).Should().BeTrue();
  }

  [Fact]
  public void A_twin_left_over_is_never_guessed_against_a_different_holding_later()
  {
    // A and B are twins; the first cancel takes one. C opens later on the same train and price, paid
    // from another top-up. The second cancel could close the twin left over or C: they hold different
    // pieces, so it is refused, never matched FIFO.
    var f = new LedgerReplayTests.Ledger(512);
    f.Deposit(8, "card");
    f.Add(TransactionType.BookingRequest, 4);
    f.Add(TransactionType.BookingRequest, 4);
    f.Add(TransactionType.BookingCancel, 4);
    f.Add(TransactionType.BookingRequest, 4, key: "Z");
    f.Deposit(4, "card");
    f.Add(TransactionType.BookingRequest, 4);
    f.Add(TransactionType.BookingCancel, 4);
    var r = Replay(f, NoBookings);
    r.Issues.Should().Contain(i => i.Reason == LedgerReplay.IdenticalReason, "the first cancel is a twin match");
    Blocked(r).Should().BeTrue("the second cancel must not guess between the twin left over and C");

    // the same with Bookings facts: C and the twins all Cancelled, so the previous replay's same-kind
    // FIFO (both card) would pick, but not with a twin among the candidates
    var g = new LedgerReplayTests.Ledger(513);
    g.Deposit(8, "card");
    Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
    Booked(g, g.Add(TransactionType.BookingRequest, 4), a);
    Booked(g, g.Add(TransactionType.BookingRequest, 4), b);
    g.Add(TransactionType.BookingDuplicate, 4);
    g.Add(TransactionType.BookingRequest, 4, key: "Z");
    g.Deposit(4, "card");
    Booked(g, g.Add(TransactionType.BookingRequest, 4), c);
    g.Add(TransactionType.BookingCancel, 4);
    var facts = new Dictionary<Guid, BookingFacts>
    {
      [a] = new(BookStatus.Cancelled, null, KeyA), [b] = new(BookStatus.Cancelled, null, KeyA), [c] = new(BookStatus.Cancelled, null, KeyA),
    };
    var s = Replay(g, facts);
    s.Issues.Should().Contain(i => i.Reason == LedgerReplay.IdenticalReason);
    Blocked(s).Should().BeTrue(Why(s));
    s.Issues.Should().NotContain(i => i.Reason == LedgerReplay.InterchangeableReason);
  }

  [Fact]
  public void A_twin_left_over_settles_again_with_a_later_identical_holding()
  {
    // after the twin match, D opens from the same top-up: identical to the twin left over again, so the
    // next cancel is a twin match too, and the result is the same whichever was taken each time
    var f = new LedgerReplayTests.Ledger(514);
    f.Deposit(20, "card");
    f.Add(TransactionType.BookingRequest, 4);
    f.Add(TransactionType.BookingRequest, 4);
    f.Add(TransactionType.BookingCancel, 4);
    f.Add(TransactionType.BookingRequest, 4);
    f.Add(TransactionType.BookingCancel, 4);
    f.Add(TransactionType.BookingComplete, 4);
    var r = Replay(f, NoBookings);
    Blocked(r).Should().BeFalse(Why(r));
    r.Issues.Count(i => i.Reason == LedgerReplay.IdenticalReason).Should().Be(2, "both cancels; the completion then has one candidate");
    SamePersisted(r, Replay(f, NoBookings, newest: true));
    LotEngine.Matches(r.State, f.Balance).Should().BeTrue();
  }

  [Fact]
  public void Random_histories_twin_matches_give_exactly_the_true_pieces_and_never_change_an_accepted_wallet()
  {
    // Simulated customers: top-ups (card, PayNow, promo), seats on two trains at two prices, priority
    // fees, every way a seat ends, terminations, fee refunds and withdrawals. The close rows carry no
    // link (as the old code wrote them) except, sometimes, an explicit one; the truth is known here.
    // Bookings facts: none, truthful, or for some seats only.
    var twinWallets = 0;
    var activated = 0;
    for (var seed = 1; seed <= 4000; seed++)
    {
      var rng = new Random(seed);
      var f = new LedgerReplayTests.Ledger(100_000 + seed);
      var truth = new Dictionary<Guid, Guid>();
      var bookingOf = new Dictionary<Guid, Guid>();
      var outcome = new Dictionary<Guid, BookStatus>();
      var open = new List<LedgerRow>();
      var collected = new List<LedgerRow>();
      var charges = new List<LedgerRow>();
      var factsMode = rng.Next(3); // 0 none, 1 all truthful, 2 some
      for (var step = 0; step < 16; step++)
      {
        var key = rng.Next(4) == 0 ? "B" : "A";
        var usable = f.Balance.Usable;
        switch (rng.Next(9))
        {
          case 0:
            f.Deposit(new[] { 4m, 8m, 12m }[rng.Next(3)], rng.Next(3) == 0 ? "pay_now" : "card");
            break;
          case 1:
            if (rng.Next(3) == 0) f.Add(TransactionType.Promotional, 4);
            else f.Deposit(4, "card");
            break;
          case 2:
          case 3:
            var price = rng.Next(3) == 0 ? 6m : 4m;
            if (usable < price) break;
            var request = f.Add(TransactionType.BookingRequest, price, key);
            if (factsMode == 1 || (factsMode == 2 && rng.Next(2) == 0))
            {
              var booking = Guid.NewGuid();
              request = Booked(f, request, booking);
              bookingOf[request.Id] = booking;
              outcome[booking] = BookStatus.Pending;
            }
            open.Add(request);
            break;
          case 4:
            var fee = rng.Next(2) == 0 ? 1m : 2m;
            if (usable < fee) break;
            charges.Add(f.Add(TransactionType.PriorityFee, fee, key));
            break;
          case 5:
          case 6:
            if (open.Count == 0) break;
            var seat = open[rng.Next(open.Count)];
            var (type, status) = rng.Next(4) switch
            {
              0 => (TransactionType.BookingCancel, BookStatus.Cancelled),
              1 => (TransactionType.BookingRefund, BookStatus.Refunded),
              2 => (TransactionType.BookingDuplicate, BookStatus.Duplicate),
              _ => (TransactionType.BookingComplete, BookStatus.Completed),
            };
            var close = f.Add(type, seat.Amount, LedgerReplay.KeyOf(seat.Description)!.Split('|')[0]);
            truth[close.Id] = seat.Id;
            open.Remove(seat);
            if (type == TransactionType.BookingComplete) collected.Add(seat);
            if (bookingOf.TryGetValue(seat.Id, out var closed)) outcome[closed] = status;
            break;
          case 7:
            if (collected.Count > 0 && rng.Next(2) == 0)
            {
              var done = collected[rng.Next(collected.Count)];
              var term = f.Add(TransactionType.BookingTerminated, done.Amount / 2, LedgerReplay.KeyOf(done.Description)!.Split('|')[0]);
              truth[term.Id] = done.Id;
              collected.Remove(done);
              if (bookingOf.TryGetValue(done.Id, out var ended)) outcome[ended] = BookStatus.Terminated;
            }
            else if (charges.Count > 0)
            {
              var charge = charges[rng.Next(charges.Count)];
              var back = f.Add(TransactionType.PriorityFee, charge.Amount, LedgerReplay.KeyOf(charge.Description)!.Split('|')[0], inflow: true);
              truth[back.Id] = charge.Id;
              charges.Remove(charge);
            }
            break;
          default:
            if (usable < 3) break;
            var w = Guid.NewGuid();
            f.Add(TransactionType.WithdrawRequest, 3, withdrawalId: w, withdrawalStatus: 1);
            f.Add(TransactionType.WithdrawComplete, 3, withdrawalId: w, withdrawalStatus: 1);
            break;
        }
      }
      // sometimes a close row names what it closes (newer rows do)
      for (var i = 0; i < f.Rows.Count; i++)
        if (truth.TryGetValue(f.Rows[i].Id, out var target) && rng.Next(6) == 0)
          f.Rows[i] = f.Rows[i] with { ReversesTransactionId = target };
      var facts = bookingOf.Values.ToDictionary(b => b, b => new BookingFacts(outcome[b], null, KeyA));
      foreach (var (request, booking) in bookingOf)
        if (LedgerReplay.KeyOf(f.Rows.Single(r => r.Id == request).Description)!.StartsWith("B", StringComparison.Ordinal))
          facts[booking] = facts[booking] with { Key = "B|01 January 2026|05:00 AM" };
      var truthRows = f.Rows.Select(r => truth.TryGetValue(r.Id, out var t) ? r with { ReversesTransactionId = t } : r).ToArray();

      var previous = Replay(f, facts, twins: false);
      var now = Replay(f, facts);
      var newest = Replay(f, facts, newest: true);
      var real = Replay(truthRows, f, facts);
      Blocked(real).Should().BeFalse($"seed {seed}: the truth replays: {Why(real)}");
      LotEngine.Matches(real.State, f.Balance).Should().BeTrue();

      // what the backfill activates: no refusal AND the pieces add up to the wallet to the cent (a wrong
      // guess by the previous replay's same-kind FIFO can make a later named row miss: a mismatch, refused)
      bool Activates(ReplayReport r) => !Blocked(r) && LotEngine.Matches(r.State, f.Balance);
      Activates(newest).Should().Be(Activates(now), $"seed {seed}");
      if (Activates(previous))
      {
        Activates(now).Should().BeTrue($"seed {seed}: never newly refused");
        SamePersisted(previous, now);
      }
      if (!Activates(now)) continue;
      activated++;
      if (!Activates(previous)) twinWallets++;
      SamePersisted(now, newest);
      // unless the previous replay's same-kind FIFO was used (it persists its guess), every persisted link
      // is the truth and the pieces are exactly the true ones
      if (now.Issues.Any(i => i.Reason == LedgerReplay.InterchangeableReason)) continue;
      foreach (var link in now.Links.Where(l => truth.ContainsKey(l.TransactionId)))
      {
        if (link.ReversesTransactionId != null) link.ReversesTransactionId.Should().Be(truth[link.TransactionId], $"seed {seed}");
        if (link.BookingId != null) link.BookingId.Should().Be(bookingOf[truth[link.TransactionId]], $"seed {seed}");
      }
      now.State.Lots.Should().Equal(real.State.Lots, $"seed {seed}");
      now.Movements.Should().Equal(real.Movements, $"seed {seed}");
    }
    output.WriteLine($"4000 histories: {activated} activate, {twinWallets} of them only thanks to the twins rule");
    twinWallets.Should().BeGreaterThan(100, "the simulation must exercise the twins rule");
    activated.Should().BeGreaterThan(twinWallets);
  }
}
