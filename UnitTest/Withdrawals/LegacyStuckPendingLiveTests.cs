using App.Modules.Withdrawals.API.V1;
using CSharp_Result;
using Domain.Audit;
using Domain.Exceptions;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using UnitTest.Admin;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// Legacy stuck-Pending on real Postgres: a LEGACY PayNow withdrawal that is
// Pending but carries payout bookkeeping from an Airwallex send by older zinc
// (which returned the row to Pending on ANY create failure, a timeout included).
// The admin "Refresh status" (Reconcile) proves GET-only that no transfer of the
// withdrawal is alive or paid before anything may release or re-send its money.
public partial class LegacyWithdrawalLiveTests
{
  // what older zinc left behind: Pending, a fee snapshot and an attempt counter, no gateway word
  private async Task Stick(Rig rig, Guid id, int attempt, string? transferId = null, DateTime? requestedAt = null, string? gatewayStatus = null)
  {
    await using var db = postgres.Context();
    var row = await db.Withdrawals.SingleAsync(x => x.Id == id);
    row.Fee = 0.25m;
    row.PayoutAttempt = attempt;
    row.ConfirmationNumber = transferId;
    row.PayoutRequestedAt = requestedAt;
    row.GatewayStatus = gatewayStatus;
    await db.SaveChangesAsync();
    _ = rig;
  }

  private static GatewayPayout Transfer(string requestId, string status, string? id = null) => new()
  {
    Id = id ?? $"trf_{requestId}", RequestId = requestId, GatewayStatus = status,
    Outcome = status is "PAID" or "SETTLED" ? PayoutOutcome.Settled
      : status is "FAILED" or "CANCELLED" or "REJECTED" or "RETURNED" ? PayoutOutcome.Failed : PayoutOutcome.InFlight,
  };

  private static string[] Candidates(Guid id, int attempt) => LegacyPayoutProof.CandidateRequestIds(id, attempt).ToArray();

  private async Task<Rig> StuckRig() { var rig = await NewRig(); await rig.PayNowDeposit(50); return rig; }

  private static void Unchanged(WithdrawalPrincipal p)
  {
    p.Status.Status.Should().Be(WithdrawStatus.Pending);
    p.Payout!.GatewayStatus.Should().BeNull();
    p.Payout.ToRes().DefinitivelyFailed.Should().BeFalse();
  }

  private async Task ReleasingActionsAreRefused(Rig rig, Guid id)
  {
    var books = await rig.Books();
    (await rig.Run(s => s.Reject(id, rig.Admin, "stuck"))).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    (await rig.Run(s => s.Cancel(id, rig.User, "stuck"))).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    (await rig.Run(s => s.Approve(id))).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    (await rig.Run(s => s.Complete(id, rig.Admin, "paid by hand", new MemoryStream([1]), HandPayments.CashOut))).FailureOrDefault()
      .Should().BeOfType<InvalidWithdrawalOperationException>("paying by hand while an earlier transfer may land pays twice");
    (await rig.Books()).Should().Be(books);
    rig.Gateway.PayoutCalls.Should().BeEmpty("nothing is ever sent while an earlier transfer may exist");
    (await rig.Read(id)).Status.Status.Should().Be(WithdrawStatus.Pending);
  }

