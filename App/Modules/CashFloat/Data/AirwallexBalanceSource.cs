using System.Collections.Concurrent;
using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.CashFloat;

namespace App.Modules.CashFloat.Data;

// The Airwallex wallet balances, cached 60 s process-wide so refreshing the page never hammers the
// gateway (it has a ~14 calls/s limit). A failure is cached just as long and answered as Unavailable:
// the float itself never depends on the gateway.
public class AirwallexBalanceSource(
  AirWallexClient client, TimeProvider clock, ILogger<AirwallexBalanceSource> logger, TimeSpan? callTimeout = null
) : IAirwallexBalanceSource
{
  public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);
  // a hanging gateway must degrade to "unavailable" quickly (the page and the static gate wait on this call)
  public static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(5);
  private readonly TimeSpan timeout = callTimeout ?? DefaultCallTimeout;

  private static readonly ConcurrentDictionary<string, (DateTimeOffset At, AirwallexFloat Value)> Cache = new();
  private static readonly SemaphoreSlim Gate = new(1, 1);
  private const string Key = "balances";

  public static void ResetCache() => Cache.Clear();

  public async Task<AirwallexFloat> Current(CancellationToken ct = default)
  {
    if (Fresh(out var hit)) return hit;
    await Gate.WaitAsync(ct);
    try
    {
      if (Fresh(out hit)) return hit;
      var value = await Fetch();
      Cache[Key] = (clock.GetUtcNow(), value);
      return value;
    }
    finally
    {
      Gate.Release();
    }
  }

  private bool Fresh(out AirwallexFloat value)
  {
    if (Cache.TryGetValue(Key, out var e) && clock.GetUtcNow() - e.At < Ttl)
    {
      value = e.Value;
      return true;
    }
    value = null!;
    return false;
  }

  private async Task<AirwallexFloat> Fetch()
  {
    try
    {
      var call = client.GetCurrentBalances();
      _ = call.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
      // the client call takes no token: stop waiting after the timeout (the late answer is dropped, errors observed)
      var r = await call.WaitAsync(this.timeout, clock).ConfigureAwait(false);
      if (r.IsFailure())
      {
        logger.LogWarning("Airwallex balances unavailable: {Reason}", r.FailureOrDefault()?.Message);
        return Unavailable();
      }
      return new AirwallexFloat
      {
        Available = true, AsOf = clock.GetUtcNow().UtcDateTime,
        Balances = r.Get().Select(b => new AirwallexBalance
        {
          Currency = b.Currency, Available = b.AvailableAmount, Pending = b.PendingAmount, Total = b.TotalAmount,
        }).OrderBy(b => b.Currency, StringComparer.Ordinal).ToArray(),
      };
    }
    catch (TimeoutException)
    {
      logger.LogWarning("Airwallex balances unavailable: no answer within {Seconds} s", this.timeout.TotalSeconds);
      return Unavailable();
    }
    catch (Exception e)
    {
      logger.LogWarning(e, "Airwallex balances unavailable");
      return Unavailable();
    }
  }

  private static AirwallexFloat Unavailable() => new() { Available = false, Balances = [] };
}
