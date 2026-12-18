using CSharp_Result;
using Domain.Exceptions;
using Domain.Withdrawal;

namespace UnitTest.Withdrawals;

public class WithdrawalLegSnapshotTests
{
  // the approver reviews the EXECUTABLE legs only (here every leg is unsubmitted, hence all of them)
  private static ExpectedWithdrawalLeg[] Snapshot(WithdrawalPrincipal p) =>
    p.Legs.Where(l => l.Status == WithdrawalLegStatus.Pending && !l.AbsorbedByFee).Select(l => new ExpectedWithdrawalLeg(l.Id, l.Status, l.Gross, l.Net,
      l.Rail == WithdrawalLegRail.PayNow ? new ExpectedPayNow(l.PayNowFullName ?? p.Record.PayeeName!, l.PayNowPhone ?? p.Record.PayNowNumber!) : null)).ToArray();

  [Fact]
  public async Task Any_expected_leg_set_or_money_mismatch_refuses_before_any_claim_or_gateway_submission()
  {
    var w = new LegWorld().Card(1, 20).PayNow(2, 10);
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 10)));
    var expected = Snapshot(p);
    var first = expected[0];
    var changes = new IReadOnlyList<ExpectedWithdrawalLeg>[] {
      [], [first], [first, first],
      [first with { LegId = Guid.NewGuid() }, expected[1]],
      [first with { Status = WithdrawalLegStatus.Processing }, expected[1]],
      [first with { Gross = first.Gross + 0.01m }, expected[1]],
      [first with { Net = first.Net + 0.01m }, expected[1]],
    };
    foreach (var changed in changes)
    {
      var result = await w.Svc.Approve(p.Id, null, changed);
      result.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be("legs_changed");
      w.Now_(p.Id).Legs.Should().OnlyContain(l => l.Status == WithdrawalLegStatus.Pending && l.Attempt == 0);
      w.Fragments.Should().BeEmpty();
      w.Gateway.RefundCalls.Should().BeEmpty(); w.Gateway.PayoutCalls.Should().BeEmpty();
      w.AssertPieces();
    }
    await w.Ok(w.Svc.Approve(p.Id, null, expected.Reverse().ToArray()));
    (await w.Svc.Approve(p.Id, null, expected)).FailureOrDefault()
      .Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be("legs_changed");
    w.Gateway.RefundCalls.Should().ContainSingle(); w.Gateway.PayoutCalls.Should().ContainSingle();
  }

  [Fact]
  public async Task Expected_snapshot_is_rechecked_under_the_claim_lock_after_a_concurrent_approval_during_sync()
  {
    var w = new LegWorld().Card(1, 20);
    var p = await w.Create(LegWorld.Picks((1, 20)));
    var snapshot = Snapshot(p);
    var sync = w.Sync.Answer;
    w.Sync.Answer = intents => {
      w.Sync.Answer = sync;
      var concurrent = w.Svc.Approve(p.Id).GetAwaiter().GetResult();
      concurrent.IsSuccess().Should().BeTrue(concurrent.FailureOrDefault()?.ToString());
      return sync!(intents);
    };
    var stale = await w.Svc.Approve(p.Id, null, snapshot);
    stale.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be("legs_changed");
    w.Gateway.RefundCalls.Should().ContainSingle("only the concurrent valid approval submits money");
    w.Fragments.Should().ContainSingle();
    w.State.Balance.WithdrawReserve.Should().Be(20);
    w.AssertPieces();
  }
}
