using System.Collections.Concurrent;
using CSharp_Result;
using Domain.Payment;
using Microsoft.Extensions.Caching.Memory;

namespace App.Modules.Payments.Airwallex;

// IPaymentSyncSource over the Airwallex API, GET only: the intent, its payment
// attempts and its refunds (by payment_intent_id).
//
//   - every gateway call (token fetch included) runs under a 5 s timeout, and
//     inside a process-wide gate of 4 concurrent calls
//   - an intent's facts are cached for 60 s ABSOLUTE (never extended by later
//     reads); fresh=true bypasses the cache. Only a Verified read is ever
//     served from it
//   - one fetch per wallet at a time, so concurrent callers for the same
//     wallet cannot interleave their cache updates
//   - never throws (cancellation aside): when an intent cannot be read
//     (timeout, error, unknown intent) the LAST KNOWN facts come back flagged
//     Verified=false (and are stored that way, so a failed refresh can never
//     leave a Verified=true entry behind), or the intent is omitted when
//     nothing was ever read for it
//   - logs carry the HTTP status and Airwallex request id only, never a
//     provider response body
public class AirwallexPaymentSyncSource(
  AirWallexClient client,
  IMemoryCache cache,
  ILogger<AirwallexPaymentSyncSource> logger,
  TimeSpan? callTimeout = null,
  TimeProvider? clock = null
) : IPaymentSyncSource
{
  public static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(5);
  public static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan LastKnownFor = TimeSpan.FromHours(24);

  private static readonly SemaphoreSlim Gate = new(4);

  // permits not held by a call (a stalled call holds its permit until it REALLY ends): lets a test observe that instead of sleeping
  public const int MaxInFlight = 4;
  public static int FreeGateSlots => Gate.CurrentCount;
  private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> WalletLocks = new();

  private TimeSpan Timeout => callTimeout ?? DefaultCallTimeout;

  // the call deadline runs on this clock (tests pass a virtual one: no real timer, no sleeping)
  private TimeProvider Time => clock ?? TimeProvider.System;

  private static string FreshKey(string intentId) => $"payment-sync:fresh:{intentId}";

  private static string LastKey(string intentId) => $"payment-sync:last:{intentId}";

  private static MemoryCacheEntryOptions Absolute(TimeSpan ttl) =>
    new() { AbsoluteExpirationRelativeToNow = ttl };

  public async Task<IReadOnlyDictionary<string, GatewayIntentFact>> Fetch(
    Guid walletId,
    IReadOnlyCollection<string> intentIds,
    bool fresh,
    CancellationToken ct = default
  ) => (await this.FetchWithMisses(walletId, intentIds, fresh, ct)).Facts;

  // Fetch, plus the intents whose GET answered 404 (the gateway does not know
  // them). The facts, caching and fallbacks are exactly Fetch's: a 404 is
  // still a failed read for them.
  public async Task<GatewayFetch> FetchWithMisses(
    Guid walletId,
    IReadOnlyCollection<string> intentIds,
    bool fresh,
    CancellationToken ct = default
  )
  {
    var walletLock = WalletLocks.GetOrAdd(walletId, _ => new SemaphoreSlim(1, 1));
    await walletLock.WaitAsync(ct);
    try
    {
      var result = new Dictionary<string, GatewayIntentFact>(StringComparer.Ordinal);
      var notFound = new HashSet<string>(StringComparer.Ordinal);
      var toRead = new List<string>();
      foreach (var id in intentIds.Distinct(StringComparer.Ordinal))
        if (
          !fresh
          && cache.TryGetValue(FreshKey(id), out GatewayIntentFact? cached)
          && cached is { Verified: true }
        )
          result[id] = cached;
        else
          toRead.Add(id);

      var reads = await Task.WhenAll(
        toRead.Select(async id =>
        {
          var (read, missing) = await this.Read(id, ct);
          // evict the moment a refresh fails, so a sibling that is cancelled
          // or throws cannot leave a Verified=true entry behind
          if (read is null)
            cache.Remove(FreshKey(id));
          return (Read: read, Missing: missing);
        })
      );
      for (var i = 0; i < toRead.Count; i++)
      {
        var id = toRead[i];
        var (read, missing) = reads[i];
        if (missing)
          notFound.Add(id);
        if (read is not null)
        {
          result[id] = read;
          cache.Set(FreshKey(id), read, Absolute(FreshFor));
          cache.Set(LastKey(id), read, Absolute(LastKnownFor));
        }
        else
        {
          // the refresh failed: nothing verified may remain cached
          cache.Remove(FreshKey(id));
          if (cache.TryGetValue(LastKey(id), out GatewayIntentFact? known) && known is not null)
          {
            // never claim a stale read is verified, and store it as such
            var unverified = known with { Verified = false };
            result[id] = unverified;
            cache.Set(LastKey(id), unverified, Absolute(LastKnownFor));
          }
        }
      }

      return new GatewayFetch { Facts = result, NotFound = notFound };
    }
    finally
    {
      walletLock.Release();
    }
  }

  // Fact null = could not be read (timeout / error / unknown intent);
  // NotFound = the intent GET answered 404 (the gateway does not know it)
  private async Task<(GatewayIntentFact? Fact, bool NotFound)> Read(
    string intentId,
    CancellationToken ct
  )
  {
    try
    {
      var (intentOk, intent) = await this.Call(
        intentId,
        t => client.GetPaymentIntent(intentId, t),
        ct
      );
      if (!intentOk)
        return (null, false);
      if (intent is null)
        return (null, true);
      var (_, attempts) = await this.Call(
        intentId,
        t => client.ListPaymentAttemptsByPaymentIntent(intentId, t),
        ct
      );
      if (attempts is null)
        return (null, false);
      var (_, refunds) = await this.Call(
        intentId,
        t => client.ListRefundsByPaymentIntent(intentId, t),
        ct
      );
      if (refunds is null)
        return (null, false);

      return (new GatewayIntentFact
      {
        IntentId = intentId,
        Status = intent.Status ?? string.Empty,
        CapturedAmount = intent.CapturedAmount,
        Attempts = attempts
          .Select(a => new GatewayAttemptFact
          {
            Status = a.Status ?? string.Empty,
            PaymentMethodType = a.PaymentMethod?.Type,
            CapturedAmount = a.CapturedAmount,
            CardBrand = a.PaymentMethod?.Card?.Brand,
            CardLast4 = a.PaymentMethod?.Card?.Last4,
            CardFingerprint = a.PaymentMethod?.Card?.Fingerprint,
          })
          .ToArray(),
        Refunds = refunds
          .Select(r => new GatewayRefundFact
          {
            Amount = r.Amount,
            Status = r.Status,
            Id = r.Id,
            RequestId = r.RequestId,
          })
          .ToArray(),
        Verified = true,
      }, false);
    }
    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      // type only: an exception message may quote provider text
      logger.LogWarning(
        "Payment sync could not read intent '{IntentId}': {ErrorType}",
        intentId,
        e.GetType().Name
      );
      return (null, false);
    }
  }

  // One gateway call under the per-call timeout. Ok=false on timeout /
  // failure; Ok=true with a null Value is the call's own null answer (a 404
  // for the intent GET).
  // The whole call — the authenticator's token fetch included, which is not
  // cancellable and may block before its first await — runs on the pool and
  // is awaited with the timeout. The gate slot is held until the call REALLY
  // ends (not merely until we stop waiting for it), so stalled calls can never
  // pile up beyond the gate's size.
  private async Task<(bool Ok, T? Value)> Call<T>(
    string intentId,
    Func<CancellationToken, Task<Result<T>>> call,
    CancellationToken ct
  )
    where T : class
  {
    await Gate.WaitAsync(ct);
    // true while THIS call holds the permit and has not yet handed it to the completion continuation: the finally below frees it
    var owned = true;
    CancellationTokenSource? deadline = null;
    CancellationTokenSource? cts = null;
    Task<Result<T>> work;
    try
    {
      // everything built after the permit is taken runs inside this guarded scope
      deadline = new CancellationTokenSource(this.Timeout, this.Time);
      cts = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
      var callToken = cts.Token;
      work = Task.Run(() => call(callToken), callToken);
      var linked = cts;
      var timer = deadline;
      _ = work.ContinueWith(
        t =>
        {
          _ = t.Exception; // observed: a call abandoned by the timeout may still fault
          try
          {
            try
            {
              linked.Dispose();
            }
            finally
            {
              timer.Dispose();
            }
          }
          finally
          {
            Gate.Release();
          }
        },
        TaskScheduler.Default
      );
      // the continuation is attached: it owns the permit and the timers now
      owned = false;
    }
    finally
    {
      if (owned)
      {
        try
        {
          try
          {
            cts?.Dispose();
          }
          finally
          {
            deadline?.Dispose();
          }
        }
        finally
        {
          Gate.Release();
        }
      }
    }

    try
    {
      var r = await work.WaitAsync(this.Timeout, this.Time, ct);
      if (!r.IsSuccess())
      {
        // GatewayFailure messages carry only the HTTP status and request id
        var failure = r.FailureOrDefault();
        logger.LogWarning(
          "Payment sync gateway call for intent '{IntentId}' failed: {Error}",
          intentId,
          failure is HttpRequestException h ? h.Message : failure?.GetType().Name
        );
        return (false, null);
      }
      return (true, r.Get());
    }
    catch (Exception e) when (e is TimeoutException or OperationCanceledException)
    {
      if (ct.IsCancellationRequested)
        throw;
      logger.LogWarning(
        "Payment sync gateway call for intent '{IntentId}' timed out after {Timeout}",
        intentId,
        this.Timeout
      );
      return (false, null);
    }
  }
}
