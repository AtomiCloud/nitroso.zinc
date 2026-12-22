using App.Modules.Common;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;

namespace App.Modules.Withdrawals;

// Durable retry of the withdrawal MONEY emails (Completed, details required, upgrade-cancelled, re-made, card refund
// returned / refused). Every such email is claimed once (a column on its withdrawal / leg) and then sent. If the mail
// server DEFINITELY refuses, the claim is released and a row in WithdrawalEmailDeliveries says when to try again
// (1 min, 5 min, 30 min, 2 h, 6 h, then every 12 h, for 3 days: WithdrawalEmailRetryPolicy). This worker, on ONE pod
// (SingleRunnerJob: advisory lock + shared last-run time), sends what is due. Pods restart: nothing is in memory.
//   - each retry re-renders from the CURRENT state, behind the same once-only claim, and is dropped (reason logged)
//     when the withdrawal has left the state the email describes (reversed, cancelled...): WithdrawalEmailOwed;
//   - after the last try the row is GaveUp: an audit row (withdrawal.email_gave_up) and an error log;
//   - UNCERTAIN outcomes are never resent: a send whose answer is unknown (a timeout, a dropped connection) keeps its
//     claim and is flagged (withdrawal.email_uncertain). The same flag covers a pod that died between the claim and
//     the answer: its row is still Sending after StaleSendingAfter.
// SMTP has no idempotency protocol, so exactly-once delivery is impossible: this is at-most-once with retry only
// when the failure proves nothing was delivered.
public class WithdrawalEmailRetryWorker(
  IServiceScopeFactory scopeFactory,
  IOptionsMonitor<BackgroundSyncOption> options,
  IOptionsMonitor<AppOption> app,
  ILogger<WithdrawalEmailRetryWorker> logger,
  TimeProvider? time = null
) : SingleRunnerJob(scopeFactory, options, logger)
{
  public const string LockKey = "withdrawal-email-retry";

  private readonly TimeProvider time = time ?? TimeProvider.System;

  protected override string JobKey => LockKey;

  protected override TimeSpan Interval => TimeSpan.FromSeconds(Settings(app.CurrentValue.EmailRetry).IntervalSeconds);

  // nested options are not annotation-validated at startup: clamp here
  public static EmailRetryOption Settings(EmailRetryOption? o)
  {
    o ??= new EmailRetryOption();
    return new EmailRetryOption
    {
      Enabled = o.Enabled,
      IntervalSeconds = Math.Clamp(o.IntervalSeconds, 10, 3600),
      MaxPerRun = Math.Clamp(o.MaxPerRun, 1, 500),
    };
  }

  protected override async Task Run(IServiceProvider services, CancellationToken ct)
  {
    var o = Settings(app.CurrentValue.EmailRetry);
    if (!o.Enabled)
    {
      logger.LogDebug("Withdrawal email retry skipped: App:EmailRetry:Enabled is off");
      return;
    }
    var now = this.time.GetUtcNow().UtcDateTime;
    var store = services.GetRequiredService<IWithdrawalEmailDeliveryStore>();
    var stale = await store.FlagStale(now - WithdrawalEmailRetryPolicy.StaleSendingAfter, o.MaxPerRun);
    var due = await store.Due(now, o.MaxPerRun);
    if (due.Count == 0 && stale.Count == 0) return;
    var tally = new Dictionary<string, int>();
    foreach (var row in due)
    {
      ct.ThrowIfCancellationRequested();
      string outcome;
      try
      {
        await using var scope = scopeFactory.CreateAsyncScope();
        outcome = await scope.ServiceProvider.GetRequiredService<IWithdrawalEmailRetrier>().Retry(row);
      }
      catch (Exception e) when (e is not OperationCanceledException)
      {
        logger.LogWarning("Withdrawal email retry of {Kind} for {WithdrawalId} crashed ({Failure}); the next tick tries again",
          row.Key.Kind, row.Key.WithdrawalId, e.GetType().Name);
        outcome = "crashed";
      }
      tally[outcome] = tally.GetValueOrDefault(outcome) + 1;
    }
    logger.LogInformation("Withdrawal email retry: {Due} due, {Stale} flagged as interrupted: {Tally}", due.Count, stale.Count,
      string.Join(", ", tally.OrderBy(t => t.Key).Select(t => $"{t.Key}={t.Value}")));
  }
}
