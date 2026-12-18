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

// IPaymentMethodLookup over the Airwallex API, GET only: the intent's
// latest_payment_attempt, else the single money-taking attempt of the intent.
// Runs under a short timeout and never throws (cancellation aside): the caller
// credits the money whatever this returns.
public class AirwallexPaymentMethodLookup(
  AirWallexClient client,
  ILogger<AirwallexPaymentMethodLookup> logger,
  TimeSpan? timeout = null
) : IPaymentMethodLookup
{
  public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

  public async Task<CapturedMethod?> ForIntent(string intentId, CancellationToken ct = default)
  {
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    cts.CancelAfter(timeout ?? DefaultTimeout);
    try
    {
      var intent = await client.GetPaymentIntent(intentId, cts.Token);
      if (!intent.IsSuccess())
      {
        logger.LogWarning(
          "Payment method lookup for intent '{IntentId}' failed: {ErrorType}",
          intentId,
          intent.FailureOrDefault()?.GetType().Name
        );
        return null;
      }

      var fromIntent = AirwallexMethodExtractor.FromAttempt(intent.Get()?.LatestPaymentAttempt);
      if (fromIntent is not null)
        return fromIntent;

      // the intent's latest attempt is not (or not known to be) the paying
      // one: use the intent's only money-taking attempt
      var attempts = await client.ListPaymentAttemptsByPaymentIntent(intentId, cts.Token);
      if (!attempts.IsSuccess())
      {
        logger.LogWarning(
          "Payment method lookup for intent '{IntentId}': attempts could not be read: {ErrorType}",
          intentId,
          attempts.FailureOrDefault()?.GetType().Name
        );
        return null;
      }
      var paid = attempts.Get().Where(a => PaymentSync.AttemptTookMoney(a.Status ?? "")).ToArray();
      return paid.Length == 1 ? AirwallexMethodExtractor.FromAttempt(paid[0]) : null;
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
