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
// cancellable) runs on the pool and is awaited with a hard timeout, so a
// stalled gateway can never hold the webhook past it. Never throws
// (cancellation aside): the caller credits the money whatever this returns.
public class AirwallexPaymentMethodLookup(
  AirWallexClient client,
  ILogger<AirwallexPaymentMethodLookup> logger,
  TimeSpan? timeout = null
) : IPaymentMethodLookup
{
  public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(4);

  public async Task<CapturedMethod?> ForIntent(string intentId, CancellationToken ct = default)
  {
    var limit = timeout ?? DefaultTimeout;
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    cts.CancelAfter(limit);
    Task<Result<AirwallexPaymentIntentRes?>>? work = null;
    try
    {
      work = Task.Run(() => client.GetPaymentIntent(intentId, cts.Token), cts.Token);
      var intent = await work.WaitAsync(limit, ct);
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
      // a call abandoned by the timeout may still fault later: observe it
      _ = work?.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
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
