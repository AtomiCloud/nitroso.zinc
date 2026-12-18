using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

public class PaymentOption
{
  public const string Key = "Payment";

  public AirwallexOption Airwallex { get; set; } = new();
}

public class AirwallexOption
{
  [Required, Url]
  public string BaseAddress { get; set; } = string.Empty;

  [Required, MinLength(1)]
  public string ClientId { get; set; } = string.Empty;

  [Required, MinLength(1)]
  public string ApiKey { get; set; } = string.Empty;

  // Explicit, documented opt-in for a NON-production landscape to use the
  // live Airwallex API (owner decision 2026-12-18: BB staging/pikachu runs on
  // live keys). Production (raichu) never needs it. Anything else without it
  // refuses to start against live (AirwallexEnvironmentGuard).
  public bool AllowLive { get; set; } = false;

  [Required, MaxLength(1)]
  public string WebhookKey { get; set; } = string.Empty;
}
