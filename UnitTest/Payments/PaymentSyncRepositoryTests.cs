using System.Transactions;
using App.Modules.Payments.Data;
using App.Modules.Transactions.Data;
using CSharp_Result;
using Domain.Payment;
using Domain.Transaction;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Payments;

// Provider-backed tests of the sync's only write, PaymentRepository.RestoreSucceeded,
// on a throwaway Unix-socket PostgreSQL (opt-in: ZINC_TEST_POSTGRES_BIN).
public class PaymentSyncRepositoryTests
{
  private const string Regressed = "REQUIRES_CUSTOMER_ACTION";

  [PaymentRacePostgresFact]
  public async Task A_regressed_row_with_a_matching_deposit_is_restored_with_a_history_entry()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await SeedTransaction(o, id, TransactionType.Deposit, 40m);

      var r = await Restore(o, id, Regressed, 0m, 40m);

      r.Restored.Should().BeTrue();
      var row = await Read(o, id);
      row.Status.Should().Be("SUCCEEDED");
      row.CapturedAmount.Should().Be(40m);
      row.Statuses.Statuses.Select(s => s.Status).Should().Contain("SUCCEEDED (resync)");
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_SUCCEEDED_committed_between_dry_run_and_apply_makes_the_apply_skip()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      // the reviewer's case: planned as REQUIRES_CUSTOMER_ACTION/0 -> 40, then a
      // webhook commits SUCCEEDED/40 before the apply
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await SeedTransaction(o, id, TransactionType.Deposit, 40m);
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
      {
        var row = await c.Payments.SingleAsync(x => x.Id == id);
        row.Status = "SUCCEEDED";
        row.CapturedAmount = 40m;
        await c.SaveChangesAsync();
      }

      var r = await Restore(o, id, Regressed, 0m, 40m);

      r.Restored.Should().BeFalse();
      r.Reason.Should().Be("changed since plan");
      var after = await Read(o, id);
      after.Status.Should().Be("SUCCEEDED");
      after.CapturedAmount.Should().Be(40m);
      after.Statuses.Statuses.Select(s => s.Status).Should().NotContain("SUCCEEDED (resync)");
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_writer_holding_the_row_lock_while_the_apply_waits_is_never_overwritten()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await SeedTransaction(o, id, TransactionType.Deposit, 40m);

      // a webhook transaction has written SUCCEEDED/40 but not yet committed
      await using var writer = PaymentRepositoryRaceTests.Ctx(o);
      var scope = new TransactionScope(
        TransactionScopeOption.RequiresNew,
        new TransactionOptions { IsolationLevel = IsolationLevel.RepeatableRead },
        TransactionScopeAsyncFlowOption.Enabled
      );
      var row = await writer.Payments.SingleAsync(x => x.Id == id);
      row.Status = "SUCCEEDED";
      row.CapturedAmount = 40m;
      await writer.SaveChangesAsync();

      // its own request: must not join the writer's ambient transaction
      var apply = Task.Run(async () =>
      {
        using var own = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        return await Restore(o, id, Regressed, 0m, 40m);
      });
      await Task.Delay(500);
      apply.IsCompleted.Should().BeFalse("the apply must wait on the row lock");
      scope.Complete();
      scope.Dispose();

      var r = await apply;
      r.Restored.Should().BeFalse();
      var after = await Read(o, id);
      after.Status.Should().Be("SUCCEEDED");
      after.CapturedAmount.Should().Be(40m);
      after.Statuses.Statuses.Select(s => s.Status).Should().NotContain("SUCCEEDED (resync)");
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_context_that_still_tracks_the_old_row_cannot_apply_a_stale_plan()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await SeedTransaction(o, id, TransactionType.Deposit, 40m);

      await using var stale = PaymentRepositoryRaceTests.Ctx(o);
      (await stale.Payments.SingleAsync(x => x.Id == id)).Status.Should().Be(Regressed);
      await using (var other = PaymentRepositoryRaceTests.Ctx(o))
      {
        var row = await other.Payments.SingleAsync(x => x.Id == id);
        row.Status = "SUCCEEDED";
        row.CapturedAmount = 40m;
        await other.SaveChangesAsync();
      }

      var r = await new PaymentRepository(stale, NullLogger<PaymentRepository>.Instance)
        .RestoreSucceeded(id, Regressed, 0m, 40m);

