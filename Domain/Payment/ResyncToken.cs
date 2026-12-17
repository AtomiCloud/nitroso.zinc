using System.Globalization;
using System.Text;

namespace Domain.Payment;

// What an apply must echo from a dry run of the SAME page.
//
//   token = base64url( issuedAtUnix | scope | cursor | pageSize | planHash )
//
// An apply is accepted only when the token is at most 30 minutes old, names
// the same scope / cursor / pageSize as the request, and its planHash equals
// the hash of a FRESH plan of that page (see PaymentSync.PlanHash).
//
// This is integrity + freshness, NOT authentication: the token is not signed
// or secret, anyone who can call the endpoint can mint one by hand. Who may
// call the endpoint is decided by the admin-only authorisation policy.
// Its job is to stop a stale or mismatched diff from being applied.
public record ResyncTokenData(
  DateTimeOffset IssuedAt,
  string Scope,
  string Cursor,
  int PageSize,
  string PlanHash
);

public static class ResyncToken
{
  public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(30);

  // tolerated clock skew for a token that claims to come from the future
  private static readonly TimeSpan Skew = TimeSpan.FromMinutes(1);

  public static string Issue(
    DateTimeOffset now,
    string scope,
    string? cursor,
    int pageSize,
    string planHash
  )
  {
    var raw = string.Join(
      '|',
      now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
      scope,
      cursor ?? string.Empty,
      pageSize.ToString(CultureInfo.InvariantCulture),
      planHash
    );
    return Base64Url.Encode(Encoding.UTF8.GetBytes(raw));
  }

  // the scope may itself contain '|' (a user id), so the fixed-shape fields
  // are peeled from both ends and the middle is the scope
  public static bool TryParse(string? token, out ResyncTokenData data)
  {
    data = null!;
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

    var first = raw.IndexOf('|');
    var last = raw.LastIndexOf('|');
    if (first < 0 || last <= first)
      return false;
    var beforeLast = raw.LastIndexOf('|', last - 1);
    if (beforeLast <= first)
      return false;
    var beforeBeforeLast = raw.LastIndexOf('|', beforeLast - 1);
    if (beforeBeforeLast < first)
      return false;
    // scope lives between `first` and `beforeBeforeLast`
    if (
      !long.TryParse(raw[..first], NumberStyles.None, CultureInfo.InvariantCulture, out var unix)
      || !int.TryParse(
        raw[(beforeLast + 1)..last],
        NumberStyles.None,
        CultureInfo.InvariantCulture,
        out var pageSize
      )
    )
      return false;
    try
    {
      data = new ResyncTokenData(
        DateTimeOffset.FromUnixTimeSeconds(unix),
        raw[(first + 1)..beforeBeforeLast],
        raw[(beforeBeforeLast + 1)..beforeLast],
        pageSize,
        raw[(last + 1)..]
      );
      return true;
    }
    catch (ArgumentOutOfRangeException)
    {
      return false;
    }
  }

  public static bool IsFresh(ResyncTokenData data, DateTimeOffset now)
  {
    var age = now - data.IssuedAt;
    return age <= MaxAge && age >= -Skew;
  }
}

// a wallet id as an opaque page cursor
public static class ResyncCursor
{
  public static string Encode(Guid walletId) => Base64Url.Encode(walletId.ToByteArray());

  public static bool TryDecode(string? cursor, out Guid walletId)
  {
    walletId = default;
    if (!Base64Url.TryDecode(cursor ?? string.Empty, out var bytes) || bytes.Length != 16)
      return false;
    walletId = new Guid(bytes);
    return true;
  }
}

internal static class Base64Url
{
  public static string Encode(byte[] bytes) =>
    Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

  public static bool TryDecode(string s, out byte[] bytes)
  {
    bytes = [];
    if (s.Length == 0 || s.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
      return false;
    var b64 = s.Replace('-', '+').Replace('_', '/');
    b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
    try
    {
      bytes = Convert.FromBase64String(b64);
      return true;
    }
    catch (FormatException)
    {
      return false;
    }
  }
}
