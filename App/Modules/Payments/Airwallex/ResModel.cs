using System.Text.Json.Serialization;

namespace App.Modules.Payments.Airwallex;

public record AirwallexAuthTokenRes
{
  [JsonPropertyName("expires_at")]
  public string ExpiresAt { get; set; } = null!;

  [JsonPropertyName("token")]
  public string Token { get; set; } = null!;
}

public record AirwallexCreateIntentRes
{
  [JsonPropertyName("id")]
  public string Id { get; set; } = null!;

  [JsonPropertyName("request_id")]
  public Guid RequestId { get; set; }

  [JsonPropertyName("amount")]
  public decimal Amount { get; set; }

  [JsonPropertyName("currency")]
  public string Currency { get; set; } = null!;

  [JsonPropertyName("merchant_order_id")]
  public Guid MerchantOrderId { get; set; }

  [JsonPropertyName("descriptor")]
  public string Descriptor { get; set; } = null!;

  [JsonPropertyName("status")]
  public string Status { get; set; } = null!;

  [JsonPropertyName("captured_amount")]
  public decimal CapturedAmount { get; set; }

  [JsonPropertyName("created_at")]
  public string CreatedAt { get; set; } = null!;

  [JsonPropertyName("updated_at")]
  public string UpdatedAt { get; set; } = null!;

  [JsonPropertyName("available_payment_method_types")]
  public string[] AvailablePaymentMethodTypes { get; set; } = null!;

  [JsonPropertyName("client_secret")]
  public string ClientSecret { get; set; } = null!;

  [JsonPropertyName("base_amount")]
  public decimal BaseAmount { get; set; }

  [JsonPropertyName("base_currency")]
  public string BaseCurrency { get; set; } = null!;
}

public record AirwallexTransferFailureDetails
{
  [JsonPropertyName("code")] public string? Code { get; set; }
  [JsonPropertyName("message")] public string? Message { get; set; }
  public string? Description => string.Join(": ", new[] { Code, Message }.Where(x => !string.IsNullOrWhiteSpace(x))) is { Length: > 0 } text ? text : null;
}

public record AirwallexTransferRes
{
  [JsonPropertyName("failure_details")] public AirwallexTransferFailureDetails? FailureDetails { get; set; }
  [JsonPropertyName("failure_reason")] public string? FailureReason { get; set; }
  [JsonIgnore] public string? FailureDescription => FailureDetails?.Description ?? FailureReason;
  [JsonPropertyName("id")]
  public string Id { get; set; } = null!;

  [JsonPropertyName("request_id")]
  public string RequestId { get; set; } = null!;

  [JsonPropertyName("status")]
  public string Status { get; set; } = null!;

  [JsonPropertyName("short_reference_id")]
  public string? ShortReferenceId { get; set; }
}

public record AirwallexTransferListRes
{
  [JsonPropertyName("items")]
  public AirwallexTransferRes[]? Items { get; set; }
}

// Shared status classification for transfer objects, used by both the webhook
// adapter and the reconciliation lookup so the two paths can never disagree
public static class AirwallexTransferStatuses
{
  public static readonly string[] Settled = ["PAID", "SETTLED"];

  public static readonly string[] Failed = ["FAILED", "CANCELLED", "REJECTED", "RETURNED"];
}

// The slice of an Airwallex payment intent needed for fee capture: the
// gateway keys a PAYMENT's financial transactions by the payment ATTEMPT id
// (latest_payment_attempt.id), not the intent id we store, so the fee source
// resolves intent -> attempt before querying the fee ledger. A missing
// attempt just means "nothing to query yet".
public record AirwallexCardRes
{
  // Only string values of an object are read; anything else is ignored, and a
  // string that cannot be decoded (e.g. an escaped unpaired surrogate) drops
  // just that one field, never the other evidence.
  public static AirwallexCardRes? Parse(global::System.Text.Json.JsonElement? raw)
  {
    if (raw is not { ValueKind: global::System.Text.Json.JsonValueKind.Object } card)
      return null;
    string? S(string name)
    {
      try
      {
        return card.TryGetProperty(name, out var p) && p.ValueKind == global::System.Text.Json.JsonValueKind.String
          ? p.GetString()
          : null;
      }
      catch (global::System.InvalidOperationException)
      {
        return null;
      }
    }
    return new AirwallexCardRes { Brand = S("brand"), Last4 = S("last4"), Fingerprint = S("fingerprint") };
  }

