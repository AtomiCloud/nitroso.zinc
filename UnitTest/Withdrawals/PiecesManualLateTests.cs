using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals;

// Abuse review findings #13 / #14 (the exploit repros live in PiecesManualLateReproTests): the claim / release
// / resolve behaviour, the freeze, and the bounded reconcile window, on the fake-edge harness.
public class PiecesManualLateTests
{
  private const string Fp = "card:fp_A";

  private static string Code<T>(Result<T> r) =>
    r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject.Code;

  private static string RefundOf(WithdrawalLeg leg) => LegGateway.RefundId(leg.GetRequestId());

  private static RefundStatus SettledAnswer(string refundId) => new() {
    Outcome = PayoutOutcome.Settled, ConfirmationNumber = refundId, AcquirerReferenceNumber = "ARN-LATE", GatewayStatus = "SETTLED",
  };

  // single-source card withdrawal of `amount`, approved, its (only) leg failed but NOT yet provable: return pending
  private static async Task<(LegWorld World, WithdrawalPrincipal P, WithdrawalLeg Leg)> FailedUnproven(decimal amount = 30m, bool payNowFunds = false)
  {
    var w = new LegWorld(x => { x.Card(1, amount, ageDays: 3, fingerprint: "fp_A"); if (payNowFunds) x.PayNow(2, 20m, ageDays: 2); });
    var p = await w.CreateSource(Fp, amount);
    await w.Ok(w.Approve(p.Id));
    var leg = w.Now_(p.Id).Legs.Single();
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Failed, "FAILED"));
    w.Now_(p.Id).ManualReason.Should().Be("card_refund_returning");
    return (w, p, w.Now_(p.Id).Legs.Single());
  }

  private static async Task<(LegWorld World, WithdrawalPrincipal P, WithdrawalLeg Leg)> Returned()
  {
    // PayNow money that is not the returned card money: once the gateway shows that card refund settled, the
    // card money itself is quarantined (funding_reversed, review #3), so a refused create below can only be the freeze
    var (w, p, leg) = await FailedUnproven(payNowFunds: true);
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.Sync(p.Id));
    var read = w.Now_(p.Id);
    read.Status.Status.Should().Be(WithdrawStatus.Rejected);
    return (w, p, read.Legs.Single());
  }

  // ------------------------------------------------------------------ #13

  [Fact]
  public async Task A_claim_suppresses_the_automatic_return_and_then_mark_paid_is_allowed()
  {
    var (w, p, leg) = await FailedUnproven();
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));

    var claimed = await w.Ok(w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying by hand, card is closed", true));

    (claimed.Status.Status, claimed.ManualReason).Should().Be((WithdrawStatus.RequireManualIntervention, "manual_resolution_claimed"));
    var held = w.Now_(p.Id).Legs.Single();
    (held.ManualClaimedBy, held.ManualClaimNote).Should().Be(("admin-1", "paying by hand, card is closed"));
    held.ManualClaimedAt.Should().NotBeNull();
    // every path that used to return the money now refuses the claimed leg
    await w.Ok(w.Svc.Sync(p.Id));
    await w.Ok(w.Svc.Reconcile(p.Id));
    w.Now_(p.Id).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Failed);
    w.Count(TransactionType.WithdrawReturned).Should().Be(0);
    w.State.Balance.WithdrawReserve.Should().Be(30m);

    var paid = await w.Ok(w.Svc.MarkPaid(p.Id, leg.Id, "admin-1", new MemoryStream([1]), HandPayments.CashOut));
    paid.Status.Status.Should().Be(WithdrawStatus.Completed);
    w.Now_(p.Id).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Completed);
    w.Count(TransactionType.WithdrawReturned).Should().Be(0);
    w.State.Balance.WithdrawReserve.Should().Be(0m);
    w.Sum(TransactionType.WithdrawComplete).Should().BeGreaterThan(0m);
  }

  [Fact]
  public async Task A_claim_needs_a_reason_a_failed_leg_and_a_single_holder()
  {
    var (w, p, leg) = await FailedUnproven();
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    Code(await w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "  ", true)).Should().Be("manual_claim_note_required");
    Code(await w.Svc.ClaimManualResolution(p.Id, leg.Id, "", "why", true)).Should().Be("manual_claim_note_required");
    Code(await w.Svc.ClaimManualResolution(p.Id, Guid.NewGuid(), "admin-1", "why", true)).Should().Be("manual_claim_not_applicable");
    // an unprovable failure cannot be claimed (the gateway must still confirm the exact attempt)
    w.Gateway.RefundStatuses.Clear();
    Code(await w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "why", true)).Should().Be("leg_not_failed");

    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "why", true));
    (await w.Ok(w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "again", true))).Id.Should().Be(p.Id, "the same admin re-claiming is a no-op");
    w.Now_(p.Id).Legs.Single().ManualClaimNote.Should().Be("why");
    Code(await w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-2", "mine", true)).Should().Be("manual_claim_held");
  }

  [Fact]
  public async Task A_claim_after_the_return_is_refused_so_nobody_pays_by_hand_on_top()
  {
    var (w, p, leg) = await Returned();
    Code(await w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "why", true)).Should().Be("leg_already_returned");
    Code(await w.Svc.MarkPaid(p.Id, leg.Id, "admin-1", new MemoryStream([1]))).Should().Be("leg_not_failed");
    w.State.Balance.Usable.Should().Be(50m, "the returned 30 plus the separate PayNow 20");
    w.State.Balance.WithdrawReserve.Should().Be(0m);
  }

  [Fact]
  public async Task Releasing_a_claim_gives_the_leg_back_to_the_automatic_return_right_away()
  {
    var (w, p, leg) = await FailedUnproven();
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "looking into it", true));
    (await w.Svc.ReleaseManualResolution(Guid.NewGuid(), leg.Id, "admin-1")).IsFailure().Should().BeTrue();

    await w.Ok(w.Svc.ReleaseManualResolution(p.Id, leg.Id, "admin-1"));

    var read = w.Now_(p.Id);
    read.Legs.Single().Status.Should().Be(WithdrawalLegStatus.ReturnedToWallet);
    read.Legs.Single().ManualClaimed.Should().BeFalse();
    read.Status.Status.Should().Be(WithdrawStatus.Rejected);
    (w.State.Balance.Usable, w.State.Balance.WithdrawReserve).Should().Be((30m, 0m));
    Code(await w.Svc.ReleaseManualResolution(p.Id, leg.Id, "admin-1")).Should().Be("manual_claim_not_held");
  }

  // ------------------------------------------------------------------ #14

  [Fact]
  public async Task A_late_settlement_is_recorded_once_keeps_the_ledger_untouched_and_freezes_the_wallet_until_resolved()
  {
    var (w, p, leg) = await Returned();
    var ledgerBefore = w.Ledger.Count;
    var before = w.State.Balance;

    w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));
    var late = await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));

    (late.Status.Status, late.ManualReason).Should().Be((WithdrawStatus.RequireManualIntervention, "late_settlement_after_return"));
    var flagged = w.Now_(p.Id).Legs.Single();
    flagged.LateSettledAt.Should().NotBeNull();
    flagged.LateSettlementOpen.Should().BeTrue();
    flagged.Status.Should().Be(WithdrawalLegStatus.ReturnedToWallet, "the money movement itself is untouched: finance decides");
    flagged.Refund!.Status.Should().Be(RefundFragmentStatus.Settled, "the evidence shows what really happened");
    flagged.Refund.AirwallexRefundId.Should().Be(RefundOf(leg));
    (w.Ledger.Count, w.State.Balance).Should().Be((ledgerBefore, before));

    // replayed events and reconcile are idempotent no-ops
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));
    w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));
    await w.Ok(w.Svc.Reconcile(p.Id));
    w.Now_(p.Id).Legs.Single().LateSettledAt.Should().Be(flagged.LateSettledAt);

    // review #3 on top: the gateway shows that card money refunded, so the returned card money itself is quarantined
    (await w.Pieces.Pieces(LegWorld.UserId, true)).Get().Pieces.Single(x => x.Source == LotSource.Card)
      .Should().Match<WithdrawablePiece>(x => x.BlockedReason == PieceReason.FundingReversed && x.PayNowAmount == 0m && x.BlockedAmount > 0m,
        "only the card room left after the settled refund stays on the card rail; the rest is never cash");
    // the wallet is frozen: no new withdrawal, whatever the source
    var key = Guid.NewGuid();
    Code(await w.TryCreateSource("paynow", 10m, key: key)).Should().Be("withdrawals_frozen");
    Code(await w.Svc.Reject(p.Id, "admin-1", "no")).Should().Be("withdrawal_in_flight");

    // finance resolves it: the withdrawal is Rejected again and withdrawing works
    Code(await w.Svc.ResolveLateSettlement(p.Id, leg.Id, "admin-1", " ")).Should().Be("late_resolution_note_required");
    var resolved = await w.Ok(w.Svc.ResolveLateSettlement(p.Id, leg.Id, "admin-1", "debited 30.00 from the wallet, ticket F-1"));
    (resolved.Status.Status, resolved.ManualReason).Should().Be((WithdrawStatus.Rejected, (string?)null));
    var closed = w.Now_(p.Id).Legs.Single();
    (closed.LateResolvedBy, closed.LateSettlementOpen).Should().Be(("admin-1", false));
    Code(await w.Svc.ResolveLateSettlement(p.Id, leg.Id, "admin-1", "again")).Should().Be("late_settlement_not_open");
    (await w.TryCreateSource("paynow", 10m, key: Guid.NewGuid())).IsSuccess().Should().BeTrue();
    // a resolved incident stays resolved when the same event is replayed
    w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Rejected);
  }

  [Fact]
  public async Task A_frozen_wallet_still_answers_a_create_replay_and_refuses_to_approve_other_withdrawals()
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 3, fingerprint: "fp_A").PayNow(2, 20m, ageDays: 2));
    var first = await w.CreateSource(Fp, 30m);
    var key = Guid.NewGuid();
    var second = (await w.TryCreateSource("paynow", 20m, key: key)).Get();
    await w.Ok(w.Approve(first.Id));
    var leg = w.Now_(first.Id).Legs.Single();
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.ObserveRefund(first.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Failed, "FAILED"));
    w.Now_(first.Id).Status.Status.Should().Be(WithdrawStatus.Rejected);
    w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));
    await w.Ok(w.Svc.ObserveRefund(first.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));

    // the OTHER withdrawal of this wallet cannot be approved while the incident is open
    var refused = await w.Approve(second.Id);
    refused.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be("withdrawals_frozen");
    w.Gateway.PayoutCalls.Should().BeEmpty();
    // ... but a retried create of an EXISTING request still answers with the original
    var replay = await w.Svc.Create(LegWorld.UserId, CreatePiecesWithdrawal.FromSource("paynow", 20m, null, LegWorld.Name, LegWorld.Phone, key));
    replay.IsSuccess().Should().BeTrue(replay.FailureOrDefault()?.ToString());
    replay.Get().Id.Should().Be(second.Id);

    await w.Ok(w.Svc.ResolveLateSettlement(first.Id, leg.Id, "admin-1", "recovered, F-2"));
    (await w.Approve(second.Id)).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task A_refund_that_settles_while_another_leg_is_still_moving_parks_without_collecting_and_resumes_after_resolve()
  {
    var w = new LegWorld(x => x.Card(1, 20m, ageDays: 3, fingerprint: "fp_A").Card(2, 30m, ageDays: 2, fingerprint: "fp_A"));
    var p = await w.CreateSource(Fp, 50m);
    await w.Ok(w.Approve(p.Id));
    var both = w.Now_(p.Id).Legs;
    var (one, two) = (both.Single(l => l.LegNo == 1), both.Single(l => l.LegNo == 2));
    w.Gateway.ConfirmFailedRefund(RefundOf(two));
    await w.Ok(w.Svc.ObserveRefund(p.Id, 2, two.Attempt, RefundOf(two), PayoutOutcome.Failed, "FAILED"));
    w.Now_(p.Id).Legs.Single(l => l.LegNo == 2).Status.Should().Be(WithdrawalLegStatus.ReturnedToWallet);

    w.Gateway.RefundStatuses[RefundOf(two)] = SettledAnswer(RefundOf(two));
    await w.Ok(w.Svc.ObserveRefund(p.Id, 2, two.Attempt, RefundOf(two), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));
    w.Now_(p.Id).ManualReason.Should().Be("late_settlement_after_return");
    // the other leg settles meanwhile: nothing is collected while the incident is open
    await w.Settle(w.Now_(p.Id), 1);
    var parked = w.Now_(p.Id);
    (parked.Status.Status, parked.ManualReason, parked.ReserveCollectedAt).Should().Be((WithdrawStatus.RequireManualIntervention, "late_settlement_after_return", (DateTime?)null));
    w.Count(TransactionType.WithdrawComplete).Should().Be(0);

    await w.Ok(w.Svc.ResolveLateSettlement(p.Id, two.Id, "admin-1", "handled"));
    var done = w.Now_(p.Id);
    done.Status.Status.Should().Be(WithdrawStatus.Completed);
    done.ReserveCollectedAt.Should().NotBeNull();
    w.Count(TransactionType.WithdrawComplete).Should().BeGreaterThan(0);
    w.State.Balance.WithdrawReserve.Should().Be(0m);
  }

  [Fact]
  public async Task A_cancelled_attempt_of_a_rejected_withdrawal_is_watched_too_and_resolving_restores_Rejected()
  {
    var (w, p, leg) = await FailedUnproven(payNowFunds: true);
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    // the admin rejects while the return is still pending: the proven failed leg is cancelled with the withdrawal
    var rejected = await w.Ok(w.Svc.Reject(p.Id, "admin-1", "card refund failed"));
    rejected.Status.Status.Should().Be(WithdrawStatus.Rejected);
    w.Now_(p.Id).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Cancelled);

    w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));
    await w.Ok(w.Svc.Reconcile(p.Id));

    var read = w.Now_(p.Id);
    (read.Status.Status, read.ManualReason).Should().Be((WithdrawStatus.RequireManualIntervention, "late_settlement_after_return"));
    read.Legs.Single().LateSettledAt.Should().NotBeNull();
    Code(await w.TryCreateSource("paynow", 10m)).Should().Be("withdrawals_frozen");
    await w.Ok(w.Svc.ResolveLateSettlement(p.Id, leg.Id, "admin-1", "recovered"));
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Rejected);
  }

  [Fact]
  public async Task A_hand_paid_leg_whose_refund_later_settles_is_a_double_payment_incident()
  {
    var (w, p, leg) = await FailedUnproven(payNowFunds: true);
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "bank transfer", true));
    (await w.Ok(w.Svc.MarkPaid(p.Id, leg.Id, "admin-1", new MemoryStream([1]), HandPayments.CashOut))).Status.Status.Should().Be(WithdrawStatus.Completed);
    // days later the card refund SETTLES after all: the customer was paid twice
    w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));

    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));

    var read = w.Now_(p.Id);
    (read.Status.Status, read.ManualReason).Should().Be((WithdrawStatus.RequireManualIntervention, "late_settlement_after_return"));
    var flagged = read.Legs.Single();
    (flagged.Status, flagged.Receipt, flagged.LateSettlementOpen).Should().Be((WithdrawalLegStatus.Completed, "receipt-1", true));
    Code(await w.TryCreateSource("paynow", 10m)).Should().Be("withdrawals_frozen");
    await w.Ok(w.Svc.ResolveLateSettlement(p.Id, leg.Id, "admin-1", "recovered from the customer"));
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Completed);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task A_claimed_failed_leg_whose_refund_settles_anyway_is_a_double_payment_incident_not_a_revival(bool viaReconcile)
  {
    var (w, p, leg) = await FailedUnproven(payNowFunds: true);
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying by bank", true));
    // the admin pays by hand, then the refund settles after all
    w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));

    if (viaReconcile) await w.Ok(w.Svc.Reconcile(p.Id));
    else await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));

    var read = w.Now_(p.Id);
    (read.Status.Status, read.ManualReason, read.ReserveCollectedAt).Should().Be((WithdrawStatus.RequireManualIntervention, "late_settlement_after_return", (DateTime?)null));
    var flagged = read.Legs.Single();
    (flagged.Status, flagged.LateSettlementOpen, flagged.ManualClaimed).Should().Be((WithdrawalLegStatus.Failed, true, true));
    w.Count(TransactionType.WithdrawComplete).Should().Be(0, "nothing is collected while the incident is open");
    Code(await w.TryCreateSource("paynow", 10m)).Should().Be("withdrawals_frozen");
    Code(await w.Svc.Reject(p.Id, "admin-2", "away")).Should().Be("withdrawals_frozen");

    // finance resolves: the refund really paid the leg, so it ends Completed and the reserve is collected once
    await w.Ok(w.Svc.ResolveLateSettlement(p.Id, leg.Id, "admin-1", "customer paid twice, recovering 30.00"));
    var done = w.Now_(p.Id);
    (done.Status.Status, done.Legs.Single().Status).Should().Be((WithdrawStatus.Completed, WithdrawalLegStatus.Completed));
    w.State.Balance.WithdrawReserve.Should().Be(0m);
    w.Count(TransactionType.WithdrawComplete).Should().Be(1);
  }

  [Fact]
  public async Task Reject_is_refused_while_a_late_settlement_is_open()
  {
    var w = new LegWorld(x => x.Card(1, 20m, ageDays: 3, fingerprint: "fp_A").Card(2, 30m, ageDays: 2, fingerprint: "fp_A"));
    var p = await w.CreateSource(Fp, 50m);
    await w.Ok(w.Approve(p.Id));
    var legs = w.Now_(p.Id).Legs;
    var (one, two) = (legs.Single(l => l.LegNo == 1), legs.Single(l => l.LegNo == 2));
    w.Gateway.ConfirmFailedRefund(RefundOf(two));
    await w.Ok(w.Svc.ObserveRefund(p.Id, 2, two.Attempt, RefundOf(two), PayoutOutcome.Failed, "FAILED"));
    w.Gateway.RefundStatuses[RefundOf(two)] = SettledAnswer(RefundOf(two));
    await w.Ok(w.Svc.ObserveRefund(p.Id, 2, two.Attempt, RefundOf(two), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));
    // leg 1 also fails and is provable: without the guard a reject would release more reserve and hide the incident
    w.Gateway.ConfirmFailedRefund(RefundOf(one));
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, one.Attempt, RefundOf(one), PayoutOutcome.Failed, "FAILED"));

    var rejected = await w.Svc.Reject(p.Id, "admin-1", "no");
    rejected.IsFailure().Should().BeTrue();
    w.Now_(p.Id).ManualReason.Should().Be("late_settlement_after_return");
  }

  // runs once, right after the unlocked part of an observation / revive and before its locked body: the interleaving point
  private sealed class OnceLock(Func<Task> hook) : IWithdrawalPayoutLock
  {
    private int calls;
    private sealed class Lease : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }
    public async Task<IAsyncDisposable> Lock(Guid id)
    {
      if (Interlocked.Increment(ref calls) == 1) await hook();
      return new Lease();
    }
  }

  [Fact]
  public async Task A_claimed_failed_leg_whose_refund_is_only_in_flight_is_never_reopened()
  {
    var (w, p, leg) = await FailedUnproven(payNowFunds: true);
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying by bank", true));
    w.Gateway.RefundStatuses[RefundOf(leg)] = new RefundStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = RefundOf(leg), GatewayStatus = "IN_FLIGHT", AcquirerReferenceNumber = null };

    await w.Ok(w.Svc.Reconcile(p.Id));

    var held = w.Now_(p.Id).Legs.Single();
    (held.Status, held.ManualClaimed).Should().Be((WithdrawalLegStatus.Failed, true), "a Processing leg that later settles would complete and collect with no incident");
    // it settles afterwards: that is the double-payment incident, never a normal completion
    w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));
    await w.Ok(w.Svc.Reconcile(p.Id));
    var read = w.Now_(p.Id);
    (read.Status.Status, read.ManualReason, read.Legs.Single().LateSettlementOpen).Should().Be((WithdrawStatus.RequireManualIntervention, "late_settlement_after_return", true));
    w.Count(TransactionType.WithdrawComplete).Should().Be(0);
  }

  [Fact]
  public async Task An_admin_claim_that_lands_between_the_gateway_read_and_the_revive_is_still_a_double_payment_incident()
  {
    var (w, p, leg) = await FailedUnproven(payNowFunds: true);
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    // reconcile reads the leg as failed + unclaimed and the gateway says SETTLED; the claim commits before the revive's lock
    var svc = w.RebuildWithLock(new OnceLock(async () =>
    {
      w.Gateway.ConfirmFailedRefund(RefundOf(leg));
      await w.Ok(w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying by bank", true));
      w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));
    }));
    w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));

    await w.Ok(svc.Reconcile(p.Id));

    var read = w.Now_(p.Id);
    (read.Status.Status, read.ManualReason, read.ReserveCollectedAt).Should().Be((WithdrawStatus.RequireManualIntervention, "late_settlement_after_return", (DateTime?)null));
    var flagged = read.Legs.Single();
    (flagged.Status, flagged.ManualClaimed, flagged.LateSettlementOpen).Should().Be((WithdrawalLegStatus.Failed, true, true));
    w.Count(TransactionType.WithdrawComplete).Should().Be(0);
  }

  [Fact]
  public async Task A_settled_event_is_not_recorded_unverified_when_a_claim_lands_after_its_peek()
  {
    var (w, p, leg) = await FailedUnproven(payNowFunds: true);
    // a stale SETTLED event for a still-failed, unclaimed leg: the peek sees no late target, so no gateway read happens
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    var svc = w.RebuildWithLock(new OnceLock(async () => await w.Ok(w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying by bank", true))));

    var r = await svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE");

    Code(r).Should().Be("late_unverified", "the body must not record a late settlement nobody read at the gateway");
    var read = w.Now_(p.Id);
    (read.Legs.Single().LateSettledAt, read.ManualReason).Should().Be(((DateTime?)null, "manual_resolution_claimed"));
    // retried, the event now goes through the gateway read: FAILED there, so it is stale and nothing is frozen
    var retry = await svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE");
    retry.FailureOrDefault().Should().BeOfType<StalePayoutEventException>();
    w.Now_(p.Id).Legs.Single().LateSettledAt.Should().BeNull();
  }

  [Fact]
  public async Task A_claim_cannot_be_released_while_a_late_settlement_is_open_on_it()
  {
    var (w, p, leg) = await FailedUnproven(payNowFunds: true);
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying by bank", true));
    w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));
    await w.Ok(w.Svc.Reconcile(p.Id));

    Code(await w.Svc.ReleaseManualResolution(p.Id, leg.Id, "admin-1")).Should().Be("late_settlement_open");
    w.Now_(p.Id).Legs.Single().ManualClaimedBy.Should().Be("admin-1");
  }

  [Fact]
  public async Task Reject_is_refused_while_a_leg_is_claimed_and_only_the_claimer_can_release_it()
  {
    var (w, p, leg) = await FailedUnproven();
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying by hand", true));

    // admin B cannot reject the withdrawal away while admin A is paying the leg by hand
    Code(await w.Svc.Reject(p.Id, "admin-2", "looks stuck")).Should().Be("withdrawal_in_flight");
    Code(await w.Svc.ReleaseManualResolution(p.Id, leg.Id, "admin-2")).Should().Be("manual_claim_held");
    (w.State.Balance.Usable, w.State.Balance.WithdrawReserve).Should().Be((0m, 30m));
    w.Now_(p.Id).Legs.Single().ManualClaimedBy.Should().Be("admin-1");
  }

  [Fact]
  public async Task A_settled_webhook_is_only_believed_after_a_fresh_gateway_read()
  {
    var (w, p, leg) = await Returned();
    // a reordered / redelivered old SETTLED event while the gateway says FAILED: no incident, no freeze
    var stale = await w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE");
    stale.FailureOrDefault().Should().BeOfType<StalePayoutEventException>();
    w.Now_(p.Id).Legs.Single().LateSettledAt.Should().BeNull();
    w.Now_(p.Id).Legs.Single().Refund!.Status.Should().Be(RefundFragmentStatus.Failed, "the failed fragment is not flipped by an unverified event");

    // a gateway that cannot answer makes the event retry (it is NOT acknowledged as stale)
    w.Gateway.RefundStatusAnswer = _ => Task.FromResult<Result<RefundStatus>>(new TimeoutException("synthetic gateway timeout"));
    var unknown = await w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE");
    unknown.IsFailure().Should().BeTrue();
    unknown.FailureOrDefault().Should().NotBeOfType<StalePayoutEventException>();

    w.Gateway.RefundStatusAnswer = null;
    w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));
    w.Now_(p.Id).Legs.Single().LateSettlementOpen.Should().BeTrue();
  }

  [Fact]
  public async Task A_failed_event_after_a_late_settlement_keeps_the_settled_evidence()
  {
    var (w, p, leg) = await Returned();
    w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));

    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Failed, "FAILED"));

    var read = w.Now_(p.Id).Legs.Single();
    (read.Status, read.PostSettlementFailure, read.LateSettlementOpen, read.Refund!.Status)
      .Should().Be((WithdrawalLegStatus.ReturnedToWallet, false, true, RefundFragmentStatus.Settled));
  }

  [Fact]
  public async Task Approve_reads_the_wallets_recent_returns_first_so_a_silent_late_settlement_cannot_be_approved_past()
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 3, fingerprint: "fp_A").PayNow(2, 20m, ageDays: 2));
    var first = await w.CreateSource(Fp, 30m);
    var second = (await w.TryCreateSource("paynow", 20m)).Get();
    await w.Ok(w.Approve(first.Id));
    var leg = w.Now_(first.Id).Legs.Single();
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.ObserveRefund(first.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Failed, "FAILED"));
    w.Now_(first.Id).Status.Status.Should().Be(WithdrawStatus.Rejected);

    // the gateway cannot be read: nothing is guessed, the approval is refused and nothing is sent
    w.Gateway.RefundStatusAnswer = _ => Task.FromResult<Result<RefundStatus>>(new TimeoutException("synthetic gateway timeout"));
    Code(await w.Approve(second.Id)).Should().Be("late_check_unavailable");
    w.Gateway.PayoutCalls.Should().BeEmpty();

    // the refund settled and NO webhook ever arrived: the approval itself finds it, parks it and refuses
    w.Gateway.RefundStatusAnswer = null;
    w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));
    Code(await w.Approve(second.Id)).Should().Be("withdrawals_frozen");
    w.Gateway.PayoutCalls.Should().BeEmpty();
    (w.Now_(first.Id).Status.Status, w.Now_(first.Id).ManualReason).Should().Be((WithdrawStatus.RequireManualIntervention, "late_settlement_after_return"));

    // a still-failed refund does not stand in the way
    var calm = new LegWorld(x => x.Card(1, 30m, ageDays: 3, fingerprint: "fp_A").PayNow(2, 20m, ageDays: 2));
    var a = await calm.CreateSource(Fp, 30m);
    var b = (await calm.TryCreateSource("paynow", 20m)).Get();
    await calm.Ok(calm.Approve(a.Id));
    var l = calm.Now_(a.Id).Legs.Single();
    calm.Gateway.ConfirmFailedRefund(RefundOf(l));
    await calm.Ok(calm.Svc.ObserveRefund(a.Id, 1, l.Attempt, RefundOf(l), PayoutOutcome.Failed, "FAILED"));
    (await calm.Approve(b.Id)).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task Reconcile_only_watches_a_returned_attempt_for_the_bounded_window()
  {
    var (w, p, leg) = await Returned();
    w.Gateway.RefundStatuses[RefundOf(leg)] = SettledAnswer(RefundOf(leg));
    // the same attempt, but its money went back to the wallet longer ago than the window
    w.Store[p.Id] = w.Store[p.Id] with { Legs = w.Store[p.Id].Legs.Select(l => l with {
      ReturnedAt = Now - WithdrawalLegService.LateWatchWindow - TimeSpan.FromHours(1) }).ToArray() };

    await w.Ok(w.Svc.Reconcile(p.Id));

    var read = w.Now_(p.Id);
    (read.Status.Status, read.Legs.Single().LateSettledAt).Should().Be((WithdrawStatus.Rejected, (DateTime?)null));
    (await w.TryCreateSource("paynow", 10m)).IsSuccess().Should().BeTrue("outside the window nothing is looked at");
    // ...but the gateway facts still show that card money refunded: it is quarantined, never PayNow cash (review #3)
    (await w.Pieces.Pieces(LegWorld.UserId, true)).Get().Pieces.Single(x => x.Source == LotSource.Card)
      .Should().Match<WithdrawablePiece>(x => x.BlockedReason == PieceReason.FundingReversed && x.PayNowAmount == 0m && x.BlockedAmount > 0m,
        "only the card room left after the settled refund stays on the card rail; the rest is never cash");
  }

  [Fact]
  public async Task Reconcile_inside_the_window_looks_but_a_still_failed_refund_changes_nothing()
  {
    var (w, p, leg) = await Returned();
    var before = w.Now_(p.Id);
    w.Gateway.ConfirmFailedRefund(RefundOf(leg)); // still failed at the gateway
    await w.Ok(w.Svc.Reconcile(p.Id));
    w.Gateway.RefundStatusAnswer = _ => Task.FromResult<Result<RefundStatus>>(new TimeoutException("synthetic gateway timeout"));
    await w.Ok(w.Svc.Reconcile(p.Id));
    var after = w.Now_(p.Id);
    (after.Status.Status, after.Legs.Single().LateSettledAt).Should().Be((WithdrawStatus.Rejected, (DateTime?)null));
    after.Legs.Single().Should().BeEquivalentTo(before.Legs.Single());
  }
}
