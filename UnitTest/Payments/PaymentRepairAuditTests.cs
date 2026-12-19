using App.Modules.Payments.Data;
using App.Modules.Transactions.Data;
using CSharp_Result;
using Domain.Audit;
using Domain.Payment;
using Domain.Transaction;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Admin;

namespace UnitTest.Payments;

// The admin payment repairs (payments/resync apply, payments/methods/backfill apply) relabel money: each
// written repair leaves exactly one admin audit row in ITS OWN transaction, a skipped one none, and a failed
// audit write undoes the repair. Real Postgres (opt-in: ZINC_TEST_POSTGRES_BIN).
public class PaymentRepairAuditTests
{
  private static async Task Credit(PaymentRepositoryRaceTests.LocalOptions o, Guid paymentId)
  {
    await using var c = PaymentRepositoryRaceTests.Ctx(o);
    var wallet = await c.Payments.AsNoTracking().Where(x => x.Id == paymentId).Select(x => x.WalletId).SingleAsync();
    c.Transactions.Add(new TransactionData
    {
      Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow, Name = "t", Description = "t", TransactionType = (short)TransactionType.Deposit,
      Amount = 40m, From = "gateway", To = "wallet", WalletId = wallet, PaymentId = paymentId,
    });
    await c.SaveChangesAsync();
  }

  private static async Task<List<App.Modules.Admin.Data.AdminAuditEventData>> Rows(PaymentRepositoryRaceTests.LocalOptions o, Guid paymentId)
  {
    await using var c = PaymentRepositoryRaceTests.Ctx(o);
    return await AdminAuditKit.Rows(c, q => q.Where(x => x.SubjectId == paymentId));
  }

  [PaymentRacePostgresFact]
  public async Task A_resync_restore_writes_one_row_a_skip_none_and_a_failed_audit_undoes_it()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await Credit(o, id);

      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        (await new PaymentRepository(c, NullLogger<PaymentRepository>.Instance, new FailingAuditLog())
          .RestoreSucceeded(id, "REQUIRES_CUSTOMER_ACTION", 0m, 40m)).IsFailure().Should().BeTrue();
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        (await c.Payments.AsNoTracking().SingleAsync(x => x.Id == id)).Status.Should().Be("REQUIRES_CUSTOMER_ACTION");
      (await Rows(o, id)).Should().BeEmpty();

      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        (await new PaymentRepository(c, NullLogger<PaymentRepository>.Instance, AdminAuditKit.Log(c, new TestAuditActor { Id = "owner-1" }))
          .RestoreSucceeded(id, "REQUIRES_CUSTOMER_ACTION", 0m, 40m)).Get().Restored.Should().BeTrue();
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        (await new PaymentRepository(c, NullLogger<PaymentRepository>.Instance, AdminAuditKit.Log(c, new TestAuditActor()))
          .RestoreSucceeded(id, "REQUIRES_CUSTOMER_ACTION", 0m, 40m)).Get().Restored.Should().BeFalse();

      var row = (await Rows(o, id)).Should().ContainSingle().Subject;
      (row.Type, row.ActorId, row.Amount, row.SubjectKind).Should().Be((AdminAuditTypes.PaymentResyncRestore, "owner-1", 40m, "Payment"));
      row.WalletId.Should().NotBeNull();
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_method_backfill_write_is_one_row_with_no_card_details_and_a_failed_audit_undoes_it()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await Credit(o, id);
      var visa = new CapturedMethod("card", "visa", "4242", "fp_secret_1");

      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        (await new PaymentRepository(c, NullLogger<PaymentRepository>.Instance, new FailingAuditLog())
          .WriteMethodIfNull(id, $"int_{id:N}", visa)).IsFailure().Should().BeTrue();
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        (await c.Payments.AsNoTracking().SingleAsync(x => x.Id == id)).Method.Should().BeNull();

      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        (await new PaymentRepository(c, NullLogger<PaymentRepository>.Instance, AdminAuditKit.Log(c, new TestAuditActor()))
          .WriteMethodIfNull(id, $"int_{id:N}", visa)).Get().Written.Should().BeTrue();

      var row = (await Rows(o, id)).Should().ContainSingle().Subject;
      (row.Type, row.Outcome).Should().Be((AdminAuditTypes.PaymentMethodBackfill, "written"));
      row.Details.Should().Contain("card");
      await using var check = PaymentRepositoryRaceTests.Ctx(o);
      var raw = string.Join("\n", await check.Database.SqlQuery<string>(
        $"SELECT row_to_json(a)::text AS \"Value\" FROM \"AdminAuditEvents\" a WHERE a.\"SubjectId\" = {id}").ToListAsync());
      raw.Should().NotContain("4242").And.NotContain("fp_secret_1");
    });
  }
}
