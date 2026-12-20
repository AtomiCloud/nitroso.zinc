using System.Text.Json.Serialization;
using Domain.Payment;

namespace App.Modules.Payments.Airwallex;

// Read only the code: failure_details.message/details can contain card or risk data.
public record AirwallexPaymentFailureDetails
{
  [JsonPropertyName("code")]
  public string? Code { get; set; }
}

public static class AirwallexDepositFailure
{
  // Airwallex's attempt failure_code and failure_details.code are different taxonomies:
  // https://www.airwallex.com/docs/api/payments/payment_intents/api
  // https://www.airwallex.com/docs/payments/troubleshooting/error-response-codes
  // fraud_rejected + risk_declined are the observed staging failure, not a bank decline.
  // Unrecognised codes deliberately remain Unknown; never return provider messages.
  public static DepositFailureReason Reason(AirwallexPaymentIntentRes intent)
  {
    var attempt = intent.LatestPaymentAttempt;
    if (HasMoney(intent)) return DepositFailureReason.Unknown;
    var codes = new[] { attempt?.FailureCode, attempt?.FailureDetails?.Code }
      .Select(c => c?.ToLowerInvariant()).ToArray();
    if (codes.Any(c => c is "fraud_rejected" or "risk_declined"))
      return DepositFailureReason.RiskBlocked;
    if (codes.Any(c => c is "authentication_failed" or "authentication_declined" or "authentication_decline" or "3ds_failed" or "3ds_cancelled"))
      return DepositFailureReason.AuthenticationFailed;
    if (codes.Any(c => c is "issuer_declined" or "insufficient_funds" or "do_not_honor" or "card_declined"))
      return DepositFailureReason.BankDeclined;
    if (IsCancelled(intent.Status) || IsCancelled(attempt?.Status))
      return DepositFailureReason.Cancelled;
    return DepositFailureReason.Unknown;
  }

  // Full history is mandatory. A cancelled intent can still contain a PAID attempt; a FAILED
  // capture can still leave an authorization hold. Unknown/pending/cancelled attempt history is
  // not proof that no authorization ever occurred. Only explicit pre-authorization failures qualify.
  // https://www.airwallex.com/docs/payments/reference/payment-statuses
  // https://www.airwallex.com/docs/api/payments/payment_attempts/retrieve
  public static bool NothingCharged(AirwallexPaymentIntentRes intent, IReadOnlyList<AirwallexPaymentAttemptRes>? attempts = null)
  {
    if (attempts is null || !intent.HasCapturedAmount || intent.CapturedAmount != 0m || HasMoney(intent)
      || intent.Status?.ToUpperInvariant() is not ("REQUIRES_PAYMENT_METHOD" or "CANCELLED" or "EXPIRED"))
      return false;
    if (intent.LatestPaymentAttempt is { } latest
      && (!BeforeAuthorization(latest) || string.IsNullOrEmpty(latest.Id) || !attempts.Any(a => a.Id == latest.Id)))
      return false;
    if (attempts.Any(a => string.IsNullOrEmpty(a.Id) || !BeforeAuthorization(a))
      || attempts.Select(a => a.Id).Distinct(StringComparer.Ordinal).Count() != attempts.Count)
      return false;
    return attempts.Count > 0 || (intent.LatestPaymentAttempt is null && IsCancelled(intent.Status));
  }

  private static bool BeforeAuthorization(AirwallexPaymentAttemptRes attempt) =>
    string.Equals(attempt.Status, "FAILED", StringComparison.OrdinalIgnoreCase)
    && attempt.CapturedAmount == 0m && string.IsNullOrWhiteSpace(attempt.AuthorizationCode)
    && attempt.FailureCode?.ToLowerInvariant() is "fraud_rejected" or "authentication_failed" or "authorization_failed";

  private static bool IsCancelled(string? status) =>
    status?.ToUpperInvariant() is "CANCELLED" or "CANCELED" or "EXPIRED";

  private static bool HasMoney(AirwallexPaymentIntentRes intent) =>
    intent.CapturedAmount > 0m || intent.LatestPaymentAttempt?.CapturedAmount > 0m
    || !string.IsNullOrWhiteSpace(intent.LatestPaymentAttempt?.AuthorizationCode)
    || intent.Status?.ToUpperInvariant() is "REQUIRES_CAPTURE" or "PENDING_REVIEW" or "AUTHORIZED"
    || string.Equals(intent.Status, "SUCCEEDED", StringComparison.OrdinalIgnoreCase)
    || PaymentSync.AttemptTookMoney(intent.LatestPaymentAttempt?.Status ?? "");
}
