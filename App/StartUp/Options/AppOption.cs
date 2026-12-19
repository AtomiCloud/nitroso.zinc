using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

public class AppOption
{
  public const string Key = "App";

  public bool WalletPiecesEnabled { get; set; } = false;

  // the automatic reconcile of in-flight payouts (ReconcileWorker); on unless switched off
  public AutoReconcileOption AutoReconcile { get; set; } = new();

  [Required, MinLength(2)]
  public string Landscape { get; set; } = string.Empty;

  [Required, MinLength(2)]
  public string Platform { get; set; } = string.Empty;

  [Required, MinLength(2)]
  public string Service { get; set; } = string.Empty;

  [Required, MinLength(2)]
  public string Module { get; set; } = string.Empty;

  [Required, RegularExpression(@"\d+\.\d+\.\d+")]
  public string Version { get; set; } = string.Empty;

  [Required]
  public bool GenerateConfig { get; set; } = true;

  [Required]
  public bool EnableSwagger { get; set; } = true;

  [Required, MinLength(1)]
  public string DefaultCors { get; set; } = string.Empty;

  [Required, AllowedValues("Server", "Migration")]
  public string Mode { get; set; } = string.Empty;
}

// App:AutoReconcile — the ReconcileWorker. One pod runs a cycle every IntervalSeconds (fleet-wide), looking
// first at open deposits (created MinAgeSeconds .. DepositMaxAgeHours ago, never credited), then at in-flight
// payouts sent at least MinAgeSeconds ago (the webhook and the approve get the first go), at
// most MaxPerRun per cycle and MaxPerMinute per minute, ItemSpacingMs apart. A payout that keeps answering
// "still in flight" is looked at less often: FreeMisses looks at the normal cadence, then doubling up to
// MaxBackoffMinutes. Out-of-range values are clamped by the worker (nested options are not annotation-validated).
public class AutoReconcileOption
{
  public bool Enabled { get; set; } = true;

  [Range(10, 3600)]
  public int IntervalSeconds { get; set; } = 60;

  [Range(0, 86400)]
  public int MinAgeSeconds { get; set; } = 30;

  [Range(1, 500)]
  public int MaxPerRun { get; set; } = 50;

  [Range(1, 600)]
  public int MaxPerMinute { get; set; } = 60;

  [Range(0, 10000)]
  public int ItemSpacingMs { get; set; } = 250;

  [Range(0, 100)]
  public int FreeMisses { get; set; } = 3;

  [Range(1, 1440)]
  public int MaxBackoffMinutes { get; set; } = 30;

  // deposits: payment intents older than this are never looked at again (Airwallex intents expire)
  [Range(1, 720)]
  public int DepositMaxAgeHours { get; set; } = 72;
}
