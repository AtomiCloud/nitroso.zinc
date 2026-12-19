using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals;

// Abuse review 2026-12-18, findings #13 and #14, reproduced on the fake-edge harness with ONLY the
// pre-fix public API (these FAIL on v1.86.0 main and pass with the fix):
//   #13 an admin can MarkPaid a single-source failed card leg that the service itself is about to
//       auto-return to the wallet (the UI lock is advisory): the manual payout and the returned money
//       are then both real.
//   #14 a refund that SETTLES after its leg was returned to the wallet is acknowledged as a stale
//       event: nothing parks it, nothing freezes the wallet, reconcile never looks at it again.
public class PiecesManualLateReproTests
{
  private const string Fp = "card:fp_A";

  private static string Code<T>(Result<T> r) =>
    r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject.Code;

  private static string RefundOf(WithdrawalLeg leg) => LegGateway.RefundId(leg.GetRequestId());

  private static RefundStatus Settled(string refundId) => new() {
    Outcome = PayoutOutcome.Settled, ConfirmationNumber = refundId, AcquirerReferenceNumber = "ARN-LATE", GatewayStatus = "SETTLED",
  };

  private static async Task<(LegWorld World, WithdrawalPrincipal P)> ReturnedWithdrawal()
  {
    // PayNow money that is not the returned card money: once the gateway shows that card refund settled, the
    // card money itself is quarantined (funding_reversed, review #3), so a refused create below can only be the freeze
    var w = new LegWorld(x => { x.Card(1, 30m, ageDays: 3, fingerprint: "fp_A"); x.PayNow(2, 20m, ageDays: 2); });
    var p = await w.CreateSource(Fp, 30m);
    await w.Ok(w.Approve(p.Id));
    var leg = w.Now_(p.Id).Legs.Single();
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Failed, "FAILED"));
    var read = w.Now_(p.Id);
    read.Legs.Single().Status.Should().Be(WithdrawalLegStatus.ReturnedToWallet);
    read.Status.Status.Should().Be(WithdrawStatus.Rejected);
    return (w, p);
  }

  // ------------------------------------------------------------------ #13

  [Fact]
  public async Task Mark_paid_of_a_single_source_failed_card_leg_is_refused_while_the_service_will_return_it()
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 3, fingerprint: "fp_A"));
    var p = await w.CreateSource(Fp, 30m);
    await w.Ok(w.Approve(p.Id));
    var leg = w.Now_(p.Id).Legs.Single();
    // the failure is recorded but the gateway proof is not readable yet: the return is pending
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Failed, "FAILED"));
    var waiting = w.Now_(p.Id);
    (waiting.Status.Status, waiting.ManualReason).Should().Be((WithdrawStatus.Processing, "card_refund_returning"));
    // the gateway can now prove the failure: the very next sweep WOULD return the money
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));

    var manual = await w.Svc.MarkPaid(p.Id, leg.Id, "staff-1", new MemoryStream([1, 2, 3]));

    // pre-fix this succeeds: the leg is Completed with a receipt (a manual payout) and the reserve is consumed,
    // while the staff member never needed any claim and the automatic return was never suppressed on purpose
    manual.IsFailure().Should().BeTrue("a manual payment of a leg that goes back to the wallet needs a durable claim first");
    Code(manual).Should().Be("manual_claim_required");
    var after = w.Now_(p.Id);
    after.Legs.Single().Status.Should().Be(WithdrawalLegStatus.Failed);
    after.Legs.Single().Receipt.Should().BeNull();
    w.State.Balance.WithdrawReserve.Should().Be(30m);
  }

  // ------------------------------------------------------------------ #14

  [Fact]
  public async Task A_refund_that_settles_after_its_leg_was_returned_is_parked_for_finance_via_the_webhook()
  {
    var (w, p) = await ReturnedWithdrawal();
    var leg = w.Now_(p.Id).Legs.Single();

    w.Gateway.RefundStatuses[RefundOf(leg)] = Settled(RefundOf(leg)); // the gateway really did settle it
    var late = await w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE");

    // pre-fix: StalePayoutEventException, i.e. the webhook acknowledges it and nothing is recorded
    late.IsSuccess().Should().BeTrue(late.FailureOrDefault()?.ToString());
    var read = w.Now_(p.Id);
    (read.Status.Status, read.ManualReason).Should().Be((WithdrawStatus.RequireManualIntervention, "late_settlement_after_return"));
    var frozen = await w.TryCreateSource("paynow", 10m);
    Code(frozen).Should().Be("withdrawals_frozen", "the customer holds the returned money AND the refund went out");
  }

  [Fact]
  public async Task A_refund_that_settles_after_its_leg_was_returned_is_parked_for_finance_via_reconcile()
  {
    var (w, p) = await ReturnedWithdrawal();
    var leg = w.Now_(p.Id).Legs.Single();
    w.Gateway.RefundStatuses[RefundOf(leg)] = Settled(RefundOf(leg));

    var swept = await w.Svc.Reconcile(p.Id);

    // pre-fix: a Rejected withdrawal is never reconciled again, so the settled refund is never noticed
    swept.IsSuccess().Should().BeTrue(swept.FailureOrDefault()?.ToString());
    var read = w.Now_(p.Id);
    (read.Status.Status, read.ManualReason).Should().Be((WithdrawStatus.RequireManualIntervention, "late_settlement_after_return"));
    Code(await w.TryCreateSource("paynow", 10m)).Should().Be("withdrawals_frozen");
  }
}