  // the object at wallet.tokenized_card of a googlepay / applepay method
  public static AirwallexCardRes? ParseWallet(global::System.Text.Json.JsonElement? wallet) =>
    wallet is { ValueKind: global::System.Text.Json.JsonValueKind.Object } w
    && w.TryGetProperty("tokenized_card", out var card)
      ? Parse(card)
      : null;

  public string? Brand { get; set; }

  public string? Last4 { get; set; }

  public string? Fingerprint { get; set; }
}

public record AirwallexPaymentMethodRes
{
  [JsonPropertyName("type")]
  public string? Type { get; set; }

  // Present when the attempt paid by card (card / googlepay / applepay). Kept
  // raw and parsed tolerantly (see Card): this record is shared by the payment
  // sync and fee reads, which must never fail because card metadata has an
  // unexpected shape.
  [JsonPropertyName("card")]
  public global::System.Text.Json.JsonElement? RawCard { get; set; }

  // Airwallex documents wallet card details under <type>.tokenized_card
  [JsonPropertyName("googlepay")]
  public global::System.Text.Json.JsonElement? RawGooglePay { get; set; }

  [JsonPropertyName("applepay")]
  public global::System.Text.Json.JsonElement? RawApplePay { get; set; }

  // The card details for this method's type: wallets read their
  // tokenized_card, everything else reads `card`. Shared by the webhook, the
  // fallback lookup and the backfill so all three agree.
  [JsonIgnore]
  public AirwallexCardRes? Card =>
    string.Equals(this.Type, "googlepay", StringComparison.OrdinalIgnoreCase)
      ? AirwallexCardRes.ParseWallet(this.RawGooglePay) ?? AirwallexCardRes.Parse(this.RawCard)
    : string.Equals(this.Type, "applepay", StringComparison.OrdinalIgnoreCase)
      ? AirwallexCardRes.ParseWallet(this.RawApplePay) ?? AirwallexCardRes.Parse(this.RawCard)
    : AirwallexCardRes.Parse(this.RawCard);
}

public record AirwallexPaymentAttemptRes
{
  // Presence is evidence of a past authorization even if the attempt later failed/cancelled.
  [JsonPropertyName("authorization_code")]
  public string? AuthorizationCode { get; set; }

  [JsonPropertyName("failure_code")]
  public string? FailureCode { get; set; }

  [JsonPropertyName("failure_details")]
  public AirwallexPaymentFailureDetails? FailureDetails { get; set; }

  [JsonPropertyName("id")]
  public string Id { get; set; } = null!;

  // RECEIVED / AUTHORIZED / CAPTURE_REQUESTED / PAID / SETTLED / CANCELLED ...
  [JsonPropertyName("status")]
  public string? Status { get; set; }

  [JsonPropertyName("captured_amount")]
  public decimal CapturedAmount { get; set; }

  [JsonPropertyName("payment_method")]
  public AirwallexPaymentMethodRes? PaymentMethod { get; set; }

  // last change of the attempt (for a paying attempt: the capture, or a later
  // settlement); only dates a credit, so an unreadable value is null
  [JsonPropertyName("updated_at")]
  [JsonConverter(typeof(AirwallexLenientDateTimeConverter))]
  public DateTime? UpdatedAt { get; set; }
}

public record AirwallexPaymentAttemptListRes
{
  private bool? hasMore;

  [JsonPropertyName("has_more")]
  public bool HasMore { get => this.hasMore ?? false; set => this.hasMore = value; }

  [JsonIgnore]
  public bool HasMoreKnown => this.hasMore.HasValue;

  [JsonPropertyName("items")]
  public AirwallexPaymentAttemptRes[]? Items { get; set; }
}

public record AirwallexPaymentIntentRes
{
  private decimal? capturedAmount;

  [JsonPropertyName("id")]
  public string Id { get; set; } = null!;

  [JsonPropertyName("status")]
  public string? Status { get; set; }

