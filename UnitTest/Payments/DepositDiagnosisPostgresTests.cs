using App.Modules.Payments;
using App.Modules.Payments.Data;
using App.Modules.Withdrawals.Data;
using Microsoft.EntityFrameworkCore;
using UnitTest.Wallets;

namespace UnitTest.Payments;

public class DepositDiagnosisPostgresTests(WalletPiecesLivePostgres postgres) : IClassFixture<WalletPiecesLivePostgres>
{
  [LocalPostgresFact]
  public async Task Diagnosis_budget_is_global_user_bounded_and_cannot_spend_or_pause_the_worker_row()
  {
    await using var db = postgres.Context();
    var worker = new PostgresGatewayCallBudget(db);
    (await worker.TryTake(20)).Should().BeTrue();
    var takes = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
    {
      await using var pod = postgres.Context();
      return (User: i % 3, Took: await new PostgresDepositDiagnosisBudget(pod).ForUser($"user-{i % 3}").TryTake(5));
    }));
    takes.Count(t => t.Took).Should().Be(5);
    takes.GroupBy(t => t.User).Should().OnlyContain(g => g.Count(t => t.Took) <= 2);
    var row = await db.AutoReconcileBudgets.AsNoTracking().SingleAsync(b => b.Key == PostgresGatewayCallBudget.WorkerKey);
    row.Tokens.Should().Be(19);
    await new PostgresDepositDiagnosisBudget(db).ForUser("user-0").Pause(TimeSpan.FromMinutes(1));
    (await worker.PausedUntil()).Should().BeNull();
    (await worker.TryTake(20)).Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task Immutable_credit_marker_is_evidence_even_when_no_transaction_exists()
  {
    await using var db = postgres.Context();
    var id = Guid.NewGuid();
    var evidence = new PaymentCreditEvidence(db);
    (await evidence.HasCredit(id)).Should().BeFalse();
    db.PaymentCredits.Add(new PaymentCreditData { PaymentId = id, WalletId = Guid.NewGuid(), Amount = 1m, CreatedAt = DateTime.UtcNow });
    await db.SaveChangesAsync();
    (await db.Transactions.AnyAsync(t => t.PaymentId == id)).Should().BeFalse();
    (await evidence.HasCredit(id)).Should().BeTrue();
  }
}
