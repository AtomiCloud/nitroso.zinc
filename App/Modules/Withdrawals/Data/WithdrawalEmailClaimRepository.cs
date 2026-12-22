using App.Modules.Admin.Data;
using App.StartUp.Options;
using Microsoft.Extensions.Options;
using App.StartUp.Database;
using Domain.Audit;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
namespace App.Modules.Withdrawals.Data;

public record EmailSettled(WithdrawalEmailDeliveryState State, int Attempts, DateTime? NextAttemptAt);

public interface IWithdrawalEmailClaimRepository
{
  // Commit the once-only claim BEFORE sending (SMTP has no idempotency protocol: an uncertain delivery must never
  // trigger an automatic duplicate). One conditional UPDATE: the claim value (the time) only for the single caller
  // that flipped the column from null while the withdrawal is in the right status, null for everyone else. The
  // delivery row goes to Sending in the same transaction, so a pod that dies after the claim leaves a trace.
  Task<DateTime?> Claim(Guid id, WithdrawalEmailKind kind);

  // Per-leg claim (CardRefundReturned): the claim value only for the single caller that flipped the leg's
  // claim column while the leg is ReturnedToWallet.
  Task<DateTime?> ClaimLeg(Guid withdrawalId, Guid legId, WithdrawalEmailKind kind);

  // Record what the send did, for the attempt that holds `claimedAt` (null: the failure happened BEFORE the
  // claim, e.g. a render failure; nothing to release):
  //   Sent             -> row Sent
  //   DefinitelyFailed -> the claim is released ONLY if it still holds claimedAt, the row goes to Retry with the
  //                       next time of WithdrawalEmailRetryPolicy; after the last try: GaveUp + audit row
  //   Uncertain        -> the claim STAYS, the row goes to Uncertain + audit row (never resent automatically)
  // A claim that is no longer ours (the sweeper flagged it) is left alone.
  Task<EmailSettled?> Settle(WithdrawalEmailKey key, DateTime? claimedAt, EmailAttemptResult result, string? error);

  // The Completed email waits for a card refund ARN (WithdrawalEmailArnHold): nothing is claimed; the delivery row is
  // Held, looked at again at NextAttemptAt and released at `until` at the latest. Never touches a row whose email is
  // being sent or was sent.
  // false = nothing was held: the email's claim is already taken (somebody sent it), or its row is Sending / Sent / Uncertain
  Task<bool> Hold(WithdrawalEmailKey key, DateTime until);
}

public record WithdrawalEmailDelivery(WithdrawalEmailKey Key, WithdrawalEmailDeliveryState State, int Attempts,
  DateTime? NextAttemptAt, DateTime? FirstFailedAt, string? LastError, DateTime UpdatedAt, DateTime? HoldUntil = null);

// What the retry worker needs (reads and closes; the attempts themselves go through IWithdrawalEmailClaimRepository).
public interface IWithdrawalEmailDeliveryStore
{
  Task<IReadOnlyList<WithdrawalEmailDelivery>> Due(DateTime now, int limit);
  Task<WithdrawalEmailDelivery?> Get(WithdrawalEmailKey key);
  // Sending rows older than `olderThan`: the pod that claimed them died (or lost its answer) -> Uncertain + audit
  Task<IReadOnlyList<WithdrawalEmailKey>> FlagStale(DateTime olderThan, int limit);
  // close a Retry row: Sent (somebody else delivered it) or Dropped (no longer owed); `reason` is a short code
  // `ifUpdatedAt`: only the row exactly as the caller read it (an attempt that moved it since is left alone)
  Task<bool> Close(WithdrawalEmailKey key, WithdrawalEmailDeliveryState state, string reason, DateTime? ifUpdatedAt = null);
  // a Retry row exactly as read -> GaveUp (+ audit "gave_up") or Uncertain (+ audit "uncertain"), for a reason that needs a person
  Task<bool> Flag(WithdrawalEmailDelivery row, WithdrawalEmailDeliveryState state, string reason);
  Task<bool> IsClaimed(WithdrawalEmailKey key);
}