  [LocalPostgresFact]
  public async Task No_transfer_under_any_request_id_proves_the_stuck_row_retired_and_reject_then_releases_once()
  {
    var rig = await StuckRig();
    rig.Actor.Id = rig.Admin;
    var id = await rig.Seed(10, WithdrawalMethod.PayNow);
    await Stick(rig, id, attempt: 2);
    await ReleasingActionsAreRefused(rig, id);
    var books = await rig.Books();

    var proven = Rig.Ok(await rig.Run(s => s.Reconcile(id)));

    rig.Gateway.ListedRequestIds.Should().Equal(Candidates(id, 2));
    var created = (await rig.Read(id)).CreatedAt;
    rig.Gateway.ListingScopes.Should().OnlyContain(x => x.OwnerPrefix == id.ToString() && x.From == created.AddDays(-1),
      "an explicit window from a day before the withdrawal, never the gateway's 30-day default");
    proven.Payout!.ProvenAttempt.Should().Be(2);
    rig.Gateway.ListedRequestIds.Should().Contain([id.ToString(), $"{id}-0", $"{id}-1", $"{id}-2", $"{id}-5"]);
    proven.Status.Status.Should().Be(WithdrawStatus.Pending);
    proven.Payout!.GatewayStatus.Should().Be("FAILED");
    proven.Payout.ToRes().DefinitivelyFailed.Should().BeTrue("argon shows Reject / Cancel / Approve for a definitively failed payout");
    proven.Payout.GatewayCheckedAt.Should().NotBeNull();
    proven.Payout.LastError.Should().StartWith("Proven at").And.Contain($"{id}-5");
    (await rig.Books()).Should().Be(books, "the proof never moves money");
    var audit = (await Audit(id)).Should().ContainSingle().Subject;
    (audit.Type, audit.Outcome, audit.ActorId).Should().Be((AdminAuditTypes.WithdrawalPayoutProvenRetired, "no_transfer", rig.Admin));

    // a second refresh is a no-op (already retired): no new lookups, no new audit row
    rig.Gateway.ListedRequestIds.Clear();
    Rig.Ok(await rig.Run(s => s.Reconcile(id)));
    rig.Gateway.ListedRequestIds.Should().BeEmpty();

    Rig.Ok(await rig.Run(s => s.Reject(id, rig.Admin, "stuck legacy payout, proven never created")));
    (await rig.Books()).Should().Be((books.Usable + 10, books.WithdrawReserve - 10));
    (await rig.Run(s => s.Reject(id, rig.Admin, "again"))).IsFailure().Should().BeTrue();
    (await rig.Run(s => s.Cancel(id, rig.User, "again"))).IsFailure().Should().BeTrue();
    (await rig.Books()).Should().Be((books.Usable + 10, books.WithdrawReserve - 10), "released exactly once");
    rig.Gateway.PayoutCalls.Should().BeEmpty();
  }

  // Review blocker: older zinc requeued a parked row without asking the gateway,
  // so attempt 1 may be PAID behind a later attempt 2 that FAILED. The FAILED word
  // speaks only for attempt 2: nothing may release the reserve until the full
  // proof has looked at every attempt, and here it must refuse.
  [LocalPostgresFact]
  public async Task A_failed_latest_attempt_does_not_retire_earlier_ones()
  {
    var rig = await StuckRig();
    var id = await rig.Seed(10, WithdrawalMethod.PayNow);
    await Stick(rig, id, attempt: 2, gatewayStatus: "FAILED");
    rig.Gateway.Transfers[$"{id}-1"] = [Transfer($"{id}-1", "PAID")];
    rig.Gateway.Transfers[$"{id}-2"] = [Transfer($"{id}-2", "FAILED")];
    (await rig.Read(id)).ToRes().Payout!.DefinitivelyFailed.Should().BeFalse("argon must not offer Reject / Cancel / Approve");
    await ReleasingActionsAreRefused(rig, id);

    var after = Rig.Ok(await rig.Run(s => s.Reconcile(id)));

    rig.Gateway.ListedRequestIds.Should().Equal(Candidates(id, 2), "the terminal word alone never short-circuits the proof");
    (after.Status.Status, after.Payout!.GatewayStatus, after.Payout.ProvenAttempt).Should().Be((WithdrawStatus.Pending, "FAILED", (int?)null));
    after.Payout.LastError.Should().StartWith("NOT safe").And.Contain("PAID");
    await ReleasingActionsAreRefused(rig, id);

    // once attempt 1 is gone too, the proof retires the row for every attempt and Reject works
    rig.Gateway.Transfers.Remove($"{id}-1");
    var proven = Rig.Ok(await rig.Run(s => s.Reconcile(id)));
    proven.Payout!.ProvenAttempt.Should().Be(2);
    proven.ToRes().Payout!.DefinitivelyFailed.Should().BeTrue();
    var books = await rig.Books();
    Rig.Ok(await rig.Run(s => s.Reject(id, rig.Admin, "proven")));
    (await rig.Books()).Should().Be((books.Usable + 10, books.WithdrawReserve - 10));
  }

