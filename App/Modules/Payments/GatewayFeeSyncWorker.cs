using App.Modules.Common;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Payment;
using Microsoft.Extensions.Options;

namespace App.Modules.Payments;

// Recurring gateway-fee sync: what the manual POST payment/gateway-fees/sync
// endpoint does, on a schedule, so fee data accrues without an admin ever
// triggering it. Each tick drains the pending backlog in bounded batches
// (the per-source gateway calls stay sequential), so the first run after a
// deploy backfills all history over a few hours. Each tick then sweeps
// account-level FEE transactions (fees billed against no movement we track —
// see GatewayAccountFeeSweep): full history on the first run, incremental
// with an overlap window after. A third sweep does the same for KTMB card
// top-ups from the issuing ledger (KtmbTopupSweep), which is where the
// partner invoice gets its blended MYR->SGD rate. Every failure is logged and
// retried on the next tick — this worker must never take the API down.
//
// It shares the Airwallex rate limit with deposits and payouts, so (see
// SingleRunnerJob / GatewayCallPacer): one pod per tick (advisory lock), a
// jittered start and interval, spaced lookups, 429 backoff, and when the
// gateway keeps throttling the tick stops — later steps included — and the
// rest waits for the next tick.
public class GatewayFeeSyncWorker(
  IServiceScopeFactory scopeFactory,
  IOptionsMonitor<BackgroundSyncOption> options,
  ILogger<GatewayFeeSyncWorker> logger
) : SingleRunnerJob(scopeFactory, options, logger)
{
  public const string LockKey = "gateway-fee-sync";

  public static readonly TimeSpan BaseInterval = TimeSpan.FromHours(1);

  protected override string JobKey => LockKey;

  protected override TimeSpan Interval => BaseInterval;

  protected override async Task Run(IServiceProvider services, CancellationToken ct)
  {
    // one pacer per tick (scoped): shared by all three steps, so once the
    // gateway keeps answering 429 the remaining steps are skipped too
    var pacer = services.GetRequiredService<GatewayCallPacer>();

    var runner = services.GetRequiredService<GatewayFeeSyncRunner>();
    var run = await runner.Drain(GatewayFeeSyncRunner.MaxBatchesPerRun, ct);
    if (run.IsSuccess())
    {
      var report = run.SuccessOrDefault();
      logger.LogInformation(
        "Gateway fee sync run complete: {Synced} synced over {Batches} batch(es), "
          + "{Missing} still missing, rate limited: {RateLimited}",
        report.Synced,
        report.Batches,
        report.Missing,
        report.RateLimited
      );
    }
    else
    {
      logger.LogError(run.FailureOrDefault(), "Gateway fee sync run failed; retrying next tick");
    }
    if (this.StopForRateLimit(pacer, "account-level fee sweep and KTMB top-up sweep"))
      return;

    // second sweep: account-level fees. Independent of the per-source
    // drain above — one failing must not stop the other.
    var sweep = services.GetRequiredService<GatewayAccountFeeSweep>();
    var swept = await sweep.Sweep(DateTime.UtcNow, ct);
    if (swept.IsSuccess())
    {
      var report = swept.SuccessOrDefault();
      logger.LogInformation(
        "Account-level gateway fee sweep complete: {Wrote} row(s) written for [{From}, {To})",
        report.Wrote,
        report.FromUtc,
        report.ToUtc
      );
    }
    else
    {
      logger.LogError(
        swept.FailureOrDefault(),
        "Account-level gateway fee sweep failed; retrying next tick"
      );
    }
    if (this.StopForRateLimit(pacer, "KTMB top-up sweep"))
      return;

    // third sweep: KTMB card top-ups from the issuing ledger. Also
    // independent — the invoice needs these for its FX rate, and losing
    // them must not cost us the fee data (or the reverse).
    var topups = services.GetRequiredService<KtmbTopupSweep>();
    var toppedUp = await topups.Sweep(DateTime.UtcNow, ct);
    if (toppedUp.IsSuccess())
    {
      var report = toppedUp.SuccessOrDefault();
      logger.LogInformation(
        "KTMB card top-up sweep complete: {Wrote} row(s) written for [{From}, {To})",
        report.Wrote,
        report.FromUtc,
        report.ToUtc
      );
    }
    else
    {
      logger.LogError(toppedUp.FailureOrDefault(), "KTMB card top-up sweep failed; retrying next tick");
    }
  }

  private bool StopForRateLimit(GatewayCallPacer pacer, string skipped)
  {
    if (!pacer.Exhausted)
      return false;
    logger.LogWarning(
      "Gateway fee sync tick stopped early: Airwallex kept answering HTTP 429; skipping {Skipped} until the next tick",
      skipped
    );
    return true;
  }
}
