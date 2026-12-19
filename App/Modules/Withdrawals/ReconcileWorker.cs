using App.Modules.Common;
using App.StartUp.Options;
using CSharp_Result;
using Domain;
using Domain.Audit;
using Domain.Payment;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;

namespace App.Modules.Withdrawals;

// Automatic reconcile (App:AutoReconcile, on by default): a gentle SAFETY NET under the Airwallex webhooks,
// not a poller. Staging gets no webhooks at all (the shared Airwallex account delivers them to production
// only) and production depends on them; a missed one left a paid payout "Processing" or a paid top-up
// uncredited until someone noticed. When the webhooks work it makes ~0 Airwallex calls.
//
// Every ~IntervalSeconds, on ONE pod (SingleRunnerJob: advisory lock + shared last-run time), unless the
// worker is paused after a 429, it lists what is still open MinAgeSeconds (5 min) after it started — first
// deposits (IAutoReconcileStore.DuePayments: never credited, picked up while created within
// DepositMaxAgeHours), then payouts (IAutoReconcileStore.Due) — and settles each through the SAME code the
// webhooks use:
//   - deposits: one intent GET, then PaymentService.CompleteById (the webhook's idempotent credit: one
//     Deposit ledger row ever) or UpdateById for another status (IPaymentReconcileService, not audited);
//   - payouts: IWithdrawalService.AutoReconcile = the reconcile the webhook poke and tin's sweep run, with the
//     poke's rules: a settled / failed answer goes through the existing guarded, conditional transitions
//     (reserve collected once, #111 email once, #113 refused-card return once); anything inconclusive never
//     moves money and never adds a strike.
// Audit rows are exactly those of the webhook path (actor "system", no request), plus reconcile.gave_up.
// Each item runs in its own DI scope (own DbContext), like each webhook re-check.
//
// Airwallex load: every HTTP call an item makes takes a token from ONE shared budget for all pods
// (IGatewayCallBudget: MaxGatewayCallsPerMinute a minute); a call the budget refuses is not made (it fails
// like a transport error: nothing changes) and ends the cycle; a 429 pauses the whole worker for Retry-After
// (at most MaxPauseSeconds). An item that does not move is looked at again after 5 min, 15 min, 1 h, then every
// 6 h (AutoReconcilePolicy.Schedule), and GiveUpAfterHours after its first miss the worker stops and flags it
// for a human: the backoff row's GaveUpAt + an audit reconcile.gave_up row (+ a warning log). No money moves.
// (An abandoned unpaid checkout is dropped quietly after UnpaidGiveUpAfterHours.) A look that needs more calls
// than the bucket holds counts as a miss ("budget"), so it can never eat every cycle. A given-up withdrawal that
// moves by any route — webhook, admin Refresh, tin — is put back on the schedule (fingerprint check, no call).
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

  protected override TimeSpan Interval => TimeSpan.FromSeconds(Settings(app.CurrentValue.AutoReconcile).IntervalSeconds);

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
      MaxGatewayCallsPerMinute = Math.Clamp(o.MaxGatewayCallsPerMinute, 1, 600),
      ItemSpacingMs = Math.Clamp(o.ItemSpacingMs, 0, 10000),
      GiveUpAfterHours = Math.Clamp(o.GiveUpAfterHours, 1, 720),
      UnpaidGiveUpAfterHours = Math.Clamp(o.UnpaidGiveUpAfterHours, 1, 720),
      DepositMaxAgeHours = Math.Clamp(o.DepositMaxAgeHours, 1, 720),
      MaxPauseSeconds = Math.Clamp(o.MaxPauseSeconds, 1, 86400),
    };
  }

  public GatewayCallMeter Meter(IGatewayCallBudget budget, AutoReconcileOption o) =>
    new(budget, o.MaxGatewayCallsPerMinute, TimeSpan.FromSeconds(o.MaxPauseSeconds));

  protected override async Task Run(IServiceProvider services, CancellationToken ct)
  {
    var o = Settings(app.CurrentValue.AutoReconcile);
    if (!o.Enabled)
    {
      logger.LogDebug("Automatic reconcile skipped: App:AutoReconcile:Enabled is off");
      return;
    }
    var budget = services.GetRequiredService<IGatewayCallBudget>();
    if (await budget.PausedUntil(ct) is { } paused)
    {
      logger.LogInformation("Automatic reconcile paused until {Until:o} (Airwallex answered 429)", paused);
      return;
    }
    var store = services.GetRequiredService<IAutoReconcileStore>();
    var interval = TimeSpan.FromSeconds(o.IntervalSeconds);
    var now = this.Now;
    var depositsFrom = now - TimeSpan.FromHours(o.DepositMaxAgeHours);
    var pruned = await store.Prune(depositsFrom, ct);
    if (pruned.IsFailure())
      logger.LogWarning("Automatic reconcile could not prune settled backoffs ({Failure}); continuing", pruned.FailureOrDefault().GetType().Name);

    await this.ResumeMoved(store, ct);

    // deposits first (a customer is waiting for the credit), then payouts, inside ONE cycle cap
    var cap = o.MaxPerRun;
    var startedBefore = now - TimeSpan.FromSeconds(o.MinAgeSeconds);
    var ids = new List<(string Kind, Guid Id)>();
    var deposits = await store.DuePayments(depositsFrom, startedBefore, now, cap, ct);
    if (deposits.IsFailure())
      logger.LogError("Automatic reconcile could not list open deposits ({Failure}); payouts still run", deposits.FailureOrDefault().GetType().Name);
    else
      ids.AddRange(deposits.Get().Select(id => (AutoReconcileKinds.Payment, id)));
    if (ids.Count < cap)
    {
      var due = await store.Due(startedBefore, now, cap - ids.Count, ct);
      if (due.IsFailure())
        logger.LogError("Automatic reconcile could not list in-flight withdrawals ({Failure}); retrying next cycle", due.FailureOrDefault().GetType().Name);
      else
        ids.AddRange(due.Get().Select(id => (AutoReconcileKinds.Withdrawal, id)));
    }
    if (ids.Count == 0) return;

    var budgetTime = interval * 0.8;
    var clock = global::System.Diagnostics.Stopwatch.StartNew();
    var tally = new Dictionary<string, int>();
    var looked = 0;
    var calls = 0;
    foreach (var (kind, id) in ids)
    {
      ct.ThrowIfCancellationRequested();
      if (looked > 0)
      {
        if (clock.Elapsed >= budgetTime)
        {
          logger.LogWarning("Automatic reconcile stopped after {Done} of {Total}: cycle time spent; the rest waits for the next cycle", looked, ids.Count);
          break;
        }
        if (o.ItemSpacingMs > 0)
          await this.delay(TimeSpan.FromMilliseconds(o.ItemSpacingMs), ct);
      }
      looked++;
      var meter = this.Meter(budget, o);
      string outcome;
      using (GatewayCallMeter.Begin(meter))
        outcome = kind == AutoReconcileKinds.Payment
          ? "deposit_" + await this.OnePayment(id, store, services, o, meter, now, ct)
          : await this.One(id, store, services, o, meter, now, ct);
      calls += meter.Calls;
      tally[outcome] = tally.GetValueOrDefault(outcome) + 1;
      if (meter.Refused || meter.RateLimited)
      {
        logger.LogWarning("Automatic reconcile stopped after {Done} of {Total}: {Why}; the rest waits for the next cycle",
          looked, ids.Count, meter.RateLimited ? "Airwallex answered 429 (worker paused)" : "the per-minute Airwallex call budget is spent");
        break;
      }
    }
    logger.LogInformation("Automatic reconcile looked at {Looked} of {Due} open deposit(s) / in-flight withdrawal(s) with {Calls} Airwallex call(s): {Tally}",
      looked, ids.Count, calls, string.Join(", ", tally.OrderBy(t => t.Key).Select(t => $"{t.Key}={t.Value}")));
  }

  // A look cut short says nothing about the item and is not a miss — unless the item itself is too expensive:
  // the budget refused it AFTER it had already made calls (it needs more than the bucket holds), which is
  // counted (outcome "budget") so it backs off and is given up instead of eating every cycle's budget.
  private static bool CutShort(GatewayCallMeter meter) => meter.RateLimited || (meter.Refused && meter.Calls == 0);

  private static bool TooExpensive(GatewayCallMeter meter) => !meter.RateLimited && meter.Refused && meter.Calls > 0;

  // A given-up withdrawal that moved by any route (webhook, admin Refresh, tin) since its last look goes back
  // on the normal schedule: its row is cleared. Database reads only, never a gateway call. (Settled ones are
  // removed by Prune; a given-up deposit can only settle, so Prune covers it.)
  private async Task ResumeMoved(IAutoReconcileStore store, CancellationToken ct)
  {
    var given = await store.GivenUp(AutoReconcileKinds.Withdrawal, 200, ct);
    if (given.IsFailure()) return;
    foreach (var row in given.Get())
    {
      var now = await this.Read(row.SubjectId);
      if (now == null || row.Fingerprint == null) continue;
      if (!AutoReconcilePolicy.InFlight(now) || AutoReconcilePolicy.Fingerprint(now) != row.Fingerprint)
      {
        logger.LogInformation("Automatic reconcile resumes Withdrawal {WithdrawalId}: it moved after the worker gave up", row.SubjectId);
        await store.Clear(AutoReconcileKinds.Withdrawal, row.SubjectId, ct);
      }
    }
  }

  // One withdrawal, in its own scopes. Returns what happened: settled (left flight), moved, in_flight,
  // error, gone (no longer in flight before we looked) or skipped (the call budget cut it short).
  private async Task<string> One(Guid id, IAutoReconcileStore store, IServiceProvider services, AutoReconcileOption o,
    GatewayCallMeter meter, DateTime cycleStart, CancellationToken ct)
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
      // it moved (e.g. one leg of several settled): back to the start of the schedule
      await store.Clear(AutoReconcileKinds.Withdrawal, id, ct);
      return "moved";
    }
    if (CutShort(meter)) return "skipped";

    var kind = TooExpensive(meter) ? AutoReconcileOutcomes.Budget
      : result.IsFailure() || before == null || after == null ? AutoReconcileOutcomes.Error : AutoReconcileOutcomes.InFlight;
    if (kind == AutoReconcileOutcomes.Budget)
      logger.LogWarning("Automatic reconcile of Withdrawal {WithdrawalId} needs more than {Calls} Airwallex calls (the per-minute budget); backing off", id, meter.Calls);
    else if (result.IsFailure())
      // by TYPE only: messages can carry gateway bodies or row data
      logger.LogWarning("Automatic reconcile of Withdrawal {WithdrawalId} failed ({Failure}); backing off", id, result.FailureOrDefault().GetType().Name);
    var print = after ?? before;
    await this.Miss(AutoReconcileKinds.Withdrawal, id, kind, store, services, o, cycleStart, ct,
      print == null ? null : AutoReconcilePolicy.Fingerprint(print));
    return kind;
  }

  // One open deposit, in its own scope: one intent GET, then the payment_intent webhook's own path
  // (IPaymentReconcileService, not audited, like the webhook). credited / updated clear the backoff;
  // anything else (still unpaid at the gateway, not found, a failed read) backs off.
  private async Task<string> OnePayment(Guid id, IAutoReconcileStore store, IServiceProvider services, AutoReconcileOption o,
    GatewayCallMeter meter, DateTime cycleStart, CancellationToken ct)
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
    if (CutShort(meter)) return "skipped";
    if (result.IsFailure())
      logger.LogWarning("Automatic reconcile of Payment {PaymentId} failed ({Failure}); backing off", id, result.FailureOrDefault().GetType().Name);
    var kind = TooExpensive(meter) ? AutoReconcileOutcomes.Budget
      : result.IsFailure() ? AutoReconcileOutcomes.Error
      : string.Equals(result.Get().GatewayStatus, "REQUIRES_PAYMENT_METHOD", StringComparison.OrdinalIgnoreCase) ? AutoReconcileOutcomes.Unpaid
      : AutoReconcileOutcomes.InFlight;
    await this.Miss(AutoReconcileKinds.Payment, id, kind, store, services, o, cycleStart, ct);
    return kind;
  }

  private async Task Miss(string subjectKind, Guid id, string outcome, IAutoReconcileStore store, IServiceProvider services,
    AutoReconcileOption o, DateTime cycleStart, CancellationToken ct, string? fingerprint = null)
  {
    var prior = await store.Get(subjectKind, id, ct);
    var previous = prior.IsSuccess() ? prior.Get() : null;
    var misses = (previous?.Misses ?? 0) + 1;
    // (a row from before the give-up clock existed reads as long ago: start it now)
    var firstMiss = previous is { } p && p.FirstMissAt.Year > 2000 ? p.FirstMissAt : cycleStart;
    var now = this.Now;
    // anchored to the CYCLE start, so the cycle that comes round when it is due finds it due
    var saved = await store.Save(new AutoReconcileBackoff(subjectKind, id, misses, cycleStart + AutoReconcilePolicy.Delay(misses),
      outcome, now, firstMiss, null, fingerprint), ct);
    if (saved.IsFailure())
    {
      logger.LogWarning("Automatic reconcile could not save the backoff of {Kind} {SubjectId} ({Failure})", subjectKind, id, saved.FailureOrDefault().GetType().Name);
      return;
    }
    var unpaid = subjectKind == AutoReconcileKinds.Payment && outcome == AutoReconcileOutcomes.Unpaid;
    if (AutoReconcilePolicy.GiveUp(firstMiss, now, TimeSpan.FromHours(unpaid ? o.UnpaidGiveUpAfterHours : o.GiveUpAfterHours)))
      await this.GiveUp(subjectKind, id, outcome, misses, firstMiss, store, services, now, ct);
  }

  // Stop looking and flag it for a human. A deposit that only ever waited for the customer to pay (an
  // abandoned checkout) is dropped quietly; everything else gets an audit reconcile.gave_up row, written in
  // the same transaction as the flag. Nothing else changes: no money, no withdrawal / payment state.
  private async Task GiveUp(string subjectKind, Guid id, string outcome, int misses, DateTime firstMiss, IAutoReconcileStore store,
    IServiceProvider services, DateTime now, CancellationToken ct)
  {
    var quiet = subjectKind == AutoReconcileKinds.Payment && outcome == AutoReconcileOutcomes.Unpaid;
    var audit = services.GetService<IAdminAuditLog>();
    var tm = services.GetRequiredService<ITransactionManager>();
    var done = await tm.Start(async () =>
    {
      var flagged = await store.GiveUp(subjectKind, id, now, ct);
      if (flagged.IsFailure() || quiet) return flagged;
      return await audit.RecordOrSkip(new AdminAuditEntry
      {
        Type = AdminAuditTypes.ReconcileGaveUp,
        Outcome = "gave_up",
        WithdrawalId = subjectKind == AutoReconcileKinds.Withdrawal ? id : null,
        SubjectId = subjectKind == AutoReconcileKinds.Payment ? id : null,
        SubjectKind = subjectKind == AutoReconcileKinds.Payment ? "payment" : null,
        Details = new Dictionary<string, string?>
        {
          ["kind"] = subjectKind,
          ["misses"] = misses.ToString(global::System.Globalization.CultureInfo.InvariantCulture),
          ["first_miss_at"] = firstMiss.ToString("o"),
          ["last_outcome"] = outcome,
        },
      });
    });
    if (done.IsFailure())
      logger.LogError("Automatic reconcile could not give up on {Kind} {SubjectId} ({Failure}); it is retried next time", subjectKind, id, done.FailureOrDefault().GetType().Name);
    else if (quiet)
      logger.LogInformation("Automatic reconcile stopped watching Payment {PaymentId}: still unpaid after {Misses} look(s) (abandoned checkout)", id, misses);
    else
      logger.LogWarning("Automatic reconcile GAVE UP on {Kind} {SubjectId} after {Misses} look(s) since {FirstMiss:o}: needs a human (audit reconcile.gave_up)",
        subjectKind, id, misses, firstMiss);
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
