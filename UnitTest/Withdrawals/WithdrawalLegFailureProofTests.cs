using Domain.Exceptions;
using CSharp_Result;
using Domain.Transaction;
using Domain.Withdrawal;

namespace UnitTest.Withdrawals;

public class WithdrawalLegFailureProofTests
{
  [Fact]
  public async Task Reject_refuses_a_new_failed_sibling_that_was_not_in_its_proven_attempt_set()
  {
    var w = new LegWorld(x => x.Card(1, 10).Card(2, 10));
    var p = await w.Create(LegWorld.Picks((1, 10), (2, 10)), null, null);
    var a = p.Legs.First(); var b = p.Legs.Last();
    var slice = a.Slices.Single();
    var fragment = new WithdrawalRefundFragment { Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = slice.PaymentId!.Value,
      PaymentIntentId = slice.PaymentIntentId!, Amount = a.Net, RequestId = $"{p.Id}-L{a.LegNo}-1", AirwallexRefundId = "rfd_a",
      Status = RefundFragmentStatus.Failed, CreatedAt = DateTime.UtcNow, SettledAt = null };
    w.Fragments[fragment.Id] = fragment;
    w.Store[p.Id] = p with { Status = new() { Status = WithdrawStatus.RequireManualIntervention },
      Legs = [a with { Status = WithdrawalLegStatus.Failed, Attempt = 1, RefundFragmentId = fragment.Id, Refund = fragment }, b] };
    w.Gateway.RefundStatusAnswer = async refundId => {
      refundId.Should().Be("rfd_a");
      await w.Ok(w.Approve(p.Id));
      var claimed = w.Now_(p.Id).Legs.Single(l => l.Id == b.Id);
      await w.Ok(w.Svc.ObserveRefund(p.Id, claimed.LegNo, claimed.Attempt, claimed.Refund!.AirwallexRefundId!, PayoutOutcome.Failed, "FAILED"));
      return new RefundStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = refundId, AcquirerReferenceNumber = null };
    };
    var result = await w.Svc.Reject(p.Id, "admin", "reject after proof");
    result.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be("withdrawal_in_flight");
    w.State.Balance.WithdrawReserve.Should().Be(20); w.Sum(TransactionType.WithdrawRejected).Should().Be(0); w.AssertPieces();
  }

  [Fact]
  public async Task A_proven_first_paynow_refusal_can_be_resolved_after_fresh_exact_key_notfound()
  {
    var w = new LegWorld(x => x.PayNow(1, 20)); var p = await w.Create(LegWorld.Picks((1, 20)));
    w.Gateway.PayoutBehavior = _ => new PayoutRejectedException("synthetic definitive refusal");
    (await w.Approve(p.Id)).IsFailure().Should().BeTrue();
    var failed = w.Now_(p.Id).Legs.Single(); failed.CreateRefused.Should().BeTrue();
    w.Gateway.PayoutStatusAnswer = (_, _) => Task.FromResult<Result<PayoutStatus>>(new PayoutStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null });
    var paid = await w.Ok(w.Svc.MarkPaid(p.Id, failed.Id, "paying-admin", new MemoryStream([1]), HandPayments.CashOut));
    paid.Legs.Single().CompleterId.Should().Be("paying-admin");
    paid.Legs.Single().DefinitivelyFailed.Should().BeFalse(); w.AssertPieces();
  }

  private static async Task<(LegWorld W, WithdrawalPrincipal P, WithdrawalLeg Leg)> FailedCard()
  {
    var w = new LegWorld(x => x.Card(1, 30));
    var p = await w.Create(LegWorld.Picks((1, 30)), null, null);
    await w.Ok(w.Approve(p.Id));
    var leg = w.Now_(p.Id).Legs.Single();
    await w.Ok(w.Svc.ObserveRefund(p.Id, leg.LegNo, leg.Attempt, leg.Refund!.AirwallexRefundId!, PayoutOutcome.Failed, "FAILED"));
    return (w, p, w.Now_(p.Id).Legs.Single());
  }

  [Fact]
  public async Task A_local_failure_does_not_authorize_switch_reject_or_manual_payment_when_gateway_is_live()
  {
    var (w, p, leg) = await FailedCard();
    // The callback says Failed, but a fresh authoritative read is still live.
    foreach (var result in new[] {
      await w.Svc.SwitchToPayNow(p.Id, leg.Id, true, "owner switches the card money"), await w.Svc.Reject(p.Id, "admin", "no"),
      await w.Svc.MarkPaid(p.Id, leg.Id, "admin", new MemoryStream([1]), HandPayments.CashOut),
    })
      result.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be("leg_not_failed");
    w.Gateway.PayoutCalls.Should().BeEmpty(); w.Gateway.Saved.Should().Be(0);
    w.State.Balance.WithdrawReserve.Should().Be(30);
    w.Count(TransactionType.WithdrawRejected).Should().Be(0); w.AssertPieces();
  }

  [Fact]
  public async Task A_definitively_refused_refund_without_an_id_can_be_paid_only_after_a_fresh_clear_intent_listing()
  {
    var (w, p, leg) = await FailedCard();
    var fragment = leg.Refund! with { AirwallexRefundId = null };
    w.Fragments[fragment.Id] = fragment;
    w.Store[p.Id] = w.Now_(p.Id) with { Legs = [leg with { Refund = fragment,
      Payout = leg.Payout! with { ConfirmationNumber = null } }] };
    // The same request still exists at the gateway: missing local id is no proof.
    (await w.Svc.MarkPaid(p.Id, leg.Id, "admin", new MemoryStream([1]))).IsFailure().Should().BeTrue();
    w.Gateway.Refunds.Clear();
    var paid = await w.Ok(w.Svc.MarkPaid(p.Id, leg.Id, "admin", new MemoryStream([1]), HandPayments.CashOut));
    paid.Status.Status.Should().Be(WithdrawStatus.Completed);
    paid.Legs.Single().DefinitivelyFailed.Should().BeFalse();
    w.Sum(TransactionType.WithdrawComplete).Should().Be(29.25m);
    w.Sum(TransactionType.WithdrawFee).Should().Be(0.75m);
  }

  [Fact]
  public async Task Approve_cannot_override_a_submitted_beneficiary_for_a_new_failover_leg()
  {
    var w = new LegWorld(x => x.Card(1, 20).PayNow(2, 20));
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 20)));
    await w.Ok(w.Approve(p.Id));
    var card = w.Now_(p.Id).Legs.Single(l => l.Rail == WithdrawalLegRail.Card);
    await w.Ok(w.Svc.ObserveRefund(p.Id, card.LegNo, card.Attempt, card.Refund!.AirwallexRefundId!, PayoutOutcome.Failed, "FAILED"));
    w.Gateway.ConfirmFailedRefund(card.Refund!.AirwallexRefundId!);
    await w.Ok(w.Svc.SwitchToPayNow(p.Id, card.Id, true, "owner switches the card money"));
    var result = await w.Approve(p.Id, "OTHER PERSON");
    result.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Status.Should().Be(400);
    w.Gateway.PayoutCalls.Should().ContainSingle();
  }

  [Fact]
  public async Task Beneficiary_stays_locked_after_any_paynow_transfer_even_if_new_details_are_needed()
  {
    var w = new LegWorld(x => x.PayNow(1, 30));
    var p = await w.Create(LegWorld.Picks((1, 20)));
    await w.Ok(w.Approve(p.Id));
    w.Store[p.Id] = w.Now_(p.Id) with { Status = new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention },
      ManualReason = "paynow_details_required" };
    var result = await w.Svc.SetPayNowDetails(p.Id, LegWorld.UserId, "OTHER PERSON", "81234567");
    result.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be("paynow_details_locked");
    w.Now_(p.Id).Record.PayeeName.Should().Be(LegWorld.Name);
    w.Now_(p.Id).Legs.Single().PayNowPhone.Should().Be(LegWorld.StoredPhone);
  }
}