  [JsonPropertyName("captured_amount")]
  public decimal CapturedAmount { get => this.capturedAmount ?? 0m; set => this.capturedAmount = value; }

  [JsonIgnore]
  public bool HasCapturedAmount => this.capturedAmount.HasValue;

  [JsonPropertyName("amount")]
  public decimal? Amount { get; set; }

  [JsonPropertyName("currency")]
  public string? Currency { get; set; }

  [JsonPropertyName("latest_payment_attempt")]
  public AirwallexPaymentAttemptRes? LatestPaymentAttempt { get; set; }

  // last change of the intent (for a SUCCEEDED one: when it succeeded, unless
  // something touched it since); only dates a credit, so an unreadable value is null
  [JsonPropertyName("updated_at")]
  [JsonConverter(typeof(AirwallexLenientDateTimeConverter))]
  public DateTime? UpdatedAt { get; set; }
}

// One Airwallex "financial transaction" — the gateway's own money-movement
// ledger, including its fee take. Field names follow the public
// financial_transactions API (id, source_id, transaction_type, amount, fee,
// net, currency, created_at); the record deliberately tolerates any extra
// fields the gateway adds, and every non-id field is defaulted so a missing
// field never throws during deserialization.
public record AirwallexFinancialTransactionRes
{
  [JsonPropertyName("id")]
  public string Id { get; set; } = null!;

  [JsonPropertyName("source_id")]
  public string? SourceId { get; set; }

  [JsonPropertyName("transaction_type")]
  public string? TransactionType { get; set; }

  [JsonPropertyName("status")]
  public string? Status { get; set; }

  [JsonPropertyName("amount")]
  public decimal Amount { get; set; }

  [JsonPropertyName("fee")]
  public decimal Fee { get; set; }

  [JsonPropertyName("net")]
  public decimal Net { get; set; }

  [JsonPropertyName("currency")]
  public string Currency { get; set; } = string.Empty;

  [JsonPropertyName("created_at")]
  [JsonConverter(typeof(AirwallexDateTimeConverter))]
  public DateTime CreatedAt { get; set; }
}

public record AirwallexFinancialTransactionListRes
{
  [JsonPropertyName("has_more")]
  public bool HasMore { get; set; }

  [JsonPropertyName("items")]
  public AirwallexFinancialTransactionRes[]? Items { get; set; }
}

public record AirwallexRefundRes
{
  [JsonPropertyName("id")]
  public string Id { get; set; } = null!;

  [JsonPropertyName("request_id")]
  public string RequestId { get; set; } = null!;

  [JsonPropertyName("payment_intent_id")]
  public string PaymentIntentId { get; set; } = null!;

  [JsonPropertyName("amount")]
  public decimal Amount { get; set; }

  [JsonPropertyName("status")]
  public string Status { get; set; } = null!;

  // Acquirer Reference Number: the card network's own handle on the refund,
  // and the only identifier a card issuer (or a tax auditor) can trace the
  // money back with. Nullable on purpose — the gateway publishes it only once
  // the refund SETTLES, so a freshly-created refund legitimately has none.
  [JsonPropertyName("acquirer_reference_number")]
  public string? AcquirerReferenceNumber { get; set; }

  // When the refund was created at the gateway. Only the LIST endpoint is
  // filtered on it, and the reconciliation matcher scores a candidate
  // withdrawal by how close its timestamps sit to this — so it is read, not
  // merely carried. Nullable: the single-refund lookup paths never needed it
  // and their fakes do not set it.
  [JsonPropertyName("created_at")]
  [JsonConverter(typeof(AirwallexNullableDateTimeConverter))]
  public DateTime? CreatedAt { get; set; }

  // Last state change. For a SETTLED refund this is the closest thing the list
  // endpoint offers to a settlement time — the single-refund object carries no
  // settled_at at all.
  [JsonPropertyName("updated_at")]
  [JsonConverter(typeof(AirwallexNullableDateTimeConverter))]
  public DateTime? UpdatedAt { get; set; }

  [JsonPropertyName("currency")]
  public string? Currency { get; set; }
}

