using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

public class PaymentOption
{
  public const string Key = "Payment";

  public AirwallexOption Airwallex { get; set; } = new();

  // The smallest top-up (payment intent) a customer can create, in SGD. Default 5.00 keeps
  // production as it always was; staging lowers it (radon values.<landscape>.yaml) so live
  // tests on the shared Airwallex account cost less. This is the hard server minimum.
  // Exposed read-only to clients by GET Payment/limits so the Top up sheet agrees with it.
  [Range(0.01, 999.99)]
  public decimal MinDepositAmount { get; set; } = 5.00m;

  // Hosted checkout method minimums, advertised to the UI. Null inherits the hard
  // minimum. Card includes Google Pay and Apple Pay. The HPP methods parameter is
  // browser-controlled; these are NOT server-side per-method enforcement.
  [Range(0.01, 999.99)]
  public decimal? MinDepositAmountCard { get; set; }

  [Range(0.01, 999.99)]
  public decimal? MinDepositAmountPayNow { get; set; }

  // BunnyBooker wind-down kill switch (Payment:DepositsEnabled). Default true: nothing changes
  // until radon sets it to false. When false, POST Payment/{walletId} (the only way to start a
  // top-up: card, Google Pay, Apple Pay and PayNow all go through it) answers 409
  // deposits_disabled. Payments started earlier still complete: webhook, sync, reconcile and
  // auto-credit never read this. Withdrawals and admin routes are untouched.
  // Exposed to clients by GET Payment/limits (depositsEnabled).
  public bool DepositsEnabled { get; set; } = true;

  public decimal CardMinimum() => this.MinDepositAmountCard ?? this.MinDepositAmount;

  public decimal PayNowMinimum() => this.MinDepositAmountPayNow ?? this.MinDepositAmount;

  public bool HasValidMethodMinimums() =>
    IsValidMinDeposit(this.CardMinimum()) && IsValidMinDeposit(this.PayNowMinimum())
    && this.CardMinimum() >= this.MinDepositAmount && this.PayNowMinimum() >= this.MinDepositAmount;

  // whole cents, at most 999.99 (CreatePaymentReqValidator caps an amount at PrecisionScale(5, 2))
  public static bool IsValidMinDeposit(decimal min) =>
    min >= 0.01m && min <= 999.99m && decimal.Round(min, 2) == min;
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
