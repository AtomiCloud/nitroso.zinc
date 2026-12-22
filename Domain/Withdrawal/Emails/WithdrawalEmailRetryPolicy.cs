namespace Domain.Withdrawal;

// What happened to one send attempt of a withdrawal money email, as far as zinc can tell.
public enum EmailAttemptResult
{
  // the mail server accepted the message
  Sent,
  // the mail server (or our own code) refused it before accepting any data: nothing was delivered, so the
  // claim is released and a retry is scheduled
  DefinitelyFailed,
  // the outcome is unknown (a timeout or a dropped connection after the message may have been sent): the
  // claim is KEPT, nothing is ever resent automatically, a human is told
  Uncertain,
}

public enum WithdrawalEmailDeliveryState
{
  // claimed, the send is running (or its pod died: the sweeper flags it after StaleSendingAfter)
  Sending,
  // the Completed email waits for the ARN of a settled card refund (WithdrawalEmailArnHold): nothing is claimed, the
  // job looks again at NextAttemptAt and sends at the latest at HoldUntil, with or without the ARN
  Held,

  // a definite failure: the claim is free and the retry worker sends again at NextAttemptAt
  Retry,
  Sent,
  // flagged for a human: the send's outcome is unknown, the claim stays set, nothing is resent
  Uncertain,
  // flagged for a human: every retry in the window failed (the claim is free again)
  GaveUp,
  // closed on purpose (the withdrawal is no longer in the state this email describes); the reason is logged
  Dropped,
}

// The durable retry schedule of a withdrawal money email after a DEFINITE send failure: 1 min, 5 min, 30 min,
// 2 h, 6 h, then every 12 h, until Window after the first failure (a last try lands exactly on that deadline).
public static class WithdrawalEmailRetryPolicy
{
  public static readonly TimeSpan[] Steps = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30),
    TimeSpan.FromHours(2), TimeSpan.FromHours(6)];
  public static readonly TimeSpan Then = TimeSpan.FromHours(12);
  public static readonly TimeSpan Window = TimeSpan.FromDays(3);
  // a try is still allowed this long after the deadline (the last one is scheduled exactly ON it); past that, the row has
  // outlived its window (a pause, a rollback, a disabled job): it is given up, never sent
  public static readonly TimeSpan ExpiryGrace = TimeSpan.FromHours(1);

  // a Sending row older than this belongs to a pod that died between the claim and the answer
  public static readonly TimeSpan StaleSendingAfter = TimeSpan.FromMinutes(15);

  // Owner rule (2026-12-22): no customer email from a migration, backfill or repair unless the owner approved the email and
  // its wording. The two emails the admin migration tools send (the cut-over cancellation and the remake notice) are never
  // retried by the job: a definite failure frees their claim and flags it for a human (who can re-run the tool).
  public static bool Retries(WithdrawalEmailKind kind) => kind is not (WithdrawalEmailKind.Remade or WithdrawalEmailKind.CancelledUpgrade);

  public static TimeSpan Delay(int failedAttempts) =>
    failedAttempts <= 0 ? Steps[0] : failedAttempts <= Steps.Length ? Steps[failedAttempts - 1] : Then;

  // When to try again after the failedAttempts-th failure at `now`; null = that was the last try.
  public static DateTime? NextAttempt(WithdrawalEmailKind kind, int failedAttempts, DateTime firstFailedAt, DateTime now) =>
    Retries(kind) ? NextAttempt(failedAttempts, firstFailedAt, now) : null;

  public static DateTime? NextAttempt(int failedAttempts, DateTime firstFailedAt, DateTime now)
  {
    var deadline = firstFailedAt + Window;
    if (now >= deadline) return null;
    var next = now + Delay(failedAttempts);
    return next > deadline ? deadline : next;
  }
}

// Owner (!A343): the Completed email lists each card refund with its "Bank reference (ARN)". The network publishes the ARN
// some time AFTER the refund settles (zinc's hourly RefundArnBackfillWorker fills it), so while a settled card refund has
// none the email is HELD (nothing claimed, a Held delivery row, no timer in memory) and the retry job looks again every few
// minutes. It is sent as soon as every settled card refund has its ARN, and at the latest MaxHold after the LAST settle,
// without the missing ARN. An amount an admin paid by hand has no card and needs none.
public static class WithdrawalEmailArnHold
{
  public static readonly TimeSpan MaxHold = TimeSpan.FromHours(24);
  public static readonly TimeSpan Recheck = TimeSpan.FromMinutes(5);

  // a card refund that SETTLED and has no ARN yet. An amount an admin paid by hand (old style: ManualRemainder; new style: a leg
  // with a hand receipt, PaidByHand) has no card refund behind it: no ARN will ever come, none is waited for or printed.
  private static bool IsSettledCardRefund(WithdrawalEmailLeg l) =>
    l.Rail == WithdrawalEmailLegRail.Card && l.Status == WithdrawalEmailLegStatus.Completed && !l.AbsorbedByFee
    && !l.ManualRemainder && !l.PaidByHand;

  public static bool NeedsArn(WithdrawalEmailLeg l) => IsSettledCardRefund(l) && string.IsNullOrWhiteSpace(l.CardArn);

  // null = send now. Otherwise the moment the hold ends. `completedAt` stands in for a refund whose settle time is unknown.
  public static DateTime? HoldUntil(IReadOnlyList<WithdrawalEmailLeg> legs, DateTime completedAt, DateTime now)
  {
    if (!legs.Any(NeedsArn)) return null;
    var lastSettle = legs
      .Where(IsSettledCardRefund)
      .Select(l => l.SettledAt ?? completedAt).DefaultIfEmpty(completedAt).Max();
    var until = lastSettle + MaxHold;
    return now < until ? until : null;
  }

  public static DateTime NextCheck(DateTime now, DateTime until) => now + Recheck < until ? now + Recheck : until;
}
