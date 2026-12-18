using Domain.Exceptions;
using Domain.Withdrawal;

namespace UnitTest.Withdrawals;

public class WithdrawalLegDispatchOrderTests
{
  [Fact]
  public async Task Delayed_initial_work_cannot_claim_first_send_refusal_after_a_newer_redrive_sent_first()
  {
    var sendLock = new DelayedFirstLock();
    var w = new LegWorld(x => { x.PayNow(1, 20); x.SendLock = sendLock; });
    var p = await w.Create(LegWorld.Picks((1, 20)));
    var calls = 0;
    w.Gateway.PayoutBehavior = _ => {
      if (Interlocked.Increment(ref calls) == 1) return new InvalidOperationException("synthetic ambiguous timeout");
      return new PayoutRejectedException("synthetic later rejection");
    };
    var original = Task.Run(() => w.Approve(p.Id));
    await sendLock.FirstWaiting.Task.WaitAsync(TimeSpan.FromSeconds(20));
    var newer = await w.Approve(p.Id);
    newer.IsFailure().Should().BeTrue();
    sendLock.ReleaseFirst.TrySetResult();
    (await original.WaitAsync(TimeSpan.FromSeconds(20))).IsFailure().Should().BeTrue();
    w.Gateway.PayoutCalls.Should().HaveCount(2);
    w.Gateway.PayoutCalls.Select(r => r.RequestId).Distinct().Should().ContainSingle();
    var leg = w.Now_(p.Id).Legs.Single();
    leg.DispatchStartedAt.Should().NotBeNull(); leg.CreateRefused.Should().BeFalse();
    leg.Status.Should().Be(WithdrawalLegStatus.Processing); leg.Attempt.Should().Be(1);
    (await w.Svc.Reject(p.Id, "admin", "unsafe")).IsFailure().Should().BeTrue();
    (await w.Svc.MarkPaid(p.Id, leg.Id, "admin", new MemoryStream([1]))).IsFailure().Should().BeTrue();
    w.State.Balance.WithdrawReserve.Should().Be(20); w.AssertPieces();
  }

  private sealed class DelayedFirstLock : IWithdrawalPayoutLock
  {
    private readonly SemaphoreSlim mutex = new(1, 1); private int calls;
    public TaskCompletionSource FirstWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async Task<IAsyncDisposable> Lock(Guid id)
    {
      if (Interlocked.Increment(ref calls) == 1) { FirstWaiting.SetResult(); await ReleaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(20)); }
      await mutex.WaitAsync(); return new Lease(mutex);
    }
    private sealed class Lease(SemaphoreSlim mutex) : IAsyncDisposable
    {
      public ValueTask DisposeAsync() { mutex.Release(); return ValueTask.CompletedTask; }
    }
  }
}
