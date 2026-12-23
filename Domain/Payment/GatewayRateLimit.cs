using System.Net;
using CSharp_Result;

namespace Domain.Payment;

// The gateway answered HTTP 429 (too_many_requests). A subclass of
// HttpRequestException with StatusCode 429, so every caller that already
// handles HttpRequestException (deposits, payouts, webhooks) behaves exactly
// as before; only the background jobs look for this type to back off.
public class GatewayRateLimitedException(string message, TimeSpan? retryAfter = null)
  : HttpRequestException(message, null, HttpStatusCode.TooManyRequests)
{
  // the gateway's Retry-After, when it sent one
  public TimeSpan? RetryAfter { get; } = retryAfter;
}

// The one shared 429 classification: the background jobs use it to back off
// and stop early; user-facing paths are not changed by it.
public static class GatewayRateLimit
{
  public static bool IsRateLimited(Exception? e) =>
    e is GatewayRateLimitedException
    || e is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests };

  public static TimeSpan? RetryAfterOf(Exception? e) =>
    e is GatewayRateLimitedException { RetryAfter: { } r } && r >= TimeSpan.Zero ? r : null;
}

// How the background jobs pace their gateway calls.
public record GatewayPacing
{
  // a fixed gap before every lookup after the first one of a run
  public TimeSpan Spacing { get; init; } = TimeSpan.FromMilliseconds(100);

  // retries of ONE call after a 429 (backoff 1 s, 2 s, 4 s by default)
  public int MaxRetries { get; init; } = 3;

  public TimeSpan BaseBackoff { get; init; } = TimeSpan.FromSeconds(1);

  // a Retry-After longer than this is not waited out: the run stops and the
  // next one picks the work up
  public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromSeconds(60);

  // once a call is still rate limited after its retries, fail every later
  // call of the run fast (true for the background jobs)
  public bool StopWhenExhausted { get; init; } = true;

  // no spacing, no retries, no fail-fast: every call goes straight to the
  // gateway as before pacing existed (the default when nothing is injected)
  public static readonly GatewayPacing None = new()
  {
    Spacing = TimeSpan.Zero,
    MaxRetries = 0,
    BaseBackoff = TimeSpan.Zero,
    StopWhenExhausted = false,
  };
}

// Paces the gateway calls of ONE background run (registered scoped; each
// worker tick gets its own scope, so its own pacer):
//   - a fixed spacing between sequential lookups
//   - on a 429, wait Retry-After when the gateway sent one, else exponential
//     backoff (1 s, 2 s, 4 s), at most MaxRetries times
//   - when the gateway is still rate limiting after that, the pacer is
//     EXHAUSTED: that call and every later call of this run fail fast with a
//     GatewayRateLimitedException without touching the gateway, so the job
//     stops early and leaves the remaining work for the next run
// Non-429 failures come back unchanged and are never retried here.
public class GatewayCallPacer(
  GatewayPacing pacing,
  Func<TimeSpan, CancellationToken, Task>? delay = null
)
{
  private readonly Func<TimeSpan, CancellationToken, Task> delay = delay ?? Task.Delay;
  private int calls;

  public GatewayPacing Pacing { get; } = pacing;

  // the gateway kept answering 429: this run must stop calling it
  public bool Exhausted { get; private set; }

  // gateway calls actually made (retries included)
  public int GatewayCalls { get; private set; }

  public async Task<Result<T>> Call<T>(Func<Task<Result<T>>> call, CancellationToken ct = default)
  {
    if (this.Exhausted)
      return Stopped();
    if (this.calls++ > 0 && this.Pacing.Spacing > TimeSpan.Zero)
      await this.delay(this.Pacing.Spacing, ct);

    for (var attempt = 0; ; attempt++)
    {
      ct.ThrowIfCancellationRequested();
      this.GatewayCalls++;
      var r = await call();
      if (r.IsSuccess())
        return r;
      var failure = r.FailureOrDefault();
      if (!GatewayRateLimit.IsRateLimited(failure))
        return r;
      if (attempt >= this.Pacing.MaxRetries)
      {
        this.Exhausted = this.Pacing.StopWhenExhausted;
        return failure;
      }

      var wait =
        GatewayRateLimit.RetryAfterOf(failure)
        ?? TimeSpan.FromTicks(this.Pacing.BaseBackoff.Ticks * (1L << attempt));
      // a retry is still a lookup: never sooner than the spacing (a
      // Retry-After of 0 or an expired date must not mean "immediately")
      if (wait < this.Pacing.Spacing)
        wait = this.Pacing.Spacing;
      if (wait > this.Pacing.MaxRetryAfter)
      {
        // honouring it would park the run for too long: stop, next run retries
        this.Exhausted = this.Pacing.StopWhenExhausted;
        return failure;
      }
      await this.delay(wait, ct);
    }
  }

  private static GatewayRateLimitedException Stopped() =>
    new("Gateway rate limit: this run stopped calling the gateway after repeated HTTP 429");
}

// Follow-up 3 (review of #162): ONLY the late-settlement watch meters its reconcile reads. The pacer is registered for every DI scope, so a request, a webhook
// and the automatic reconcile hold one too: they must read exactly as before (no spacing, no 429 retry, no early exhaustion). The watch worker opens a meter for
// the withdrawal it reconciles; a read made outside one is a plain call. Deferred = the last metered read was rate limited and the pacer gave up: that is NOT an
// inconclusive check (no strike, no state change), the work simply waits for a later tick.
public sealed class WatchMeter
{
  public bool Deferred { get; set; }
}

public static class WatchMetering
{
  private static readonly AsyncLocal<WatchMeter?> current = new();

  public static WatchMeter? Current => current.Value;

  public static IDisposable Begin()
  {
    var meter = new WatchMeter();
    current.Value = meter;
    return new End();
  }

  private sealed class End : IDisposable
  {
    public void Dispose() => current.Value = null;
  }
}
