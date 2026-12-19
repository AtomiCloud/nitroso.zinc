using Domain.Withdrawal;

namespace App.Modules.Common;

// The Airwallex calls of ONE automatic-reconcile look (or one admin payment sync), metered against the
// shared IGatewayCallBudget. Begin() makes it current for the async flow below it; every Airwallex HTTP
// call made in that flow (AirwallexCallMeterHandler) first takes a token, and a 429 pauses the whole
// worker. Calls made outside a meter (webhooks, approves, admin pages) are never metered.
public sealed class GatewayCallMeter(IGatewayCallBudget budget, int perMinute, TimeSpan maxPause)
{
  private static readonly AsyncLocal<GatewayCallMeter?> Ambient = new();

  public static GatewayCallMeter? Current => Ambient.Value;

  private int calls;

  public int Calls => Volatile.Read(ref this.calls);

  // a call was not made: no token left, or the worker is paused
  public bool Refused { get; private set; }

  // Airwallex answered 429 (the worker is now paused)
  public bool RateLimited { get; private set; }

  public static IDisposable Begin(GatewayCallMeter meter)
  {
    var previous = Ambient.Value;
    Ambient.Value = meter;
    return new Restore(previous);
  }

  // before an Airwallex call: false = do not make it
  public async Task<bool> TryCall(CancellationToken ct = default)
  {
    if (this.Refused || this.RateLimited) return false;
    if (!await budget.TryTake(perMinute, ct))
    {
      this.Refused = true;
      return false;
    }
    Interlocked.Increment(ref this.calls);
    return true;
  }

  // after Airwallex answered 429: pause everyone for Retry-After (default 60 s), at most maxPause
  public async Task RateLimitedFor(TimeSpan? retryAfter, CancellationToken ct = default)
  {
    this.RateLimited = true;
    var wait = retryAfter ?? TimeSpan.FromSeconds(60);
    if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);
    if (wait > maxPause) wait = maxPause;
    await budget.Pause(wait, ct);
  }

  private sealed class Restore(GatewayCallMeter? previous) : IDisposable
  {
    public void Dispose() => Ambient.Value = previous;
  }
}

// thrown INSTEAD of making an Airwallex call the budget does not allow: every caller already treats a
// transport failure as an inconclusive answer (no state change), so this one is too
public class GatewayBudgetExhaustedException(string message) : HttpRequestException(message);
