using Domain.Withdrawal;

namespace UnitTest.Withdrawals;

public class WithdrawalLegDetailsEffectsTests
{
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task Accepted_details_remain_successful_when_post_commit_delivery_or_refresh_throws(bool refreshFails)
  {
    var w = new LegWorld(x => {
      x.PayNow(1, 20);
      x.Effects = new Effects(_ => {
        if (refreshFails) x.ThrowReads = true;
        else throw new InvalidOperationException("synthetic delivery failure");
      });
    });
    var p = await w.Create(LegWorld.Picks((1, 20)));
    var result = await w.Svc.SetPayNowDetails(p.Id, LegWorld.UserId, "TAN AH TAN", "91234567");
    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    result.Get().Record.PayeeName.Should().Be("TAN AH TAN");
    w.Store[p.Id].Record.PayeeName.Should().Be("TAN AH TAN");
    w.State.Balance.WithdrawReserve.Should().Be(20);
    w.AssertPieces();
  }

  private sealed class Effects(Action<Guid> run) : IWithdrawalLegEffects
  {
    public Task TryDeliver(Guid id) { run(id); return Task.CompletedTask; }
  }
}
