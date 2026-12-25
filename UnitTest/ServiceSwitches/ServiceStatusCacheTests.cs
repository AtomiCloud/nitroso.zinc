using App.Modules.ServiceSwitches.Data;
using Domain.ServiceSwitch;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Common;

namespace UnitTest.ServiceSwitches;

// The public status read (GET Service/switches) keeps a 5 s per-pod cache: on a virtual clock, so "5 s" is
// exact and nothing sleeps. A failed read keeps the last known value; with nothing known the answer is OPEN.
public class ServiceStatusCacheTests
{
  private sealed class Source : IServiceStatusSource
  {
    public ServiceStatus Value { get; set; } = ServiceStatus.Open;
    public bool Fail { get; set; }
    public int Reads;
    public TaskCompletionSource? Hold { get; set; }

    public async Task<ServiceStatus> Read(CancellationToken ct)
    {
      Interlocked.Increment(ref Reads);
      if (Hold != null) await Hold.Task;
      return Fail ? throw new InvalidOperationException("database down") : Value;
    }
  }

  private static ServiceStatusCache Cache(Source source, ControllableTime clock) =>
    new(source, clock, NullLogger<ServiceStatusCache>.Instance);

  private static readonly ServiceStatus DepositsPaused = new(false, true);

  [Fact]
  public async Task It_reads_the_database_once_per_five_seconds_and_not_a_moment_sooner()
  {
    var clock = new ControllableTime();
    var source = new Source();
    var cache = Cache(source, clock);

    (await cache.Status()).Should().Be(ServiceStatus.Open);
    source.Value = DepositsPaused;
    clock.Advance(TimeSpan.FromMilliseconds(4999));
    (await cache.Status()).Should().Be(ServiceStatus.Open, "still inside the 5 s window");
    source.Reads.Should().Be(1);

    clock.Advance(TimeSpan.FromMilliseconds(1));
    (await cache.Status()).Should().Be(DepositsPaused, "the window is over: one new read");
    source.Reads.Should().Be(2);
    (await cache.Status()).Should().Be(DepositsPaused);
    source.Reads.Should().Be(2);
  }

  [Fact]
  public async Task A_failed_read_keeps_the_last_known_value_and_waits_a_period_before_trying_again()
  {
    var clock = new ControllableTime();
    var source = new Source { Value = DepositsPaused };
    var cache = Cache(source, clock);
    (await cache.Status()).Should().Be(DepositsPaused);

    source.Fail = true;
    clock.Advance(TimeSpan.FromSeconds(5));
    (await cache.Status()).Should().Be(DepositsPaused, "the database blip does not reopen or close anything");
    source.Reads.Should().Be(2);
    (await cache.Status()).Should().Be(DepositsPaused);
    source.Reads.Should().Be(2, "a down database is not hammered on every request");

    source.Fail = false;
    source.Value = ServiceStatus.Open;
    clock.Advance(TimeSpan.FromSeconds(5));
    (await cache.Status()).Should().Be(ServiceStatus.Open, "it recovers on the next period");
  }

  [Fact]
  public async Task With_nothing_known_a_failing_database_means_open()
  {
    var clock = new ControllableTime();
    var source = new Source { Fail = true, Value = DepositsPaused };
    var cache = Cache(source, clock);
    (await cache.Status()).Should().Be(ServiceStatus.Open);
    (await cache.Status()).Should().Be(ServiceStatus.Open);
    source.Reads.Should().Be(1);
  }

  [Fact]
  public async Task Invalidate_makes_the_very_next_read_go_to_the_database()
  {
    var clock = new ControllableTime();
    var source = new Source();
    var cache = Cache(source, clock);
    (await cache.Status()).Should().Be(ServiceStatus.Open);

    source.Value = DepositsPaused;
    cache.Invalidate();
    (await cache.Status()).Should().Be(DepositsPaused);
    source.Reads.Should().Be(2);
  }

  [Fact]
  public async Task Callers_arriving_together_share_one_read()
  {
    var clock = new ControllableTime();
    var source = new Source { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
    var cache = Cache(source, clock);

    var calls = Enumerable.Range(0, 8).Select(_ => Task.Run(cache.Status)).ToArray();
    await ControllableTime.Until(() => source.Reads >= 1);
    source.Hold.SetResult();
    var all = await Task.WhenAll(calls);
    all.Should().OnlyContain(s => s == ServiceStatus.Open);
    source.Reads.Should().Be(1);
  }
}
