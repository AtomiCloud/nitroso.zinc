using App.Modules.Common;
using App.Modules.Payments;
using App.Modules.Withdrawals;
using App.StartUp.Options;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Wallets;

namespace UnitTest.Payments;

// The Airwallex background jobs' scheduling: one runner per tick (advisory
// lock), a jittered first run and interval, and a tick that never escapes.
public class BackgroundJobTests
{
  internal sealed class Options(BackgroundSyncOption value) : IOptionsMonitor<BackgroundSyncOption>
  {
    public BackgroundSyncOption CurrentValue { get; } = value;

    public BackgroundSyncOption Get(string? name) => this.CurrentValue;

    public IDisposable? OnChange(Action<BackgroundSyncOption, string?> listener) => null;
  }

  internal static Options NoDelay() =>
    new(new BackgroundSyncOption { InitialDelayMinSeconds = 0, InitialDelayMaxSeconds = 0 });

  // in-memory stand-in for the advisory lock + the shared last-run table:
  // one holder per key, and a "database clock" the test moves by hand
  internal sealed class FakeLock : IBackgroundJobLock
  {
    private readonly HashSet<string> held = [];
    public Dictionary<string, DateTime> LastStarted { get; } = [];
    public DateTime DbNow = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);
    public List<string> Released { get; } = [];

    public Task<IBackgroundJobLease?> TryAcquire(string jobKey, CancellationToken ct = default)
    {
      lock (this.held)
        if (!this.held.Add(jobKey))
          return Task.FromResult<IBackgroundJobLease?>(null);
      return Task.FromResult<IBackgroundJobLease?>(new Handle(this, jobKey));
    }

    private sealed class Handle(FakeLock owner, string key) : IBackgroundJobLease
    {
      public Task<bool> TryClaimRun(TimeSpan minGap, CancellationToken ct = default)
      {
        lock (owner.held)
        {
          if (owner.LastStarted.TryGetValue(key, out var last) && last > owner.DbNow - minGap)
            return Task.FromResult(false);
          owner.LastStarted[key] = owner.DbNow;
          return Task.FromResult(true);
        }
      }

