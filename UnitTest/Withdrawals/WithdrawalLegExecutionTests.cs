using System.Collections.Immutable;
using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using UnitTest.Withdrawals.Pieces;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;
using DomainWithdrawal = Domain.Withdrawal.Withdrawal;
using DomainTx = Domain.Transaction.Transaction;

namespace UnitTest.Withdrawals;
// Z6c: approve, settlement, replay, out-of-order events, failure, switch/merge/failover,
// mark-paid and never-release rules of the REAL WithdrawalLegService on the in-memory
// harness (see WithdrawalLegHarness.cs). Create/cancel/reject live in WithdrawalLegTests.
public class WithdrawalLegExecutionTests
{
  private static LegWorld Owner() => new LegWorld().Card(1, 30).PayNow(2, 26);
  private static readonly IReadOnlyList<QuotePick> OwnerPicks = LegWorld.Picks((1, 30), (2, 26));

  private static string Code(Result<WithdrawalPrincipal> r) =>
    r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject.Code;

  [Fact]
  public async Task An_absorbed_paynow_leg_is_never_executed_and_the_fee_still_collects_exactly()
  {
    var w = new LegWorld().Card(1, 20, ageDays: 10).Card(2, 35, ageDays: 1).PayNow(3, 1);
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 35), (3, 1)), null, null);
    await w.Ok(w.Approve(p.Id));
    w.Gateway.PayoutCalls.Should().BeEmpty();
    w.Gateway.RefundCalls.Select(r => (r.PaymentIntentId, r.Amount)).Should()
      .BeEquivalentTo(new[] { ("int_1", 20m), ("int_2", 34.6m) });
    foreach (var legNo in w.Now_(p.Id).Legs.Where(l => l.Rail == WithdrawalLegRail.Card).Select(l => l.LegNo)) await w.Settle(p, legNo);

    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Completed);
    w.Sum(TransactionType.WithdrawComplete).Should().Be(54.6m);
    w.Sum(TransactionType.WithdrawFee).Should().Be(1.4m);
    w.Lots().Should().OnlyContain(l => l.Reserve == 0 && l.Usable == 0);
    w.State.Balance.Should().Be(new WalletRecord { Usable = 0, BookingReserve = 0, WithdrawReserve = 0 });
  }

  // ---- approve

  [Fact]
  public async Task Approve_is_refused_until_every_leg_is_verified_and_calls_no_gateway_meanwhile()
  {
    var w = Owner();
    var p = await w.Create(OwnerPicks);
    w.SyncVerified = false;

    var refused = await w.Approve(p.Id);
    Code(refused).Should().Be("sync_unverified");
    w.Gateway.RefundCalls.Should().BeEmpty();
    w.Gateway.PayoutCalls.Should().BeEmpty();
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Pending);
    w.Now_(p.Id).Legs.Should().OnlyContain(l => l.Status == WithdrawalLegStatus.Pending && l.Attempt == 0);
    w.State.Balance.WithdrawReserve.Should().Be(56);

    w.SyncVerified = true;
    await w.Ok(w.Approve(p.Id));
    w.Gateway.RefundCalls.Should().HaveCount(1);
    w.Gateway.PayoutCalls.Should().HaveCount(1);
  }

  [Fact]
  public async Task Approve_creates_one_refund_fragment_per_card_leg_on_its_own_intent_plus_one_paynow_payout()
  {
    var w = new LegWorld().Card(1, 20, ageDays: 10).Card(2, 30, ageDays: 1).PayNow(3, 10);
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 30), (3, 10)));
    await w.Ok(w.Approve(p.Id));

    // fee 1.5 comes off PayNow first (10 of it), then 0.5 off the newest card piece
    var cards = w.Now_(p.Id).Legs.Where(l => l.Rail == WithdrawalLegRail.Card).OrderBy(l => l.LegNo).ToArray();
    w.Gateway.RefundCalls.Should().HaveCount(2);
    foreach (var leg in cards)
    {
      var call = w.Gateway.RefundCalls.Single(c => c.RequestId == $"{p.Id}-L{leg.LegNo}-1");
      call.PaymentIntentId.Should().Be(leg.Slices.Single().PaymentIntentId, "a card leg is refunded to its own payment intent only");
      call.Amount.Should().Be(leg.Net);
      call.RequestId.Length.Should().BeLessThanOrEqualTo(64);
      leg.Status.Should().Be(WithdrawalLegStatus.Processing);
      leg.Refund.Should().NotBeNull();
      w.Fragments.Values.Count(f => f.RequestId == call.RequestId).Should().Be(1, "exactly one fragment per card leg");
      w.Fragments.Values.Single(f => f.RequestId == call.RequestId).Amount.Should().Be(leg.Net);
    }
    var pn = w.Now_(p.Id).Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow);
    var payout = w.Gateway.PayoutCalls.Should().ContainSingle().Subject;
    payout.RequestId.Should().Be($"{p.Id}-L{pn.LegNo}-1");
    payout.Amount.Should().Be(pn.Net);
    payout.PayeeName.Should().Be(LegWorld.Name);
    payout.PayNowNumber.Should().Be(LegWorld.StoredPhone);
    pn.Status.Should().Be(WithdrawalLegStatus.Processing);
    w.State.Balance.WithdrawReserve.Should().Be(60, "nothing is collected until every leg is final");
    w.Ledger.Should().OnlyContain(t => t.Type == TransactionType.WithdrawRequest);
  }

  [Fact]
  public async Task Repeated_and_concurrent_approve_clicks_send_each_leg_to_the_gateway_once()
  {
    var w = Owner();
    var p = await w.Create(OwnerPicks);
    var first = await w.Ok(w.Approve(p.Id));
    await w.Approve(p.Id);
    await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => w.Approve(p.Id)));

    w.Gateway.RefundCalls.Select(c => c.RequestId).Distinct().Should().HaveCount(1);
    w.Gateway.PayoutCalls.Select(c => c.RequestId).Distinct().Should().HaveCount(1);
    w.Gateway.Refunds.Should().HaveCount(1);
    w.Fragments.Should().HaveCount(1);
    w.Now_(p.Id).Legs.Should().OnlyContain(l => l.Attempt == 1 && l.Status == WithdrawalLegStatus.Processing);
    w.Ledger.Should().OnlyContain(t => t.Type == TransactionType.WithdrawRequest);
    first.Legs.Should().HaveCount(2);
  }

  // ---- settlement

  [Fact]
  public async Task Owner_example_settles_into_net_plus_fee_and_pieces_equal_the_wallet_at_every_step()
  {
    var w = Owner();
    var p = await w.Create(OwnerPicks);
    w.State.Balance.Should().Be(new WalletRecord { Usable = 0, BookingReserve = 0, WithdrawReserve = 56 });

    await w.Ok(w.Approve(p.Id));
    w.AssertPieces();
    w.State.Balance.WithdrawReserve.Should().Be(56);

    await w.Settle(p, 1); // card settles first: still nothing collected
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Processing);
    w.Now_(p.Id).Legs.Single(l => l.LegNo == 1).Status.Should().Be(WithdrawalLegStatus.Completed);
    w.State.Balance.WithdrawReserve.Should().Be(56);
    w.Count(TransactionType.WithdrawComplete).Should().Be(0);

    await w.Settle(p, 2); // PayNow settles: everything final
    var done = w.Now_(p.Id);
    done.Status.Status.Should().Be(WithdrawStatus.Completed);
    done.ReserveCollectedAt.Should().NotBeNull();
    w.Sum(TransactionType.WithdrawComplete).Should().Be(54.6m);
    w.Sum(TransactionType.WithdrawFee).Should().Be(1.4m);
    w.Count(TransactionType.WithdrawComplete).Should().Be(1);
    w.Count(TransactionType.WithdrawFee).Should().Be(1);
    w.State.Balance.Should().Be(new WalletRecord { Usable = 0, BookingReserve = 0, WithdrawReserve = 0 });
    w.Lots().Should().OnlyContain(l => l.Reserve == 0 && l.Usable == 0);
    w.State.Withdrawals.Should().BeEmpty("the whole reservation is consumed");
    w.AssertPieces();
  }

  [Fact]
  public async Task Duplicate_and_replayed_settlement_events_never_collect_money_twice()
  {
    var w = Owner();
    var p = await w.Create(OwnerPicks);
    await w.Ok(w.Approve(p.Id));
    await w.Settle(p, 1);
    await w.Settle(p, 1); // replay of the card event before the PayNow one
    w.Count(TransactionType.WithdrawComplete).Should().Be(0);
    await w.Settle(p, 2);
    var rows = w.Ledger.Count;

    for (var i = 0; i < 3; i++)
    {
      await w.Svc.ObserveRefund(p.Id, 1, 1, LegGateway.RefundId($"{p.Id}-L1-1"), PayoutOutcome.Settled, "SETTLED", "ARN-1");
      await w.Svc.ObservePayout(p.Id, 2, 1, LegGateway.TransferId($"{p.Id}-L2-1"), PayoutOutcome.Settled, "PAID");
      await w.Svc.Reconcile(p.Id);
      await w.Svc.Sync(p.Id);
    }
    w.Ledger.Should().HaveCount(rows);
    w.Sum(TransactionType.WithdrawComplete).Should().Be(54.6m);
    w.Sum(TransactionType.WithdrawFee).Should().Be(1.4m);
    w.Lots().Should().OnlyContain(l => l.Reserve == 0);
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Completed);
    w.AssertPieces();
  }

  [Fact]
  public async Task Out_of_order_and_foreign_events_change_nothing()
  {
    var w = Owner();
    var p = await w.Create(OwnerPicks);
    await w.Ok(w.Approve(p.Id));
    var before = w.Now_(p.Id);
    var ledger = w.Ledger.Count;

    // wrong leg, wrong attempt, unknown withdrawal, wrong rail for the leg
    await w.Svc.ObserveRefund(p.Id, 9, 1, "rfd_x", PayoutOutcome.Settled, "SETTLED");
    await w.Svc.ObserveRefund(p.Id, 1, 99, "rfd_x", PayoutOutcome.Settled, "SETTLED");
    await w.Svc.ObservePayout(p.Id, 2, 99, "trf_x", PayoutOutcome.Settled, "PAID");
    await w.Svc.ObservePayout(Guid.NewGuid(), 1, 1, "trf_x", PayoutOutcome.Settled, "PAID");
    await w.Svc.ObservePayout(p.Id, 1, 1, "trf_x", PayoutOutcome.Settled, "PAID");
    await w.Svc.ObserveRefund(p.Id, 2, 1, "rfd_x", PayoutOutcome.Settled, "SETTLED");

    w.Ledger.Should().HaveCount(ledger);
    w.Now_(p.Id).Legs.Select(l => l.Status).Should().Equal(before.Legs.Select(l => l.Status));
    w.State.Balance.WithdrawReserve.Should().Be(56);

    // PayNow settling BEFORE the card is fine; completion waits for the last leg
    await w.Settle(p, 2);
    w.Now_(p.Id).Status.Status.Should().NotBe(WithdrawStatus.Completed);
    w.Count(TransactionType.WithdrawComplete).Should().Be(0);
    await w.Settle(p, 1);
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Completed);
    w.Sum(TransactionType.WithdrawComplete).Should().Be(54.6m);
  }

  [Fact]
  public async Task A_late_failure_after_settlement_never_releases_or_re_collects_money()
  {
    var w = new LegWorld().PayNow(1, 26);
    var p = await w.Create(LegWorld.Picks((1, 26)));
    await w.Ok(w.Approve(p.Id));
    await w.Settle(p, 1);
    var ledger = w.Ledger.ToList();
    var balance = w.State.Balance;

    await w.Svc.ObservePayout(p.Id, 1, 1, LegGateway.TransferId($"{p.Id}-L1-1"), PayoutOutcome.Failed, "FAILED", "returned by bank");

    w.Ledger.Should().BeEquivalentTo(ledger, o => o.WithStrictOrdering());
    w.State.Balance.Should().Be(balance);
    w.Count(TransactionType.WithdrawCancelled).Should().Be(0);
    w.Count(TransactionType.WithdrawRejected).Should().Be(0);
    w.Now_(p.Id).Status.Status.Should().NotBe(WithdrawStatus.Cancel).And.NotBe(WithdrawStatus.Rejected);
    Code(await w.Svc.Reject(p.Id, "admin", "late")).Should().Be("withdrawal_in_flight");
    w.AssertPieces();
  }

  // ---- failure, switch, merge

  private static async Task<(LegWorld World, WithdrawalPrincipal P)> CardOnlyFailed()
  {
    var w = new LegWorld().Card(1, 30);
    var p = await w.Create(LegWorld.Picks((1, 30)), null, null);
    await w.Ok(w.Approve(p.Id));
    var leg = w.Now_(p.Id).Legs.Single();
    leg.Net.Should().Be(29.25m);
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, 1, LegGateway.RefundId($"{p.Id}-L1-1"), PayoutOutcome.Failed, "FAILED"));
    return (w, p);
  }

  [Fact]
  public async Task Definitive_card_failure_switches_to_paynow_then_needs_details_then_pays_out_and_completes()
  {
    var (w, p) = await CardOnlyFailed();
    var failed = w.Now_(p.Id);
    failed.Legs.Single().DefinitivelyFailed.Should().BeTrue();
    failed.Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    w.State.Balance.WithdrawReserve.Should().Be(30, "a failed refund keeps the reserve");

    w.Gateway.ConfirmFailedRefund(LegGateway.RefundId($"{p.Id}-L1-1"));
    var switched = await w.Ok(w.Svc.SwitchToPayNow(p.Id, failed.Legs.Single().Id, true, "owner switches the card money"));
    switched.Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    switched.ManualReason.Should().Be("paynow_details_required");
    switched.Legs.Single(l => l.LegNo == 1).Status.Should().Be(WithdrawalLegStatus.SwitchedToPayNow);
    var pn = switched.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow);
    (pn.LegNo, pn.Gross, pn.Fee, pn.Net).Should().Be((2, 29.25m, 0m, 29.25m));
    pn.Slices.Sum(s => s.Amount).Should().Be(29.25m);
    w.Gateway.PayoutCalls.Should().BeEmpty("no transfer without beneficiary details");

    var detailed = await w.Ok(w.Svc.SetPayNowDetails(p.Id, LegWorld.UserId, " TAN AH KOW ", LegWorld.Phone));
    detailed.Status.Status.Should().Be(WithdrawStatus.Pending);
    detailed.Record.PayNowNumber.Should().Be(LegWorld.StoredPhone);

    await w.Ok(w.Approve(p.Id));
    var payout = w.Gateway.PayoutCalls.Should().ContainSingle().Subject;
    (payout.RequestId, payout.Amount, payout.PayNowNumber).Should().Be(($"{p.Id}-L2-1", 29.25m, LegWorld.StoredPhone));
    w.Gateway.RefundCalls.Should().HaveCount(1, "the failed card leg is never re-sent");
    await w.Settle(p, 2);

    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Completed);
    w.Sum(TransactionType.WithdrawComplete).Should().Be(29.25m);
    w.Sum(TransactionType.WithdrawFee).Should().Be(0.75m);
    w.Lots().Should().OnlyContain(l => l.Reserve == 0 && l.Usable == 0);
    w.AssertPieces();
  }

  [Fact]
  public async Task Switch_is_refused_for_a_card_leg_that_has_not_definitively_failed()
  {
    var w = new LegWorld().Card(1, 30);
    var p = await w.Create(LegWorld.Picks((1, 30)), null, null);
    var pendingLeg = p.Legs.Single().Id;
    Code(await w.Svc.SwitchToPayNow(p.Id, pendingLeg, true, "owner switches the card money")).Should().Be("leg_not_failed");
    await w.Ok(w.Approve(p.Id));
    Code(await w.Svc.SwitchToPayNow(p.Id, pendingLeg, true, "owner switches the card money")).Should().Be("leg_not_failed", "in flight is not failed");
    Code(await w.Svc.SwitchToPayNow(p.Id, Guid.NewGuid(), true, "owner switches the card money")).Should().Be("leg_not_failed");
    w.Now_(p.Id).Legs.Should().ContainSingle();
    w.Count(TransactionType.WithdrawComplete).Should().Be(0);
  }

  [Fact]
  public async Task Switch_merges_into_a_still_pending_paynow_leg_without_a_new_fee_or_new_leg_key()
  {
    var w = Owner();
    var p = await w.Create(OwnerPicks);
    // The card refund definitively failed before any transfer was created.
    var card = p.Legs.Single(l => l.Rail == WithdrawalLegRail.Card);
    var fragment = new WithdrawalRefundFragment {
      Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = Id(1001), PaymentIntentId = "int_1",
      AirwallexRefundId = "rfd_seed", RequestId = $"{p.Id}-L1-1", Amount = card.Net,
      Status = RefundFragmentStatus.Failed, CreatedAt = Now, SettledAt = null,
    };
    w.Fragments[fragment.Id] = fragment;
    w.Store[p.Id] = p with { Status = new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention }, Legs = p.Legs
      .Select(l => l.Id != card.Id ? l : l with { Attempt = 1, Status = WithdrawalLegStatus.Failed, RefundFragmentId = fragment.Id, Refund = fragment }).ToArray() };

    w.Gateway.ConfirmFailedRefund("rfd_seed");
    var merged = await w.Ok(w.Svc.SwitchToPayNow(p.Id, card.Id, true, "owner switches the card money"));
    var pnLegs = merged.Legs.Where(l => l.Rail == WithdrawalLegRail.PayNow).ToArray();
    pnLegs.Should().ContainSingle("a pending PayNow leg absorbs the switched slices");
    var pn = pnLegs.Single();
    (pn.LegNo, pn.Gross, pn.Fee, pn.Net).Should().Be((2, 56m, 1.4m, 54.6m));
    pn.Slices.Sum(s => s.Amount).Should().Be(56m);
    pn.Slices.Sum(s => s.Fee).Should().Be(1.4m);
    merged.Legs.Single(l => l.Id == card.Id).Status.Should().Be(WithdrawalLegStatus.SwitchedToPayNow);
    merged.Legs.Should().HaveCount(2);

    await w.Ok(w.Approve(p.Id));
    var payout = w.Gateway.PayoutCalls.Should().ContainSingle().Subject;
    (payout.RequestId, payout.Amount).Should().Be(($"{p.Id}-L2-1", 54.6m));
    await w.Settle(p, 2);
    w.Sum(TransactionType.WithdrawComplete).Should().Be(54.6m);
    w.Sum(TransactionType.WithdrawFee).Should().Be(1.4m);
    w.Lots().Should().OnlyContain(l => l.Reserve == 0);
  }

  [Fact]
  public async Task Switch_after_the_paynow_leg_was_submitted_creates_a_new_fee_free_leg_with_a_new_request_key()
  {
    var w = Owner();
    var p = await w.Create(OwnerPicks);
    await w.Ok(w.Approve(p.Id)); // both legs are now in flight
    var cardLeg = w.Now_(p.Id).Legs.Single(l => l.Rail == WithdrawalLegRail.Card);
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, 1, LegGateway.RefundId($"{p.Id}-L1-1"), PayoutOutcome.Failed, "FAILED"));

    w.Gateway.ConfirmFailedRefund(LegGateway.RefundId($"{p.Id}-L1-1"));
    var switched = await w.Ok(w.Svc.SwitchToPayNow(p.Id, cardLeg.Id, true, "owner switches the card money"));
    var legs = switched.Legs.OrderBy(l => l.LegNo).ToArray();
    legs.Should().HaveCount(3);
    legs[1].Status.Should().Be(WithdrawalLegStatus.Processing, "a submitted transfer is never changed");
    (legs[1].Gross, legs[1].Fee, legs[1].Net, legs[1].Attempt).Should().Be((26m, 1.4m, 24.6m, 1));
    var added = legs[2];
    (added.LegNo, added.Rail, added.Gross, added.Fee, added.Net).Should().Be((3, WithdrawalLegRail.PayNow, 30m, 0m, 30m));

    await w.Ok(w.Approve(p.Id));
    w.Gateway.PayoutCalls.Select(c => (c.RequestId, c.Amount)).Should()
      .BeEquivalentTo(new[] { ($"{p.Id}-L2-1", 24.6m), ($"{p.Id}-L3-1", 30m) });
    await w.Settle(p, 2);
    w.Now_(p.Id).Status.Status.Should().NotBe(WithdrawStatus.Completed);
    await w.Settle(p, 3);
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Completed);
    w.Sum(TransactionType.WithdrawComplete).Should().Be(54.6m);
    w.Sum(TransactionType.WithdrawFee).Should().Be(1.4m);
    w.Lots().Should().OnlyContain(l => l.Reserve == 0);
  }

  // ---- mark paid

  [Fact]
  public async Task Mark_paid_requires_the_gateway_to_confirm_the_exact_failure()
  {
    var (w, p) = await CardOnlyFailed();
    var legId = w.Now_(p.Id).Legs.Single().Id;
    var refundId = w.Now_(p.Id).Legs.Single().Refund!.AirwallexRefundId!;

    // the gateway still says in flight (or says nothing): the admin cannot declare it paid
    Code(await w.Svc.MarkPaid(p.Id, legId, "admin", new MemoryStream([1]), HandPayments.CashOut)).Should().Be("leg_not_failed");
    w.Gateway.Saved.Should().Be(0);
    w.Count(TransactionType.WithdrawComplete).Should().Be(0);

    w.Gateway.RefundStatuses[refundId] = new RefundStatus {
      Outcome = PayoutOutcome.Failed, ConfirmationNumber = refundId, AcquirerReferenceNumber = null, GatewayStatus = "FAILED",
    };
    var paid = await w.Ok(w.Svc.MarkPaid(p.Id, legId, "admin", new MemoryStream([1]), HandPayments.CashOut));
    paid.Status.Status.Should().Be(WithdrawStatus.Completed);
    w.Sum(TransactionType.WithdrawComplete).Should().Be(29.25m);
    w.Sum(TransactionType.WithdrawFee).Should().Be(0.75m);
    w.Lots().Should().OnlyContain(l => l.Reserve == 0);
    Code(await w.Svc.MarkPaid(p.Id, legId, "admin", new MemoryStream([1]), HandPayments.CashOut)).Should().Be("leg_not_failed");
    w.Count(TransactionType.WithdrawComplete).Should().Be(1);
  }

  [Fact]
  public async Task Card_money_that_already_left_blocks_reject_when_the_paynow_leg_fails_and_mark_paid_finishes_it()
  {
    var w = Owner();
    var p = await w.Create(OwnerPicks);
    await w.Ok(w.Approve(p.Id));
    await w.Settle(p, 1);
    await w.Ok(w.Svc.ObservePayout(p.Id, 2, 1, LegGateway.TransferId($"{p.Id}-L2-1"), PayoutOutcome.Failed, "FAILED", "rejected"));
    var pn = w.Now_(p.Id).Legs.Single(l => l.LegNo == 2);
    pn.DefinitivelyFailed.Should().BeTrue();

    Code(await w.Svc.Reject(p.Id, "admin", "no")).Should().Be("withdrawal_in_flight");
    Code(await w.Svc.Cancel(p.Id, LegWorld.UserId, "no")).Should().Be("withdrawal_in_flight");
    w.State.Balance.WithdrawReserve.Should().Be(56);
    w.Count(TransactionType.WithdrawRejected).Should().Be(0);

    w.Gateway.PayoutStatuses[pn.GetRequestId()] = new PayoutStatus {
      Outcome = PayoutOutcome.Failed, GatewayStatus = "FAILED", ConfirmationNumber = pn.Payout!.ConfirmationNumber,
    };
    var done = await w.Ok(w.Svc.MarkPaid(p.Id, pn.Id, "admin", new MemoryStream([1])));
    done.Status.Status.Should().Be(WithdrawStatus.Completed);
    w.Sum(TransactionType.WithdrawComplete).Should().Be(54.6m);
    w.Sum(TransactionType.WithdrawFee).Should().Be(1.4m);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task Unknown_gateway_outcome_never_releases_the_reserve(bool cardRail)
  {
    var w = cardRail ? new LegWorld().Card(1, 30) : new LegWorld().PayNow(1, 30);
    var p = await w.Create(LegWorld.Picks((1, 30)), cardRail ? null : LegWorld.Name, cardRail ? null : LegWorld.Phone);
    // the request timed out: we cannot know whether the gateway moved money
    w.Gateway.RefundBehavior = _ => new TimeoutException("synthetic timeout");
    w.Gateway.PayoutBehavior = _ => new TimeoutException("synthetic timeout");
    await w.Approve(p.Id);

    (await w.Svc.Reject(p.Id, "admin", "x")).IsFailure().Should().BeTrue("a request that may have landed cannot be rejected");
    (await w.Svc.Cancel(p.Id, LegWorld.UserId, "x")).IsFailure().Should().BeTrue();
    w.Count(TransactionType.WithdrawRejected).Should().Be(0);
    w.Count(TransactionType.WithdrawCancelled).Should().Be(0);
    w.State.Balance.WithdrawReserve.Should().Be(30);
    w.Lot(1).Usable.Should().Be(0);
    w.AssertPieces();
  }

  [Fact]
  public async Task Reject_is_allowed_after_a_definitive_card_failure_and_returns_the_pieces()
  {
    var (w, p) = await CardOnlyFailed();
    w.Now_(p.Id).Legs.Single().DefinitivelyFailed.Should().BeTrue();
    w.Gateway.ConfirmFailedRefund(LegGateway.RefundId($"{p.Id}-L1-1"));
    var rejected = await w.Ok(w.Svc.Reject(p.Id, "admin", "refund failed"));
    rejected.Status.Status.Should().Be(WithdrawStatus.Rejected);
    w.Lot(1).Should().Match<WalletLot>(l => l.Usable == 30 && l.WithdrawReserve == 0);
    w.Sum(TransactionType.WithdrawRejected).Should().Be(30);
  }

  [Fact]
  public async Task Execution_operations_leave_a_legacy_withdrawal_and_its_reserve_untouched()
  {
    var w = Owner();
    var p = await w.Create(OwnerPicks);
    w.Store[p.Id] = p with { Flow = WithdrawalFlow.Legacy, Legs = [], Record = p.Record with { Method = WithdrawalMethod.PayNow } };
    var rows = w.Ledger.Count;
    var legId = Guid.NewGuid();

    foreach (var result in new[] {
      await w.Svc.SwitchToPayNow(p.Id, legId, true, "owner switches the card money"), await w.Svc.MarkPaid(p.Id, legId, "admin", new MemoryStream([1]), HandPayments.CashOut),
      await w.Approve(p.Id), await w.Svc.Sync(p.Id),
    })
      result.IsFailure().Should().BeTrue();

    await w.Svc.ObserveRefund(p.Id, 1, 1, "rfd", PayoutOutcome.Settled, "SETTLED");
    await w.Svc.ObservePayout(p.Id, 1, 1, "trf", PayoutOutcome.Settled, "PAID");
    w.Ledger.Should().HaveCount(rows);
    w.State.Balance.WithdrawReserve.Should().Be(56);
    w.Gateway.RefundCalls.Should().BeEmpty();
    w.Gateway.PayoutCalls.Should().BeEmpty();
    w.Store[p.Id].Flow.Should().Be(WithdrawalFlow.Legacy);
  }
}
