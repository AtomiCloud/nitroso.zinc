using System.Net.Http.Headers;
using System.Text.Json;
using App.StartUp.Registry;
using App.Utility;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;

namespace App.Modules.Payments.Airwallex;

public class AirWallexClient(
  IHttpClientFactory factory,
  IGatewayAuthenticator authenticator,
  ILogger<AirWallexClient> logger
)
{
  private HttpClient HttpClient => factory.CreateClient(HttpClients.Airwallex);

  // the id Airwallex stamps on a response, for support tickets; bounded and
  // limited to header-safe characters so it cannot smuggle anything into a log
  internal static string? RequestIdOf(HttpResponseMessage response)
  {
    foreach (var name in new[] { "x-request-id", "request-id", "x-correlation-id" })
      if (
        response.Headers.TryGetValues(name, out var values)
        && values.FirstOrDefault() is { Length: > 0 } v
      )
      {
        var id = new string(v.Take(64).Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());
        if (id.Length > 0)
          return id;
      }
    return null;
  }

  // A failed GET as an exception that names only the HTTP status and the
  // Airwallex request id — never the response body, so whoever logs the
  // exception message cannot leak provider text. A 429 comes back as the
  // GatewayRateLimitedException subclass (same message and StatusCode) so the
  // background jobs can back off; every other caller sees no difference.
  private static HttpRequestException GatewayFailure(string what, HttpResponseMessage response)
  {
    var requestId = RequestIdOf(response);
    var message =
      $"{what} failed (HTTP {(int)response.StatusCode}"
      + (requestId is null ? string.Empty : $", request id {requestId}")
      + ")";
    if (response.StatusCode == global::System.Net.HttpStatusCode.TooManyRequests)
      return new GatewayRateLimitedException(message, RetryAfterOf(response, DateTimeOffset.UtcNow));
    return new HttpRequestException(message, null, response.StatusCode);
  }

  // A failed GET of the background-job lookups, keeping their historical
  // message (and, like before, no StatusCode on non-429 failures). A 429 is
  // the GatewayRateLimitedException subclass carrying the gateway's
  // Retry-After, so the background jobs can back off and stop early.
  private static HttpRequestException GetFailure(HttpResponseMessage response, string message) =>
    response.StatusCode == global::System.Net.HttpStatusCode.TooManyRequests
      ? new GatewayRateLimitedException(message, RetryAfterOf(response, DateTimeOffset.UtcNow))
      : new HttpRequestException(message);

  // The gateway's Retry-After as a wait from now: delta-seconds as given, an
  // HTTP date as the time left until then (never negative); null when absent.
  public static TimeSpan? RetryAfterOf(HttpResponseMessage response, DateTimeOffset now)
  {
    var header = response.Headers.RetryAfter;
    if (header?.Delta is { } delta)
      return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
    if (header?.Date is { } date)
      return date > now ? date - now : TimeSpan.Zero;
    return null;
  }

  public Task<Result<AirwallexCreateIntentRes>> CreateIntent(AirwallexCreateIntentReq req)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        var request = new HttpRequestMessage
        {
          Method = HttpMethod.Post,
          RequestUri = new Uri("api/v1/pa/payment_intents/create", UriKind.Relative),
          Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
          Content = JsonContent.Create(req),
        };
        using var response = await this.HttpClient.SendAsync(request);

        var body = await response.Content.ReadAsStringAsync();
        try
        {
          response.EnsureSuccessStatusCode();
        }
        catch (HttpRequestException e)
        {
          logger.LogError(
            e,
            "Failed to authenticate with Airwallex (HTTP Error), Error: {Error}",
            GatewayError.Describe(response, body)
          );
          return e;
        }
        catch (Exception e)
        {
          logger.LogError(e, "Failed to authenticate with Airwallex");
          throw;
        }
        return body.ToObj<AirwallexCreateIntentRes>().ToResult();
      });
  }

  public static bool IsDefinitiveTransferRejection(global::System.Net.HttpStatusCode status, string body)
  {
    if (status != global::System.Net.HttpStatusCode.BadRequest) return false;
    try
    {
      using var json = JsonDocument.Parse(body);
      return json.RootElement.TryGetProperty("code", out var code)
        && code.GetString() is "validation_failed" or "validation_error" or "field_required" or "invalid_argument";
    }
    catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
  }

  public static bool TryReadDuplicateTransfer(HttpResponseMessage response, string body,
    string requestId, out string? transferId)
  {
    transferId = null;
    if (response.StatusCode != global::System.Net.HttpStatusCode.BadRequest) return false;
    try
    {
      using var json = JsonDocument.Parse(body);
      var root = json.RootElement;
      if (!root.TryGetProperty("code", out var code) || code.GetString() is not ("duplicate_request_id" or "request_id_duplicate")) return false;
      if (!root.TryGetProperty("details", out var details) && !root.TryGetProperty("params", out details)) return false;
      if (details.TryGetProperty("request_id", out var echoed) && echoed.GetString() != requestId) return false;
      if (!details.TryGetProperty("id", out var id) || !Guid.TryParse(id.GetString(), out var parsed)) return false;
      transferId = parsed.ToString();
      return true;
    }
    catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
  }

  // Payout (transfer) calls pin the Airwallex API version. The account default
  // is older than 2024-09-27, the version that introduced /transfers/* with
  // transfer_currency / transfer_method: on the default, transfers/create
  // rejected our body with "field [currency] is required" (BB staging,
  // 2026-12-18), while POST /transfers/validate accepted the SAME body under
  // 2024-09-27, 2026-02-27 and 2026-08-21. 2026-02-27 is the version
  // SnatcherSeal ran real transfers with. Only transfer calls send it:
  // payment intents, refunds and webhooks keep the account default.
  // https://www.airwallex.com/docs/api/versioning
  // Do NOT bump past 2026-06-30 without code changes: that version replaces
  // the top-level failure_reason (read as FailureDescription) with a failure
  // object, which would silently drop the payout error text.
  public const string TransferApiVersion = "2026-02-27";
  public const string ApiVersionHeader = "x-api-version";

  public Task<Result<AirwallexTransferRes>> CreateTransfer(AirwallexCreateTransferReq req)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        var request = new HttpRequestMessage
        {
          Method = HttpMethod.Post,
          RequestUri = new Uri("api/v1/transfers/create", UriKind.Relative),
          Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
          Content = JsonContent.Create(req),
        };
        request.Headers.Add(ApiVersionHeader, TransferApiVersion);
        // every failure below is returned as a failed Result, never thrown:
        // Approve's compensation logic must be able to classify it
        try
        {
          using var response = await this.HttpClient.SendAsync(request);
          var body = await response.Content.ReadAsStringAsync();
          if (response.IsSuccessStatusCode)
            return body.ToObj<AirwallexTransferRes>().ToResult();

          logger.LogError(
            "Failed to create transfer with Airwallex, Status: {Status}, Error: {Error}",
            (int)response.StatusCode,
            GatewayError.Describe(response, body)
          );
          // A duplicate proves the original transfer exists; recover its id.
          // https://www.airwallex.com/docs/payouts/errors/transfer-error-codes
          if (TryReadDuplicateTransfer(response, body, req.RequestId, out var existingId))
            return new AirwallexTransferRes { Id = existingId!, RequestId = req.RequestId, Status = "" }.ToResult();
          if (body.Contains("duplicate_request_id", StringComparison.OrdinalIgnoreCase)
              || body.Contains("request_id_duplicate", StringComparison.OrdinalIgnoreCase))
            return (Result<AirwallexTransferRes>)new HttpRequestException("An Airwallex transfer already exists for this request; reconcile to recover it.");
          // a definitive validation rejection proves no transfer was created;
          // 408/429 give no such proof and stay ambiguous, like 5xx/network
          var status = (int)response.StatusCode;
          if (IsDefinitiveTransferRejection(response.StatusCode, body))
            return (Result<AirwallexTransferRes>)
              new PayoutRejectedException($"Airwallex rejected the transfer ({status}): {GatewayError.Describe(response, body)}");
          return (Result<AirwallexTransferRes>)
            new HttpRequestException($"Airwallex transfer creation failed ({status}): {GatewayError.Describe(response, body)}");
        }
        catch (Exception e)
        {
          // network fault / timeout: the transfer may or may not exist —
          // ambiguous by definition
          logger.LogError(e, "Failed to create transfer with Airwallex (transport error)");
          return (Result<AirwallexTransferRes>)e;
        }
      });
  }

  public Task<Result<AirwallexRefundRes>> CreateRefund(AirwallexCreateRefundReq req)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        var request = new HttpRequestMessage
        {
          Method = HttpMethod.Post,
          RequestUri = new Uri("api/v1/pa/refunds/create", UriKind.Relative),
          Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
          Content = JsonContent.Create(req),
        };
        // like CreateTransfer: every failure is a failed Result, never a
        // throw — the approve flow's compensation logic must classify it.
        // Unlike transfers, refunds are never bounced back to Pending on a
        // 4xx: sibling fragments may already exist at the gateway, so ALL
        // failures are treated as ambiguous by the caller.
        try
        {
          using var response = await this.HttpClient.SendAsync(request);
          var body = await response.Content.ReadAsStringAsync();
          if (response.IsSuccessStatusCode)
            return body.ToObj<AirwallexRefundRes>().ToResult();

          logger.LogError(
            "Failed to create refund with Airwallex, Status: {Status}, Error: {Error}",
            (int)response.StatusCode,
            GatewayError.Describe(response, body)
          );
          return (Result<AirwallexRefundRes>)
            new RefundCreateFailedException(
              $"Airwallex refund creation failed ({(int)response.StatusCode}): {GatewayError.Describe(response, body)}",
              RefundCreateDiagnostic((int)response.StatusCode, body)
            );
        }
        catch (Exception e)
        {
          logger.LogError(e, "Failed to create refund with Airwallex (transport error)");
          // the exception text is not ours to persist; a fixed summary is
          return (Result<AirwallexRefundRes>)
            new RefundCreateFailedException(
              "Airwallex refund creation failed (transport error)",
              "Airwallex could not be reached (network error or timeout)",
              e
            );
        }
      });
  }

  // A controlled one-line summary of a refund-create rejection: the HTTP
  // status plus the gateway's documented error envelope fields (code,
  // message), each length-capped. Never the raw body.
  private static string RefundCreateDiagnostic(int status, string body)
  {
    AirwallexErrorRes? error = null;
    try
    {
      error = body.ToObj<AirwallexErrorRes>();
    }
    catch (Exception)
    {
      // not the documented envelope: the status alone is still useful
    }
    static string? Cap(string? v, int max) =>
      string.IsNullOrWhiteSpace(v) ? null
      : v.Length > max ? v[..max]
      : v;
    var code = Cap(error?.Code, 64);
    var message = Cap(error?.Message, 300);
    return (code, message) switch
    {
      (null, null) => $"Airwallex rejected the refund (HTTP {status})",
      (_, null) => $"Airwallex rejected the refund (HTTP {status}, {code})",
      (null, _) => $"Airwallex rejected the refund (HTTP {status}): {message}",
      _ => $"Airwallex rejected the refund (HTTP {status}, {code}): {message}",
    };
  }

  // Point-in-time refund lookup for reconciliation. Returns null (not an
  // error) when the gateway definitively has no such refund.
  public Task<Result<AirwallexRefundRes?>> GetRefund(string refundId)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        var request = new HttpRequestMessage
        {
          Method = HttpMethod.Get,
          RequestUri = new Uri($"api/v1/pa/refunds/{refundId}", UriKind.Relative),
          Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
        };
        try
        {
          using var response = await this.HttpClient.SendAsync(request);
          var body = await response.Content.ReadAsStringAsync();
          if ((int)response.StatusCode == 404)
            return (Result<AirwallexRefundRes?>)(AirwallexRefundRes?)null;
          if (!response.IsSuccessStatusCode)
          {
            logger.LogError(
              "Failed to look up Airwallex refund, Status: {Status}, Error: {Error}",
              (int)response.StatusCode,
              GatewayError.Describe(response, body)
            );
            return (Result<AirwallexRefundRes?>)
              GetFailure(response,
                $"Airwallex refund lookup failed ({(int)response.StatusCode}): {GatewayError.Describe(response, body)}"
              );
          }
          return body.ToObj<AirwallexRefundRes>()
            .ToResult()
            .Then(r => (AirwallexRefundRes?)r, Errors.MapNone);
        }
        catch (Exception e)
        {
          logger.LogError(e, "Failed to look up Airwallex refund (transport error)");
          return (Result<AirwallexRefundRes?>)e;
        }
      });
  }

  // Every refund the gateway created in [fromUtc, toUtc), following page_num
  // until has_more is false. This is the comb side of the historic-refund
  // reconciliation: refunds issued manually before the CardRefund method
  // existed are addressable only this way, since zinc stored no refund id for
  // them and the single-refund lookup needs one.
  //
  // NOTE the hard limit this inherits from the gateway: a refund is queryable
  // for at most 2 YEARS since creation. A window older than that comes back
  // empty and those refunds are unrecoverable, permanently — the caller must
  // clamp rather than assume an empty page means "no refunds happened".
  public Task<Result<AirwallexRefundRes[]>> ListRefunds(DateTime fromUtc, DateTime toUtc)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        try
        {
          var from = Uri.EscapeDataString(fromUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"));
          var to = Uri.EscapeDataString(toUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"));
          var items = new List<AirwallexRefundRes>();
          var page = 0;
          while (true)
          {
            var request = new HttpRequestMessage
            {
              Method = HttpMethod.Get,
              RequestUri = new Uri(
                $"api/v1/pa/refunds?from_created_at={from}&to_created_at={to}"
                  + $"&page_num={page}&page_size=100",
                UriKind.Relative
              ),
              Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
            };
            using var response = await this.HttpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            // a 404 is "no refunds in this window" — a normal empty answer
            if ((int)response.StatusCode == 404)
              return (Result<AirwallexRefundRes[]>)items.ToArray();
            if (!response.IsSuccessStatusCode)
            {
              logger.LogError(
                "Failed to list Airwallex refunds in [{From}, {To}), "
                  + "Status: {Status}, Error: {Error}",
                fromUtc,
                toUtc,
                (int)response.StatusCode,
                GatewayError.Describe(response, body)
              );
              return (Result<AirwallexRefundRes[]>)
                new HttpRequestException(
                  $"Airwallex refund listing failed ({(int)response.StatusCode}): {GatewayError.Describe(response, body)}"
                );
            }

            var list = body.ToObj<AirwallexRefundListRes>();
            items.AddRange(list.Items ?? []);
            if (!list.HasMore || list.Items is not { Length: > 0 })
              return (Result<AirwallexRefundRes[]>)items.ToArray();
            page++;
          }
        }
        catch (Exception e)
        {
          logger.LogError(
            e,
            "Failed to list Airwallex refunds in [{From}, {To}) (transport error)",
            fromUtc,
            toUtc
          );
          return (Result<AirwallexRefundRes[]>)e;
        }
      });
  }

  // Every refund the gateway holds against ONE payment intent, whoever issued
  // it, following page_num until has_more is false. The refundable pool reads
  // this: refunds issued by hand on the dashboard (before the CardRefund rail
  // existed) live only here, never in zinc's fragment table. Same retention
  // limit as the window listing above.
  public Task<Result<AirwallexRefundRes[]>> ListRefundsByPaymentIntent(
    string paymentIntentId,
    CancellationToken ct = default
  )
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        try
        {
          var intent = Uri.EscapeDataString(paymentIntentId);
          var items = new List<AirwallexRefundRes>();
          var page = 0;
          while (true)
          {
            var request = new HttpRequestMessage
            {
              Method = HttpMethod.Get,
              RequestUri = new Uri(
                $"api/v1/pa/refunds?payment_intent_id={intent}&page_num={page}&page_size=100",
                UriKind.Relative
              ),
              Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
            };
            using var response = await this.HttpClient.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            // no special case for 404: the list endpoint answers an empty
            // items array when nothing matches, so a 404 is an unexpected
            // answer and the pool must fail rather than read it as "nothing
            // refunded yet"
            if (!response.IsSuccessStatusCode)
            {
              logger.LogError(
                "Failed to list Airwallex refunds of intent '{IntentId}', "
                  + "Status: {Status}, Error: {Error}",
                paymentIntentId,
                (int)response.StatusCode,
                GatewayError.Describe(response, body)
              );
              return (Result<AirwallexRefundRes[]>)
                GatewayFailure($"Airwallex refund listing for intent '{paymentIntentId}'", response);
            }

            var list = body.ToObj<AirwallexRefundListRes>();
            items.AddRange(list.Items ?? []);
            if (!list.HasMore)
              return (Result<AirwallexRefundRes[]>)items.ToArray();
            // has_more with an empty page: the listing is incomplete, never "all"
            if (list.Items is not { Length: > 0 })
              return (Result<AirwallexRefundRes[]>)
                new HttpRequestException(
                  $"Airwallex refund listing for intent '{paymentIntentId}' was incomplete (has_more with an empty page)"
                );
            page++;
          }
        }
        catch (Exception e)
        {
          logger.LogError(
            e,
            "Failed to list Airwallex refunds of intent '{IntentId}' (transport error)",
            paymentIntentId
          );
          return (Result<AirwallexRefundRes[]>)e;
        }
      });
  }

  // Point-in-time intent lookup: the gateway keys a payment's financial
  // transactions by the payment ATTEMPT id, so fee capture resolves the
  // intent's latest_payment_attempt through this. Returns null (not an
  // error) when the gateway definitively has no such intent.
  public Task<Result<AirwallexPaymentIntentRes?>> GetPaymentIntent(
    string intentId,
    CancellationToken ct = default
  )
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        // a caller that gave up while the (non-cancellable) token fetch was
        // still running must not send the request afterwards
        ct.ThrowIfCancellationRequested();
        var request = new HttpRequestMessage
        {
          Method = HttpMethod.Get,
          RequestUri = new Uri(
            $"api/v1/pa/payment_intents/{Uri.EscapeDataString(intentId)}",
            UriKind.Relative
          ),
          Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
        };
        try
        {
          using var response = await this.HttpClient.SendAsync(request, ct);
          var body = await response.Content.ReadAsStringAsync(ct);
          if ((int)response.StatusCode == 404)
            return (Result<AirwallexPaymentIntentRes?>)(AirwallexPaymentIntentRes?)null;
          if (!response.IsSuccessStatusCode)
          {
            logger.LogError(
              "Failed to look up Airwallex payment intent, Status: {Status}, Error: {Error}",
              (int)response.StatusCode,
              GatewayError.Describe(response, body)
            );
            return (Result<AirwallexPaymentIntentRes?>)
              GatewayFailure("Airwallex payment intent lookup", response);
          }
          return body.ToObj<AirwallexPaymentIntentRes>()
            .ToResult()
            .Then(i => (AirwallexPaymentIntentRes?)i, Errors.MapNone);
        }
        catch (Exception e)
        {
          logger.LogError(e, "Failed to look up Airwallex payment intent (transport error)");
          return (Result<AirwallexPaymentIntentRes?>)e;
        }
      });
  }

  // Every payment attempt of ONE intent (GET only), following page_num until
  // has_more is false. An intent's own status can read CANCELLED or
  // REQUIRES_* even though an attempt was PAID, so the sync reads attempts as
  // the stronger evidence of money arriving.
  public Task<Result<AirwallexPaymentAttemptRes[]>> ListPaymentAttemptsByPaymentIntent(
    string paymentIntentId,
    CancellationToken ct = default
  )
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        try
        {
          var intent = Uri.EscapeDataString(paymentIntentId);
          var items = new List<AirwallexPaymentAttemptRes>();
          var page = 0;
          while (true)
          {
            var request = new HttpRequestMessage
            {
              Method = HttpMethod.Get,
              RequestUri = new Uri(
                $"api/v1/pa/payment_attempts?payment_intent_id={intent}&page_num={page}&page_size=100",
                UriKind.Relative
              ),
              Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
            };
            using var response = await this.HttpClient.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
              // new code path: status + request id only, never the provider body
              logger.LogError(
                "Failed to list Airwallex attempts of intent '{IntentId}', "
                  + "Status: {Status}, RequestId: {RequestId}",
                paymentIntentId,
                (int)response.StatusCode,
                RequestIdOf(response)
              );
              return (Result<AirwallexPaymentAttemptRes[]>)
                GatewayFailure($"Airwallex attempt listing for intent '{paymentIntentId}'", response);
            }

            var list = body.ToObj<AirwallexPaymentAttemptListRes>();
            if (!list.HasMoreKnown || list.Items is null)
              return (Result<AirwallexPaymentAttemptRes[]>)new HttpRequestException("Airwallex attempt listing was incomplete");
            items.AddRange(list.Items ?? []);
            if (!list.HasMore)
              return (Result<AirwallexPaymentAttemptRes[]>)items.ToArray();
            // has_more with an empty page: the listing is incomplete, never "all"
            if (list.Items is not { Length: > 0 })
              return (Result<AirwallexPaymentAttemptRes[]>)
                new HttpRequestException(
                  $"Airwallex attempt listing for intent '{paymentIntentId}' was incomplete (has_more with an empty page)"
                );
            page++;
          }
        }
        catch (Exception e)
        {
          logger.LogError(
            e,
            "Failed to list Airwallex attempts of intent '{IntentId}' (transport error)",
            paymentIntentId
          );
          return (Result<AirwallexPaymentAttemptRes[]>)e;
        }
      });
  }

  // The gateway's own fee ledger for one money movement: every financial
  // transaction reported against source_id (an intent, transfer or refund
  // id), following page_num until has_more is false. An empty list is a
  // normal answer — fees post with delay.
  public Task<Result<AirwallexFinancialTransactionRes[]>> ListFinancialTransactionsBySource(
    string sourceId
  )
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        try
        {
          var items = new List<AirwallexFinancialTransactionRes>();
          var page = 0;
          while (true)
          {
            var request = new HttpRequestMessage
            {
              Method = HttpMethod.Get,
              RequestUri = new Uri(
                $"api/v1/financial_transactions?source_id={Uri.EscapeDataString(sourceId)}"
                  + $"&page_num={page}&page_size=100",
                UriKind.Relative
              ),
              Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
            };
            using var response = await this.HttpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            // a 404 is "no rows for this source (yet)" — a normal empty answer
            if ((int)response.StatusCode == 404)
              return (Result<AirwallexFinancialTransactionRes[]>)items.ToArray();
            if (!response.IsSuccessStatusCode)
            {
              logger.LogError(
                "Failed to list Airwallex financial transactions for '{SourceId}', "
                  + "Status: {Status}, Error: {Error}",
                sourceId,
                (int)response.StatusCode,
                GatewayError.Describe(response, body)
              );
              return (Result<AirwallexFinancialTransactionRes[]>)
                GetFailure(response,
                  $"Airwallex financial transaction listing failed ({(int)response.StatusCode}): {GatewayError.Describe(response, body)}"
                );
            }

            var list = body.ToObj<AirwallexFinancialTransactionListRes>();
            items.AddRange(list.Items ?? []);
            if (!list.HasMore || list.Items is not { Length: > 0 })
              return (Result<AirwallexFinancialTransactionRes[]>)items.ToArray();
            page++;
          }
        }
        catch (Exception e)
        {
          logger.LogError(
            e,
            "Failed to list Airwallex financial transactions for '{SourceId}' (transport error)",
            sourceId
          );
          return (Result<AirwallexFinancialTransactionRes[]>)e;
        }
      });
  }

  // The gateway's ledger filtered by transaction type over a created-at
  // window: every financial transaction of the given type (e.g. FEE — the
  // account-level fee billings that own no movement we track) created in
  // [fromUtc, toUtc), following page_num until has_more is false. Same
  // endpoint and paging as the source_id listing above; from_created_at /
  // to_created_at are the API's documented window params.
  public Task<Result<AirwallexFinancialTransactionRes[]>> ListFinancialTransactionsByType(
    string transactionType,
    DateTime fromUtc,
    DateTime toUtc
  )
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        try
        {
          var from = Uri.EscapeDataString(fromUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"));
          var to = Uri.EscapeDataString(toUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"));
          var items = new List<AirwallexFinancialTransactionRes>();
          var page = 0;
          while (true)
          {
            var request = new HttpRequestMessage
            {
              Method = HttpMethod.Get,
              RequestUri = new Uri(
                $"api/v1/financial_transactions?transaction_type={Uri.EscapeDataString(transactionType)}"
                  + $"&from_created_at={from}&to_created_at={to}"
                  + $"&page_num={page}&page_size=100",
                UriKind.Relative
              ),
              Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
            };
            using var response = await this.HttpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            // a 404 is "no rows in this window" — a normal empty answer
            if ((int)response.StatusCode == 404)
              return (Result<AirwallexFinancialTransactionRes[]>)items.ToArray();
            if (!response.IsSuccessStatusCode)
            {
              logger.LogError(
                "Failed to list Airwallex financial transactions of type '{Type}', "
                  + "Status: {Status}, Error: {Error}",
                transactionType,
                (int)response.StatusCode,
                GatewayError.Describe(response, body)
              );
              return (Result<AirwallexFinancialTransactionRes[]>)
                GetFailure(response,
                  $"Airwallex financial transaction listing failed ({(int)response.StatusCode}): {GatewayError.Describe(response, body)}"
                );
            }

            var list = body.ToObj<AirwallexFinancialTransactionListRes>();
            items.AddRange(list.Items ?? []);
            if (!list.HasMore || list.Items is not { Length: > 0 })
              return (Result<AirwallexFinancialTransactionRes[]>)items.ToArray();
            page++;
          }
        }
        catch (Exception e)
        {
          logger.LogError(
            e,
            "Failed to list Airwallex financial transactions of type '{Type}' (transport error)",
            transactionType
          );
          return (Result<AirwallexFinancialTransactionRes[]>)e;
        }
      });
  }

  // Point-in-time lookup for reconciliation. Returns null (not an error) when
  // the gateway definitively has no such transfer.
  public Task<Result<AirwallexTransferRes?>> GetTransfer(string transferId)
  {
    return this.LookupTransfer($"api/v1/transfers/{transferId}", isList: false);
  }

  // page=0 removes the default 30-day listing window. A false NotFound
  // for an old transfer must never authorize a second payout.
  // https://www.airwallex.com/docs/api/payouts/transfers/create (list transfers)
  public Task<Result<AirwallexTransferRes?>> GetTransferByRequestId(string requestId)
  {
    return this.LookupTransfer(
      $"api/v1/transfers?request_id={Uri.EscapeDataString(requestId)}&page=0&page_size=1",
      isList: true
    );
  }

  public const int StrictListingPageSize = 100;

  // STRICT listing for the legacy absence proof. Only a definite answer is a
  // success — see ParseStrictTransferListing. Unlike LookupTransfer a 404 here
  // is NOT "absent": it is an unexpected answer from a list endpoint and fails.
  // The created-at window is EXPLICIT: without from_created_at the listing only
  // covers the last 30 days, and legacy rows are older than that; page=0 is kept
  // exactly as the production lookup sends it.
  // https://www.airwallex.com/docs/api/payouts/transfers/list
  public static string StrictListingPath(string requestId, DateTime fromUtc, DateTime toUtc) =>
    "api/v1/transfers?request_id=" + Uri.EscapeDataString(requestId)
    + "&from_created_at=" + Uri.EscapeDataString(fromUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'+0000'", global::System.Globalization.CultureInfo.InvariantCulture))
    + "&to_created_at=" + Uri.EscapeDataString(toUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'+0000'", global::System.Globalization.CultureInfo.InvariantCulture))
    + $"&page=0&page_size={StrictListingPageSize}";

  public Task<Result<AirwallexTransferRes[]>> ListTransfersByRequestIdStrict(string requestId, string ownerPrefix, DateTime fromUtc)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        var request = new HttpRequestMessage
        {
          Method = HttpMethod.Get,
          RequestUri = new Uri(StrictListingPath(requestId, fromUtc, DateTime.UtcNow.AddHours(1)), UriKind.Relative),
          Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
        };
        request.Headers.Add(ApiVersionHeader, TransferApiVersion);
        try
        {
          using var response = await this.HttpClient.SendAsync(request);
          var body = await response.Content.ReadAsStringAsync();
          var parsed = ParseStrictTransferListing((int)response.StatusCode, body, requestId, ownerPrefix);
          if (parsed.IsFailure())
            // status only: the body can describe the beneficiary / account
            logger.LogError("Strict Airwallex transfer listing was not definite, Status: {Status}", (int)response.StatusCode);
          return parsed;
        }
        catch (Exception e)
        {
          logger.LogError(e, "Failed to list Airwallex transfers by request id (transport error)");
          return (Result<AirwallexTransferRes[]>)e;
        }
      });
  }

  // A listing is definite only when ALL of these hold; anything else fails:
  //   - HTTP 200 exactly;
  //   - the body is a JSON object with an `items` ARRAY (a missing / null
  //     `items` is not "empty", it is an answer we do not understand);
  //   - there is no further page: `has_more` is not true, and a FULL page
  //     carries no `page_after` cursor — otherwise a transfer could sit on a
  //     page we never read (a cursor on a partial page has nothing after it);
  //   - every item has an id and a request_id that is the requested one or at
  //     least this withdrawal's (`ownerPrefix`: the filter may match by prefix;
  //     the caller judges such items under their own id) — an item of anyone
  //     else means the filter was not applied, so an empty answer could not be
  //     trusted either.
  public static Result<AirwallexTransferRes[]> ParseStrictTransferListing(int status, string body, string requestId,
    string? ownerPrefix = null, int pageSize = StrictListingPageSize)
  {
    if (status != 200)
      return new HttpRequestException($"Airwallex transfer listing answered {status}, not a definite 200.", null,
        (global::System.Net.HttpStatusCode)status);
    try
    {
      using var doc = JsonDocument.Parse(body);
      var root = doc.RootElement;
      if (root.ValueKind != JsonValueKind.Object
          || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        return new InvalidOperationException("Airwallex transfer listing has no items array; not a definite answer.");
      if (root.TryGetProperty("has_more", out var more) && more.ValueKind != JsonValueKind.False
          && more.ValueKind != JsonValueKind.Null)
        return new InvalidOperationException("Airwallex transfer listing has more pages; not a definite answer.");
      if (root.TryGetProperty("page_after", out var after) && after.ValueKind != JsonValueKind.Null
          && !(after.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(after.GetString()))
          && (after.ValueKind != JsonValueKind.String || items.GetArrayLength() >= pageSize))
        return new InvalidOperationException("Airwallex transfer listing has a next page; not a definite answer.");
      var list = new List<AirwallexTransferRes>();
      foreach (var item in items.EnumerateArray())
      {
        var t = item.ValueKind == JsonValueKind.Object ? item.Deserialize<AirwallexTransferRes>() : null;
        if (t == null || string.IsNullOrWhiteSpace(t.Id) || t.RequestId == null
            || !(string.Equals(t.RequestId, requestId, StringComparison.Ordinal)
              || (!string.IsNullOrEmpty(ownerPrefix) && t.RequestId.StartsWith(ownerPrefix, StringComparison.Ordinal))))
          return new InvalidOperationException("Airwallex transfer listing returned a transfer under another request id; not a definite answer.");
        list.Add(t);
      }
      return list.ToArray();
    }
    catch (Exception e) when (e is JsonException or InvalidOperationException or NotSupportedException)
    {
      return new InvalidOperationException("Airwallex transfer listing body could not be read; not a definite answer.", e);
    }
  }

  private Task<Result<AirwallexTransferRes?>> LookupTransfer(string path, bool isList)
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        var request = new HttpRequestMessage
        {
          Method = HttpMethod.Get,
          RequestUri = new Uri(path, UriKind.Relative),
          Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
        };
        request.Headers.Add(ApiVersionHeader, TransferApiVersion);
        try
        {
          using var response = await this.HttpClient.SendAsync(request);
          var body = await response.Content.ReadAsStringAsync();
          if ((int)response.StatusCode == 404)
            return (Result<AirwallexTransferRes?>)(AirwallexTransferRes?)null;
          if (!response.IsSuccessStatusCode)
          {
            // status only: the error body can describe the beneficiary / account
            logger.LogError(
              "Failed to look up Airwallex transfer, Status: {Status}",
              (int)response.StatusCode
            );
            return (Result<AirwallexTransferRes?>)
              new HttpRequestException(
                $"Airwallex transfer lookup failed ({(int)response.StatusCode})",
                null,
                response.StatusCode
              );
          }
          if (!isList)
            return body.ToObj<AirwallexTransferRes>().ToResult().Then(
              t => (AirwallexTransferRes?)t,
              Errors.MapNone
            );
          var list = body.ToObj<AirwallexTransferListRes>();
          return (Result<AirwallexTransferRes?>)(
            list.Items is { Length: > 0 } ? list.Items[0] : null
          );
        }
        catch (Exception e)
        {
          logger.LogError(e, "Failed to look up Airwallex transfer (transport error)");
          return (Result<AirwallexTransferRes?>)e;
        }
      });
  }

  // The ISSUING ledger: card transactions (what we spend, as opposed to the
  // financial_transactions ledger of what customers pay us) over a created-at
  // window, following page_num until has_more is false.
  //
  // The window is not optional in practice. Called with no window the endpoint
  // answers with roughly the last month only — a silent truncation that would
  // make a backfill look complete while missing everything older. Verified
  // against production: unwindowed returns 40 rows back to 13 Aug, while an
  // explicit 25 May - 11 Sep window returns 118.
  //
  // Two quirks of this endpoint, both confirmed against production and both
  // deliberately encoded here rather than left to the caller:
  //
  //   - page_size has a MINIMUM. page_size=5 is rejected with
  //     BELOW_MIN_PAGE_SIZE; 10 is accepted. 100 is used, as elsewhere.
  //   - unknown query params are IGNORED, not rejected. A misspelled window
  //     param returns 200 with the unfiltered (truncated) answer rather than
  //     an error, so the param names below were each verified to actually
  //     narrow the result set.
  public Task<Result<AirwallexIssuingTransactionRes[]>> ListIssuingTransactions(
    DateTime fromUtc,
    DateTime toUtc
  )
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        try
        {
          var from = Uri.EscapeDataString(fromUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"));
          var to = Uri.EscapeDataString(toUtc.ToString("yyyy-MM-ddTHH:mm:ssZ"));
          var items = new List<AirwallexIssuingTransactionRes>();
          var page = 0;
          while (true)
          {
            var request = new HttpRequestMessage
            {
              Method = HttpMethod.Get,
              RequestUri = new Uri(
                $"api/v1/issuing/transactions?from_created_at={from}&to_created_at={to}"
                  + $"&page_num={page}&page_size=100",
                UriKind.Relative
              ),
              Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
            };
            using var response = await this.HttpClient.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            // a 404 is "no rows in this window" — a normal empty answer
            if ((int)response.StatusCode == 404)
              return (Result<AirwallexIssuingTransactionRes[]>)items.ToArray();
            if (!response.IsSuccessStatusCode)
            {
              logger.LogError(
                "Failed to list Airwallex issuing transactions, Status: {Status}, "
                  + "Error: {Error}",
                (int)response.StatusCode,
                GatewayError.Describe(response, body)
              );
              return (Result<AirwallexIssuingTransactionRes[]>)
                GetFailure(response,
                  $"Airwallex issuing transaction listing failed ({(int)response.StatusCode}): {GatewayError.Describe(response, body)}"
                );
            }

            var list = body.ToObj<AirwallexIssuingTransactionListRes>();
            items.AddRange(list.Items ?? []);
            if (!list.HasMore || list.Items is not { Length: > 0 })
              return (Result<AirwallexIssuingTransactionRes[]>)items.ToArray();
            page++;
          }
        }
        catch (Exception e)
        {
          logger.LogError(e, "Failed to list Airwallex issuing transactions (transport error)");
          return (Result<AirwallexIssuingTransactionRes[]>)e;
        }
      });
  }

  // The account's current balance per currency (read-only; one call, no paging).
  // https://www.airwallex.com/docs/api/balances/current_balances/retrieve
  public Task<Result<AirwallexBalanceRes[]>> GetCurrentBalances()
  {
    return authenticator
      .GetToken()
      .ThenAwait(async token =>
      {
        try
        {
          var request = new HttpRequestMessage
          {
            Method = HttpMethod.Get,
            RequestUri = new Uri("api/v1/balances/current", UriKind.Relative),
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
          };
          using var response = await this.HttpClient.SendAsync(request);
          var body = await response.Content.ReadAsStringAsync();
          if (!response.IsSuccessStatusCode)
          {
            logger.LogError(
              "Failed to read Airwallex balances, Status: {Status}, Error: {Error}",
              (int)response.StatusCode,
              GatewayError.Describe(response, body)
            );
            return (Result<AirwallexBalanceRes[]>)GatewayFailure("Airwallex balances read", response);
          }
          return (Result<AirwallexBalanceRes[]>)(body.ToObj<AirwallexBalanceRes[]>() ?? []);
        }
        catch (Exception e)
        {
          logger.LogError(e, "Failed to read Airwallex balances (transport error)");
          return (Result<AirwallexBalanceRes[]>)e;
        }
      });
  }
}