      public ValueTask DisposeAsync()
      {
        lock (owner.held)
          owner.held.Remove(key);
        owner.Released.Add(key);
        return ValueTask.CompletedTask;
      }
    }
  }

  internal sealed class TestJob(
    IServiceScopeFactory scopes,
    IOptionsMonitor<BackgroundSyncOption> options,
    string key = "test-job"
  ) : SingleRunnerJob(scopes, options, NullLogger.Instance)
  {
    public int Runs;
    public Func<Task>? Body;
    public TaskCompletionSource FirstRun { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override string JobKey => key;

    protected override TimeSpan Interval => TimeSpan.FromHours(1);

    protected override async Task Run(IServiceProvider services, CancellationToken ct)
    {
      Interlocked.Increment(ref this.Runs);
      this.FirstRun.TrySetResult();
      if (this.Body is not null)
        await this.Body();
    }
  }

  private static IServiceScopeFactory Scopes(IBackgroundJobLock jobLock) =>
    new ServiceCollection()
      .AddSingleton(jobLock)
      .BuildServiceProvider()
      .GetRequiredService<IServiceScopeFactory>();

  // ---- jitter ----

  [Fact]
  public void The_first_run_waits_between_the_configured_bounds()
  {
    var random = new Random(42);
    var min = TimeSpan.FromMinutes(2);
    var max = TimeSpan.FromMinutes(10);
    var samples = Enumerable.Range(0, 2000).Select(_ => BackgroundJitter.InitialDelay(random, min, max)).ToArray();

    samples.Should().OnlyContain(d => d >= min && d <= max);
    samples.Min().Should().BeLessThan(TimeSpan.FromMinutes(3), "spread over the whole range");
    samples.Max().Should().BeGreaterThan(TimeSpan.FromMinutes(9));
  }

  [Fact]
  public void Zero_initial_delay_is_zero()
  {
    BackgroundJitter.InitialDelay(new Random(1), TimeSpan.Zero, TimeSpan.Zero).Should().Be(TimeSpan.Zero);
  }

  [Fact]
  public void Every_interval_is_jittered_by_at_most_ten_percent()
  {
    var random = new Random(7);
    var hour = TimeSpan.FromHours(1);
    var samples = Enumerable.Range(0, 2000).Select(_ => BackgroundJitter.NextInterval(random, hour, 0.10)).ToArray();

    samples.Should().OnlyContain(d => d >= TimeSpan.FromMinutes(54) && d <= TimeSpan.FromMinutes(66));
    samples.Min().Should().BeLessThan(TimeSpan.FromMinutes(55));
    samples.Max().Should().BeGreaterThan(TimeSpan.FromMinutes(65));
    BackgroundJitter.NextInterval(random, hour, 0).Should().Be(hour);
  }

  [Fact]
  public void Default_options_are_a_2_to_10_minute_start_and_ten_percent()
  {
    var o = new BackgroundSyncOption();
    o.InitialDelayMinSeconds.Should().Be(120);
    o.InitialDelayMaxSeconds.Should().Be(600);
    o.IntervalJitterPercent.Should().Be(10);
    var p = o.ToPacing();
    p.Spacing.Should().Be(TimeSpan.FromMilliseconds(100));
    p.MaxRetries.Should().Be(3);
    p.BaseBackoff.Should().Be(TimeSpan.FromSeconds(1));
  }

  [Fact]
  public void Each_job_has_its_own_fixed_lock_key()
  {
    GatewayFeeSyncWorker.LockKey.Should().NotBe(RefundArnBackfillWorker.LockKey);
  }

  // ---- single runner ----

  [Fact]
  public async Task A_second_runner_skips_the_tick_while_the_first_holds_the_lock()
  {
    var jobLock = new FakeLock();
    var gate = new TaskCompletionSource();
    var podA = new TestJob(Scopes(jobLock), NoDelay()) { Body = () => gate.Task };
    var podB = new TestJob(Scopes(jobLock), NoDelay());

    var running = podA.TickOnce(CancellationToken.None);
    await podA.FirstRun.Task.WaitAsync(TimeSpan.FromSeconds(5));

    (await podB.TickOnce(CancellationToken.None)).Should().BeFalse();
    podB.Runs.Should().Be(0, "the second pod never touches the gateway");

    gate.SetResult();
    (await running).Should().BeTrue();
    jobLock.Released.Should().Equal("test-job");
  }

  [Fact]
  public async Task Right_after_one_pods_run_another_pods_tick_is_skipped_until_the_interval_passed()
  {
    var jobLock = new FakeLock();
    var podA = new TestJob(Scopes(jobLock), NoDelay());
    var podB = new TestJob(Scopes(jobLock), NoDelay());

    (await podA.TickOnce(CancellationToken.None)).Should().BeTrue();
    jobLock.DbNow += TimeSpan.FromMinutes(1);
    (await podB.TickOnce(CancellationToken.None)).Should().BeFalse("pod A ran a minute ago");

    // min gap = 1 h x (1 - 10%) = 54 min, on the database clock
    jobLock.DbNow += TimeSpan.FromMinutes(52);
    (await podB.TickOnce(CancellationToken.None)).Should().BeFalse("53 min < 54 min");
    jobLock.DbNow += TimeSpan.FromMinutes(1);
    (await podB.TickOnce(CancellationToken.None)).Should().BeTrue("54 min have passed");
    (await podA.TickOnce(CancellationToken.None)).Should().BeFalse("pod B just ran");

    podA.Runs.Should().Be(1);
    podB.Runs.Should().Be(1);
    jobLock.Released.Should().HaveCount(5, "every tick released the lock, skipped or not");
  }

  [Fact]
  public void The_minimum_gap_is_the_shortest_jittered_interval()
  {
    BackgroundJitter.MinGap(TimeSpan.FromHours(1), 0.10).Should().Be(TimeSpan.FromMinutes(54));
    BackgroundJitter.MinGap(TimeSpan.FromHours(1), 0).Should().Be(TimeSpan.FromHours(1));
  }

  [Fact]
  public async Task A_crashing_tick_is_contained_and_still_releases_the_lock()
  {
    var jobLock = new FakeLock();
    var job = new TestJob(Scopes(jobLock), NoDelay()) { Body = () => throw new InvalidOperationException("boom") };

    (await job.TickOnce(CancellationToken.None)).Should().BeFalse();
    jobLock.Released.Should().Equal("test-job");
    // the crashed run still counts as the hour's run; the lock is free
    (await new TestJob(Scopes(jobLock), NoDelay()).TickOnce(CancellationToken.None)).Should().BeFalse();
    jobLock.DbNow += TimeSpan.FromHours(1);
    (await new TestJob(Scopes(jobLock), NoDelay()).TickOnce(CancellationToken.None)).Should().BeTrue();
  }

  [Fact]
  public async Task With_zero_initial_delay_the_first_tick_runs_right_after_start()
  {
    var job = new TestJob(Scopes(new FakeLock()), NoDelay());

    await job.StartAsync(CancellationToken.None);
    await job.FirstRun.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await job.StopAsync(CancellationToken.None);

    job.Runs.Should().Be(1, "the next tick is an hour away");
  }

  [Fact]
  public async Task With_an_initial_delay_nothing_runs_at_start()
  {
    var job = new TestJob(
      Scopes(new FakeLock()),
      new Options(new BackgroundSyncOption { InitialDelayMinSeconds = 120, InitialDelayMaxSeconds = 600 })
    );

    await job.StartAsync(CancellationToken.None);
    await Task.Delay(200);
    await job.StopAsync(CancellationToken.None);

    job.Runs.Should().Be(0);
  }
}