public class WithdrawalEmailClaimRepository(
  MainDbContext db,
  IAdminAuditLog? audit = null,
  ILogger<WithdrawalEmailClaimRepository>? logger = null,
  TimeProvider? time = null
) : IWithdrawalEmailClaimRepository, IWithdrawalEmailDeliveryStore
{
  private readonly TimeProvider clock = time ?? TimeProvider.System;

  // The delivery rows and their audit flags are the SYSTEM's, whoever's request was running when a send failed: the audit
  // log is built here with the system actor (docs/admin-audit-trail.md), never taken from the request's.
  public static WithdrawalEmailClaimRepository ForSystem(MainDbContext db, IOptions<EncryptionOption> encryption,
    ILoggerFactory loggers, TimeProvider? time = null) =>
    new(db, new AdminAuditLog(db, new SystemAdminAuditActor(), encryption, loggers.CreateLogger<AdminAuditLog>()),
      loggers.CreateLogger<WithdrawalEmailClaimRepository>(), time);

  // PostgreSQL keeps microseconds: a claim value must survive the round trip to be compared with later
  private DateTime Stamp()
  {
    var t = this.clock.GetUtcNow().UtcDateTime;
    return t.AddTicks(-(t.Ticks % 10));
  }

  private bool InTransaction => db.Database.CurrentTransaction != null || global::System.Transactions.Transaction.Current != null;

  public async Task<DateTime?> Claim(Guid id, WithdrawalEmailKind kind)
  {
    var key = new WithdrawalEmailKey(id, kind);
    var at = await this.ClaimWith(key, now => kind switch
    {
      // reuses the #87 column: one completed email per withdrawal, ever
      WithdrawalEmailKind.Completed => db.Withdrawals
        .Where(x => x.Id == id && x.PayoutEmailClaimedAt == null && x.Status == (byte)WithdrawStatus.Completed
          // a legacy card refund row is only ever emailed when ITS completion transition stamped the marker:
          // rows completed before the email existed have none and can never be claimed, by any caller
          && (x.Method != (byte)WithdrawalMethod.CardRefund || x.CardRefundEmailDueAt != null))
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.PayoutEmailClaimedAt, now)),
      WithdrawalEmailKind.PayNowDetailsRequired => db.Withdrawals
        .Where(x => x.Id == id && x.PayNowDetailsEmailClaimedAt == null
          && x.Status == (byte)WithdrawStatus.RequireManualIntervention
          && x.ManualReason == "paynow_details_required")
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.PayNowDetailsEmailClaimedAt, now)),
      WithdrawalEmailKind.CancelledUpgrade => db.Withdrawals
        .Where(x => x.Id == id && x.UpgradeCancelEmailClaimedAt == null && x.Status == (byte)WithdrawStatus.Cancel)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.UpgradeCancelEmailClaimedAt, now)),
      // the re-made notice: once per ORIGINAL withdrawal, which must be the one this tool cancelled
      WithdrawalEmailKind.Remade => db.Withdrawals
        .Where(x => x.Id == id && x.RemadeEmailClaimedAt == null && x.Status == (byte)WithdrawStatus.Cancel)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.RemadeEmailClaimedAt, now)),
      // legacy card withdrawal whose money came back because the card refused it
      WithdrawalEmailKind.CardRefundRejected => db.Withdrawals
        .Where(x => x.Id == id && x.CardRefusalEmailClaimedAt == null && x.Method == (byte)WithdrawalMethod.CardRefund
          && (x.Status == (byte)WithdrawStatus.Rejected || x.Status == (byte)WithdrawStatus.Cancel))
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.CardRefusalEmailClaimedAt, now)),
      _ => Task.FromResult(0),
    });
    // The claim is committed: whatever happens next, the caller must learn it won. Syncing the
    // tracked copy is best effort (a failure here must not turn a won claim into a lost email).
    if (at != null) await ReloadTracked(id);
    return at;
  }

  public async Task<DateTime?> ClaimLeg(Guid withdrawalId, Guid legId, WithdrawalEmailKind kind)
  {
    if (kind != WithdrawalEmailKind.CardRefundReturned) return null;
    return await this.ClaimWith(new WithdrawalEmailKey(withdrawalId, kind, legId), now => db.WithdrawalLegs
      .Where(x => x.Id == legId && x.WithdrawalId == withdrawalId && x.ReturnEmailClaimedAt == null
        && x.Status == (byte)WithdrawalLegStatus.ReturnedToWallet && x.Rail == (byte)WithdrawalLegRail.Card && !x.AbsorbedByFee)
      .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReturnEmailClaimedAt, now)));
  }

  // Public so the legacy PayNow claim (WithdrawalPayoutDeliveryRepository.ClaimEmail, its own conditions) shares
  // the same claim + Sending row transaction.
  public async Task<DateTime?> ClaimWith(WithdrawalEmailKey key, Func<DateTime, Task<int>> update)
  {
    var now = this.Stamp();
    await using var tx = this.InTransaction ? null : await db.Database.BeginTransactionAsync();
    var changed = await update(now);
    if (changed != 1)
    {
      if (tx != null) await tx.RollbackAsync();
      return null;
    }
    var leg = key.LegId ?? Guid.Empty;
    var kind = key.Kind.ToString();
    var sending = nameof(WithdrawalEmailDeliveryState.Sending);
    await db.Database.ExecuteSqlInterpolatedAsync($@"
      INSERT INTO ""WithdrawalEmailDeliveries"" (""WithdrawalId"", ""Kind"", ""LegId"", ""State"", ""Attempts"", ""ClaimedAt"", ""CreatedAt"", ""UpdatedAt"")
      VALUES ({key.WithdrawalId}, {kind}, {leg}, {sending}, 0, {now}, {now}, {now})
      ON CONFLICT (""WithdrawalId"", ""Kind"", ""LegId"")
      DO UPDATE SET ""State"" = {sending}, ""ClaimedAt"" = {now}, ""NextAttemptAt"" = NULL, ""HoldUntil"" = NULL, ""UpdatedAt"" = {now}");
    if (tx != null) await tx.CommitAsync();
    return now;
  }

  private async Task ReloadTracked(Guid id)
  {
    try
    {
      var tracked = db.ChangeTracker.Entries<WithdrawalData>().FirstOrDefault(x => x.Entity.Id == id);
      if (tracked != null) await tracked.ReloadAsync();
    }
    catch (Exception) { /* detached next to the claim: nothing else reads this tracked row */ }
  }

  private IQueryable<WithdrawalEmailDeliveryData> Rows(WithdrawalEmailKey key)
  {
    var kind = key.Kind.ToString();
    var leg = key.LegId ?? Guid.Empty;
    return db.WithdrawalEmailDeliveries.Where(x => x.WithdrawalId == key.WithdrawalId && x.Kind == kind && x.LegId == leg);
  }

  // Release the claim ONLY while it still holds `claimedAt` (a later claim by someone else is never undone).
  private async Task<int> Release(WithdrawalEmailKey key, DateTime claimedAt)
  {
    var id = key.WithdrawalId;
    return key.Kind switch
    {
      WithdrawalEmailKind.Completed => await db.Withdrawals.Where(x => x.Id == id && x.PayoutEmailClaimedAt == claimedAt)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.PayoutEmailClaimedAt, (DateTime?)null)),
      WithdrawalEmailKind.PayNowDetailsRequired => await db.Withdrawals.Where(x => x.Id == id && x.PayNowDetailsEmailClaimedAt == claimedAt)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.PayNowDetailsEmailClaimedAt, (DateTime?)null)),
      WithdrawalEmailKind.CancelledUpgrade => await db.Withdrawals.Where(x => x.Id == id && x.UpgradeCancelEmailClaimedAt == claimedAt)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.UpgradeCancelEmailClaimedAt, (DateTime?)null)),
      WithdrawalEmailKind.Remade => await db.Withdrawals.Where(x => x.Id == id && x.RemadeEmailClaimedAt == claimedAt)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.RemadeEmailClaimedAt, (DateTime?)null)),
      WithdrawalEmailKind.CardRefundRejected => await db.Withdrawals.Where(x => x.Id == id && x.CardRefusalEmailClaimedAt == claimedAt)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.CardRefusalEmailClaimedAt, (DateTime?)null)),
      WithdrawalEmailKind.CardRefundReturned => await db.WithdrawalLegs
        .Where(x => x.Id == key.LegId && x.WithdrawalId == id && x.ReturnEmailClaimedAt == claimedAt)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReturnEmailClaimedAt, (DateTime?)null)),
      _ => 0,
    };
  }

  public async Task<bool> IsClaimed(WithdrawalEmailKey key)
  {
    var id = key.WithdrawalId;
    return key.Kind switch
    {
      WithdrawalEmailKind.Completed => await db.Withdrawals.AnyAsync(x => x.Id == id && x.PayoutEmailClaimedAt != null),
      WithdrawalEmailKind.PayNowDetailsRequired => await db.Withdrawals.AnyAsync(x => x.Id == id && x.PayNowDetailsEmailClaimedAt != null),
      WithdrawalEmailKind.CancelledUpgrade => await db.Withdrawals.AnyAsync(x => x.Id == id && x.UpgradeCancelEmailClaimedAt != null),
      WithdrawalEmailKind.Remade => await db.Withdrawals.AnyAsync(x => x.Id == id && x.RemadeEmailClaimedAt != null),
      WithdrawalEmailKind.CardRefundRejected => await db.Withdrawals.AnyAsync(x => x.Id == id && x.CardRefusalEmailClaimedAt != null),
      WithdrawalEmailKind.CardRefundReturned => await db.WithdrawalLegs.AnyAsync(x => x.Id == key.LegId && x.ReturnEmailClaimedAt != null),
      _ => false,
    };
  }

  public async Task<bool> Hold(WithdrawalEmailKey key, DateTime until)
  {
    var now = this.Stamp();
    var next = WithdrawalEmailArnHold.NextCheck(now, until);
    var leg = key.LegId ?? Guid.Empty;
    var kind = key.Kind.ToString();
    var held = nameof(WithdrawalEmailDeliveryState.Held);
    // Only while the Completed claim is free: an email somebody already sent (an old pod: claim set, no delivery row) is not
    // held, and so never turns into a false "needs a human" flag later.
    var rows = await db.Database.ExecuteSqlInterpolatedAsync($@"
      INSERT INTO ""WithdrawalEmailDeliveries"" (""WithdrawalId"", ""Kind"", ""LegId"", ""State"", ""Attempts"", ""NextAttemptAt"", ""HoldUntil"", ""CreatedAt"", ""UpdatedAt"")
      SELECT {key.WithdrawalId}, {kind}, {leg}, {held}, 0, {next}, {until}, {now}, {now}
      WHERE NOT EXISTS (SELECT 1 FROM ""Withdrawals"" w WHERE w.""Id"" = {key.WithdrawalId} AND w.""PayoutEmailClaimedAt"" IS NOT NULL)
      ON CONFLICT (""WithdrawalId"", ""Kind"", ""LegId"")
      DO UPDATE SET ""State"" = {held}, ""NextAttemptAt"" = {next}, ""HoldUntil"" = {until}, ""UpdatedAt"" = {now}
      WHERE ""WithdrawalEmailDeliveries"".""State"" IN ('Held', 'Retry', 'GaveUp', 'Dropped')
        AND NOT EXISTS (SELECT 1 FROM ""Withdrawals"" w WHERE w.""Id"" = {key.WithdrawalId} AND w.""PayoutEmailClaimedAt"" IS NOT NULL)");
    return rows > 0;
  }

  public async Task<EmailSettled?> Settle(WithdrawalEmailKey key, DateTime? claimedAt, EmailAttemptResult result, string? error)
  {
    var now = this.Stamp();
    var failure = error is { Length: > 128 } ? error[..128] : error;
    if (result == EmailAttemptResult.Sent)
    {
      var done = await this.Rows(key).Where(x => x.State == nameof(WithdrawalEmailDeliveryState.Sending) && x.ClaimedAt == claimedAt)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, nameof(WithdrawalEmailDeliveryState.Sent))
          .SetProperty(x => x.SentAt, now).SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.NextAttemptAt, (DateTime?)null)
          .SetProperty(x => x.LastError, (string?)null));
      return done == 1 ? new EmailSettled(WithdrawalEmailDeliveryState.Sent, 0, null) : null;
    }

    await using var tx = this.InTransaction ? null : await db.Database.BeginTransactionAsync();
    var row = await this.Rows(key).AsNoTracking().FirstOrDefaultAsync();
    // the attempt must still own its row: a Sending row of ours, or (before any claim) no row / a Retry row
    var owned = claimedAt != null
      ? row is { State: nameof(WithdrawalEmailDeliveryState.Sending) } && row.ClaimedAt == claimedAt
      : row == null || row.State is nameof(WithdrawalEmailDeliveryState.Retry) or nameof(WithdrawalEmailDeliveryState.Held);
    if (!owned)
    {
      if (tx != null) await tx.RollbackAsync();
      return null;
    }

    if (result == EmailAttemptResult.Uncertain)
    {
      // the ownership is part of the write itself: a row somebody else moved since the read is left alone
      var flaggedRows = await this.Rows(key).Where(x => x.State == nameof(WithdrawalEmailDeliveryState.Sending) && x.ClaimedAt == claimedAt)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, nameof(WithdrawalEmailDeliveryState.Uncertain))
          .SetProperty(x => x.LastError, failure).SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.FlaggedAt, now)
          .SetProperty(x => x.NextAttemptAt, (DateTime?)null));
      if (flaggedRows != 1)
      {
        if (tx != null) await tx.RollbackAsync();
        return null;
      }
      await this.Flag(key, AdminAuditTypes.WithdrawalEmailUncertain, "uncertain", row!.Attempts, row.FirstFailedAt, failure);
      if (tx != null) await tx.CommitAsync();
      logger?.LogError("Withdrawal money email {Kind} for {WithdrawalId} leg {LegId}: the send's outcome is UNKNOWN ({Error}); the claim is kept and nothing is resent: a human must check",
        key.Kind, key.WithdrawalId, key.LegId, failure);
      return new EmailSettled(WithdrawalEmailDeliveryState.Uncertain, row.Attempts, null);
    }

    // a definite failure: the next try is scheduled and the claim goes free (only if it is still ours)
    var attempts = (row?.Attempts ?? 0) + 1;
    var first = row?.FirstFailedAt ?? now;
    var next = WithdrawalEmailRetryPolicy.NextAttempt(key.Kind, attempts, first, now);
    var state = next == null ? nameof(WithdrawalEmailDeliveryState.GaveUp) : nameof(WithdrawalEmailDeliveryState.Retry);
    var flagged = next == null ? (DateTime?)now : null;
    var leg = key.LegId ?? Guid.Empty;
    var kind = key.Kind.ToString();
    // The ownership is part of the write itself (not only of the read above): a claimed attempt only moves the Sending row
    // that still holds ITS claim value; a pre-claim failure only moves the Retry row it read (same UpdatedAt) or creates the
    // row when there is none. If anything else moved the row since: nothing is written, released, flagged or logged.
    int written;
    if (claimedAt != null)
      written = await this.Rows(key).Where(x => x.State == nameof(WithdrawalEmailDeliveryState.Sending) && x.ClaimedAt == claimedAt)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, state).SetProperty(x => x.Attempts, attempts)
          .SetProperty(x => x.ClaimedAt, (DateTime?)null).SetProperty(x => x.NextAttemptAt, next)
          .SetProperty(x => x.FirstFailedAt, first).SetProperty(x => x.LastError, failure)
          .SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.FlaggedAt, flagged));
    else if (row != null)
    {
      var before = row.UpdatedAt;
      written = await this.Rows(key).Where(x => (x.State == nameof(WithdrawalEmailDeliveryState.Retry) || x.State == nameof(WithdrawalEmailDeliveryState.Held)) && x.UpdatedAt == before)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, state).SetProperty(x => x.Attempts, attempts)
          .SetProperty(x => x.NextAttemptAt, next).SetProperty(x => x.FirstFailedAt, first).SetProperty(x => x.LastError, failure)
          .SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.FlaggedAt, flagged));
    }
    else
      written = await db.Database.ExecuteSqlInterpolatedAsync($@"
        INSERT INTO ""WithdrawalEmailDeliveries"" (""WithdrawalId"", ""Kind"", ""LegId"", ""State"", ""Attempts"", ""ClaimedAt"", ""NextAttemptAt"",
          ""FirstFailedAt"", ""LastError"", ""CreatedAt"", ""UpdatedAt"", ""FlaggedAt"")
        VALUES ({key.WithdrawalId}, {kind}, {leg}, {state}, {attempts}, NULL, {next}, {first}, {failure}, {now}, {now}, {flagged})
        ON CONFLICT (""WithdrawalId"", ""Kind"", ""LegId"") DO NOTHING");
    if (written != 1)
    {
      if (tx != null) await tx.RollbackAsync();
      return null;
    }
    // only now, with the row ours, the claim goes free (and only while it still holds our claim value)
    if (claimedAt is { } mine) await this.Release(key, mine);
    if (next == null) await this.Flag(key, AdminAuditTypes.WithdrawalEmailGaveUp, "gave_up", attempts, first, failure);
    if (tx != null) await tx.CommitAsync();
    if (next == null)
      logger?.LogError("Withdrawal money email {Kind} for {WithdrawalId} leg {LegId} GAVE UP after {Attempts} failed attempt(s) since {First:o} ({Error}): needs a human",
        key.Kind, key.WithdrawalId, key.LegId, attempts, first, failure);
    else
      logger?.LogWarning("Withdrawal money email {Kind} for {WithdrawalId} leg {LegId} failed (attempt {Attempts}, {Error}); retry at {Next:o}",
        key.Kind, key.WithdrawalId, key.LegId, attempts, failure, next);
    return new EmailSettled(next == null ? WithdrawalEmailDeliveryState.GaveUp : WithdrawalEmailDeliveryState.Retry, attempts, next);
  }

  // ids, counts and enum words only (docs/admin-audit-trail.md): no address, no name, no message text
  private async Task Flag(WithdrawalEmailKey key, string type, string outcome, int attempts, DateTime? firstFailedAt, string? error)
  {
    var recorded = await audit.RecordOrSkip(new AdminAuditEntry
    {
      Type = type,
      Outcome = outcome,
      WithdrawalId = key.WithdrawalId,
      LegId = key.LegId,
      Details = new Dictionary<string, string?>
      {
        ["kind"] = key.Kind.ToString(),
        ["attempts"] = attempts.ToString(global::System.Globalization.CultureInfo.InvariantCulture),
        ["first_failed_at"] = firstFailedAt?.ToString("o"),
        ["last_error"] = error,
      },
    });
    if (recorded.IsFailure()) throw recorded.FailureOrDefault()!;
  }

  public async Task<IReadOnlyList<WithdrawalEmailDelivery>> Due(DateTime now, int limit)
  {
    var retry = nameof(WithdrawalEmailDeliveryState.Retry);
    var held = nameof(WithdrawalEmailDeliveryState.Held);
    var rows = await db.WithdrawalEmailDeliveries.AsNoTracking()
      .Where(x => (x.State == retry || x.State == held) && x.NextAttemptAt <= now)
      .OrderBy(x => x.NextAttemptAt).Take(limit).ToListAsync();
    return rows.Select(ToDomain).ToArray();
  }

  public async Task<WithdrawalEmailDelivery?> Get(WithdrawalEmailKey key)
  {
    var row = await this.Rows(key).AsNoTracking().FirstOrDefaultAsync();
    return row == null ? null : ToDomain(row);
  }

  public async Task<IReadOnlyList<WithdrawalEmailKey>> FlagStale(DateTime olderThan, int limit)
  {
    var sending = nameof(WithdrawalEmailDeliveryState.Sending);
    var stale = await db.WithdrawalEmailDeliveries.AsNoTracking()
      .Where(x => x.State == sending && x.UpdatedAt < olderThan).OrderBy(x => x.UpdatedAt).Take(limit).ToListAsync();
    var flagged = new List<WithdrawalEmailKey>();
    foreach (var row in stale)
    {
      var key = ToDomain(row).Key;
      var now = this.Stamp();
      await using var tx = this.InTransaction ? null : await db.Database.BeginTransactionAsync();
      var changed = await this.Rows(key).Where(x => x.State == sending && x.UpdatedAt == row.UpdatedAt)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, nameof(WithdrawalEmailDeliveryState.Uncertain))
          .SetProperty(x => x.LastError, "interrupted").SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.FlaggedAt, now));
      if (changed != 1)
      {
        if (tx != null) await tx.RollbackAsync();
        continue;
      }
      await this.Flag(key, AdminAuditTypes.WithdrawalEmailUncertain, "uncertain", row.Attempts, row.FirstFailedAt, "interrupted");
      if (tx != null) await tx.CommitAsync();
      flagged.Add(key);
      logger?.LogError("Withdrawal money email {Kind} for {WithdrawalId} leg {LegId}: claimed at {ClaimedAt:o} and never settled (a pod died, or lost the answer); the claim is kept and nothing is resent: a human must check",
        key.Kind, key.WithdrawalId, key.LegId, row.ClaimedAt);
    }
    return flagged;
  }

  public async Task<bool> Flag(WithdrawalEmailDelivery row, WithdrawalEmailDeliveryState state, string reason)
  {
    if (state is not (WithdrawalEmailDeliveryState.GaveUp or WithdrawalEmailDeliveryState.Uncertain))
      throw new ArgumentOutOfRangeException(nameof(state));
    var key = row.Key;
    var now = this.Stamp();
    var retry = nameof(WithdrawalEmailDeliveryState.Retry);
    var name = state.ToString();
    var before = row.UpdatedAt;
    await using var tx = this.InTransaction ? null : await db.Database.BeginTransactionAsync();
    var changed = await this.Rows(key).Where(x => (x.State == retry || x.State == nameof(WithdrawalEmailDeliveryState.Held)) && x.UpdatedAt == before)
      .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, name).SetProperty(x => x.LastError, reason)
        .SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.FlaggedAt, now).SetProperty(x => x.NextAttemptAt, (DateTime?)null));
    if (changed != 1)
    {
      if (tx != null) await tx.RollbackAsync();
      return false;
    }
    await this.Flag(key, state == WithdrawalEmailDeliveryState.GaveUp ? AdminAuditTypes.WithdrawalEmailGaveUp : AdminAuditTypes.WithdrawalEmailUncertain,
      state == WithdrawalEmailDeliveryState.GaveUp ? "gave_up" : "uncertain", row.Attempts, row.FirstFailedAt, reason);
    if (tx != null) await tx.CommitAsync();
    logger?.LogError("Withdrawal money email {Kind} for {WithdrawalId} leg {LegId} is now {State} ({Reason}): needs a human; nothing is sent",
      key.Kind, key.WithdrawalId, key.LegId, state, reason);
    return true;
  }

  public async Task<bool> Close(WithdrawalEmailKey key, WithdrawalEmailDeliveryState state, string reason, DateTime? ifUpdatedAt = null)
  {
    var now = this.Stamp();
    var retry = nameof(WithdrawalEmailDeliveryState.Retry);
    var name = state.ToString();
    var held = nameof(WithdrawalEmailDeliveryState.Held);
    return await this.Rows(key).Where(x => (x.State == retry || x.State == held) && (ifUpdatedAt == null || x.UpdatedAt == ifUpdatedAt))
      .ExecuteUpdateAsync(s => s.SetProperty(x => x.State, name).SetProperty(x => x.LastError, reason)
        .SetProperty(x => x.UpdatedAt, now).SetProperty(x => x.NextAttemptAt, (DateTime?)null)) == 1;
  }

  private static WithdrawalEmailDelivery ToDomain(WithdrawalEmailDeliveryData x) => new(
    new WithdrawalEmailKey(x.WithdrawalId, Enum.Parse<WithdrawalEmailKind>(x.Kind), x.LegId == Guid.Empty ? null : x.LegId),
    Enum.Parse<WithdrawalEmailDeliveryState>(x.State), x.Attempts, x.NextAttemptAt, x.FirstFailedAt, x.LastError, x.UpdatedAt, x.HoldUntil);
}