  // The one-attempt case keeps today's behaviour: a first send the gateway refused
  // definitively (REJECTED) is retired without a proof.
  [LocalPostgresFact]
  public async Task A_single_definitively_rejected_attempt_needs_no_proof()
  {
    var rig = await StuckRig();
    var id = await rig.Seed(10, WithdrawalMethod.PayNow);
    await Stick(rig, id, attempt: 1, gatewayStatus: "REJECTED");
    (await rig.Read(id)).ToRes().Payout!.DefinitivelyFailed.Should().BeTrue();
    Rig.Ok(await rig.Run(s => s.Reconcile(id)));
    rig.Gateway.ListedRequestIds.Should().BeEmpty();
    Rig.Ok(await rig.Run(s => s.Reject(id, rig.Admin, "refused by the gateway")));
  }

  [LocalPostgresFact]
  public async Task A_proven_row_can_be_cancelled_and_its_reserve_returns_once()
  {
    var rig = await StuckRig();
    var id = await rig.Seed(10, WithdrawalMethod.PayNow);
    await Stick(rig, id, attempt: 1);
    var books = await rig.Books();
    Rig.Ok(await rig.Run(s => s.Reconcile(id)));
    Rig.Ok(await rig.Run(s => s.Cancel(id, rig.User, "changed my mind")));
    (await rig.Books()).Should().Be((books.Usable + 10, books.WithdrawReserve - 10));
  }

  [LocalPostgresFact]
  public async Task A_live_transfer_under_attempt_1_only_changes_nothing()
  {
    // a blank status is not terminal either
    foreach (var status in new[] { "PROCESSING", "IN_APPROVAL", "" })
    {
      var rig = await StuckRig();
      var id = await rig.Seed(10, WithdrawalMethod.PayNow);
      await Stick(rig, id, attempt: 2);
      rig.Gateway.Transfers[$"{id}-1"] = [Transfer($"{id}-1", status)];

      var after = Rig.Ok(await rig.Run(s => s.Reconcile(id)));

      Unchanged(after);
      after.Payout!.LastError.Should().StartWith("NOT safe");
      (await Audit(id)).Should().BeEmpty();
      await ReleasingActionsAreRefused(rig, id);
    }
  }

  [LocalPostgresFact]
  public async Task Every_found_transfer_terminally_failed_proves_retired()
  {
    var rig = await StuckRig();
    var id = await rig.Seed(10, WithdrawalMethod.PayNow);
    await Stick(rig, id, attempt: 2);
    rig.Gateway.Transfers[$"{id}-1"] = [Transfer($"{id}-1", "FAILED")];
    rig.Gateway.Transfers[$"{id}-2"] = [Transfer($"{id}-2", "CANCELLED")];

    var proven = Rig.Ok(await rig.Run(s => s.Reconcile(id)));

    proven.Payout!.GatewayStatus.Should().Be("CANCELLED", "the current attempt's own terminal word");
    proven.Payout.ToRes().DefinitivelyFailed.Should().BeTrue();
    (await Audit(id)).Should().ContainSingle().Which.Outcome.Should().Be("all_failed");
  }

  [LocalPostgresFact]
  public async Task A_gateway_error_or_timeout_on_one_request_id_changes_nothing()
  {
    foreach (var failure in new Func<Task<Result<IReadOnlyList<GatewayPayout>>>>[]
             {
               () => Task.FromResult(Down<IReadOnlyList<GatewayPayout>>()),
               () => throw new TaskCanceledException("synthetic timeout"),
             })
    {
      var rig = await StuckRig();
      var id = await rig.Seed(10, WithdrawalMethod.PayNow);
      await Stick(rig, id, attempt: 2);
      rig.Gateway.ListPayoutsAnswer = r => r == $"{id}-1" ? failure()
        : Task.FromResult<Result<IReadOnlyList<GatewayPayout>>>(Array.Empty<GatewayPayout>());

      var after = Rig.Ok(await rig.Run(s => s.Reconcile(id)));

      Unchanged(after);
      after.Payout!.LastError.Should().StartWith("Could not prove");
      (await Audit(id)).Should().BeEmpty();
      await ReleasingActionsAreRefused(rig, id);
    }
  }

