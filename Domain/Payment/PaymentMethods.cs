namespace Domain.Payment;

// The payment method of one money-taking attempt, in the shape stored on
// Payments (Method / CardBrand / CardLast4 / CardFingerprint).
public record CapturedMethod(
  string Method,
  string? CardBrand = null,
  string? CardLast4 = null,
  string? CardFingerprint = null
);

// Airwallex payment_method.type -> the stored Payments.Method value.
//
//   card      -> card
//   paynow    -> pay_now
//   googlepay -> googlepay
//   applepay  -> card      (a wallet over a card; same lot source)
//   anything else -> stored lowercase as-is (PaymentSource.FromMethod maps it
//                    to Unknown, so the wallet-pieces backfill flags it)
//
// The column is varchar(32): an over-long type is cut, never allowed to make
// the write (and so the credit) fail.
public static class PaymentMethods
{
  public const string Card = "card";
  public const string PayNow = "pay_now";
  public const string GooglePay = "googlepay";

  private const int MethodMax = 32;
  private const int BrandMax = 32;
  private const int Last4Max = 4;
  private const int FingerprintMax = 256;

  public static string? Normalise(string? gatewayType)
  {
    var t = gatewayType?.Trim().ToLowerInvariant();
    // gateway text is untrusted: anything outside [a-z0-9_.-] (control or NUL
    // characters, which Postgres rejects, spaces, separators) is "no method",
    // never a failed write
    if (string.IsNullOrEmpty(t) || !t.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
      return null;
    return t switch
    {
      "card" => Card,
      "paynow" => PayNow,
      "googlepay" => GooglePay,
      "applepay" => Card,
      _ => t.Length > MethodMax ? t[..MethodMax] : t,
    };
  }

  // null when the gateway stated no method type. Card details are kept only
  // when present, and are sanitised to the column sizes.
  public static CapturedMethod? From(
    string? gatewayType,
    string? brand,
    string? last4,
    string? fingerprint
  )
  {
    var method = Normalise(gatewayType);
    if (method is null)
      return null;
    return new CapturedMethod(
      method,
      Clean(brand, BrandMax, extra: " _-."),
      Digits4(last4),
      Clean(fingerprint, FingerprintMax, extra: "_-.=+/")
    );
  }

  // printable ASCII from a small allow-list, cut to the column size; anything
  // else (NUL / control characters, '|' used by the plan hash, ...) is dropped
  private static string? Clean(string? v, int max, string extra)
  {
    var t = v?.Trim();
    if (string.IsNullOrEmpty(t) || !t.All(c => char.IsAsciiLetterOrDigit(c) || extra.Contains(c)))
      return null;
    return t.Length > max ? t[..max] : t;
  }

  // last4 is exactly four digits or nothing: a malformed value is dropped
  private static string? Digits4(string? v)
  {
    var t = v?.Trim();
    return t is { Length: Last4Max } && t.All(char.IsAsciiDigit) ? t : null;
  }
}

// Looks up the money-taking attempt's method of an intent at the gateway (GET
// only). Never throws (cancellation aside); null = unknown (read failed, no
// money-taking attempt, no method type).
public interface IPaymentMethodLookup
{
  Task<CapturedMethod?> ForIntent(string intentId, CancellationToken ct = default);
}
