using CSharp_Result;
using Domain.Withdrawal;

namespace App.Modules.Withdrawals.Data;

public interface IWithdrawalEmailRetrier
{
  // One due retry, in its own scope. Returns what happened (a short word, for the tally).
  Task<string> Retry(WithdrawalEmailDelivery row);
}

// The existing re-delivery paths a retry goes through: each re-reads the withdrawal, re-renders from its CURRENT
// state and sends behind the once-only claim (the same code the first send and the admin retry endpoint use).
public interface IWithdrawalRedelivery
{
  // pieces withdrawal: receipts, then ONLY the email being retried (never its siblings: a retry must not send a
  // historical email that was never delivered)
  Task<Result<Unit>> Pieces(Guid withdrawalId, WithdrawalEmailKey only);
  // legacy PayNow payout / legacy card refund completed email
  Task<Result<Unit>> Legacy(Guid withdrawalId);
  Task<Result<Unit>> CardRefusal(Guid withdrawalId);
}

public class WithdrawalRedelivery(
  WithdrawalLegEffects legEffects,
  WithdrawalSettlementEffects settlementEffects,
  IWithdrawalCardRefusalNotifier refusals
) : IWithdrawalRedelivery
{
  public Task<Result<Unit>> Pieces(Guid withdrawalId, WithdrawalEmailKey only) => legEffects.Regenerate(withdrawalId, only);

  public Task<Result<Unit>> Legacy(Guid withdrawalId) => settlementEffects.Regenerate(withdrawalId);

  public async Task<Result<Unit>> CardRefusal(Guid withdrawalId)
  {
    await refusals.TryNotify(withdrawalId);
    return new Unit();
  }
}

