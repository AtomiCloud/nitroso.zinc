using CSharp_Result;
using Domain;
using Domain.Transaction;
using Domain.Withdrawal;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals;

// Fair-share withdrawal fee (single-source card): the fee is always the configured rate of what
// was actually paid out. A failed card refund goes back to the wallet; the fee is recomputed on the
// legs that stay and the difference goes back too (or stays reserved as FeeRetained until the
// withdrawal settles). Same fake-edge harness as SingleSourceTests: real services, quoter and
// LotEngine, in-memory repositories; every step asserts the pieces equal the wallet. Synthetic data.
public class FairShareFeeTests
{
  private const string Fp = "card:fp_A";
  private static readonly FeeSpec Four = new() { Percentage = 4m, FlatAmount = 0m };

  // S$100 from two card pieces: 60 (older, leg 1) + 40 (newest, leg 2). 4% -> quoted fee 4 on leg 2.
  private static LegWorld TwoPieces(FeeSpec? fees = null, decimal older = 60m, decimal newest = 40m) =>
    new(x => { x.Fees = fees ?? Four; x.Card(1, older, ageDays: 10, fingerprint: "fp_A").Card(2, newest, ageDays: 2, fingerprint: "fp_A"); });

  private static async Task<WithdrawalPrincipal> Started(LegWorld w, decimal amount = 100m)
  {
    var p = await w.CreateSource(Fp, amount);
    await w.Ok(w.Approve(p.Id));
    return p;
  }

  private static async Task Fail(LegWorld w, WithdrawalPrincipal p, int legNo)
  {
    var leg = w.Now_(p.Id).Legs.Single(l => l.LegNo == legNo);
    var refundId = LegGateway.RefundId(leg.GetRequestId());
    w.Gateway.ConfirmFailedRefund(refundId);
    await w.Ok(w.Svc.ObserveRefund(p.Id, legNo, leg.Attempt, refundId, PayoutOutcome.Failed, "FAILED"));
  }

  private static (decimal Usable, decimal Reserve) Wallet(LegWorld w) => (w.State.Balance.Usable, w.State.Balance.WithdrawReserve);

  // reserve is empty, nothing is held on any piece, and usable + paid + fee == what the wallet started with
  private static void Whole(LegWorld w, decimal original)
  {
    w.AssertPieces();
    w.State.Balance.WithdrawReserve.Should().Be(0m);
    w.State.Lots.Should().OnlyContain(l => l.WithdrawReserve == 0m);
    (w.State.Balance.Usable + w.Sum(TransactionType.WithdrawComplete) + w.Sum(TransactionType.WithdrawFee)).Should().Be(original);
  }

  [Fact]
  public async Task All_legs_succeeding_pays_exactly_the_quoted_fee()
  {
    var w = TwoPieces();
    var p = await Started(w);
    p.Legs.Select(l => (l.Gross, l.Fee, l.Net, l.FeeRetained)).Should().Equal((60m, 0m, 60m, 0m), (40m, 4m, 36m, 0m));
    p.FeeSpec.Should().Be(Four, "the spec is persisted at create");
    await w.Settle(p, 1);
    await w.Settle(p, 2);
    var done = w.Now_(p.Id);
    done.Status.Status.Should().Be(WithdrawStatus.Completed);
    done.FinalFee.Should().Be(4m);
    (w.Sum(TransactionType.WithdrawComplete), w.Sum(TransactionType.WithdrawFee), w.Count(TransactionType.WithdrawReturned)).Should().Be((96m, 4m, 0));
    Whole(w, 100m);
  }

  [Fact]
  public async Task The_newest_leg_failing_charges_the_rate_of_what_was_paid()
  {
    var w = TwoPieces();
    var p = await Started(w);
    await w.Settle(p, 1);
    await Fail(w, p, 2); // the fee-carrying leg fails: today the customer would pay no fee at all

    var done = w.Now_(p.Id);
    done.Status.Status.Should().Be(WithdrawStatus.Completed);
    var failed = done.Legs.Single(l => l.LegNo == 2);
    failed.Status.Should().Be(WithdrawalLegStatus.ReturnedToWallet);
    failed.FeeRetained.Should().Be(2.40m, "4% of the 60 that was paid is held back from the returned 40");
    done.FinalFee.Should().Be(2.40m);
    (w.Sum(TransactionType.WithdrawComplete), w.Sum(TransactionType.WithdrawFee), w.Sum(TransactionType.WithdrawReturned))
      .Should().Be((60m, 2.40m, 37.60m));
    Wallet(w).Should().Be((37.60m, 0m));
    (w.Lot(1).Usable, w.Lot(2).Usable).Should().Be((0m, 37.60m));
    Whole(w, 100m);
  }