      r.Get().Restored.Should().BeFalse();
      (await Read(o, id)).Status.Should().Be("SUCCEEDED");
    });
  }

  [PaymentRacePostgresFact]
  public async Task Without_a_matching_Deposit_ledger_row_nothing_is_written()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var none = await PaymentRepositoryRaceTests.SeedPending(o);
      var wrongAmount = await PaymentRepositoryRaceTests.SeedPending(o);
      await SeedTransaction(o, wrongAmount, TransactionType.Deposit, 25m);
      var wrongType = await PaymentRepositoryRaceTests.SeedPending(o);
      await SeedTransaction(o, wrongType, TransactionType.BookingRefund, 40m);

      foreach (var id in new[] { none, wrongAmount, wrongType })
      {
        (await Restore(o, id, Regressed, 0m, 40m)).Restored.Should().BeFalse();
        var row = await Read(o, id);
        row.Status.Should().Be(Regressed);
        row.CapturedAmount.Should().Be(0m);
      }
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_planned_captured_that_differs_from_the_row_is_skipped()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await SeedTransaction(o, id, TransactionType.Deposit, 40m);

      (await Restore(o, id, Regressed, 5m, 40m)).Restored.Should().BeFalse();
      (await Restore(o, id, "REQUIRES_PAYMENT_METHOD", 0m, 40m)).Restored.Should().BeFalse();
      (await Restore(o, Guid.NewGuid(), Regressed, 0m, 40m)).Restored.Should().BeFalse("no such row");
      (await Read(o, id)).Status.Should().Be(Regressed);
    });
  }

  [PaymentRacePostgresFact]
  public async Task ListForSync_reports_the_amount_of_a_linked_Deposit_row_only()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var withDeposit = await PaymentRepositoryRaceTests.SeedPending(o);
      await SeedTransaction(o, withDeposit, TransactionType.Deposit, 40m);
      var withRefund = await PaymentRepositoryRaceTests.SeedPending(o);
      await SeedTransaction(o, withRefund, TransactionType.BookingRefund, 40m);
      var bare = await PaymentRepositoryRaceTests.SeedPending(o);

      await using var c = PaymentRepositoryRaceTests.Ctx(o);
      var repo = new PaymentRepository(c, NullLogger<PaymentRepository>.Instance);
      var wallets = await c.Payments.AsNoTracking().Select(x => new { x.Id, x.WalletId }).ToArrayAsync();
      var byId = new Dictionary<Guid, decimal?>();
      foreach (var w in wallets)
        foreach (var row in (await repo.ListForSync(w.WalletId)).Get())
          byId[row.Payment.Reference.Id] = row.DepositAmount;

      byId[withDeposit].Should().Be(40m);
      byId[withRefund].Should().BeNull("only a TransactionType.Deposit link means the wallet was credited");
      byId[bare].Should().BeNull();
      c.ChangeTracker.Entries().Should().BeEmpty("the plan snapshot is untracked");
    });
  }

  [PaymentRacePostgresFact]
  public async Task Wallet_ids_page_in_stable_order_strictly_after_the_cursor()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      for (var i = 0; i < 5; i++)
        await PaymentRepositoryRaceTests.SeedPending(o);
      // two payments on one wallet still count once
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
      {
        var first = await c.Payments.AsNoTracking().OrderBy(x => x.Id).FirstAsync();
        var id = Guid.NewGuid();
        c.Payments.Add(
          new PaymentData
          {
            Id = id,
            WalletId = first.WalletId,
            CreatedAt = DateTime.UtcNow,
            ExternalReference = $"int_{id:N}",
            Gateway = "Airwallex",
            Currency = "SGD",
            Amount = 1m,
            CapturedAmount = 0m,
            Status = "REQUIRES_CUSTOMER_ACTION",
            LastUpdated = DateTime.UtcNow,
            AdditionalData = System.Text.Json.JsonDocument.Parse("{}"),
            Statuses = new() { Statuses = [] },
          }
        );
        await c.SaveChangesAsync();
      }

      await using var ctx = PaymentRepositoryRaceTests.Ctx(o);
      var repo = new PaymentRepository(ctx, NullLogger<PaymentRepository>.Instance);
      var all = (await repo.WalletIdsWithPayments(null, 100)).Get();
      all.Should().HaveCount(5).And.OnlyHaveUniqueItems();

      var seen = new List<Guid>();
      Guid? cursor = null;
      while (true)
      {
        var page = (await repo.WalletIdsWithPayments(cursor, 2)).Get();
        if (page.Count == 0)
          break;
        seen.AddRange(page);
        cursor = page[^1];
      }
      seen.Should().Equal(all, "paging by 'strictly after' walks the same order without gaps or repeats");
    });
  }

  private static async Task<PaymentRestoreResult> Restore(
    PaymentRepositoryRaceTests.LocalOptions o,
    Guid id,
    string status,
    decimal captured,
    decimal newCaptured
  )
  {
    await using var c = PaymentRepositoryRaceTests.Ctx(o);
    var r = await new PaymentRepository(c, NullLogger<PaymentRepository>.Instance)
      .RestoreSucceeded(id, status, captured, newCaptured);
    return r.Get();
  }

  private static async Task<PaymentData> Read(PaymentRepositoryRaceTests.LocalOptions o, Guid id)
  {
    await using var c = PaymentRepositoryRaceTests.Ctx(o);
    return await c.Payments.AsNoTracking().SingleAsync(x => x.Id == id);
  }

  private static async Task SeedTransaction(
    PaymentRepositoryRaceTests.LocalOptions o,
    Guid paymentId,
    TransactionType type,
    decimal amount
  )
  {
    await using var c = PaymentRepositoryRaceTests.Ctx(o);
    var wallet = await c.Payments.AsNoTracking().Where(x => x.Id == paymentId).Select(x => x.WalletId).SingleAsync();
    c.Transactions.Add(
      new TransactionData
      {
        Id = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,
        Name = "t",
        Description = "t",
        TransactionType = (short)type,
        Amount = amount,
        From = "gateway",
        To = "wallet",
        WalletId = wallet,
        PaymentId = paymentId,
      }
    );
    await c.SaveChangesAsync();
  }

  [PaymentRacePostgresFact]
  public async Task Only_a_regressed_REQUIRES_row_with_captured_zero_is_ever_restored()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await SeedTransaction(o, id, TransactionType.Deposit, 40m);
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
      {
        var row = await c.Payments.SingleAsync(x => x.Id == id);
        row.Status = "CANCELLED";
        await c.SaveChangesAsync();
      }

      var cancelled = await Restore(o, id, "CANCELLED", 0m, 40m);
      var partial = await Restore(o, id, Regressed, 10m, 40m);

      cancelled.Restored.Should().BeFalse("CANCELLED is outside the incident cohort");
      partial.Restored.Should().BeFalse("a non-zero captured is outside the incident cohort");
      (await Read(o, id)).Status.Should().Be("CANCELLED");
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_stale_tracked_context_never_writes_back_an_old_status_history()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await SeedTransaction(o, id, TransactionType.Deposit, 40m);

      await using var stale = PaymentRepositoryRaceTests.Ctx(o);
      var tracked = await stale.Payments.SingleAsync(x => x.Id == id);
      tracked.Statuses.Statuses.Should().BeEmpty();

      // a repeat REQUIRES_* webhook appends history elsewhere (same status, captured 0)
      await using (var other = PaymentRepositoryRaceTests.Ctx(o))
      {
        var row = await other.Payments.SingleAsync(x => x.Id == id);
        row.Statuses.Statuses.Add(new PaymentStatusEntryData { Status = Regressed, Updated = DateTime.UtcNow });
        other.Payments.Update(row);
        await other.SaveChangesAsync();
      }

      var r = await new PaymentRepository(stale, NullLogger<PaymentRepository>.Instance)
        .RestoreSucceeded(id, Regressed, 0m, 40m);

      r.Get().Restored.Should().BeTrue();
      var after = await Read(o, id);
      after.Status.Should().Be("SUCCEEDED");
      after.Statuses.Statuses.Select(s => s.Status).Should().Equal(Regressed, "SUCCEEDED (resync)");
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_Deposit_row_deleted_while_the_apply_waits_makes_it_skip()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await SeedTransaction(o, id, TransactionType.Deposit, 40m);

      // an admin deletes the ledger row; the delete has not committed yet
      await using var deleter = PaymentRepositoryRaceTests.Ctx(o);
      var scope = new TransactionScope(
        TransactionScopeOption.RequiresNew,
        new TransactionOptions { IsolationLevel = IsolationLevel.RepeatableRead },
        TransactionScopeAsyncFlowOption.Enabled
      );
      var tx = await deleter.Transactions.SingleAsync(x => x.PaymentId == id);
      deleter.Transactions.Remove(tx);
      await deleter.SaveChangesAsync();

      var apply = Task.Run(async () =>
      {
        using var own = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
        return await Restore(o, id, Regressed, 0m, 40m);
      });
      await Task.Delay(500);
      apply.IsCompleted.Should().BeFalse("the apply must wait on the Deposit row lock");
      scope.Complete();
      scope.Dispose();

      (await apply).Restored.Should().BeFalse();
      (await Read(o, id)).Status.Should().Be(Regressed);
    });
  }

  [PaymentRacePostgresFact]
  public async Task Running_inside_an_ambient_transaction_is_refused()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await SeedTransaction(o, id, TransactionType.Deposit, 40m);

      Result<PaymentRestoreResult> r;
      using (
        var outer = new TransactionScope(
          TransactionScopeOption.RequiresNew,
          new TransactionOptions { IsolationLevel = IsolationLevel.RepeatableRead },
          TransactionScopeAsyncFlowOption.Enabled
        )
      )
      {
        await using var c = PaymentRepositoryRaceTests.Ctx(o);
        r = await new PaymentRepository(c, NullLogger<PaymentRepository>.Instance)
          .RestoreSucceeded(id, Regressed, 0m, 40m);
      }

      r.IsSuccess().Should().BeFalse();
      (await Read(o, id)).Status.Should().Be(Regressed);
    });
  }
}
