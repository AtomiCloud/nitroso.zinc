using System.Globalization;
using System.Text;
using Domain.Payment;

namespace Domain.Withdrawal.Pieces;

public enum QuoteTokenCheck
{
  // fresh, and the re-computed quote has the same hash
  Valid,

  // not a token this code issued
  Malformed,

  // older than QuoteToken.Lifetime (or dated in the future)
  Expired,

  // the money, rails, fee, pieces or verified flags changed since the quote
  Changed,
}

// The opaque `quoteHash` of a quote:
//
//   quoteHash = base64url( issuedAtUnix | base64url(SHA-256(canonical quote)) )
//
// The canonical serialisation (WithdrawalQuoter) covers the user, the issue
// time, the normalised picks, every computed leg, the fee spec and each picked
// piece's available / rails / verified flag. Because the issue time is both
// readable here AND hashed, a client cannot extend a quote's life: moving the
// time changes the hash a re-quote produces.
//
// To verify a quote (Z6 create): parse the token for its issue time, check it
// is fresh, re-quote the same picks with QuoteInput.IssuedAt = that time and
// compare hashes — WithdrawalQuoter.Check does exactly that.
//
// This is integrity + freshness, not authentication: the token is not secret
// or signed, anyone can mint one, but one only verifies against a quote that
// really has the same content (which is recomputed server side).
public static class QuoteToken
{
  public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

  // tolerated clock skew for a token dated in the future
  private static readonly TimeSpan Skew = TimeSpan.FromMinutes(1);

  public static string Encode(DateTime issuedAt, string hash) =>
    Base64Url.Encode(
      Encoding.UTF8.GetBytes(
        string.Concat(UnixSeconds(issuedAt).ToString(CultureInfo.InvariantCulture), "|", hash)
      )
    );

  public static bool TryParse(string? token, out DateTime issuedAt, out string hash)
  {
    issuedAt = default;
    hash = string.Empty;
    if (string.IsNullOrWhiteSpace(token) || !Base64Url.TryDecode(token.Trim(), out var bytes))
      return false;
    string raw;
    try
    {
      raw = new UTF8Encoding(false, true).GetString(bytes);
    }
    catch (ArgumentException)
    {
      return false;
    }
    var bar = raw.IndexOf('|');
    if (
      bar <= 0
      || bar == raw.Length - 1
      || !long.TryParse(raw[..bar], NumberStyles.None, CultureInfo.InvariantCulture, out var unix)
      || unix > DateTimeOffset.MaxValue.ToUnixTimeSeconds() / 2
    )
      return false;
    issuedAt = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
    hash = raw[(bar + 1)..];
    return true;
  }

  public static bool IsFresh(DateTime issuedAt, DateTime now)
  {
    var age = now - issuedAt;
    return age <= Lifetime && age >= -Skew;
  }

  public static long UnixSeconds(DateTime utc) =>
    new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();
}
