using App.Modules.Common;
using App.StartUp.Options;
using Domain.Payment;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.Extensions.Options;

namespace App.Modules.Withdrawals;

// #14: tin's sweep only lists Processing withdrawals, so a refund that settles AFTER its leg went back to
// the wallet (the withdrawal is Rejected / Completed by then) would never be looked at again. Each tick
// re-reconciles, newest first, the withdrawals that still have a returned, cancelled or hand-paid card
// attempt inside the bounded watch window (WithdrawalLegService.LateWatchWindow) - a settled refund is parked
// for finance, a still failed one is left alone - plus withdrawals already parked by a late settlement that
// still have a card leg moving. Approve also reads a wallet's recent returns itself before any money moves.
// Gateway reads only; every failure is logged and retried next tick. Inert while App:WalletPiecesEnabled is off
// (nothing is listed, no gateway is called), and paced + 429-aware like the other background jobs (SingleRunnerJob /
// GatewayCallPacer): the tick stops as soon as the gateway keeps answering 429.
public class LateSettlementWatchWorker(
  IServiceScopeFactory scopeFactory,
  IOptionsMonitor<BackgroundSyncOption> options,
  ILogger<LateSettlementWatchWorker> logger
) : SingleRunnerJob(scopeFactory, options, logger)
{
  public const string LockKey = "late-settlement-watch";
  public static readonly TimeSpan BaseInterval = TimeSpan.FromHours(6);
  public const int MaxPerRun = 100;

  protected override string JobKey => LockKey;
  protected override TimeSpan Interval => BaseInterval;

  protected override async Task Run(IServiceProvider services, CancellationToken ct)
  {
    if (!services.GetRequiredService<IWithdrawalPiecesConfig>().Enabled)
    {
      logger.LogDebug("Late-settlement watch skipped: wallet pieces are disabled");
      return;
    }
    var watch = services.GetRequiredService<ILateSettlementWatch>();
    var legs = services.GetRequiredService<IWithdrawalLegService>();
    var pacer = services.GetRequiredService<GatewayCallPacer>();
    var listed = await watch.RecentlyReturnedWithdrawalIds(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow, MaxPerRun);
    if (listed.IsFailure())
    {
      logger.LogError(listed.FailureOrDefault(), "Late-settlement watch could not list withdrawals; retrying next tick");
      return;
    }
    var checkedCount = 0;
    // follow-up 3: the watch alone meters its reconcile reads (spacing, 429 retries, give-up); every other caller of the service reads exactly as before
    using var metered = WatchMetering.Begin();
    foreach (var id in listed.Get())
    {
      var callsBefore = pacer.GatewayCalls;
      ct.ThrowIfCancellationRequested();
      if (pacer.Exhausted)
      {
        logger.LogWarning("Late-settlement watch stopped early: Airwallex kept answering HTTP 429; {Left} withdrawal(s) wait for the next tick", listed.Get().Count - checkedCount);
        break;
      }
      try
      {
        var result = await legs.Reconcile(id);
        if (result.IsFailure()) logger.LogWarning(result.FailureOrDefault(), "Late-settlement watch: reconcile of withdrawal {WithdrawalId} failed", id);
        checkedCount++;
        await Stamp(watch, id, pacer, callsBefore);
      }
      catch (Exception e) when (e is not OperationCanceledException)
      {
        logger.LogError(e, "Late-settlement watch: reconcile of withdrawal {WithdrawalId} threw", id);
        await Stamp(watch, id, pacer, callsBefore);
      }
    }
    logger.LogInformation("Late-settlement watch: {Checked} of {Listed} recently returned withdrawal(s) reconciled", checkedCount, listed.Get().Count);
  }

  // round 5 (3): stamp only what this run actually READ at the gateway, right after it was read. A withdrawal deferred because the tick gateway budget ran out
  // (429 on its own reads included) keeps its old stamp and so comes first next tick; one that keeps failing still moves to the back of the queue.
  // follow-up 3: AND only when the reconcile really called the gateway (the pacer counts every read of the reconcile paths): a reconcile that returned early or had
  // nothing to read is no look, so it stays first in the queue and shows in the age warning instead of looking fresh
  private async Task Stamp(ILateSettlementWatch watch, Guid id, GatewayCallPacer pacer, int callsBefore)
  {
    if (pacer.Exhausted || pacer.GatewayCalls <= callsBefore) return;
    var stamped = await watch.MarkChecked([id], DateTime.UtcNow);
    if (stamped.IsFailure()) logger.LogWarning(stamped.FailureOrDefault(), "Late-settlement watch could not stamp withdrawal {WithdrawalId}", id);
  }
}