  [Fact]
  public async Task An_older_leg_failing_stops_the_fee_on_money_that_was_never_received()
  {
    var w = TwoPieces();
    var p = await Started(w);
    await Fail(w, p, 1); // the 60 leg fails; the 40 leg carries the whole quoted fee (4)
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Processing, "leg 2 is still in flight");
    w.Now_(p.Id).Legs.Single(l => l.LegNo == 1).FeeRetained.Should().Be(0m);
    Wallet(w).Should().Be((60m, 40m));
    await w.Settle(p, 2);

    var done = w.Now_(p.Id);
    done.Status.Status.Should().Be(WithdrawStatus.Completed);
    done.FinalFee.Should().Be(1.60m, "4% of the 40 that was paid");
    (w.Sum(TransactionType.WithdrawComplete), w.Sum(TransactionType.WithdrawFee), w.Sum(TransactionType.WithdrawReturned))
      .Should().Be((36m, 1.60m, 62.40m), "the 60 plus the 2.40 of fee that was not due");
    Wallet(w).Should().Be((62.40m, 0m));
    Whole(w, 100m);
  }

  [Fact]
  public async Task Every_leg_failing_charges_no_fee_and_holds_nothing_back_in_either_order()
  {
    foreach (var order in new[] { new[] { 1, 2 }, new[] { 2, 1 } })
    {
      var w = TwoPieces();
      var p = await Started(w);
      await Fail(w, p, order[0]);
      await Fail(w, p, order[1]);
      var done = w.Now_(p.Id);
      done.Status.Status.Should().Be(WithdrawStatus.Rejected);
      done.Legs.Should().OnlyContain(l => l.Status == WithdrawalLegStatus.ReturnedToWallet && l.FeeRetained == 0m);
      done.FinalFee.Should().BeNull("nothing was settled");
      (w.Count(TransactionType.WithdrawComplete), w.Count(TransactionType.WithdrawFee), w.Sum(TransactionType.WithdrawReturned))
        .Should().Be((0, 0, 100m));
      Wallet(w).Should().Be((100m, 0m));
      Whole(w, 100m);
    }
  }

  [Theory]
  [InlineData(1, 2)] // the older leg fails first, then the newer one completes
  [InlineData(2, 1)]
  public async Task Failure_before_or_after_the_other_leg_completes_gives_the_same_numbers(int failing, int other)
  {
    // order A: the failure arrives first; order B: the other leg completes first
    var a = TwoPieces();
    var pa = await Started(a);
    await Fail(a, pa, failing);
    await a.Settle(pa, other);
    var b = TwoPieces();
    var pb = await Started(b);
    await b.Settle(pb, other);
    await Fail(b, pb, failing);

    foreach (var w in new[] { a, b })
    {
      var done = w.Now_(w.Store.Keys.Single());
      done.Status.Status.Should().Be(WithdrawStatus.Completed);
      Whole(w, 100m);
    }
    (a.Sum(TransactionType.WithdrawComplete), a.Sum(TransactionType.WithdrawFee), a.Sum(TransactionType.WithdrawReturned), Wallet(a))
      .Should().Be((b.Sum(TransactionType.WithdrawComplete), b.Sum(TransactionType.WithdrawFee), b.Sum(TransactionType.WithdrawReturned), Wallet(b)));
    a.Store.Values.Single().FinalFee.Should().Be(b.Store.Values.Single().FinalFee);
    a.Store.Values.Single().FinalFee.Should().Be(failing == 1 ? 1.60m : 2.40m);
  }

  [Fact]
  public async Task The_fair_fee_rounds_to_even_cents_like_the_quote()
  {
    // 2.5% of 30.60 = 0.765 -> 0.76 (to even, not 0.77); the quote on 50.60 is 1.265 -> 1.26
    var w = TwoPieces(TwoAndHalf, older: 30.60m, newest: 20m);
    var p = await Started(w, 50.60m);
    p.Legs.Select(l => (l.Gross, l.Fee)).Should().Equal((30.60m, 0m), (20m, 1.26m));
    await w.Settle(p, 1);
    await Fail(w, p, 2);
    var done = w.Now_(p.Id);
    done.FinalFee.Should().Be(0.76m);
    done.Legs.Single(l => l.LegNo == 2).FeeRetained.Should().Be(0.76m);
    (w.Sum(TransactionType.WithdrawComplete), w.Sum(TransactionType.WithdrawFee), w.Sum(TransactionType.WithdrawReturned))
      .Should().Be((30.60m, 0.76m, 19.24m));
    Whole(w, 50.60m);
  }

  // flat 1.00: 10 (older) + 10 + 0.50 (newest, swallowed by the fee). Quoted fee 1.00 = 0.50 on the
  // middle leg + 0.50 absorbing the newest leg.
  private static LegWorld WithAbsorbed() =>
    new(x => { x.Fees = new FeeSpec { Percentage = 0m, FlatAmount = 1.00m };
      x.Card(1, 10m, ageDays: 9, fingerprint: "fp_A").Card(2, 10m, ageDays: 5, fingerprint: "fp_A").Card(3, 0.50m, ageDays: 2, fingerprint: "fp_A"); });

  [Fact]
  public async Task A_fee_absorbed_leg_stays_and_counts_in_the_base_when_another_leg_fails()
  {
    var w = WithAbsorbed();
    var p = await Started(w, 20.50m);
    p.Legs.Select(l => (l.Gross, l.Fee, l.AbsorbedByFee)).Should().Equal((10m, 0m, false), (10m, 0.50m, false), (0.50m, 0.50m, true));
    await Fail(w, p, 2); // the leg carrying half the fee fails: the absorbed leg stays and its 0.50 still counts
    w.Now_(p.Id).Legs.Single(l => l.LegNo == 2).FeeRetained.Should().Be(0.50m, "Fee(10.50) = 1.00, leg 3 already carries 0.50");
    Wallet(w).Should().Be((9.50m, 11.00m), "leg 1 (10) in flight, the absorbed leg (0.50) and the held 0.50 reserved");
    await w.Settle(p, 1);
    var done = w.Now_(p.Id);
    done.Status.Status.Should().Be(WithdrawStatus.Completed);
    done.FinalFee.Should().Be(1.00m);
    (w.Sum(TransactionType.WithdrawComplete), w.Sum(TransactionType.WithdrawFee), w.Sum(TransactionType.WithdrawReturned))
      .Should().Be((10m, 1.00m, 9.50m));
    Whole(w, 20.50m);
  }

  [Fact]
  public async Task Only_the_absorbed_leg_left_returns_it_too_with_everything_held_released()
  {
    var w = WithAbsorbed();
    var p = await Started(w, 20.50m);
    await Fail(w, p, 2);
    await Fail(w, p, 1); // nothing is paying any more: the absorbed leg and the held fee go back as well
    var done = w.Now_(p.Id);
    done.Status.Status.Should().Be(WithdrawStatus.Rejected);
    done.Legs.Should().OnlyContain(l => l.Status == WithdrawalLegStatus.ReturnedToWallet && l.FeeRetained == 0m);
    (w.Count(TransactionType.WithdrawFee), w.Sum(TransactionType.WithdrawReturned)).Should().Be((0, 20.50m));
    Wallet(w).Should().Be((20.50m, 0m));
    Whole(w, 20.50m);
  }

  [Fact]
  public async Task A_withdrawal_created_before_the_fee_spec_was_stored_keeps_the_old_behaviour()
  {
    var w = TwoPieces();
    var p = await Started(w);
    w.Store[p.Id] = w.Store[p.Id] with { FeeSpec = null }; // an old row
    await w.Settle(p, 1);
    await Fail(w, p, 2);
    var done = w.Now_(p.Id);
    done.Legs.Single(l => l.LegNo == 2).FeeRetained.Should().Be(0m);
    (w.Sum(TransactionType.WithdrawComplete), w.Sum(TransactionType.WithdrawFee), w.Sum(TransactionType.WithdrawReturned))
      .Should().Be((60m, 0m, 40m), "legacy: the returned leg carried the fee, so none is charged");
    Whole(w, 100m);
  }

  [Fact]
  public async Task The_receipt_fee_is_the_final_fee_when_set_and_the_leg_sum_otherwise()
  {
    var w = TwoPieces();
    var p = await Started(w);
    await w.Settle(p, 1);
    await Fail(w, p, 2);
    var principal = w.Now_(p.Id);
    var domain = new Domain.Withdrawal.Withdrawal {
      Principal = principal,
      Wallet = new() { Id = Guid.NewGuid(), UserId = LegWorld.UserId, Record = new() { Usable = 0, BookingReserve = 0, WithdrawReserve = 0 } },
      User = new() { Id = LegWorld.UserId, Record = new() { Username = "Jane", Email = "jane@example.com" } },
      Completer = null,
    };
    var card = new WithdrawalEmailLeg {
      Rail = WithdrawalEmailLegRail.Card, CardBrand = "visa", CardLast4 = "4242", Gross = 60m, Fee = 0m, Net = 60m,
      Status = WithdrawalEmailLegStatus.Completed,
    };
    var model = WithdrawalCompletedEmailModel.From(domain, [card])!;
    (model.Fee, model.Total, model.Gross).Should().Be(("2.40", "60.00", "62.40"));
    WithdrawalCompletedEmailModel.From(domain with { Principal = principal with { FinalFee = null } }, [card])!.Fee
      .Should().Be("0.00", "an old row has no FinalFee: the leg fees are summed as before");
  }

  // S$100 from three card pieces: 50 (oldest) + 30 + 20 (newest, carries the quoted 4.00).
  private static LegWorld ThreePieces() =>
    new(x => { x.Fees = Four; x.Card(1, 50m, ageDays: 12, fingerprint: "fp_A").Card(2, 30m, ageDays: 6, fingerprint: "fp_A").Card(3, 20m, ageDays: 2, fingerprint: "fp_A"); });

  [Fact]
  public async Task A_later_failure_releases_part_of_an_earlier_hold()
  {
    var w = ThreePieces();
    var p = await Started(w);
    p.Legs.Select(l => (l.Gross, l.Fee)).Should().Equal((50m, 0m), (30m, 0m), (20m, 4m));
    await Fail(w, p, 3); // newest fails: 4% of the 80 still paying (3.20) is held back from its 20
    w.Now_(p.Id).Legs.Single(l => l.LegNo == 3).FeeRetained.Should().Be(3.20m);
    Wallet(w).Should().Be((16.80m, 83.20m));
    await Fail(w, p, 1); // oldest fails: only 30 still paying, fee 1.20 -> 2.00 of the hold goes back with its 50
    var mid = w.Now_(p.Id);
    mid.Legs.Single(l => l.LegNo == 3).FeeRetained.Should().Be(1.20m);
    mid.Legs.Single(l => l.LegNo == 1).FeeRetained.Should().Be(0m);
    Wallet(w).Should().Be((68.80m, 31.20m));
    w.AssertPieces();
    await w.Settle(p, 2);

    var done = w.Now_(p.Id);
    done.Status.Status.Should().Be(WithdrawStatus.Completed);
    done.FinalFee.Should().Be(1.20m, "4% of the 30 that was paid");
    (w.Sum(TransactionType.WithdrawComplete), w.Sum(TransactionType.WithdrawFee), w.Sum(TransactionType.WithdrawReturned))
      .Should().Be((30m, 1.20m, 68.80m));
    Wallet(w).Should().Be((68.80m, 0m));
    Whole(w, 100m);
  }

  [Fact]
  public async Task Rejecting_while_a_fee_is_held_releases_the_hold_too()
  {
    var w = TwoPieces();
    var p = await Started(w);
    await Fail(w, p, 2); // proven: returned, 2.40 held back for the 60 still paying
    var older = w.Now_(p.Id).Legs.Single(l => l.LegNo == 1);
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, older.Attempt, LegGateway.RefundId(older.GetRequestId()), PayoutOutcome.Failed, "FAILED")); // unproven: stays Failed
    Wallet(w).Should().Be((37.60m, 62.40m));

    w.Gateway.RefundStatusAnswer = id => id.Contains("-L1-")
      ? Task.FromResult<Result<RefundStatus>>(new RefundStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = id, AcquirerReferenceNumber = null })
      : Task.FromResult<Result<RefundStatus>>(new RefundStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = id, AcquirerReferenceNumber = null });
    var rejected = await w.Ok(w.Svc.Reject(p.Id, "admin", "card refund failed"));
    rejected.Status.Status.Should().Be(WithdrawStatus.Rejected);
    w.Now_(p.Id).Legs.Should().OnlyContain(l => l.FeeRetained == 0m);
    w.Count(TransactionType.WithdrawFee).Should().Be(0);
    (w.Sum(TransactionType.WithdrawReturned) + w.Sum(TransactionType.WithdrawRejected)).Should().Be(100m);
    Wallet(w).Should().Be((100m, 0m));
    Whole(w, 100m);
  }
}
