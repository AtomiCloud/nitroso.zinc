using App.Modules.Admin.Data;
using Domain.Audit;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using UnitTest.Admin;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// The admin audit trail (!A162) of the LEGACY withdrawal decisions on real Postgres: approve, reject, an admin
// cancel, manual completion, requeue and force-completion each write exactly one row in their transaction;
// the owner cancelling and the webhook completing write none; no beneficiary name or phone is stored.
public partial class LegacyWithdrawalLiveTests
{
  private async Task<List<AdminAuditEventData>> Audit(Guid withdrawalId)
  {
    await using var db = postgres.Context();
    return await AdminAuditKit.Rows(db, q => q.Where(x => x.WithdrawalId == withdrawalId));
  }

  private static string Attempt(Guid id, int attempt) => $"{id}-{attempt}";

  [LocalPostgresFact]
  public async Task Legacy_paynow_approve_then_force_complete_each_write_one_row_without_the_payee()
  {
    var rig = await NewRig();
    await rig.PayNowDeposit(50);
    rig.Actor.Id = rig.User; // the owner requests it (self-service)
    var w = Rig.Ok(await rig.CreatePayNow(30));
    rig.Actor.Id = rig.Admin;
    rig.Actor.Id = rig.Admin;

    Rig.Ok(await rig.Run(s => s.Approve(w.Id)));
    var approve = (await Audit(w.Id)).Should().ContainSingle().Subject;
    (approve.Type, approve.Outcome, approve.ActorId, approve.WalletId, approve.UserId, approve.Amount)
      .Should().Be((AdminAuditTypes.WithdrawalApprove, "approved", rig.Admin, rig.Wallet, rig.User, 30m));
    approve.Fee.Should().BeGreaterThan(0m);
    approve.BeneficiaryHash.Should().MatchRegex("^[0-9a-f]{64}$");

    var confirmation = (await rig.Read(w.Id)).Payout!.ConfirmationNumber;
    rig.Gateway.PayoutStatuses[Attempt(w.Id, 1)] = new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = confirmation };
    Rig.Ok(await rig.Run(s => s.ForceCompletePayout(w.Id, rig.Admin)));

    var rows = await Audit(w.Id);
    rows.Select(r => r.Type).Should().Equal(AdminAuditTypes.WithdrawalApprove, AdminAuditTypes.WithdrawalForceCompletePayout);
    var forced = rows[1];
    (forced.Direction, forced.Amount, forced.Fee, forced.BeneficiaryHash)
      .Should().Be((AdminAuditDirections.Debit, 30m, approve.Fee, approve.BeneficiaryHash), "same payee, same keyed hash");

