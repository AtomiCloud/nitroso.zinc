using System.Security.Cryptography;
using System.Text;
using App.Error.Common;
using App.Error.V1;
using App.Utility;
using CSharp_Result;
using Domain.Withdrawal;

namespace App.Modules.Payments.Airwallex;

// The authenticated front door of the webhook: raw-byte signature, freshness
// window, replay fence, and the refund-identity check. Handlers live in the
// main file.
public partial class AirwallexWebhookService
{
  // How old a signed event may be. Airwallex retries a non-2xx / timed-out
  // delivery with exponential back-off for ~3 days (docs: "Webhooks overview")
  // and the docs do not state whether a retry carries a fresh x-timestamp, so
  // the window is 7 days: it covers the full retry horizon with margin, while
  // an old captured body+signature stops being replayable after a week. The
  // unique event-id fence below drops exact replays inside the window.
  public static readonly TimeSpan DefaultTimestampTolerance = TimeSpan.FromDays(7);

  public TimeSpan TimestampTolerance { get; init; } = DefaultTimestampTolerance;

  // small allowance for clock skew on a timestamp that is slightly in the future
  public TimeSpan FutureSkew { get; init; } = TimeSpan.FromMinutes(5);

  // injectable clock for tests
  public Func<DateTimeOffset> UtcNow { get; init; } = () => DateTimeOffset.UtcNow;

  private static readonly UTF8Encoding StrictUtf8 = new(false, true);

  // Production entry: raw request bytes in, nothing parsed before the HMAC
  // (over x-timestamp + the exact bytes received) verifies. Order:
  //   1. signature  2. timestamp window  3. parse  4. event-id claim
  //   5. handle     6. mark processed (or failed, so a redelivery re-runs it)
  public async Task<Result<Unit>> ProcessRawWebhook(string? timestamp, byte[] rawBody, string? signature)
  {
    var stamp = timestamp ?? "";
    var expected = airwallexHmacCalculator.Compute(stamp, rawBody);
    if (expected.IsFailure() || !SignatureMatches(expected.SuccessOrDefault()!, signature))
      // Never echo the computed digest: it would hand out a valid signature.
      return new Unauthorized("Incorrect Signature", [], []).ToException();

    if (!TimestampIsFresh(stamp, out var staleReason))
    {
      logger.LogWarning("Rejecting signed Airwallex webhook: {Reason}", staleReason);
      return new Unauthorized("Stale or invalid webhook timestamp", [], []).ToException();
    }

    AirwallexEvent? evt;
    string body;
    try
    {
      body = StrictUtf8.GetString(rawBody);
      evt = AirwallexEventAdapter.ParseWebhookEvent(body);
    }
    catch (DecoderFallbackException)
    {
      evt = null;
      body = "";
    }
    if (evt == null)
      return new ValidationError("Malformed webhook body", new Dictionary<string, string[]>()).ToException();

    if (eventStore == null)
      return await this.Dispatch(evt, body);

    var key = EventKey(evt, stamp, rawBody);
    var claim = await eventStore.Claim(key, evt.Name);
    switch (claim)
    {
      case WebhookClaim.Duplicate:
        logger.LogInformation("Dropping replayed Airwallex event '{EventId}' ('{Name}'): already processed", key, evt.Name);
        return new Unit();
      case WebhookClaim.InProgress:
        // another delivery is handling it: answer 5xx so the gateway retries later
        return new PayoutPokeInfraException("webhook event is being processed by another delivery");
    }

    Result<Unit> outcome;
    try
    {
      outcome = await this.Dispatch(evt, body);
    }
    catch
    {
      await eventStore.Fail(key);
      throw;
    }
    if (outcome.IsSuccess())
      await eventStore.Complete(key);
    else
      await eventStore.Fail(key);
    return outcome;
  }

  private static string EventKey(AirwallexEvent evt, string timestamp, byte[] rawBody)
  {
    if (!string.IsNullOrWhiteSpace(evt.Id))
      return evt.Id.Length > 256 ? "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(evt.Id))) : evt.Id;
    // no event id: an exact replay is the same timestamp + bytes
    var stamp = Encoding.UTF8.GetBytes(timestamp);
    var all = new byte[stamp.Length + 1 + rawBody.Length];
    stamp.CopyTo(all, 0);
    all[stamp.Length] = (byte)'.';
    rawBody.CopyTo(all, stamp.Length + 1);
    return "sha256:" + Convert.ToHexString(SHA256.HashData(all)).ToLowerInvariant();
  }

  // x-timestamp is Unix milliseconds
  private bool TimestampIsFresh(string timestamp, out string reason)
  {
    reason = "";
    if (!long.TryParse(timestamp, global::System.Globalization.NumberStyles.None, global::System.Globalization.CultureInfo.InvariantCulture, out var ms))
    {
      reason = "x-timestamp is not Unix milliseconds";
      return false;
    }
    DateTimeOffset sent;
    try
    {
      sent = DateTimeOffset.FromUnixTimeMilliseconds(ms);
    }
    catch (ArgumentOutOfRangeException)
    {
      reason = "x-timestamp is out of range";
      return false;
    }
    var age = this.UtcNow() - sent;
    if (age > TimestampTolerance)
    {
      reason = $"x-timestamp is {age.TotalHours:F1}h old (window {TimestampTolerance.TotalHours:F0}h)";
      return false;
    }
    if (-age > FutureSkew)
    {
      reason = "x-timestamp is in the future";
      return false;
    }
    return true;
  }

