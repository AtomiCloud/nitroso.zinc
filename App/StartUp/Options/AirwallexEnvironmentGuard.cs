namespace App.StartUp.Options;

// Real money moves only in production. Every non-production landscape must
// talk to the Airwallex DEMO API, so a staging Approve can never send a live
// payout even if live credentials end up in its secrets (it happened: BB
// staging shipped with prod keys and the live base address).
public static class AirwallexEnvironmentGuard
{
  public const string ProductionLandscape = "raichu";
  public const string LiveHost = "api.airwallex.com";

  public const string Message =
    "The LIVE Airwallex API (https://api.airwallex.com) is only allowed in the raichu (production) landscape; "
    + "set HttpClient.Airwallex.BaseAddress and Payment.Airwallex.BaseAddress to https://api-demo.airwallex.com";

  public static bool IsLive(string? baseAddress) =>
    Uri.TryCreate(baseAddress, UriKind.Absolute, out var u)
    && string.Equals(u.Host, LiveHost, StringComparison.OrdinalIgnoreCase);

  public static bool IsAllowed(string? landscape, params string?[] baseAddresses) =>
    string.Equals(landscape, ProductionLandscape, StringComparison.OrdinalIgnoreCase)
    || !baseAddresses.Any(IsLive);
}
