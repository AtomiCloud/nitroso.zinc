using App.StartUp.Options;
using Microsoft.Extensions.Options;

namespace App.Modules.Common;

// Pure schedule maths for the background jobs, shared with the tests.
public static class BackgroundJitter
{
  // a uniformly random wait in [min, max] before the first tick after startup
  public static TimeSpan InitialDelay(Random random, TimeSpan min, TimeSpan max)
  {
    if (max <= min)
      return min < TimeSpan.Zero ? TimeSpan.Zero : min;
    return min + TimeSpan.FromTicks((long)(random.NextDouble() * (max - min).Ticks));
  }

  // the shortest gap between two runs of a job across the fleet: the
  // shortest jittered interval, so one pod's own schedule is never refused
  public static TimeSpan MinGap(TimeSpan interval, double fraction) =>
    TimeSpan.FromTicks((long)(interval.Ticks * (1d - Math.Clamp(fraction, 0d, 0.99d))));

  // the interval scaled by a uniformly random factor in [1 - p, 1 + p]
  public static TimeSpan NextInterval(Random random, TimeSpan interval, double fraction)
  {
    fraction = Math.Clamp(fraction, 0d, 0.99d);
    var factor = 1d + ((random.NextDouble() * 2d) - 1d) * fraction;
    return TimeSpan.FromTicks((long)(interval.Ticks * factor));
  }
}

// A recurring background job that
//   - waits a random InitialDelay after startup (a rollout's fresh pods do not
//     all fire at once), then runs every Interval +/- jitter
//   - runs each tick under a per-job advisory lock: a pod that cannot take it
//     skips the tick, so only ONE pod talks to the gateway at a time
//   - and, under that lock, only when the job's shared last start (database
//     clock) is at least Interval x (1 - jitter) ago: every pod keeps its own
//     timer, but the job runs about once per interval across the fleet, not
//     once per pod
//   - runs each tick in a fresh DI scope (DbContext, pacer) and never lets a
//     failure escape: it is logged and the next tick retries
public abstract class SingleRunnerJob(
  IServiceScopeFactory scopeFactory,
  IOptionsMonitor<BackgroundSyncOption> options,
  ILogger logger,
  Random? random = null
) : BackgroundService
{
  private readonly Random random = random ?? Random.Shared;

  // the fixed advisory-lock key of this job
  protected abstract string JobKey { get; }

  protected abstract TimeSpan Interval { get; }

  // one tick's work, already under the lock and inside its own scope
  protected abstract Task Run(IServiceProvider services, CancellationToken ct);

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    // yield so host startup never waits on the first tick
    await Task.Yield();
    try
    {
      var o = options.CurrentValue;
      var initial = BackgroundJitter.InitialDelay(
        this.random,
        TimeSpan.FromSeconds(o.InitialDelayMinSeconds),
        TimeSpan.FromSeconds(o.InitialDelayMaxSeconds)
      );
      logger.LogInformation("Background job '{Job}' first tick in {Delay}", this.JobKey, initial);
      await Task.Delay(initial, stoppingToken);
      while (!stoppingToken.IsCancellationRequested)
      {
        await this.TickOnce(stoppingToken);
        var next = BackgroundJitter.NextInterval(
          this.random,
          this.Interval,
          options.CurrentValue.IntervalJitterPercent / 100d
        );
        await Task.Delay(next, stoppingToken);
      }
    }
    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
    {
      // shutting down
    }
  }

  // One tick. true = this pod ran it; false = another pod holds the lock,
  // another pod ran the job less than MinGap ago, or the tick failed (logged).
  public async Task<bool> TickOnce(CancellationToken ct)
  {
    try
    {
      await using var scope = scopeFactory.CreateAsyncScope();
      var jobLock = scope.ServiceProvider.GetRequiredService<IBackgroundJobLock>();
      var held = await jobLock.TryAcquire(this.JobKey, ct);
      if (held is null)
      {
        logger.LogInformation(
          "Background job '{Job}' skipped this tick: another pod is running it",
          this.JobKey
        );
        return false;
      }
      await using (held)
      {
        var minGap = BackgroundJitter.MinGap(
          this.Interval,
          options.CurrentValue.IntervalJitterPercent / 100d
        );
        if (!await held.TryClaimRun(minGap, ct))
        {
          logger.LogInformation(
            "Background job '{Job}' skipped this tick: it already ran less than {MinGap} ago",
            this.JobKey,
            minGap
          );
          return false;
        }
        await this.Run(scope.ServiceProvider, ct);
      }
      return true;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Background job '{Job}' tick crashed; retrying next tick", this.JobKey);
      return false;
    }
  }
}