  [LocalPostgresFact]
  public async Task A_paid_transfer_of_the_current_attempt_takes_the_normal_completion_path()
  {
    var rig = await StuckRig();
    var id = await rig.Seed(10, WithdrawalMethod.PayNow);
    await Stick(rig, id, attempt: 1);
    rig.Gateway.Transfers[$"{id}-1"] = [Transfer($"{id}-1", "PAID", "trf_paid")];
    var books = await rig.Books();

    var done = Rig.Ok(await rig.Run(s => s.Reconcile(id)));

    done.Status.Status.Should().Be(WithdrawStatus.Completed);
    done.Payout!.ConfirmationNumber.Should().Be("trf_paid");
    (await rig.Books()).Should().Be((books.Usable, books.WithdrawReserve - 10), "the reserve is collected once, never released");
    (await Audit(id)).Should().ContainSingle().Which.Outcome.Should().Be("found_paid");
    rig.Gateway.PayoutCalls.Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task A_paid_transfer_of_an_older_attempt_changes_nothing()
  {
    var rig = await StuckRig();
    var id = await rig.Seed(10, WithdrawalMethod.PayNow);
    await Stick(rig, id, attempt: 2);
    rig.Gateway.Transfers[$"{id}-1"] = [Transfer($"{id}-1", "PAID")];

    var after = Rig.Ok(await rig.Run(s => s.Reconcile(id)));

    Unchanged(after);
    after.Payout!.LastError.Should().Contain("PAID");
    await ReleasingActionsAreRefused(rig, id);
  }

  [LocalPostgresFact]
  public async Task A_stored_transfer_id_is_looked_up_and_must_be_found_terminal()
  {
    // found and failed: retired
    var rig = await StuckRig();
    var id = await rig.Seed(10, WithdrawalMethod.PayNow);
    await Stick(rig, id, attempt: 2, transferId: "trf_stored");
    rig.Gateway.Transfers[$"{id}-1"] = [Transfer($"{id}-1", "FAILED", "trf_stored")];
    Rig.Ok(await rig.Run(s => s.Reconcile(id))).Payout!.GatewayStatus.Should().Be("FAILED");
    rig.Gateway.LookedUpTransferIds.Should().Equal("trf_stored");

    // positive control: a stored transfer Airwallex returns by id but NOT in its own listing
    // means the listing is incomplete, so nothing is proven
    var hidden = await rig.Seed(10, WithdrawalMethod.PayNow);
    await Stick(rig, hidden, attempt: 1, transferId: "trf_hidden");
    rig.Gateway.Transfers[$"stash-{hidden}"] = [Transfer($"{hidden}-1", "FAILED", "trf_hidden")];
    var unproven = Rig.Ok(await rig.Run(s => s.Reconcile(hidden)));
    Unchanged(unproven);
    unproven.Payout!.LastError.Should().Contain("cannot be trusted");

    // a stored id Airwallex does not find (404) proves nothing
    var other = await rig.Seed(10, WithdrawalMethod.PayNow);
    await Stick(rig, other, attempt: 1, transferId: "trf_vanished");
    var after = Rig.Ok(await rig.Run(s => s.Reconcile(other)));
    Unchanged(after);
    after.Payout!.LastError.Should().Contain("trf_vanished");
  }

  [LocalPostgresFact]
  public async Task A_recent_attempt_is_never_proven()
  {
    var rig = await StuckRig();
    var id = await rig.Seed(10, WithdrawalMethod.PayNow);
    await Stick(rig, id, attempt: 1, requestedAt: DateTime.UtcNow.AddHours(-2));
    (await rig.Run(s => s.Reconcile(id))).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    rig.Gateway.ListedRequestIds.Should().BeEmpty();
    Unchanged(await rig.Read(id));
  }

  // The proof holds the send lock across its lookups and write: an approve that
  // arrives meanwhile waits, then sees the proven row and sends exactly once.
  [LocalPostgresFact]
  public async Task Concurrent_approve_waits_for_the_proof_and_sends_once()
  {
    var rig = await StuckRig();
    var id = await rig.Seed(10, WithdrawalMethod.PayNow);
    await Stick(rig, id, attempt: 2);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var first = 0;
    rig.Gateway.ListPayoutsAnswer = async _ =>
    {
      if (Interlocked.Increment(ref first) == 1) { entered.SetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
      return Array.Empty<GatewayPayout>();
    };

    var proving = rig.Run(s => s.Reconcile(id));
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
    var approving = rig.Run(s => s.Approve(id));
    (await BlockedOnAdvisoryLock(approving)).Should().BeTrue("approve must wait for the proof's send lock");
    release.SetResult();

    Rig.Ok(await proving).Payout!.GatewayStatus.Should().Be("FAILED");
    var approved = Rig.Ok(await approving);
    approved.Status.Status.Should().Be(WithdrawStatus.Processing);
    approved.Payout!.Attempt.Should().Be(3);
    rig.Gateway.PayoutCalls.Select(c => c.RequestId).Should().Equal($"{id}-3");
  }

  // The proof read the row as stuck-Pending, then waited for the send lock
  // while an approve claimed it: after the lock it re-reads, sees the row is no
  // longer stuck-Pending, and neither looks anything up nor writes.
  [LocalPostgresFact]
  public async Task A_proof_that_waited_behind_an_approve_changes_nothing()
  {
    var rig = await StuckRig();
    var id = await rig.Seed(10, WithdrawalMethod.PayNow);
    await Stick(rig, id, attempt: 1);
    Task<Result<WithdrawalPrincipal>> proving;
    await using (var db = postgres.Context())
    {
      await using (await new App.Modules.Withdrawals.Data.WithdrawalPayoutDeliveryRepository(db).Lock(id))
      {
        proving = rig.Run(s => s.Reconcile(id));
        (await BlockedOnAdvisoryLock(proving)).Should().BeTrue("the proof waits for the send lock");
        // what an approve's claim commits while it holds the lock
        await rig.Execute($"""UPDATE "Withdrawals" SET "Status" = 4, "PayoutAttempt" = 2 WHERE "Id" = {id}""");
      }
    }
    var after = Rig.Ok(await proving);
    after.Status.Status.Should().Be(WithdrawStatus.Processing);
    after.Payout!.GatewayStatus.Should().BeNull();
    rig.Gateway.ListedRequestIds.Should().BeEmpty("the row was no longer stuck-Pending when the proof got the lock");
    (await Audit(id)).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task A_pending_row_without_any_payout_record_is_unchanged()
  {
    var rig = await StuckRig();
    var id = await rig.Seed(10, WithdrawalMethod.PayNow);
    (await rig.Run(s => s.Reconcile(id))).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    rig.Gateway.ListedRequestIds.Should().BeEmpty();
    var row = await rig.Read(id);
    (row.Status.Status, row.Payout).Should().Be((WithdrawStatus.Pending, (WithdrawalPayout?)null));
    (await Audit(id)).Should().BeEmpty();
    var books = await rig.Books();
    Rig.Ok(await rig.Run(s => s.Reject(id, rig.Admin, "no payout, as before")));
    (await rig.Books()).Should().Be((books.Usable + 10, books.WithdrawReserve - 10));
  }

  [LocalPostgresFact]
  public async Task A_webhook_poke_never_proves_a_stuck_row()
  {
    var rig = await StuckRig();
    var id = await rig.Seed(10, WithdrawalMethod.PayNow);
    await Stick(rig, id, attempt: 1);
    (await rig.Run(s => s.Reconcile(id, countInconclusive: false))).IsFailure().Should().BeTrue();
    rig.Gateway.ListedRequestIds.Should().BeEmpty();
    Unchanged(await rig.Read(id));
  }
}
