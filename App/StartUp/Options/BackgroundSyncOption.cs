using System.ComponentModel.DataAnnotations;
using Domain.Payment;

namespace App.StartUp.Options;

// Scheduling and gateway pacing of the Airwallex background jobs (gateway-fee
// sync + sweeps, refund ARN backfill). They share the Airwallex account's rate
// limit with deposits and admin payouts, so they must stay gentle:
//   - each tick runs on ONE pod only (Postgres advisory lock per job)
//   - the first tick waits a random InitialDelayMinSeconds..MaxSeconds after
//     startup, so a rollout of N fresh pods does not fire N syncs at once
//   - every interval is jittered by +/- IntervalJitterPercent
//   - lookups are spaced by GatewayCallSpacingMs; a 429 is retried after
//     Retry-After (else 1 s, 2 s, 4 s) at most RateLimitMaxRetries times,
//     then the tick stops early and the rest waits for the next tick
public class BackgroundSyncOption
{
  public const string Key = "BackgroundSync";

  [Range(0, 86400)]
  public int InitialDelayMinSeconds { get; set; } = 120;

  [Range(0, 86400)]
  public int InitialDelayMaxSeconds { get; set; } = 600;

  [Range(0, 50)]
  public int IntervalJitterPercent { get; set; } = 10;

  [Range(0, 60000)]
  public int GatewayCallSpacingMs { get; set; } = 100;

  [Range(0, 10)]
  public int RateLimitMaxRetries { get; set; } = 3;

  [Range(0, 60000)]
  public int RateLimitBaseBackoffMs { get; set; } = 1000;

  // a Retry-After longer than this stops the tick instead of being waited out
  [Range(0, 3600)]
  public int MaxRetryAfterSeconds { get; set; } = 60;

  public GatewayPacing ToPacing() =>
    new()
    {
      Spacing = TimeSpan.FromMilliseconds(this.GatewayCallSpacingMs),
      MaxRetries = this.RateLimitMaxRetries,
      BaseBackoff = TimeSpan.FromMilliseconds(this.RateLimitBaseBackoffMs),
      MaxRetryAfter = TimeSpan.FromSeconds(this.MaxRetryAfterSeconds),
    };
}
