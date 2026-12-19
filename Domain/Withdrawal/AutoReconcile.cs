using CSharp_Result;

namespace Domain.Withdrawal;

// Automatic reconciliation of in-flight payouts (the ReconcileWorker, every ~minute).
//
// Why it exists: staging and production share ONE Airwallex account whose webhooks are delivered to
// production only, and production has no sweep of its own besides tin's 6-hourly reconcile call, so a
// missed webhook left a paid payout "Processing" for hours. The worker asks the gateway about every
// in-flight payout through the SAME reconcile code the webhook poke uses (IWithdrawalService.AutoReconcile):
// a settled answer completes it, a failed / refused one fails it (and returns refused card money), and
// anything inconclusive never moves money and never adds a strike. Strike-based parking stays with tin's
// 6-hourly sweep and the admin refresh, whose cap is tuned for a 6 h cadence (8 strikes = 2 days, not 8
// minutes); the path's evidence- and time-based rules (a proven failure, a stuck return) apply as for a webhook.

// A withdrawal (or deposit) the worker has looked at without seeing it move, and when it may look again.
public record AutoReconcileBackoff(string Kind, Guid SubjectId, int Misses, DateTime NextAttemptAt, string LastOutcome, DateTime UpdatedAt);

// what a backoff row is about
public static class AutoReconcileKinds
{
  public const string Withdrawal = "withdrawal";
  // a deposit: a Payment whose intent may have succeeded without its webhook reaching us
  public const string Payment = "payment";
}

public static class AutoReconcileOutcomes
{
  // still in flight at the gateway (or the gateway could not be read: the poke path hides which)
  public const string InFlight = "in_flight";
  // our own call failed (DB trouble, a lock we could not take, an exception)
  public const string Error = "error";
}

// Shared state of the worker (all pods): which withdrawals / deposits are due, and each one's backoff.
public interface IAutoReconcileStore
{
  // In-flight withdrawals whose payout was sent at or before `sentBefore` and whose backoff (if any)
  // is due at `now`: never-looked-at first, then the least recently looked at. At most `limit`.
  Task<Result<IReadOnlyList<Guid>>> Due(DateTime sentBefore, DateTime now, int limit, CancellationToken ct = default);

  // Open deposits: payments not SUCCEEDED / CANCELLED, never credited (no Deposit ledger row, no credit
  // marker), created inside [createdAfter, createdBefore], whose backoff (if any) is due. Same order.
  Task<Result<IReadOnlyList<Guid>>> DuePayments(DateTime createdAfter, DateTime createdBefore, DateTime now, int limit,
    CancellationToken ct = default);

  Task<Result<AutoReconcileBackoff?>> Get(string kind, Guid subjectId, CancellationToken ct = default);

  Task<Result<Unit>> Save(AutoReconcileBackoff backoff, CancellationToken ct = default);

  Task<Result<Unit>> Clear(string kind, Guid subjectId, CancellationToken ct = default);

  // drops the backoff of every withdrawal no longer in flight and of every payment no longer open (or
  // created before paymentsCreatedAfter: past the deposit window, never looked at again)
  Task<Result<int>> Prune(DateTime paymentsCreatedAfter, CancellationToken ct = default);
}

public static class AutoReconcilePolicy
{
  // Wait before the next look after `misses` consecutive looks that saw no movement: the first
  // `freeMisses` looks keep the normal cadence (`baseDelay`), then it doubles each time up to `max`.
  // e.g. base 1 min, 3 free, max 30 min: 1, 1, 1, 2, 4, 8, 16, 30, 30, ...
  public static TimeSpan Delay(int misses, TimeSpan baseDelay, int freeMisses, TimeSpan max)
  {
    if (baseDelay <= TimeSpan.Zero) baseDelay = TimeSpan.FromSeconds(1);
    if (max < baseDelay) max = baseDelay;
    var exponent = Math.Max(0, misses - Math.Max(0, freeMisses));
    if (exponent >= 30) return max;
    var ticks = baseDelay.Ticks * (1L << exponent);
    return ticks <= 0 || ticks >= max.Ticks ? max : TimeSpan.FromTicks(ticks);
  }

  // A payout the worker should keep watching: a Processing legacy withdrawal with payout bookkeeping
  // (PayNow transfer or card-refund fragments), or a pieces withdrawal with a sent, unconfirmed leg.
  public static bool InFlight(WithdrawalPrincipal p)
  {
    if (p.Flow == WithdrawalFlow.Pieces)
      return p.Status.Status is WithdrawStatus.Processing or WithdrawStatus.RequireManualIntervention
        && p.Legs.Any(l => l.Status == WithdrawalLegStatus.Processing && l.Attempt > 0);
    return p.Status.Status == WithdrawStatus.Processing && p.Payout != null
      && p.Record.Method is WithdrawalMethod.PayNow or WithdrawalMethod.CardRefund;
  }

  // What counts as movement: the withdrawal's status or any leg's status / attempt. A gateway word
  // changing (SENT -> PROCESSING) is not movement: the payout is still in flight either way.
  public static string Fingerprint(WithdrawalPrincipal p) =>
    $"{p.Status.Status}|{p.ManualReason}|" + string.Join(",", p.Legs.OrderBy(l => l.LegNo).Select(l => $"{l.LegNo}:{l.Status}:{l.Attempt}"));
}