// The gateway's error envelope on a rejected request. Only the two fields a
// refund-create diagnostic carries are declared; both may be absent.
public record AirwallexErrorRes
{
  [JsonPropertyName("code")]
  public string? Code { get; set; }

  [JsonPropertyName("message")]
  public string? Message { get; set; }
}

// One page of the refunds listing. Same envelope as the financial-transaction
// listing: has_more drives the page_num walk.
public record AirwallexRefundListRes
{
  [JsonPropertyName("has_more")]
  public bool HasMore { get; set; }

  [JsonPropertyName("items")]
  public AirwallexRefundRes[]? Items { get; set; }
}

// Shared status classification for refund objects (webhook adapter and
// reconciliation lookup). Refund events are refund.received / accepted /
// settled / failed — SETTLED is the only terminal success, FAILED the only
// terminal failure; RECEIVED / ACCEPTED are in flight.
public static class AirwallexRefundStatuses
{
  public static readonly string[] Settled = ["SETTLED", "SUCCEEDED"];

  public static readonly string[] Failed = ["FAILED", "CANCELLED"];
}

// One row of the Airwallex ISSUING ledger — a card transaction, i.e. money we
// spent, as opposed to AirwallexFinancialTransactionRes which is money that
// moved through our merchant account. Only the fields the KTMB top-up sweep
// reads are declared; the gateway sends around thirty more (risk details,
// network ids, digital wallet tokens) and extras are tolerated.
//
// The amount pair is the point of this record. transaction_amount is what the
// merchant charged in their own currency (MYR for KTMB), billing_amount is
// what Airwallex billed our account in SGD. Their ratio is the realised FX
// rate. Both post NEGATIVE for spending; the domain normalises the sign.
public record AirwallexIssuingTransactionRes
{
  [JsonPropertyName("transaction_id")]
  public string TransactionId { get; set; } = null!;

  // Settlement time. Present on every production row observed, but nullable
  // because the gateway documents it as absent until a transaction clears —
  // the adapter falls back to transaction_date rather than dropping the row.
  [JsonPropertyName("posted_date")]
  [JsonConverter(typeof(AirwallexNullableDateTimeConverter))]
  public DateTime? PostedDate { get; set; }

  // When the card was presented — always present, so it is the fallback
  [JsonPropertyName("transaction_date")]
  [JsonConverter(typeof(AirwallexNullableDateTimeConverter))]
  public DateTime? TransactionDate { get; set; }

  [JsonPropertyName("transaction_amount")]
  public decimal TransactionAmount { get; set; }

  [JsonPropertyName("transaction_currency")]
  public string? TransactionCurrency { get; set; }

  [JsonPropertyName("billing_amount")]
  public decimal BillingAmount { get; set; }

  [JsonPropertyName("billing_currency")]
  public string? BillingCurrency { get; set; }

  // APPROVED or FAILED. Failed attempts cost nothing and must not enter the
  // FX blend.
  [JsonPropertyName("status")]
  public string? Status { get; set; }

  // AUTHORIZATION (a hold, at an estimated amount) or CLEARING (the amount
  // actually billed). Counting both would double every top-up.
  [JsonPropertyName("transaction_type")]
  public string? TransactionType { get; set; }

  [JsonPropertyName("merchant")]
  public AirwallexIssuingMerchantRes? Merchant { get; set; }
}

public record AirwallexIssuingMerchantRes
{
  [JsonPropertyName("name")]
  public string? Name { get; set; }
}

// One page of the issuing listing. Same envelope as the financial-transaction
// listing: has_more drives the page_num walk.
public record AirwallexIssuingTransactionListRes
{
  [JsonPropertyName("has_more")]
  public bool HasMore { get; set; }

  [JsonPropertyName("items")]
  public AirwallexIssuingTransactionRes[]? Items { get; set; }
}

// GET /api/v1/balances/current: one row per currency held on the account
public record AirwallexBalanceRes
{
  [JsonPropertyName("currency")]
  public string Currency { get; set; } = null!;

  [JsonPropertyName("available_amount")]
  public decimal AvailableAmount { get; set; }

  [JsonPropertyName("pending_amount")]
  public decimal PendingAmount { get; set; }

  [JsonPropertyName("total_amount")]
  public decimal TotalAmount { get; set; }
}
