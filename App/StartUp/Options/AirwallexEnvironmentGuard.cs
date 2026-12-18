namespace App.StartUp.Options;

// Real money moves only in production. Every non-production landscape must
// talk to the Airwallex DEMO API, so a staging Approve can never send a live
// payout even if live credentials end up in its secrets (it happened: BB
// staging shipped with prod keys and the live base address).
public static class AirwallexEnvironmentGuard
{
  public const string ProductionLandscape = "raichu";
  public const string DemoHost = "api-demo.airwallex.com";

  public const string Message =
    "The LIVE Airwallex API is only allowed in the raichu (production) landscape or with Payment.Airwallex.AllowLive = true (explicit opt-in); "
    + "set HttpClient.Airwallex.BaseAddress and Payment.Airwallex.BaseAddress to https://api-demo.airwallex.com";

  // Any airwallex.com host other than the demo one counts as live (covers
  // api.airwallex.com, a trailing-dot FQDN, and any other live subdomain).
  public static bool IsLive(string? baseAddress)
  {
    if (!Uri.TryCreate(baseAddress, UriKind.Absolute, out var u))
      return false;
    var host = u.Host.TrimEnd('.').ToLowerInvariant();
    var airwallex = host == "airwallex.com" || host.EndsWith(".airwallex.com", StringComparison.Ordinal);
    return airwallex && host != DemoHost;
  }

  // Production must be confirmed by BOTH the bound config and the LANDSCAPE
  // environment variable the deployment sets, so a stray config override in a
  // non-prod deployment cannot unlock the live API.
  public static bool IsProduction(string? configLandscape, string? envLandscape) =>
    string.Equals(configLandscape, ProductionLandscape, StringComparison.OrdinalIgnoreCase)
    && string.Equals(envLandscape, ProductionLandscape, StringComparison.OrdinalIgnoreCase);

  // The only non-production landscape the owner allowed onto live (BB
  // staging); AllowLive is ignored anywhere else, so a stray config/secret
  // override cannot unlock live on another landscape.
  public const string LiveOptInLandscape = "pikachu";

  public static bool OptedIn(string? configLandscape, string? envLandscape, bool allowLive) =>
    allowLive
    && string.Equals(configLandscape, LiveOptInLandscape, StringComparison.OrdinalIgnoreCase)
    && string.Equals(envLandscape, LiveOptInLandscape, StringComparison.OrdinalIgnoreCase);

  public static bool IsAllowed(string? configLandscape, string? envLandscape, bool allowLive, params string?[] baseAddresses) =>
    IsProduction(configLandscape, envLandscape) || OptedIn(configLandscape, envLandscape, allowLive) || !baseAddresses.Any(IsLive);
}
