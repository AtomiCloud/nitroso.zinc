using App.Modules.Common;
using App.Modules.Withdrawals;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Payment;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.Extensions.DependencyInjection;
using UnitTest.Payments;

namespace UnitTest.Withdrawals;

// The late-settlement watch worker (#14) on its production wiring over the fake-edge harness: inert while
// App:WalletPiecesEnabled is off (prod), paced and 429-aware, and under the shared single-runner lock.
public class PiecesLateWatchWorkerTests
{
  private static string RefundOf(WithdrawalLeg leg) => LegGateway.RefundId(leg.GetRequestId());

  private sealed class CountingWatch(ILateSettlementWatch inner) : ILateSettlementWatch
  {
    public int Lists { get; private set; }
    public Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIds(DateTime since, int limit) { Lists++; return inner.RecentlyReturnedWithdrawalIds(since, limit); }
    public Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIdsOfWallet(Guid walletId, DateTime since, int limit) =>
      inner.RecentlyReturnedWithdrawalIdsOfWallet(walletId, since, limit);
  }

  // a returned single-source card withdrawal whose refund is still FAILED at the gateway (nothing to find)
  private static async Task<(LegWorld World, WithdrawalPrincipal P, WithdrawalLeg Leg)> Returned(Action<LegWorld>? seed = null)
  {
    var w = new LegWorld(x => { x.Card(1, 30m, ageDays: 3, fingerprint: "fp_A"); seed?.Invoke(x); });
    var p = await w.CreateSource("card:fp_A", 30m);
    await w.Ok(w.Approve(p.Id));
    var leg = w.Now_(p.Id).Legs.Single();
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Failed, "FAILED"));
    await w.Ok(w.Svc.Sync(p.Id));
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Rejected);
    return (w, p, w.Now_(p.Id).Legs.Single());
  }

  private static (LateSettlementWatchWorker Worker, CountingWatch Watch, BackgroundJobTests.FakeLock Lock, GatewayCallPacer Pacer) Build(LegWorld w)
  {
    var watch = new CountingWatch(w.LateWatch);
    var jobLock = new BackgroundJobTests.FakeLock();
    var pacer = w.Pacer ?? new GatewayCallPacer(GatewayPacing.None);
    var services = new ServiceCollection()
      .AddLogging()
      .AddSingleton<IBackgroundJobLock>(jobLock)
      .AddSingleton<IWithdrawalPiecesConfig>(w.Config)
      .AddSingleton<ILateSettlementWatch>(watch)
      .AddSingleton(w.Svc)
      .AddSingleton(pacer)
      .BuildServiceProvider();
    var worker = new LateSettlementWatchWorker(services.GetRequiredService<IServiceScopeFactory>(), BackgroundJobTests.NoDelay(),
      services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<LateSettlementWatchWorker>>());
    return (worker, watch, jobLock, pacer);
  }

  [Fact]
  public async Task With_wallet_pieces_off_a_tick_does_nothing_at_all()
  {
    var (w, p, leg) = await Returned();
    // the gateway would now report it settled: a live tick would park the withdrawal
    w.Gateway.RefundStatuses[RefundOf(leg)] = new RefundStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = RefundOf(leg), GatewayStatus = "SETTLED", AcquirerReferenceNumber = null };
    var reads = 0;
    w.Gateway.RefundStatusAnswer = id => { reads++; return Task.FromResult<Result<RefundStatus>>(w.Gateway.RefundStatuses[id]); };
    w.Config.Enabled = false;
    var before = w.Now_(p.Id);
    var (worker, watch, _, _) = Build(w);

    (await worker.TickOnce(CancellationToken.None)).Should().BeTrue();

    watch.Lists.Should().Be(0, "the worker does not even list withdrawals");
    reads.Should().Be(0, "no Airwallex call");
    w.Now_(p.Id).Should().BeEquivalentTo(before, "no write of any kind");
  }

  [Fact]
  public async Task With_wallet_pieces_on_a_tick_finds_a_refund_that_settled_after_the_return()
  {
    var (w, p, leg) = await Returned();
    w.Gateway.RefundStatuses[RefundOf(leg)] = new RefundStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = RefundOf(leg), GatewayStatus = "SETTLED", AcquirerReferenceNumber = null };
    var (worker, watch, _, _) = Build(w);

    await worker.TickOnce(CancellationToken.None);

    watch.Lists.Should().Be(1);
    w.Now_(p.Id).ManualReason.Should().Be("late_settlement_after_return");
  }

  [Fact]
  public async Task A_tick_stops_calling_the_gateway_once_it_keeps_answering_429()
  {
    var pacing = new GatewayPacing { Spacing = TimeSpan.Zero, MaxRetries = 1, BaseBackoff = TimeSpan.Zero, StopWhenExhausted = true };
    var (w, p, _) = await Returned(x => x.Pacer = new GatewayCallPacer(pacing, (_, _) => Task.CompletedTask));
    var reads = 0;
    w.Gateway.RefundStatusAnswer = _ => { reads++; return Task.FromResult<Result<RefundStatus>>(new GatewayRateLimitedException("429")); };
    var (worker, _, _, pacer) = Build(w);

    await worker.TickOnce(CancellationToken.None);

    pacer.Exhausted.Should().BeTrue();
    reads.Should().Be(2, "one call + one retry, then the pacer fails every later read fast");
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Rejected, "a rate-limited read is inconclusive, never a verdict");
  }

  [Fact]
  public async Task Only_one_pod_runs_the_tick_at_a_time()
  {
    var (w, _, _) = await Returned();
    var (worker, watch, jobLock, _) = Build(w);
    jobLock.DbNow = jobLock.DbNow.AddHours(7);
    (await worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    // the second tick of the same instant is refused by the shared min-gap (the job just ran)
    (await worker.TickOnce(CancellationToken.None)).Should().BeFalse();
    watch.Lists.Should().Be(1);
  }
}
