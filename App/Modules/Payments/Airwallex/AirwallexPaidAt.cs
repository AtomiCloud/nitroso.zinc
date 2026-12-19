using System.Text.Json;
using Domain.Payment;

namespace App.Modules.Payments.Airwallex;

// When a SUCCEEDED intent was paid, from what the gateway already told us (no
// extra call). Airwallex publishes no captured_at: every timestamp it gives is
// a "last changed" time, so each is an UPPER bound on the capture. The earliest
// of them is the tightest. A late settlement (attempt PAID -> SETTLED a day
// on) or a later touch of the intent only ever moves one bound later, never
// earlier than the real payment. Null = nothing usable (the credit is dated
// now). PaymentService.CreditTime clamps the result to [payment created, now].
public static class AirwallexPaidAt
{
  public static DateTime? Earliest(params DateTime?[] candidates)
  {
    DateTime? best = null;
    foreach (var c in candidates)
      if (c is DateTime t && (best is null || t < best))
        best = t;
    return best;
  }

  // only an attempt that took the money dates the payment
  private static DateTime? PaidAttempt(AirwallexPaymentAttemptRes? attempt) =>
    attempt?.Status is string s && PaymentSync.AttemptTookMoney(s) ? attempt.UpdatedAt : null;

  // the intent GET (worker + admin sync)
  public static DateTime? FromIntent(AirwallexPaymentIntentRes intent) =>
    Earliest(intent.UpdatedAt, PaidAttempt(intent.LatestPaymentAttempt));

  // a payment_intent.succeeded webhook: the intent snapshot's updated_at, the
  // paying attempt's updated_at and the event's own created_at (a redelivered
  // event keeps its original created_at, so a retry hours later is still dated
  // when it was paid)
  public static DateTime? FromEvent(AirwallexEvent evt)
  {
    var payload = evt.Data.Payload;
    return Earliest(
      AirwallexLenientDateTimeConverter.TryParse(payload.UpdatedAt),
      PaidAttempt(Attempt(payload.LatestPaymentAttempt)),
      AirwallexLenientDateTimeConverter.TryParse(evt.AirwallexEventCreatedAt),
      AirwallexLenientDateTimeConverter.TryParse(evt.CreatedAt)
    );
  }

  private static AirwallexPaymentAttemptRes? Attempt(JsonElement? raw)
  {
    if (raw is not { ValueKind: JsonValueKind.Object } element)
      return null;
    try
    {
      return element.Deserialize<AirwallexPaymentAttemptRes>();
    }
    catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException)
    {
      return null;
    }
  }
}
