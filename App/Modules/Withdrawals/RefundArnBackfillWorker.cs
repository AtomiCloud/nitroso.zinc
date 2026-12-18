using App.Modules.Common;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;

namespace App.Modules.Withdrawals;

// Recurring Acquirer Reference Number backfill for settled card refunds.
// ARN capture happens on the settle path, but every fragment settled before
// that existed has a blank refund_arns slot in the tax export — and the
// gateway forgets a refund 2 years after creation, so the gap only widens.
// Each tick drains a bounded slice of that backlog with sequential gateway
// lookups, so the first runs after a deploy fill in history over a few hours.
// Every failure is logged and retried next tick — this worker must never take
// the API down. One pod per tick, jittered, paced and 429-aware (see
// SingleRunnerJob / GatewayCallPacer).
public class RefundArnBackfillWorker(
  IServiceScopeFactory scopeFactory,
  IOptionsMonitor<BackgroundSyncOption> options,
  ILogger<RefundArnBackfillWorker> logger
) : SingleRunnerJob(scopeFactory, options, logger)
{
  public const string LockKey = "refund-arn-backfill";

  public static readonly TimeSpan BaseInterval = TimeSpan.FromHours(1);

  protected override string JobKey => LockKey;

  protected override TimeSpan Interval => BaseInterval;

  protected override async Task Run(IServiceProvider services, CancellationToken ct)
  {
    var runner = services.GetRequiredService<RefundArnBackfillRunner>();
    var run = await runner.Drain(DateTime.UtcNow, RefundArnBackfillRunner.MaxBatchesPerRun, ct);
    if (run.IsSuccess())
    {
      var report = run.SuccessOrDefault();
      logger.LogInformation(
        "Refund ARN backfill complete: {Captured} captured of {Scanned} scanned over "
          + "{Batches} batch(es), {Pending} still awaiting an ARN, {Unbackfillable} "
          + "permanently unbackfillable (settled beyond the gateway's retention window), "
          + "rate limited: {RateLimited}",
        report.Captured,
        report.Scanned,
        report.Batches,
        report.Pending,
        report.Unbackfillable,
        report.RateLimited
      );
    }
    else
    {
      logger.LogError(run.FailureOrDefault(), "Refund ARN backfill run failed; retrying next tick");
    }
  }
}
