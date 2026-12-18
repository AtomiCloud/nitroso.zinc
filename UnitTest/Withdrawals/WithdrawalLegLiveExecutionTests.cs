using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using UnitTest.Wallets;
using UnitTest.Withdrawals.Pieces;


namespace UnitTest.Withdrawals;

// Z6c on real Postgres: approve, settlement, replay, failure, switch/merge/failover,
// unknown outcome and out-of-order events through the real service and all real
// repositories (shared rig: WithdrawalLegLiveRig.cs).
public class WithdrawalLegLiveExecutionTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  [LocalPostgresFact]
  public async Task Owner_example_30_card_plus_26_paynow_settles_to_54_60_net_and_1_40_fee_with_pieces_equal_to_wallet_each_step()
  {
    var rig = await NewRig();
    var card = await rig.Card(30);
    var payNow = await rig.PayNow(26);
    var p = await rig.Create((card, 30), (payNow, 26));
    await kit.AssertInvariant(rig.Wallet);

    p.Legs.Select(l => (l.Rail, l.Gross, l.Fee, l.Net)).Should().Equal(
      (WithdrawalLegRail.Card, 30m, 0m, 30m), (WithdrawalLegRail.PayNow, 26m, 1.4m, 24.6m));
    p.Record.PayNowNumber.Should().Be("+65-91234567");
    p.Record.PayeeName.Should().Be("TAN AH KOW");
    (await kit.Books(rig.Wallet)).Wallet.WithdrawReserve.Should().Be(56);

    await rig.Do(s => s.Approve(p.Id));
    await kit.AssertInvariant(rig.Wallet);
    rig.Gateway.RefundCalls.Should().ContainSingle().Which.Should().Match<RefundRequest>(r =>
      r.RequestId == $"{p.Id}-L1-1" && r.PaymentIntentId == card.Intent && r.Amount == 30);
    rig.Gateway.PayoutCalls.Should().ContainSingle().Which.Should().Match<PayoutRequest>(r =>
      r.RequestId == $"{p.Id}-L2-1" && r.Amount == 24.6m && r.PayNowNumber == "+65-91234567");
    await using (var db = postgres.Context())
      (await db.WithdrawalRefunds.CountAsync(f => f.WithdrawalId == p.Id)).Should().Be(1, "one fragment for the one card leg");

    await rig.Settle(p.Id, 1);
    await kit.AssertInvariant(rig.Wallet);
    (await kit.Books(rig.Wallet)).Wallet.WithdrawReserve.Should().Be(56);
    (await Ledger(rig.Wallet)).Completes.Should().Be(0);

    await rig.Settle(p.Id, 2);
    await kit.AssertInvariant(rig.Wallet);
    var final = await rig.Read(p.Id);
    final.Status.Status.Should().Be(WithdrawStatus.Completed);
    var (net, fee, completes, fees) = await Ledger(rig.Wallet);
    (net, fee, completes, fees).Should().Be((54.6m, 1.4m, 1, 1));
    var books = await kit.Books(rig.Wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((0m, 0m));
    (await kit.Lots(rig.Wallet)).Should().OnlyContain(l => l.WithdrawReserve == 0 && l.Usable == 0);
  }

  [LocalPostgresFact]
  public async Task Duplicate_approve_and_replayed_settlement_never_duplicate_gateway_calls_or_money()
  {
    var rig = await NewRig();
    var card = await rig.Card(30);
    var payNow = await rig.PayNow(26);
    var p = await rig.Create((card, 30), (payNow, 26));

    await rig.Do(s => s.Approve(p.Id));
    await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => rig.Run(s => s.Approve(p.Id)))); // concurrent re-clicks
    await rig.Run(s => s.Approve(p.Id));
    rig.Gateway.RefundCalls.Select(c => c.RequestId).Distinct().Should().HaveCount(1);
    rig.Gateway.PayoutCalls.Select(c => c.RequestId).Distinct().Should().HaveCount(1);
    await using (var db = postgres.Context())
      (await db.WithdrawalRefunds.CountAsync(f => f.WithdrawalId == p.Id)).Should().Be(1);

    await rig.Settle(p.Id, 1);
    await rig.Settle(p.Id, 2);
    var before = await Ledger(rig.Wallet);
    var rows = (await kit.Books(rig.Wallet)).Rows.Length;
    for (var i = 0; i < 3; i++)
    {
      await rig.Run(s => s.ObserveRefund(p.Id, 1, 1, LegGateway.RefundId($"{p.Id}-L1-1"), PayoutOutcome.Settled, "SETTLED", "ARN-1"));
      await rig.Run(s => s.ObservePayout(p.Id, 2, 1, LegGateway.TransferId($"{p.Id}-L2-1"), PayoutOutcome.Settled, "PAID"));
      await rig.Run(s => s.Reconcile(p.Id));
    }
    (await Ledger(rig.Wallet)).Should().Be(before);
    (await kit.Books(rig.Wallet)).Rows.Should().HaveCount(rows);
    before.Should().Be((54.6m, 1.4m, 1, 1));
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task Definitive_card_failure_switches_to_paynow_then_details_then_approve_and_complete()
  {
    var rig = await NewRig();
    var card = await rig.Card(30);
    var p = await rig.Create((card, 30));
    p.Record.PayNowNumber.Should().BeNull();
    await rig.Do(s => s.Approve(p.Id));
    await rig.Do(s => s.ObserveRefund(p.Id, 1, 1, LegGateway.RefundId($"{p.Id}-L1-1"), PayoutOutcome.Failed, "FAILED"));
    var failed = await rig.Read(p.Id);
    failed.Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    failed.Legs.Single().DefinitivelyFailed.Should().BeTrue();
    (await kit.Books(rig.Wallet)).Wallet.WithdrawReserve.Should().Be(30);

    rig.Gateway.ConfirmFailedRefund(LegGateway.RefundId($"{p.Id}-L1-1"));
    var switched = await rig.Do(s => s.SwitchToPayNow(p.Id, failed.Legs.Single().Id));
    switched.ManualReason.Should().Be("paynow_details_required");
    var payNowLeg = switched.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow);
    (payNowLeg.LegNo, payNowLeg.Gross, payNowLeg.Fee, payNowLeg.Net).Should().Be((2, 29.25m, 0m, 29.25m));
    rig.Gateway.PayoutCalls.Should().BeEmpty();

    var detailed = await rig.Do(s => s.SetPayNowDetails(p.Id, rig.User, "TAN AH KOW", "91234567"));
    detailed.Status.Status.Should().Be(WithdrawStatus.Pending);
    await rig.Do(s => s.Approve(p.Id));
    rig.Gateway.PayoutCalls.Should().ContainSingle().Which.Should().Match<PayoutRequest>(r =>
      r.RequestId == $"{p.Id}-L2-1" && r.Amount == 29.25m && r.PayNowNumber == "+65-91234567" && r.PayeeName == "TAN AH KOW");
    rig.Gateway.RefundCalls.Should().HaveCount(1);
    await rig.Settle(p.Id, 2);

    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    (await Ledger(rig.Wallet)).Should().Be((29.25m, 0.75m, 1, 1));
    (await kit.Lots(rig.Wallet)).Should().OnlyContain(l => l.WithdrawReserve == 0 && l.Usable == 0);
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task Switch_merges_into_a_pending_paynow_leg_and_otherwise_adds_a_new_fee_free_leg()
  {
    // --- merge: seed a definitively failed card leg beside a still-pending PayNow leg
    var rig = await NewRig();
    var card = await rig.Card(30);
    var payNow = await rig.PayNow(26);
    var p = await rig.Create((card, 30), (payNow, 26));
    var cardLeg = p.Legs.Single(l => l.Rail == WithdrawalLegRail.Card);
    var fragment = new WithdrawalRefundFragment {
      Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = card.Payment!.Value, PaymentIntentId = card.Intent!,
      AirwallexRefundId = "rfd_seed", RequestId = $"{p.Id}-L1-1", Amount = cardLeg.Net,
      Status = RefundFragmentStatus.Failed, CreatedAt = DateTime.UtcNow, SettledAt = null,
    };
    await using (var db = postgres.Context())
    {
      var seeded = await kit.Manager.Start<WithdrawalPrincipal>(async () =>
      {
        var locked = await kit.Legs(db).LockWallet(rig.User);
        if (locked.IsFailure()) return locked.FailureOrDefault()!;
        var made = await new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance).CreateMany([fragment]);
        if (made.IsFailure()) return made.FailureOrDefault()!;
        var read = await kit.Legs(db).Lock(p.Id, rig.User);
        var w = read.Get()!;
        return await kit.Legs(db).Save(w.Principal with {
          Status = new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention }, ManualReason = "leg_failed",
          Legs = w.Principal.Legs.Select(l => l.Id != cardLeg.Id ? l : l with {
            Attempt = 1, Status = WithdrawalLegStatus.Failed, RefundFragmentId = fragment.Id }).ToArray(),
        });
      });
      seeded.IsSuccess().Should().BeTrue(seeded.FailureOrDefault()?.ToString());
    }
    rig.Gateway.ConfirmFailedRefund("rfd_seed");
    var merged = await rig.Do(s => s.SwitchToPayNow(p.Id, cardLeg.Id));
    var pn = merged.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow);
    (pn.LegNo, pn.Gross, pn.Fee, pn.Net).Should().Be((2, 56m, 1.4m, 54.6m));
    merged.Legs.Should().HaveCount(2);
    merged.Legs.Single(l => l.Id == cardLeg.Id).Status.Should().Be(WithdrawalLegStatus.SwitchedToPayNow);
    await kit.AssertInvariant(rig.Wallet);
    await rig.Do(s => s.Approve(p.Id));
    rig.Gateway.PayoutCalls.Should().ContainSingle().Which.Amount.Should().Be(54.6m);
    await rig.Settle(p.Id, 2);
    (await Ledger(rig.Wallet)).Should().Be((54.6m, 1.4m, 1, 1));
    (await kit.Lots(rig.Wallet)).Should().OnlyContain(l => l.WithdrawReserve == 0);

    // --- new leg: the PayNow leg is already submitted when the card fails
    var rig2 = await NewRig();
    var card2 = await rig2.Card(30);
    var payNow2 = await rig2.PayNow(26);
    var p2 = await rig2.Create((card2, 30), (payNow2, 26));
    await rig2.Do(s => s.Approve(p2.Id));
    await rig2.Do(s => s.ObserveRefund(p2.Id, 1, 1, LegGateway.RefundId($"{p2.Id}-L1-1"), PayoutOutcome.Failed, "FAILED"));
    var failedCard = (await rig2.Read(p2.Id)).Legs.Single(l => l.Rail == WithdrawalLegRail.Card);
    rig2.Gateway.ConfirmFailedRefund(LegGateway.RefundId($"{p2.Id}-L1-1"));
    var switched = await rig2.Do(s => s.SwitchToPayNow(p2.Id, failedCard.Id));
    var legs = switched.Legs.OrderBy(l => l.LegNo).ToArray();
    legs.Should().HaveCount(3);
    (legs[1].Status, legs[1].Net).Should().Be((WithdrawalLegStatus.Processing, 24.6m));
    (legs[2].LegNo, legs[2].Gross, legs[2].Fee).Should().Be((3, 30m, 0m));
    await rig2.Do(s => s.Approve(p2.Id));
    rig2.Gateway.PayoutCalls.Select(c => (c.RequestId, c.Amount)).Should()
      .BeEquivalentTo(new[] { ($"{p2.Id}-L2-1", 24.6m), ($"{p2.Id}-L3-1", 30m) });
    await rig2.Settle(p2.Id, 2);
    await rig2.Settle(p2.Id, 3);
    (await Ledger(rig2.Wallet)).Should().Be((54.6m, 1.4m, 1, 1));
    await kit.AssertInvariant(rig2.Wallet);
  }

  [LocalPostgresFact]
  public async Task Unknown_outcome_and_post_settlement_failure_never_release_the_reserve()
  {
    // unknown: the gateway call timed out, so money may have moved
    var rig = await NewRig();
    var card = await rig.Card(30);
    var p = await rig.Create((card, 30));
    rig.Gateway.RefundBehavior = _ => new TimeoutException("synthetic timeout");
    await rig.Run(s => s.Approve(p.Id));
    (await rig.Run(s => s.Cancel(p.Id, rig.User, "x"))).IsFailure().Should().BeTrue();
    (await rig.Run(s => s.Reject(p.Id, rig.User, "x"))).IsFailure().Should().BeTrue();
    var books = await kit.Books(rig.Wallet);
    books.Wallet.WithdrawReserve.Should().Be(30);
    books.Rows.Should().NotContain(t => t.TransactionType == (short)TransactionType.WithdrawCancelled
      || t.TransactionType == (short)TransactionType.WithdrawRejected);
    await kit.AssertInvariant(rig.Wallet);

    // post-settlement: PayNow settled and was collected; a late failure moves nothing
    var rig2 = await NewRig();
    var payNow = await rig2.PayNow(26);
    var q = await rig2.Create((payNow, 26));
    await rig2.Do(s => s.Approve(q.Id));
    await rig2.Settle(q.Id, 1);
    var done = await Ledger(rig2.Wallet);
    var rows = (await kit.Books(rig2.Wallet)).Rows.Length;
    await rig2.Run(s => s.ObservePayout(q.Id, 1, 1, LegGateway.TransferId($"{q.Id}-L1-1"), PayoutOutcome.Failed, "FAILED", "returned"));
    (await rig2.Run(s => s.Reject(q.Id, rig2.User, "x"))).IsFailure().Should().BeTrue();
    (await rig2.Run(s => s.Cancel(q.Id, rig2.User, "x"))).IsFailure().Should().BeTrue();
    (await Ledger(rig2.Wallet)).Should().Be(done);
    (await kit.Books(rig2.Wallet)).Rows.Should().HaveCount(rows);
    (await kit.Books(rig2.Wallet)).Wallet.WithdrawReserve.Should().Be(0);
    await kit.AssertInvariant(rig2.Wallet);
  }

  [LocalPostgresFact]
  public async Task Out_of_order_and_foreign_events_change_nothing_in_the_database()
  {
    var rig = await NewRig();
    var card = await rig.Card(30);
    var payNow = await rig.PayNow(26);
    var p = await rig.Create((card, 30), (payNow, 26));
    await rig.Do(s => s.Approve(p.Id));
    var rows = (await kit.Books(rig.Wallet)).Rows.Length;

    await rig.Run(s => s.ObserveRefund(p.Id, 9, 1, "rfd_x", PayoutOutcome.Settled, "SETTLED"));
    await rig.Run(s => s.ObserveRefund(p.Id, 1, 99, "rfd_x", PayoutOutcome.Settled, "SETTLED"));
    await rig.Run(s => s.ObservePayout(Guid.NewGuid(), 1, 1, "trf_x", PayoutOutcome.Settled, "PAID"));
    (await kit.Books(rig.Wallet)).Rows.Should().HaveCount(rows);
    (await rig.Read(p.Id)).Legs.Should().OnlyContain(l => l.Status == WithdrawalLegStatus.Processing);

    await rig.Settle(p.Id, 2); // PayNow first
    (await Ledger(rig.Wallet)).Completes.Should().Be(0);
    (await rig.Read(p.Id)).Status.Status.Should().NotBe(WithdrawStatus.Completed);
    await rig.Settle(p.Id, 1);
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    (await Ledger(rig.Wallet)).Should().Be((54.6m, 1.4m, 1, 1));
  }

  [LocalPostgresFact]
  public async Task Unverified_sync_blocks_approve_and_absorbed_paynow_leg_is_never_executed()
  {
    var rig = await NewRig();
    var oldCard = await rig.Card(20);
    var newCard = await rig.Card(35);
    var payNow = await rig.PayNow(1);
    var p = await rig.Create((oldCard, 20), (newCard, 35), (payNow, 1));
    var pn = p.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow);
    (pn.AbsorbedByFee, pn.Status, pn.Fee, pn.Net).Should().Be((true, WithdrawalLegStatus.Skipped, 1m, 0m));
    p.Legs.Single(l => l.Slices.Single().LotId == newCard.Lot).Fee.Should().Be(0.4m, "the spill goes to the NEWEST card piece");
    p.Legs.Single(l => l.Slices.Single().LotId == oldCard.Lot).Fee.Should().Be(0m);

    rig.Verified = false;
    Code(await rig.Run(s => s.Approve(p.Id))).Should().Be("sync_unverified");
    rig.Gateway.RefundCalls.Should().BeEmpty();
    (await kit.Books(rig.Wallet)).Wallet.WithdrawReserve.Should().Be(56);

    rig.Verified = true;
    await rig.Do(s => s.Approve(p.Id));
    rig.Gateway.PayoutCalls.Should().BeEmpty();
    rig.Gateway.RefundCalls.Should().HaveCount(2);
    await rig.Settle(p.Id, 1);
    await rig.Settle(p.Id, 2);
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    (await Ledger(rig.Wallet)).Should().Be((54.6m, 1.4m, 1, 1));
    (await kit.Lots(rig.Wallet)).Should().OnlyContain(l => l.WithdrawReserve == 0 && l.Usable == 0);
    await kit.AssertInvariant(rig.Wallet);
  }

}
