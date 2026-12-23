namespace UnitTest.Common;

// A TimeProvider on a VIRTUAL clock: time only moves when a test calls Advance, and a timer (CancellationTokenSource(delay, provider),
// Task.WaitAsync(timeout, provider), Task.Delay(delay, provider)) fires only then. A test that checks "gives up after N seconds" therefore
// never sleeps, never races a real timer on a busy runner and never depends on a threshold: arm, Advance(N - 1) = still waiting,
// Advance(1) = cut off. (Hand-rolled TimeProvider fakes without CreateTimer fall back to REAL timers; this one does not.)
public sealed class ControllableTime : TimeProvider
{
  private readonly object gate = new();
  private readonly List<VirtualTimer> timers = [];
  private readonly DateTimeOffset start;
  private long elapsedTicks;

  public ControllableTime(DateTimeOffset? start = null) => this.start = start ?? new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);

  public override DateTimeOffset GetUtcNow() => start + TimeSpan.FromTicks(Volatile.Read(ref elapsedTicks));
  public override long TimestampFrequency => TimeSpan.TicksPerSecond;
  public override long GetTimestamp() => Volatile.Read(ref elapsedTicks);
  public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

  // timers armed and not yet fired or disposed: a test waits for this before Advance, so "the code under test started its clock" is observed, not guessed
  public int ArmedTimers
  {
    get { lock (gate) return timers.Count(t => t.Armed); }
  }

  public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
  {
    var timer = new VirtualTimer(this, callback, state);
    timer.Change(dueTime, period);
    return timer;
  }

  // moves the clock forward and fires every timer that falls due on the way, earliest first (a periodic one repeatedly)
  public void Advance(TimeSpan by)
  {
    var target = Volatile.Read(ref elapsedTicks) + by.Ticks;
    while (true)
    {
      VirtualTimer? next;
      lock (gate) next = timers.Where(t => t.Armed && t.DueTicks <= target).OrderBy(t => t.DueTicks).FirstOrDefault();
      if (next == null) break;
      Volatile.Write(ref elapsedTicks, Math.Max(Volatile.Read(ref elapsedTicks), next.DueTicks));
      next.Fire();
    }
    Volatile.Write(ref elapsedTicks, target);
  }

  // waits (by yielding, not sleeping) until a condition holds; the real-time bound only stops a broken test from hanging forever
  public static async Task Until(Func<bool> condition)
  {
    var watchdog = global::System.Diagnostics.Stopwatch.StartNew();
    // the loop itself stops at the watchdog (it never keeps spinning on a pool thread after the test has failed)
    await Task.Run(async () =>
    {
      while (!condition())
      {
        if (watchdog.Elapsed > TimeSpan.FromMinutes(1)) throw new TimeoutException("the condition never became true");
        await Task.Yield();
      }
    });
  }

  private sealed class VirtualTimer(ControllableTime owner, TimerCallback callback, object? state) : ITimer
  {
    private TimeSpan period = Timeout.InfiniteTimeSpan;
    public bool Armed { get; private set; }
    public long DueTicks { get; private set; }

    public bool Change(TimeSpan dueTime, TimeSpan newPeriod)
    {
      lock (owner.gate)
      {
        if (!owner.timers.Contains(this)) owner.timers.Add(this);
        period = newPeriod;
        Armed = dueTime != Timeout.InfiniteTimeSpan;
        DueTicks = Volatile.Read(ref owner.elapsedTicks) + (Armed ? dueTime.Ticks : 0);
      }
      return true;
    }

    public void Fire()
    {
      lock (owner.gate)
      {
        if (period == Timeout.InfiniteTimeSpan || period == TimeSpan.Zero) Armed = false;
        else DueTicks += period.Ticks;
      }
      callback(state);
    }

    public void Dispose()
    {
      lock (owner.gate)
      {
        Armed = false;
        owner.timers.Remove(this);
      }
    }

    public ValueTask DisposeAsync()
    {
      Dispose();
      return ValueTask.CompletedTask;
    }
  }
}

// A TimeProvider whose Nth CreateTimer call throws (the others are real timers): proves code that takes a permit and THEN builds its deadline
// gives the permit back when the build fails.
public sealed class FailingTimers(int failOn) : TimeProvider
{
  private int created;

  public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
  {
    if (Interlocked.Increment(ref this.created) == failOn) throw new InvalidOperationException("no timer for you");
    return base.CreateTimer(callback, state, dueTime, period);
  }
}
