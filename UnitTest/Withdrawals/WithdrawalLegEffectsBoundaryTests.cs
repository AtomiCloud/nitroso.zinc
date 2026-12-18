using Domain.Transaction;
using Domain.Withdrawal;

namespace UnitTest.Withdrawals;

public class WithdrawalLegEffectsBoundaryTests
{
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task A_post_commit_delivery_or_refresh_failure_retains_the_successful_money_result(bool refreshFails)
  {
    var w = new LegWorld(x => {
      x.PayNow(1, 20);
      x.Effects = new Effects(_ => { if (refreshFails) x.ThrowReads = true; else throw new InvalidOperationException("synthetic delivery failure"); });
    });
    var p = await w.Create(LegWorld.Picks((1, 20)));
    w.Gateway.PayoutBehavior = r => new PayoutConfirmation { Id = LegGateway.TransferId(r.RequestId), GatewayStatus = "PAID" };
    var result = await w.Approve(p.Id);
    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    result.Get().Status.Status.Should().Be(WithdrawStatus.Completed);
    w.Count(TransactionType.WithdrawComplete).Should().Be(1); w.Count(TransactionType.WithdrawFee).Should().Be(1);
    w.State.Balance.WithdrawReserve.Should().Be(0); w.AssertPieces();
  }

  [Fact]
  public async Task A_paid_sibling_still_runs_delivery_when_another_submit_returns_an_error()
  {
    var deliveries = 0;
    var w = new LegWorld(x => {
      x.Card(1, 10).PayNow(2, 10);
      x.Effects = new Effects(id => {
        deliveries++; x.Now_(id).Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow).Status.Should().Be(WithdrawalLegStatus.Completed);
      });
    });
    var p = await w.Create(LegWorld.Picks((1, 10), (2, 10)));
    var primary = new InvalidOperationException("synthetic card submit error");
    w.Gateway.RefundBehavior = _ => primary;
    w.Gateway.PayoutBehavior = r => new PayoutConfirmation { Id = LegGateway.TransferId(r.RequestId), GatewayStatus = "PAID" };
    var result = await w.Approve(p.Id);
    result.FailureOrDefault().Should().BeSameAs(primary);
    deliveries.Should().Be(1);
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Processing);
    w.State.Balance.WithdrawReserve.Should().Be(20); w.AssertPieces();
  }

  private sealed class Effects(Action<Guid> run) : IWithdrawalLegEffects
  {
    public Task TryDeliver(Guid id) { run(id); return Task.CompletedTask; }
  }
}