// Sends one due withdrawal money email again after a definite failure. It never builds an email itself: it checks the
// email is still owed for the withdrawal as it is NOW, then calls the SAME re-delivery path the first send used (which
// re-reads and re-renders from the current state, behind the same once-only claim), so a retry can never double-send
// and never describes a state the withdrawal has left.
public class WithdrawalEmailRetrier(
  IWithdrawalRepository withdrawals,
  IWithdrawalEmailDeliveryStore store,
  IWithdrawalEmailClaimRepository claims,
  IWithdrawalEmailService emails,
  IWithdrawalRedelivery redelivery,
  ILogger<WithdrawalEmailRetrier> logger,
  TimeProvider? time = null
) : IWithdrawalEmailRetrier
{
  public async Task<string> Retry(WithdrawalEmailDelivery row)
  {
    var key = row.Key;
    if (!WithdrawalEmailRetryPolicy.Retries(key.Kind))
    {
      await store.Close(key, WithdrawalEmailDeliveryState.Dropped, "never_retried_kind", row.UpdatedAt);
      return "dropped";
    }
    // A row that was ever held outlives its hold + window (the job was off, or we rolled back for days): it is given up WITHOUT
    // reading the withdrawal first. A failed read must not turn it into a fresh Retry row (that would send an old email), so
    // this fails closed. A claimed row is left to the check below: an old pod may have sent it ("expired" would say it did not).
    if (row.HoldUntil is { } held
        && (time ?? TimeProvider.System).GetUtcNow().UtcDateTime > held + WithdrawalEmailRetryPolicy.Window + WithdrawalEmailRetryPolicy.ExpiryGrace
        && !await store.IsClaimed(key))
    {
      await store.Flag(row, WithdrawalEmailDeliveryState.GaveUp, "expired");
      return "gave_up";
    }
    Withdrawal? w;
    try
    {
      var read = await withdrawals.Get(key.WithdrawalId, null);
      if (read.IsFailure())
        return await this.Failed(row, read.FailureOrDefault()!.GetType().Name);
      w = read.SuccessOrDefault();
    }
    catch (Exception e) { return await this.Failed(row, e.GetType().Name); }

    var gone = w == null ? "withdrawal_missing" : WithdrawalEmailOwed.NotOwedReason(key, w);
    if (gone != null)
    {
      await store.Close(key, WithdrawalEmailDeliveryState.Dropped, gone, row.UpdatedAt);
      logger.LogWarning("Withdrawal money email {Kind} for {WithdrawalId} leg {LegId} is no longer owed ({Reason}); not sent, retries stopped",
        key.Kind, key.WithdrawalId, key.LegId, gone);
      return "dropped";
    }
    // the customer opted out (or lost the address) since the failure: nothing is owed, nothing is claimed, nobody is alerted
    if (!WithdrawalEmailPolicy.ShouldSend(w!.User.Record, key.Kind))
    {
      var why = WithdrawalEmailPolicy.HasAddress(w.User.Record) ? "opted_out" : "no_address";
      await store.Close(key, WithdrawalEmailDeliveryState.Dropped, why, row.UpdatedAt);
      logger.LogInformation("Withdrawal money email {Kind} for {WithdrawalId} leg {LegId} is no longer wanted ({Reason}); not sent, retries stopped",
        key.Kind, key.WithdrawalId, key.LegId, why);
      return "dropped";
    }
    // the claim is set although the row says Retry: only an OLD pod does that (it claims, fails and keeps the claim). We have
    // no proof anybody received it, so: flag it for a person, never resend, never call it Sent. This comes BEFORE the window
    // check: an old pod may have delivered it during a rollback, and "expired" would read as "never delivered".
    if (await store.IsClaimed(key))
    {
      await store.Flag(row, WithdrawalEmailDeliveryState.Uncertain, "claimed_elsewhere");
      return "uncertain";
    }
    // a row that outlived its window (the job was off, or we rolled back) is given up, never sent
    var now = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;
    // a Held row has no failure yet: its window starts where its hold ends (a 2 h outage AT the deadline still sends)
    var startedAt = row.State == WithdrawalEmailDeliveryState.Held ? row.HoldUntil ?? row.UpdatedAt : row.FirstFailedAt;
    if (startedAt is { } first && now > first + WithdrawalEmailRetryPolicy.Window + WithdrawalEmailRetryPolicy.ExpiryGrace)
    {
      await store.Flag(row, WithdrawalEmailDeliveryState.GaveUp, "expired");
      return "gave_up";
    }

    string? failure = null;
    try
    {
      Result<Unit> result = key.Kind switch
      {
        WithdrawalEmailKind.Completed when w!.Principal.Flow == WithdrawalFlow.Legacy => await redelivery.Legacy(key.WithdrawalId),
        WithdrawalEmailKind.Completed or WithdrawalEmailKind.PayNowDetailsRequired or WithdrawalEmailKind.CardRefundReturned =>
          await redelivery.Pieces(key.WithdrawalId, key),
        WithdrawalEmailKind.CancelledUpgrade => Outcome(await emails.SendCancelledUpgrade(w!)),
        WithdrawalEmailKind.CardRefundRejected => await redelivery.CardRefusal(key.WithdrawalId),
        _ => new InvalidOperationException("unknown email kind"),
      };
      if (result.IsFailure()) failure = result.FailureOrDefault()!.GetType().Name;
    }
    catch (Exception e) { failure = e.GetType().Name; }

    var after = await store.Get(key);
    if (after != null && (after.State is not (WithdrawalEmailDeliveryState.Retry or WithdrawalEmailDeliveryState.Held) || after.UpdatedAt != row.UpdatedAt))
      return after.State.ToString().ToLowerInvariant();
    // the re-delivery never reached the claim (a guard said no, a render or read failed): that is a failed try
    return await this.Failed(row, failure ?? "not_sent");
  }

  private static Result<Unit> Outcome(Result<EmailSendOutcome> sent) => sent.IsFailure() ? sent.FailureOrDefault()! : new Unit();

  private async Task<string> Failed(WithdrawalEmailDelivery row, string error)
  {
    var settled = await claims.Settle(row.Key, null, EmailAttemptResult.DefinitelyFailed, error);
    return settled?.State.ToString().ToLowerInvariant() ?? "unchanged";
  }
}
