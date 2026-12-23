using System.Text.Json;
using CSharp_Result;
using Domain.Payment;

namespace App.Modules.Payments.Airwallex;

// Reads the payment method (type + card details) of the attempt that paid.
// Pure and defensive: any unexpected shape yields null, never an exception.
public static class AirwallexMethodExtractor
{
  // An attempt is only trusted as "the one that paid" when its status says so,
  // or states none. A failed first attempt must never be recorded as the
  // method of a payment that a later attempt completed.
  public static bool IsUsable(string? attemptStatus) =>
    string.IsNullOrWhiteSpace(attemptStatus) || PaymentSync.AttemptTookMoney(attemptStatus);

  public static CapturedMethod? FromAttempt(AirwallexPaymentAttemptRes? attempt)
  {
    if (attempt is null || !IsUsable(attempt.Status))
      return null;
    var pm = attempt.PaymentMethod;
    return PaymentMethods.From(pm?.Type, pm?.Card?.Brand, pm?.Card?.Last4, pm?.Card?.Fingerprint);
  }

  // the raw latest_payment_attempt of a webhook payload
  public static CapturedMethod? FromEventAttempt(JsonElement? raw)
  {
    if (raw is not { ValueKind: JsonValueKind.Object } element)
      return null;
    try
    {
      return FromAttempt(element.Deserialize<AirwallexPaymentAttemptRes>());
    }
    catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException)
    {
      return null;
    }
  }
}

// IPaymentMethodLookup over the Airwallex API: exactly ONE GET of the intent
// (/api/v1/pa/payment_intents/{id}), using its latest_payment_attempt when that
// attempt is the paying one. Anything else (no such attempt, a non-paying
// latest attempt, an error) is "unknown" and left to the payment-method
// backfill, so the webhook is never delayed by more than one bounded call.
//
// The whole call (the authenticator's token fetch included, which is not
// cancellable) runs on the pool and is awaited with a hard timeout. At most
// MaxInFlight calls exist process-wide, and a slot is held until its call
// REALLY ends (not merely until we stop waiting). A lookup waits for a slot
// within the SAME overall deadline (a healthy burst just queues briefly) and
// uses what is left of it for its one GET; on expiry it is unknown, so a
// stalled gateway can never pile up work behind the webhooks. Never throws
// (cancellation aside): the caller credits the money whatever this returns.
public class AirwallexPaymentMethodLookup(
  AirWallexClient client,
  ILogger<AirwallexPaymentMethodLookup> logger,
  TimeSpan? timeout = null,
  TimeProvider? clock = null
) : IPaymentMethodLookup
{
  public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(4);
  public const int MaxInFlight = 4;

  private static readonly SemaphoreSlim Slots = new(MaxInFlight);

  // slots not held by a lookup (a stalled call holds its slot until it REALLY ends): lets a test wait for that instead of sleeping
  public static int FreeSlots => Slots.CurrentCount;

  private TimeProvider Time => clock ?? TimeProvider.System;

  public async Task<CapturedMethod?> ForIntent(string intentId, CancellationToken ct = default)
  {
    var limit = timeout ?? DefaultTimeout;
    var started = this.Time.GetTimestamp();
    // true while THIS call holds the slot and has not yet handed it to the completion continuation: the finally below frees it
    var owned = false;
    CancellationTokenSource? deadline = null;
    CancellationTokenSource? cts = null;
    Task<Result<AirwallexPaymentIntentRes?>> work;
    try
    {
      try
      {
        // waiting for a slot is cut by the same one deadline (on this clock)
        using var slotDeadline = new CancellationTokenSource(limit, this.Time);
        using var slotWait = CancellationTokenSource.CreateLinkedTokenSource(ct, slotDeadline.Token);
        await Slots.WaitAsync(slotWait.Token);
        // owned from here: even disposing the wait timers (at the end of this scope) can no longer lose the slot
        owned = true;
      }
      catch (OperationCanceledException) when (!owned && !ct.IsCancellationRequested)
      {
        logger.LogWarning(
          "Payment method lookup for intent '{IntentId}' gave up waiting for a free slot",
          intentId
        );
        return null;
      }
      // everything after the permit is taken runs inside this guarded scope: whatever fails there frees the permit
      // the rest of the one deadline
      limit = limit - this.Time.GetElapsedTime(started);
      if (limit < TimeSpan.FromMilliseconds(1))
        limit = TimeSpan.FromMilliseconds(1);
      deadline = new CancellationTokenSource(limit, this.Time);
      cts = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
      var callToken = cts.Token;
      work = Task.Run(
        async () =>
        {
          // a call that was abandoned while waiting on the token never sends
          callToken.ThrowIfCancellationRequested();
          return await client.GetPaymentIntent(intentId, callToken);
        },
        callToken
      );
      var linked = cts;
      var timer = deadline;
      // runs when the call really ends: observes its fault, frees the slot and
      // the timer (the slot is freed even when disposing a timer throws)
      _ = work.ContinueWith(
        t =>
        {
          _ = t.Exception;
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
            Slots.Release();
          }
        },
        TaskScheduler.Default
      );
      // the continuation is attached: it owns the slot and the timers now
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
          Slots.Release();
        }
      }
    }

    try
    {
      var intent = await work.WaitAsync(limit, this.Time, ct);
      if (!intent.IsSuccess())
      {
        logger.LogWarning(
          "Payment method lookup for intent '{IntentId}' failed: {ErrorType}",
          intentId,
          intent.FailureOrDefault()?.GetType().Name
        );
        return null;
      }
      return AirwallexMethodExtractor.FromAttempt(intent.Get()?.LatestPaymentAttempt);
    }
    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      // type only: an exception message may quote provider text
      logger.LogWarning(
        "Payment method lookup for intent '{IntentId}' failed: {ErrorType}",
        intentId,
        e.GetType().Name
      );
      return null;
    }
  }
}
