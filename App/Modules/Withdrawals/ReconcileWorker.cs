using App.Modules.Common;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Payment;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;

namespace App.Modules.Withdrawals;

// Automatic reconcile of in-flight payouts (App:AutoReconcile, on by default): the safety net under the
// Airwallex webhooks. Staging gets no webhooks at all (the shared Airwallex account delivers them to
// production only) and production depended on them alone between tin's 6-hourly sweeps, so a missed
// webhook left a paid withdrawal "Processing" for hours.
//
// Every ~IntervalSeconds, on ONE pod (SingleRunnerJob: advisory lock + shared last-run time), it lists
// the in-flight withdrawals whose payout was sent at least MinAgeSeconds ago and whose backoff is due
// (IAutoReconcileStore.Due) and asks the gateway about each through IWithdrawalService.AutoReconcile —
// the SAME reconcile the webhook poke and tin's sweep run, with the poke's rules:
//   - a settled answer completes the payout (reserve collected once, receipt / #111 email once), a failed
//     or refused one fails it (refused card money goes back to the wallet, #113) — every transition is the
//     existing guarded, conditional one, under the per-withdrawal send lock where the path takes it, so a
//     webhook, an approve or an admin Refresh at the same moment can never double-complete;
//   - anything inconclusive (still in flight, not found, the gateway unreachable) never moves money and
//     never adds a strike: at most a "last checked" stamp. Strike-based parking stays with tin's sweep and
//     the admin Refresh. The evidence- or time-based rules of that same path still apply exactly as they do
//     for a webhook / tin (e.g. a proven-failed card refund parks, a card return stuck 3 days parks, a late
//     settlement after a return raises its incident, a healthy card answer clears earlier strikes);
//   - its audit rows are exactly the ones that path writes for a webhook (actor "system"; no request).
// Each withdrawal runs in its own DI scope (own DbContext), like each webhook re-check.
//
// Airwallex load: at most MaxPerRun WITHDRAWALS per cycle and MaxPerMinute withdrawals per minute,
// ItemSpacingMs apart, inside 80% of the interval (checked between withdrawals). The caps count
// withdrawals, not gateway calls: one look costs one GET per open PayNow transfer / refund fragment / sent
// leg (plus a refund listing for a lost refund id, or a failure proof before a return), and a pieces look is
// itself time-boxed (8 s between legs). A 429 is just an inconclusive answer: it fails closed. A withdrawal that keeps answering "still in flight" (or erroring) is
// looked at less and less often (AutoReconcilePolicy.Delay: FreeMisses at the normal cadence, then 2, 4,
// ... up to MaxBackoffMinutes), reset as soon as it moves. The backoff is shared by all pods (database).
public class ReconcileWorker(
  IServiceScopeFactory scopeFactory,
  IOptionsMonitor<BackgroundSyncOption> options,
  IOptionsMonitor<AppOption> app,
  ILogger<ReconcileWorker> logger,
  TimeProvider? time = null,
  Func<TimeSpan, CancellationToken, Task>? delay = null
) : SingleRunnerJob(scopeFactory, options, logger)
{
  public const string LockKey = "auto-reconcile";

  private readonly TimeProvider time = time ?? TimeProvider.System;
  private readonly Func<TimeSpan, CancellationToken, Task> delay = delay ?? Task.Delay;

  protected override string JobKey => LockKey;

  protected override TimeSpan Interval => TimeSpan.FromSeconds(EffectiveIntervalSeconds(Settings(app.CurrentValue.AutoReconcile)));

  private DateTime Now => this.time.GetUtcNow().UtcDateTime;

  // nested options are not annotation-validated at startup: clamp here
  public static AutoReconcileOption Settings(AutoReconcileOption? o)
  {
    o ??= new AutoReconcileOption();
    return new AutoReconcileOption
    {
      Enabled = o.Enabled,
      IntervalSeconds = Math.Clamp(o.IntervalSeconds, 10, 3600),
      MinAgeSeconds = Math.Clamp(o.MinAgeSeconds, 0, 86400),
      MaxPerRun = Math.Clamp(o.MaxPerRun, 1, 500),
      MaxPerMinute = Math.Clamp(o.MaxPerMinute, 1, 600),
      ItemSpacingMs = Math.Clamp(o.ItemSpacingMs, 0, 10000),
      FreeMisses = Math.Clamp(o.FreeMisses, 0, 100),
      MaxBackoffMinutes = Math.Clamp(o.MaxBackoffMinutes, 1, 1440),
      DepositMaxAgeHours = Math.Clamp(o.DepositMaxAgeHours, 1, 720),
    };
  }

  // The interval actually used: never so short that one withdrawal per cycle would exceed MaxPerMinute
  // (e.g. 10 s cycles with MaxPerMinute 1 run every 60 s instead), so the per-cycle cap below never has to
  // round a fraction up. Cycles are fleet-wide (shared min gap = interval x (1 - jitter)).
  public static int EffectiveIntervalSeconds(AutoReconcileOption o) =>
    Math.Max(o.IntervalSeconds, (int)Math.Ceiling(60d / Math.Max(1, o.MaxPerMinute)));

  // how many withdrawals one cycle may look at: MaxPerRun, and never more than MaxPerMinute per minute
  // of the effective interval (always >= 1 by construction of the effective interval)
  public static int CycleCap(AutoReconcileOption o) =>
    Math.Max(1, Math.Min(o.MaxPerRun, (int)Math.Floor(o.MaxPerMinute * EffectiveIntervalSeconds(o) / 60d)));

  protected override async Task Run(IServiceProvider services, CancellationToken ct)
  {
    var o = Settings(app.CurrentValue.AutoReconcile);
    if (!o.Enabled)
    {
      logger.LogDebug("Automatic reconcile skipped: App:AutoReconcile:Enabled is off");
      return;
    }
    var store = services.GetRequiredService<IAutoReconcileStore>();
    var interval = TimeSpan.FromSeconds(EffectiveIntervalSeconds(o));
    var now = this.Now;
    var depositsFrom = now - TimeSpan.FromHours(o.DepositMaxAgeHours);
    var pruned = await store.Prune(depositsFrom, ct);
    if (pruned.IsFailure())
      logger.LogWarning("Automatic reconcile could not prune settled backoffs ({Failure}); continuing", pruned.FailureOrDefault().GetType().Name);

    // deposits first (a customer is waiting for the credit), then payouts, inside ONE cycle cap
    var cap = CycleCap(o);
    var sentBefore = now - TimeSpan.FromSeconds(o.MinAgeSeconds);
    var ids = new List<(string Kind, Guid Id)>();
    var deposits = await store.DuePayments(depositsFrom, sentBefore, now, cap, ct);
    if (deposits.IsFailure())
      logger.LogError("Automatic reconcile could not list open deposits ({Failure}); payouts still run", deposits.FailureOrDefault().GetType().Name);
    else
      ids.AddRange(deposits.Get().Select(id => (AutoReconcileKinds.Payment, id)));
    if (ids.Count < cap)
    {
      var due = await store.Due(sentBefore, now, cap - ids.Count, ct);
      if (due.IsFailure())
        logger.LogError("Automatic reconcile could not list in-flight withdrawals ({Failure}); retrying next cycle", due.FailureOrDefault().GetType().Name);
      else
        ids.AddRange(due.Get().Select(id => (AutoReconcileKinds.Withdrawal, id)));
    }
    if (ids.Count == 0) return;

    var budget = interval * 0.8;
    var clock = global::System.Diagnostics.Stopwatch.StartNew();
    var tally = new Dictionary<string, int>();
    var looked = 0;
    foreach (var (kind, id) in ids)
    {
      ct.ThrowIfCancellationRequested();
      if (looked > 0)
      {
        if (clock.Elapsed >= budget)
        {
          logger.LogWarning("Automatic reconcile stopped after {Done} of {Total}: cycle budget spent; the rest waits for the next cycle", looked, ids.Count);
          break;
        }
        if (o.ItemSpacingMs > 0)
          await this.delay(TimeSpan.FromMilliseconds(o.ItemSpacingMs), ct);
      }
      looked++;
      var outcome = kind == AutoReconcileKinds.Payment
        ? "deposit_" + await this.OnePayment(id, store, o, now, ct)
        : await this.One(id, store, o, now, ct);
      tally[outcome] = tally.GetValueOrDefault(outcome) + 1;
    }
    logger.LogInformation("Automatic reconcile looked at {Looked} of {Due} open deposit(s) / in-flight withdrawal(s): {Tally}",
      looked, ids.Count, string.Join(", ", tally.OrderBy(t => t.Key).Select(t => $"{t.Key}={t.Value}")));
  }

  // One withdrawal, in its own scopes. Returns what happened: settled (left flight), moved, in_flight,
  // error, or gone (no longer in flight before we looked).
  private async Task<string> One(Guid id, IAutoReconcileStore store, AutoReconcileOption o, DateTime cycleStart, CancellationToken ct)
  {
    var before = await this.Read(id);
    if (before is { } b && !AutoReconcilePolicy.InFlight(b))
    {
      await store.Clear(AutoReconcileKinds.Withdrawal, id, ct);
      return "gone";
    }

    Result<WithdrawalPrincipal> result;
    try
    {
      await using var scope = scopeFactory.CreateAsyncScope();
      result = await scope.ServiceProvider.GetRequiredService<IWithdrawalService>().AutoReconcile(id);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      result = e;
    }

    var after = await this.Read(id);
    if (after is { } a && !AutoReconcilePolicy.InFlight(a))
    {
      logger.LogInformation("Automatic reconcile: Withdrawal {WithdrawalId} left flight, now {Status}", id, a.Status.Status);
      await store.Clear(AutoReconcileKinds.Withdrawal, id, ct);
      return "settled";
    }
    if (result.IsSuccess() && before != null && after != null
        && AutoReconcilePolicy.Fingerprint(before) != AutoReconcilePolicy.Fingerprint(after))
    {
      // it moved (e.g. one leg of several settled): back to the normal cadence
      await store.Clear(AutoReconcileKinds.Withdrawal, id, ct);
      return "moved";
    }

    var kind = result.IsFailure() || before == null || after == null ? AutoReconcileOutcomes.Error : AutoReconcileOutcomes.InFlight;
    if (result.IsFailure())
      // by TYPE only: messages can carry gateway bodies or row data
      logger.LogWarning("Automatic reconcile of Withdrawal {WithdrawalId} failed ({Failure}); backing off", id, result.FailureOrDefault().GetType().Name);
    await this.Miss(AutoReconcileKinds.Withdrawal, id, kind, store, o, cycleStart, ct);
    return kind;
  }

  // One open deposit, in its own scope: one intent GET, then the payment_intent webhook's own path
  // (IPaymentReconcileService, not audited, like the webhook). credited / updated / not open any more clear
  // the backoff; anything else (still unpaid at the gateway, not found, a failed read) backs off.
  private async Task<string> OnePayment(Guid id, IAutoReconcileStore store, AutoReconcileOption o, DateTime cycleStart, CancellationToken ct)
  {
    Result<PaymentSyncResult> result;
    try
    {
      await using var scope = scopeFactory.CreateAsyncScope();
      result = await scope.ServiceProvider.GetRequiredService<IPaymentReconcileService>().SyncOne(id, audited: false, ct);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      result = e;
    }
    if (result.IsSuccess() && result.Get().Outcome is PaymentSyncOutcome.Credited or PaymentSyncOutcome.AlreadyCredited or PaymentSyncOutcome.Updated)
    {
      var r = result.Get();
      logger.LogInformation("Automatic reconcile: Payment {PaymentId} is {Status} at the gateway ({Outcome})", id, r.GatewayStatus, r.Outcome);
      await store.Clear(AutoReconcileKinds.Payment, id, ct);
      return r.Outcome == PaymentSyncOutcome.Credited ? "credited" : "updated";
    }
    if (result.IsFailure())
      logger.LogWarning("Automatic reconcile of Payment {PaymentId} failed ({Failure}); backing off", id, result.FailureOrDefault().GetType().Name);
    var kind = result.IsFailure() ? AutoReconcileOutcomes.Error : AutoReconcileOutcomes.InFlight;
    await this.Miss(AutoReconcileKinds.Payment, id, kind, store, o, cycleStart, ct);
    return kind;
  }

  private async Task Miss(string subjectKind, Guid id, string kind, IAutoReconcileStore store, AutoReconcileOption o, DateTime cycleStart, CancellationToken ct)
  {
    var prior = await store.Get(subjectKind, id, ct);
    var misses = (prior.IsSuccess() ? prior.Get()?.Misses ?? 0 : 0) + 1;
    var interval = TimeSpan.FromSeconds(EffectiveIntervalSeconds(o));
    var wait = AutoReconcilePolicy.Delay(misses, interval, o.FreeMisses, TimeSpan.FromMinutes(o.MaxBackoffMinutes));
    // anchored to the CYCLE start (not this item's time) and a little earlier than the wait, so the cycle
    // that comes round after it — as soon as the shared min gap, interval x (1 - jitter) — still finds it due
    var saved = await store.Save(new AutoReconcileBackoff(subjectKind, id, misses, cycleStart + wait - interval * 0.2, kind, this.Now), ct);
    if (saved.IsFailure())
      logger.LogWarning("Automatic reconcile could not save the backoff of {Kind} {SubjectId} ({Failure})", subjectKind, id, saved.FailureOrDefault().GetType().Name);
  }

  // a fresh scope per read: never a DbContext the reconcile just used
  private async Task<WithdrawalPrincipal?> Read(Guid id)
  {
    try
    {
      await using var scope = scopeFactory.CreateAsyncScope();
      var read = await scope.ServiceProvider.GetRequiredService<IWithdrawalService>().Get(id, null);
      return read.IsSuccess() ? read.Get()?.Principal : null;
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogWarning("Automatic reconcile could not read Withdrawal {WithdrawalId} ({Failure})", id, e.GetType().Name);
      return null;
    }
  }
}