    await using var db = postgres.Context();
    var raw = await AdminAuditKit.RawText(db, null, w.Id);
    foreach (var pii in new[] { "Jane", "Tan", "91234567", "+65" })
      raw.Should().NotContain(pii, "audit rows never store a beneficiary name or phone");
  }

  [LocalPostgresFact]
  public async Task A_webhook_settling_the_payout_writes_no_audit_row()
  {
    var rig = await NewRig();
    await rig.PayNowDeposit(50);
    rig.Actor.Id = rig.User; // the owner requests it (self-service)
    var w = Rig.Ok(await rig.CreatePayNow(30));
    rig.Actor.Id = rig.Admin;
    Rig.Ok(await rig.Run(s => s.Approve(w.Id)));
    var confirmation = (await rig.Read(w.Id)).Payout!.ConfirmationNumber!;

    Rig.Ok(await rig.Run(s => s.CompletePayout(w.Id, confirmation, 1)));

    (await Audit(w.Id)).Select(r => r.Type).Should().Equal(AdminAuditTypes.WithdrawalApprove);
  }

  [LocalPostgresFact]
  public async Task Legacy_reject_and_admin_cancel_each_write_one_row_and_the_owner_cancel_none()
  {
    var rig = await NewRig();
    await rig.PayNowDeposit(90);
    var rejected = await rig.Seed(20, WithdrawalMethod.PayNow);
    var mine = await rig.Seed(20, WithdrawalMethod.PayNow);
    var theirs = await rig.Seed(20, WithdrawalMethod.PayNow);

    Rig.Ok(await rig.Run(s => s.Reject(rejected, rig.Admin, "duplicate")));
    rig.Actor.Kind = AdminAuditActorKinds.User;
    Rig.Ok(await rig.Run(s => s.Cancel(mine, rig.User, "changed my mind")));
    rig.Actor.Kind = AdminAuditActorKinds.Admin;
    Rig.Ok(await rig.Run(s => s.Cancel(theirs, rig.User, "cancel for upgrade")));

    var reject = (await Audit(rejected)).Should().ContainSingle().Subject;
    (reject.Type, reject.Reason, reject.Amount).Should().Be((AdminAuditTypes.WithdrawalReject, "duplicate", 20m));
    (await Audit(mine)).Should().BeEmpty();
    (await Audit(theirs)).Should().ContainSingle().Which.Type.Should().Be(AdminAuditTypes.WithdrawalCancel);
  }

  // Review #2: an admin creating a withdrawal FOR a user reserves that user's money (and names the payee):
  // one row. The owner (even a staff member on their own wallet) requesting their own: none.
  [LocalPostgresFact]
  public async Task Creating_a_withdrawal_for_a_user_is_audited_and_requesting_your_own_is_not()
  {
    var rig = await NewRig();
    await rig.PayNowDeposit(60);
    rig.Actor.Id = rig.Admin;
    var forUser = Rig.Ok(await rig.CreatePayNow(20));
    rig.Actor.Id = rig.User; // a staff member on their own wallet is self-service
    var own = Rig.Ok(await rig.CreatePayNow(20));
    Rig.Ok(await rig.Run(s => s.Cancel(own.Id, rig.User, "mine")));

    var row = (await Audit(forUser.Id)).Should().ContainSingle().Subject;
    (row.Type, row.ActorId, row.Amount, row.UserId).Should().Be((AdminAuditTypes.WithdrawalCreateForUser, rig.Admin, 20m, rig.User));
    row.LedgerTransactionId.Should().NotBeNull();
    row.BeneficiaryHash.Should().MatchRegex("^[0-9a-f]{64}$");
    (await Audit(own.Id)).Should().BeEmpty();
  }

  // The send lock opens the connection BEFORE the money transaction: a failed audit write must still roll
  // the reject (reserve release, ledger, status) back with it.
  [LocalPostgresFact]
  public async Task A_failed_audit_write_under_the_send_lock_rolls_the_legacy_reject_back()
  {
    var rig = await NewRig();
    await rig.PayNowDeposit(50);
    var id = await rig.Seed(20, WithdrawalMethod.PayNow);
    var books = await rig.Books();

    rig.AuditOverride = new FailingAuditLog();
    (await rig.Run(s => s.Reject(id, rig.Admin, "duplicate"))).IsFailure().Should().BeTrue();

    (await rig.Read(id)).Status.Status.Should().Be(WithdrawStatus.Pending);
    (await rig.Books()).Should().Be(books);
    rig.AuditOverride = null;
    Rig.Ok(await rig.Run(s => s.Reject(id, rig.Admin, "duplicate")));
    (await Audit(id)).Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task Legacy_manual_complete_writes_one_debit_row_and_a_refused_complete_none()
  {
    var rig = await NewRig();
    await rig.PayNowDeposit(50);
    var id = await rig.Seed(30, WithdrawalMethod.PayNow);

    Rig.Ok(await rig.Run(s => s.Complete(id, rig.Admin, "", new MemoryStream([1]), HandPayments.CashOut)));
    (await rig.Run(s => s.Complete(id, rig.Admin, "", new MemoryStream([1]), HandPayments.CashOut))).IsFailure().Should().BeTrue();

    var row = (await Audit(id)).Should().ContainSingle().Subject;
    (row.Type, row.Direction, row.Amount).Should().Be((AdminAuditTypes.WithdrawalManualComplete, AdminAuditDirections.Debit, 30m));
    row.Fee.Should().BeGreaterThan(0m);
  }

  [LocalPostgresFact]
  public async Task Legacy_requeue_of_a_parked_paynow_withdrawal_writes_one_row()
  {
    var rig = await NewRig();
    await rig.PayNowDeposit(50);
    rig.Actor.Id = rig.User; // the owner requests it (self-service)
    var w = Rig.Ok(await rig.CreatePayNow(30));
    rig.Actor.Id = rig.Admin;
    Rig.Ok(await rig.Run(s => s.Approve(w.Id)));
    await rig.Execute($"UPDATE \"Withdrawals\" SET \"Status\" = {(byte)WithdrawStatus.RequireManualIntervention} WHERE \"Id\" = {w.Id}");
    var confirmation = (await rig.Read(w.Id)).Payout!.ConfirmationNumber;
    rig.Gateway.PayoutStatuses[Attempt(w.Id, 1)] = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = confirmation };

    Rig.Ok(await rig.Run(s => s.Requeue(w.Id)));

    (await Audit(w.Id)).Select(r => (r.Type, r.Outcome)).Should().Equal(
      (AdminAuditTypes.WithdrawalApprove, "approved"), (AdminAuditTypes.WithdrawalRequeue, "requeued"));
  }
}
