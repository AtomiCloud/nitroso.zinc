using CSharp_Result;
using Domain.Payment;
using Microsoft.Extensions.Caching.Memory;

namespace App.Modules.Payments.Airwallex;

// IPaymentSyncSource over the Airwallex API, GET only: the intent, its payment
// attempts and its refunds (by payment_intent_id).
//
//   - every call has a 5 s timeout; gateway calls are gated to 4 at a time
//     process-wide
//   - a wallet's facts are cached for 60 s (fresh=true bypasses the read)
//   - never throws: when an intent cannot be read (timeout, error, unknown
//     intent) the LAST KNOWN facts come back flagged Verified=false, or the
//     intent is omitted when nothing was ever read for it
public class AirwallexPaymentSyncSource(
  AirWallexClient client,
  IMemoryCache cache,
  ILogger<AirwallexPaymentSyncSource> logger,
  TimeSpan? callTimeout = null
) : IPaymentSyncSource
{
  public static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(5);
  public static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan LastKnownFor = TimeSpan.FromHours(24);

  private static readonly SemaphoreSlim Gate = new(4);

  private TimeSpan Timeout => callTimeout ?? DefaultCallTimeout;

  private static string FreshKey(Guid walletId) => $"payment-sync:fresh:{walletId}";

  private static string LastKey(Guid walletId) => $"payment-sync:last:{walletId}";

  public async Task<IReadOnlyDictionary<string, GatewayIntentFact>> Fetch(
    Guid walletId,
    IReadOnlyCollection<string> intentIds,
    bool fresh,
    CancellationToken ct = default
  )
  {
    var recent = cache.Get<Dictionary<string, GatewayIntentFact>>(FreshKey(walletId)) ?? [];
    var last = cache.Get<Dictionary<string, GatewayIntentFact>>(LastKey(walletId)) ?? [];

    var result = new Dictionary<string, GatewayIntentFact>(StringComparer.Ordinal);
    var toRead = new List<string>();
    foreach (var id in intentIds.Distinct(StringComparer.Ordinal))
      if (!fresh && recent.TryGetValue(id, out var cached))
        result[id] = cached;
      else
        toRead.Add(id);

    var reads = await Task.WhenAll(toRead.Select(id => this.Read(id, ct)));
    var newRecent = new Dictionary<string, GatewayIntentFact>(recent, StringComparer.Ordinal);
    var newLast = new Dictionary<string, GatewayIntentFact>(last, StringComparer.Ordinal);
    for (var i = 0; i < toRead.Count; i++)
    {
      var id = toRead[i];
      var read = reads[i];
      if (read is not null)
      {
        result[id] = read;
        newRecent[id] = read;
        newLast[id] = read;
      }
      else if (last.TryGetValue(id, out var known))
      {
        // never claim a stale read is verified
        result[id] = known with { Verified = false };
      }
    }

    cache.Set(FreshKey(walletId), newRecent, FreshFor);
    cache.Set(LastKey(walletId), newLast, LastKnownFor);
    return result;
  }

  // null = could not be read (timeout / error / unknown intent)
  private async Task<GatewayIntentFact?> Read(string intentId, CancellationToken ct)
  {
    await Gate.WaitAsync(ct);
    try
    {
      var intent = await this.Call(t => client.GetPaymentIntent(intentId, t), ct);
      if (intent is null)
        return null;
      var attempts = await this.Call(
        t => client.ListPaymentAttemptsByPaymentIntent(intentId, t),
        ct
      );
      if (attempts is null)
        return null;
      var refunds = await this.Call(t => client.ListRefundsByPaymentIntent(intentId, t), ct);
      if (refunds is null)
        return null;

      return new GatewayIntentFact
      {
        IntentId = intentId,
        Status = intent.Status ?? string.Empty,
        CapturedAmount = intent.CapturedAmount,
        Attempts = attempts
          .Select(a => new GatewayAttemptFact
          {
            Status = a.Status ?? string.Empty,
            PaymentMethodType = a.PaymentMethod?.Type,
          })
          .ToArray(),
        Refunds = refunds
          .Select(r => new GatewayRefundFact { Amount = r.Amount, Status = r.Status })
          .ToArray(),
        Verified = true,
      };
    }
    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      logger.LogWarning(e, "Payment sync could not read intent '{IntentId}'", intentId);
      return null;
    }
    finally
    {
      Gate.Release();
    }
  }

  // one gateway call under the per-call timeout; null on timeout / failure
  private async Task<T?> Call<T>(Func<CancellationToken, Task<Result<T>>> call, CancellationToken ct)
    where T : class
  {
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    cts.CancelAfter(this.Timeout);
    try
    {
      // WaitAsync is the backstop for the token fetch, which is not cancellable
      var r = await call(cts.Token).WaitAsync(this.Timeout, ct);
      if (!r.IsSuccess())
      {
        logger.LogWarning("Payment sync gateway call failed: {Error}", r.FailureOrDefault()?.Message);
        return null;
      }
      return r.Get();
    }
    catch (Exception e) when (e is TimeoutException or OperationCanceledException)
    {
      if (ct.IsCancellationRequested)
        throw;
      logger.LogWarning("Payment sync gateway call timed out after {Timeout}", this.Timeout);
      return null;
    }
  }
}