// The real advisory lock on a throwaway PostgreSQL (opt-in:
// ZINC_TEST_POSTGRES_BIN): two "pods" (separate contexts and DI containers)
// contend for the same job.
public class BackgroundJobLockPostgresTests(WalletPiecesLivePostgres postgres)
  : IClassFixture<WalletPiecesLivePostgres>
{
  private IServiceScopeFactory Pod() =>
    new ServiceCollection()
      .AddLogging()
      .AddScoped(_ => postgres.Context())
      .AddScoped<IBackgroundJobLock, PostgresBackgroundJobLock>()
      .BuildServiceProvider()
      .GetRequiredService<IServiceScopeFactory>();

  [LocalPostgresFact]
  public async Task Only_one_pod_runs_a_tick_and_the_lock_is_free_after_it()
  {
    var gate = new TaskCompletionSource();
    var podA = new BackgroundJobTests.TestJob(Pod(), BackgroundJobTests.NoDelay(), "pg-contention")
    {
      Body = () => gate.Task,
    };
    var podB = new BackgroundJobTests.TestJob(Pod(), BackgroundJobTests.NoDelay(), "pg-contention");

    var running = podA.TickOnce(CancellationToken.None);
    await podA.FirstRun.Task.WaitAsync(TimeSpan.FromSeconds(10));

    (await podB.TickOnce(CancellationToken.None)).Should().BeFalse();
    podB.Runs.Should().Be(0);

    gate.SetResult();
    (await running).Should().BeTrue();
    (await podB.TickOnce(CancellationToken.None)).Should().BeFalse("pod A's run started moments ago");
    podB.Runs.Should().Be(0);

    // once the shared last start is an interval old, pod B runs
    await using (var db = postgres.Context())
      await db.Database.ExecuteSqlRawAsync(
        "UPDATE \"BackgroundJobRuns\" SET \"LastStartedAt\" = now() - interval '61 minutes' WHERE \"JobKey\" = 'pg-contention'"
      );
    (await podB.TickOnce(CancellationToken.None)).Should().BeTrue();
    podB.Runs.Should().Be(1);
  }

  [LocalPostgresFact]
  public async Task The_last_run_claim_uses_the_database_clock_and_the_min_gap()
  {
    await using var scope = Pod().CreateAsyncScope();
    var jobLock = scope.ServiceProvider.GetRequiredService<IBackgroundJobLock>();
    await using var db = postgres.Context();

    await using (var lease = await jobLock.TryAcquire("pg-claim"))
    {
      (await lease!.TryClaimRun(TimeSpan.FromMinutes(54))).Should().BeTrue("never ran");
      (await lease.TryClaimRun(TimeSpan.FromMinutes(54))).Should().BeFalse("just ran");
    }
    var first = await db.BackgroundJobRuns.AsNoTracking().SingleAsync(x => x.JobKey == "pg-claim");
    var dbNow = (await db.Database.SqlQuery<DateTime>($"SELECT now() AS \"Value\"").ToListAsync()).Single();
    first.LastStartedAt.Should().BeCloseTo(dbNow, TimeSpan.FromMinutes(1));

    // 53 minutes ago: still too recent for a 54 minute gap
    await db.Database.ExecuteSqlRawAsync(
      "UPDATE \"BackgroundJobRuns\" SET \"LastStartedAt\" = now() - interval '53 minutes' WHERE \"JobKey\" = 'pg-claim'"
    );
    await using (var lease = await jobLock.TryAcquire("pg-claim"))
      (await lease!.TryClaimRun(TimeSpan.FromMinutes(54))).Should().BeFalse();

    // 55 minutes ago: claimable, and the claim moves the stamp to now()
    await db.Database.ExecuteSqlRawAsync(
      "UPDATE \"BackgroundJobRuns\" SET \"LastStartedAt\" = now() - interval '55 minutes' WHERE \"JobKey\" = 'pg-claim'"
    );
    await using (var lease = await jobLock.TryAcquire("pg-claim"))
      (await lease!.TryClaimRun(TimeSpan.FromMinutes(54))).Should().BeTrue();
    var claimed = await db.BackgroundJobRuns.AsNoTracking().SingleAsync(x => x.JobKey == "pg-claim");
    claimed.LastStartedAt.Should().BeAfter(dbNow.AddMinutes(-1));

    // other jobs keep their own row
    await using (var lease = await jobLock.TryAcquire("pg-claim-other"))
      (await lease!.TryClaimRun(TimeSpan.FromMinutes(54))).Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task Different_jobs_do_not_block_each_other()
  {
    await using var scope = Pod().CreateAsyncScope();
    var jobLock = scope.ServiceProvider.GetRequiredService<IBackgroundJobLock>();
    await using var fees = await jobLock.TryAcquire(GatewayFeeSyncWorker.LockKey);
    await using var arns = await jobLock.TryAcquire(RefundArnBackfillWorker.LockKey);

    fees.Should().NotBeNull();
    arns.Should().NotBeNull();
    (await jobLock.TryAcquire(GatewayFeeSyncWorker.LockKey)).Should().BeNull("same job, already held");
  }

  [LocalPostgresFact]
  public async Task A_crashing_tick_releases_the_lock_on_its_own_session()
  {
    var crash = new BackgroundJobTests.TestJob(Pod(), BackgroundJobTests.NoDelay(), "pg-crash")
    {
      Body = () => throw new InvalidOperationException("boom"),
    };
    (await crash.TickOnce(CancellationToken.None)).Should().BeFalse();
    crash.Runs.Should().Be(1, "it did get to run, then crashed");

    await using var scope = Pod().CreateAsyncScope();
    var again = await scope.ServiceProvider.GetRequiredService<IBackgroundJobLock>().TryAcquire("pg-crash");
    again.Should().NotBeNull("the crashed tick's lock was released");
    await again!.DisposeAsync();
  }

  [LocalPostgresFact]
  public async Task The_lock_is_held_on_its_own_session_not_the_jobs_context()
  {
    await using var scope = Pod().CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<App.StartUp.Database.MainDbContext>();
    var jobLock = scope.ServiceProvider.GetRequiredService<IBackgroundJobLock>();
    await using var held = await jobLock.TryAcquire("pg-session");
    held.Should().NotBeNull();

    // the job's own context is a different backend: from there the lock is
    // seen held by someone else, and the context holds no advisory locks
    var mine = await db
      .Database.SqlQuery<int>(
        $"SELECT COUNT(*)::int AS \"Value\" FROM pg_locks WHERE locktype = 'advisory' AND pid = pg_backend_pid()"
      )
      .ToListAsync();
    mine.Single().Should().Be(0);
    var anyone = await db
      .Database.SqlQuery<int>($"SELECT COUNT(*)::int AS \"Value\" FROM pg_locks WHERE locktype = 'advisory'")
      .ToListAsync();
    anyone.Single().Should().BeGreaterThan(0);
  }
}
