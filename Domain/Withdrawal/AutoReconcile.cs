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
// FirstMissAt: when the worker first looked without seeing it move; GaveUpAt: when it stopped looking
// (GiveUpAfterHours later) and flagged it for a human (audit reconcile.gave_up). A given-up row is never listed
// again; it goes away as soon as the item settles or moves by any route (webhook, admin Refresh, tin), which
// the worker sees by comparing Fingerprint (AutoReconcilePolicy.Fingerprint at the last look) — no gateway call.
public record AutoReconcileBackoff(string Kind, Guid SubjectId, int Misses, DateTime NextAttemptAt, string LastOutcome, DateTime UpdatedAt,
  DateTime FirstMissAt, DateTime? GaveUpAt = null, string? Fingerprint = null);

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
  // a deposit whose intent is still waiting for the customer to pay (REQUIRES_PAYMENT_METHOD): most likely an
  // abandoned checkout, so giving up on it is not worth a human's attention (no audit row)
  public const string Unpaid = "unpaid";
  // one look needed more Airwallex calls than the per-minute budget holds (e.g. a card withdrawal with very
  // many refund fragments): counted as a miss so it backs off and is given up like any other
  public const string Budget = "budget";
}

// The worker's share of Airwallex, shared by every pod: a token bucket of perMinute calls a minute, and a
// pause after Airwallex answers 429. Every HTTP call the worker (or the admin payment sync) makes takes a
// token first (AirwallexCallMeterHandler); none left / paused = the call is not made (it fails like a
// transport error: inconclusive, nothing changes).
public interface IGatewayCallBudget
{
  Task<bool> TryTake(int perMinute, CancellationToken ct = default);

  Task Pause(TimeSpan duration, CancellationToken ct = default);

  // null = not paused
  Task<DateTime?> PausedUntil(CancellationToken ct = default);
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

  // mark the backoff row given up (it must exist): never listed again
  Task<Result<Unit>> GiveUp(string kind, Guid subjectId, DateTime at, CancellationToken ct = default);

  // given-up rows of this kind (oldest check first), for the no-call "did it move?" check
  Task<Result<IReadOnlyList<AutoReconcileBackoff>>> GivenUp(string kind, int limit, CancellationToken ct = default);
}

public static class AutoReconcilePolicy
{
  // A safety net, not a poller: after the n-th look that saw no movement, wait 5 min, 15 min, 1 h, then
  // every 6 h (until GiveUpAfterHours since the first miss).
  public static readonly TimeSpan[] Schedule =
    [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(6)];

  public static TimeSpan Delay(int misses) => Schedule[Math.Clamp(misses, 1, Schedule.Length) - 1];

  // stop looking (and flag it) once the first miss is this old
  public static bool GiveUp(DateTime firstMissAt, DateTime now, TimeSpan after) => now - firstMissAt >= after;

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