  // The FIRST time a refund id is bound to one of our fragments, the event must
  // prove it is about that fragment: request id, payment intent, amount and
  // currency must all equal what we created. An event that lacks any of them
  // is checked against a GET of the refund. A refund id that does not match is
  // acknowledged and never bound (a redelivery cannot fix it). Review #3b: a
  // genuine refund that no zinc fragment owns, or whose identity contradicts
  // ours, is recorded as a funding loss (wallet frozen for review) before it is
  // acknowledged; a lookup or recording failure is retried.
  // Returns null = proceed to the normal handler.
  private async Task<Result<Unit>?> VerifyRefundBinding(AirwallexEvent evt)
  {
    if (refundRepo == null)
      return null;
    var p = evt.Data.Payload;
    var requestId = p.RequestId;
    var refundId = p.Id;
    if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(refundId))
      return null;

    var read = await refundRepo.GetByRequestId(requestId);
    if (read.IsFailure())
      return read.FailureOrDefault();
    var fragment = read.SuccessOrDefault();
    if (fragment == null)
      // not a fragment of ours: whatever its request id looks like, zinc never sent it
      // (every fragment is committed before its refund is created at the gateway). Unless an admin made it by
      // hand and attached it to a leg (pay by hand): then it is that leg's own refund, not a loss.
      return await this.HandAttachedRefund(evt) ?? await this.RecordFundingLoss(evt, Domain.Payment.FundingLossKind.Refund, refundId);

    if (fragment.AirwallexRefundId != null)
    {
      if (string.Equals(fragment.AirwallexRefundId, refundId, StringComparison.Ordinal))
        return null; // already bound to this refund: not a first binding
      logger.LogError(
        "Ignoring Airwallex refund event '{Event}' ('{EventId}'): request '{RequestId}' is already bound to refund '{Bound}', the event names refund '{Other}'",
        evt.Name, evt.Id, requestId, fragment.AirwallexRefundId, refundId
      );
      return await this.RecordFundingLoss(evt, Domain.Payment.FundingLossKind.Refund, refundId);
    }

    // first binding: gather the evidence
    string? intent = NullIfBlank(p.PaymentIntentId);
    decimal? amount = p.Amount > 0 ? p.Amount : null;
    string? currency = NullIfBlank(p.Currency);
    var gatewayChecked = false; // the refund was read on the gateway here: a loss is recorded without a second GET
    if (intent == null || amount == null || currency == null)
    {
      if (refundGateway == null)
        return new PayoutPokeInfraException("refund evidence cannot be verified: no gateway lookup");
      var lookup = await refundGateway.GetRefundStatus(refundId);
      if (lookup.IsFailure())
        return new PayoutPokeInfraException("refund evidence lookup failed: " + lookup.FailureOrDefault().GetType().Name);
      var got = lookup.SuccessOrDefault()!;
      gatewayChecked = true;
      if (got.Outcome == PayoutOutcome.NotFound || !string.Equals(got.ConfirmationNumber, refundId, StringComparison.Ordinal))
      {
        logger.LogError(
          "Ignoring Airwallex refund event '{Event}' ('{EventId}'): the gateway does not know refund '{RefundId}'",
          evt.Name, evt.Id, refundId
        );
        return new Unit();
      }
      // the gateway is authoritative; whatever the event did carry must agree with it
      if (!Agrees(intent, got.PaymentIntentId, StringComparison.Ordinal)
          || (amount != null && got.Amount != null && amount != got.Amount)
          || !Agrees(currency, got.Currency, StringComparison.OrdinalIgnoreCase)
          || !Agrees(requestId, got.RequestId, StringComparison.Ordinal))
        return await this.RefundEvidenceMismatch(evt, "event and gateway disagree", got.PaymentIntentId ?? intent, got.Amount ?? amount, got.Currency ?? currency, gatewayChecked: true);
      intent ??= got.PaymentIntentId;
      amount ??= got.Amount;
      currency ??= got.Currency;
      if (!string.IsNullOrEmpty(got.RequestId) && !string.Equals(got.RequestId, requestId, StringComparison.Ordinal))
        return await this.RefundEvidenceMismatch(evt, "gateway request id differs", intent, amount, currency, gatewayChecked: true);
    }

    var payment = await paymentService.GetById(fragment.PaymentId);
    if (payment.IsFailure())
      return payment.FailureOrDefault();
    var expectedCurrency = payment.SuccessOrDefault()?.Principal.Record.Currency;

    if (!string.Equals(intent, fragment.PaymentIntentId, StringComparison.Ordinal)
        || amount != fragment.Amount
        || string.IsNullOrWhiteSpace(expectedCurrency)
        || !string.Equals(currency, expectedCurrency, StringComparison.OrdinalIgnoreCase))
      return await this.RefundEvidenceMismatch(evt, "request, intent, amount or currency differ from the fragment", intent, amount, currency, gatewayChecked);
    return null;
  }

  private async Task<Result<Unit>> RefundEvidenceMismatch(AirwallexEvent evt, string why, string? intent, decimal? amount, string? currency, bool gatewayChecked = false)
  {
    logger.LogError(
      "Ignoring Airwallex refund event '{Event}' ('{EventId}') for request '{RequestId}': refund '{RefundId}' failed the first-binding evidence check ({Why}); nothing was bound",
      evt.Name, evt.Id, evt.Data.Payload.RequestId, evt.Data.Payload.Id, why
    );
    // the refund is real (signed event; the GET, when made, found it): its money left the
    // deposit without a matching fragment, so record it against the intent it names
    return await this.RecordFundingLoss(evt, Domain.Payment.FundingLossKind.Refund, evt.Data.Payload.Id, intent, amount, currency, gatewayChecked);
  }

  private static string? NullIfBlank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v;

  // null on either side = "that side did not say"
  private static bool Agrees(string? a, string? b, StringComparison cmp) =>
    a == null || b == null || string.Equals(a, b, cmp);
}
