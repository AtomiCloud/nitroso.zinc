using System.Text.Json;
using App.Modules.Payments.Airwallex;
using App.Modules.Payments.Data;
using App.Modules.Transactions.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Transaction;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Withdrawals;

namespace UnitTest.Payments;

// Finding #9: generic API deletes must never destroy financial evidence, and a
// credited payment must stay credited even if its ledger link goes missing.
public class FinancialEvidenceTests
{
  // ---------------------------------------------------------------- unit

  [Fact]
  public async Task A_ledger_transaction_can_never_be_deleted_through_the_service()
  {
    var repo = new RecordingTransactionRepository();
    var service = new TransactionService(repo);

    var result = await service.Delete(Guid.NewGuid());

    result.IsFailure().Should().BeTrue("ledger rows are append-only evidence");
    result.FailureOrDefault().Should().BeOfType<FinancialEvidenceProtectedException>();
    repo.DeleteCalls.Should().Be(0, "the refusal must happen before the repository is touched");
  }

  [Theory]
  [InlineData(WithdrawStatus.Pending)]
  [InlineData(WithdrawStatus.Processing)]
  [InlineData(WithdrawStatus.Completed)]
  [InlineData(WithdrawStatus.Rejected)]
  public async Task A_withdrawal_can_never_be_deleted_through_the_service(WithdrawStatus status)
  {
    var withdrawal = WithdrawalServiceGuardTests.WithdrawalWith(status);
    var (service, _, _, _, _) = WithdrawalServiceGuardTests.Make(withdrawal);

    // the fake repository throws if Delete reaches it
    var result = await service.Delete(withdrawal.Principal.Id);

    result.IsFailure().Should().BeTrue("a withdrawal always carries a reserve / refund history");
    result.FailureOrDefault().Should().BeOfType<FinancialEvidenceProtectedException>();
  }

  private sealed class RecordingTransactionRepository : ITransactionRepository
  {
    public int DeleteCalls;

    public Task<Result<IEnumerable<TransactionPrincipal>>> Search(TransactionSearch search) =>
      throw new NotSupportedException();

    public Task<Result<Transaction?>> Get(Guid id, string? userId) => throw new NotSupportedException();

    public Task<Result<TransactionPrincipal>> Create(Guid walletId, TransactionRecord record, Guid? paymentId = null) =>
      throw new NotSupportedException();

    public Task<Result<Unit?>> Delete(Guid id)
    {
      DeleteCalls++;
      return Task.FromResult<Result<Unit?>>(new Unit());
    }
  }

  // ---------------------------------------------------------------- live (opt-in Postgres)

  [PaymentRacePostgresFact]
  public async Task A_credited_payment_cannot_be_deleted_by_id_or_reference()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await WebhookRig.Deliver(o, id, "evt_1");
      (await WebhookRig.Count(o, "Transactions", id)).Should().Be(1);

      await using var db = PaymentRepositoryRaceTests.Ctx(o);
      var repo = new PaymentRepository(db, NullLogger<PaymentRepository>.Instance);
      var byId = await repo.DeleteById(id);
      var byRef = await repo.DeleteByRef($"int_{id:N}");

      byId.IsFailure().Should().BeTrue();
      byId.FailureOrDefault().Should().BeOfType<FinancialEvidenceProtectedException>();
      byRef.IsFailure().Should().BeTrue();
      byRef.FailureOrDefault().Should().BeOfType<FinancialEvidenceProtectedException>();
      await using var check = PaymentRepositoryRaceTests.Ctx(o);
      (await check.Payments.AnyAsync(x => x.Id == id)).Should().BeTrue("the payment evidence survives");
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_pending_payment_without_any_money_can_still_be_deleted()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);

      await using var db = PaymentRepositoryRaceTests.Ctx(o);
      var repo = new PaymentRepository(db, NullLogger<PaymentRepository>.Instance);
      (await repo.DeleteById(id)).IsSuccess().Should().BeTrue();

      await using var check = PaymentRepositoryRaceTests.Ctx(o);
      (await check.Payments.AnyAsync(x => x.Id == id)).Should().BeFalse();
      (await repo.DeleteById(id)).Get().Should().BeNull("a second delete is a plain not-found");
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_replayed_success_webhook_after_the_ledger_link_went_missing_does_not_credit_twice()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await WebhookRig.Deliver(o, id, "evt_1");
      var (usable, lots, deposits) = await Snapshot(o, id);
      (usable, lots, deposits).Should().Be((40m, 1, 1));

      // the attack of finding #9, simulated at the database: the deposit
      // ledger row (and its lot movements) vanish while the payment stays
      // SUCCEEDED and the lot / wallet balance stay in place
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        await c.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"Transactions\" WHERE \"PaymentId\" = {id}");
      (await Snapshot(o, id)).Deposits.Should().Be(0);

      // a genuine redelivery of the success event (new event id, valid signature)
      await WebhookRig.Deliver(o, id, "evt_2");

      var after = await Snapshot(o, id);
      after.Usable.Should().Be(40m, "the wallet must not be credited a second time");
      after.Lots.Should().Be(1, "no second deposit lot");
      after.Deposits.Should().Be(0, "no second deposit ledger row is minted");
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_user_whose_wallet_holds_money_evidence_cannot_be_deleted_but_an_empty_one_can()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await WebhookRig.Deliver(o, id, "evt_1");
      string userId;
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        userId = await c.Payments.Where(x => x.Id == id).Select(x => x.Wallet.UserId).SingleAsync();

      await using var db = PaymentRepositoryRaceTests.Ctx(o);
      var repo = new App.Modules.Users.Data.UserRepository(db, NullLogger<App.Modules.Users.Data.UserRepository>.Instance);
      var refused = await repo.Delete(userId);
      refused.FailureOrDefault().Should().BeOfType<FinancialEvidenceProtectedException>();
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
      {
        (await c.Transactions.CountAsync(t => t.PaymentId == id)).Should().Be(1, "the ledger survives the refused delete");
        (await c.Payments.AnyAsync(x => x.Id == id)).Should().BeTrue();
      }

      // a user with no money evidence at all is still deletable
      var emptyId = $"empty-{Guid.NewGuid():N}";
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
      {
        c.Users.Add(new App.Modules.Users.Data.UserData { Id = emptyId, Username = emptyId });
        await c.SaveChangesAsync();
      }
      (await repo.Delete(emptyId)).IsSuccess().Should().BeTrue();
      (await repo.Delete(emptyId)).Get().Should().BeNull();
    });
  }

  [PaymentRacePostgresFact]
  public async Task The_migration_backfills_markers_from_ledger_rows_and_from_lots_whose_ledger_row_was_already_deleted()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      // roll back to just before the marker table, seed history, migrate forward
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        await Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions
          .GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(c.Database)
          .MigrateAsync("20261218212317_AddWithdrawalFairShareFee");

      var withLedger = await PaymentRepositoryRaceTests.SeedPending(o);
      var lotOnly = await PaymentRepositoryRaceTests.SeedPending(o);
      var neverCredited = await PaymentRepositoryRaceTests.SeedPending(o);
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
      {
        var w1 = await c.Payments.Where(x => x.Id == withLedger).Select(x => x.WalletId).SingleAsync();
        var w2 = await c.Payments.Where(x => x.Id == lotOnly).Select(x => x.WalletId).SingleAsync();
        c.Transactions.Add(new TransactionData { Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow, Name = "t", Description = "t", TransactionType = 0, Amount = 40m, From = "g", To = "w", WalletId = w1, PaymentId = withLedger });
        c.WalletLots.Add(new App.Modules.Wallets.Data.Lots.WalletLotData { Id = Guid.NewGuid(), WalletId = w2, PaymentId = lotOnly, Source = 1, CreatedAt = DateTime.UtcNow, Original = 40m, Usable = 40m });
        await c.SaveChangesAsync();
      }

      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        await c.Database.MigrateAsync();

      await using var check = PaymentRepositoryRaceTests.Ctx(o);
      var marked = await check.PaymentCredits.Select(x => x.PaymentId).ToListAsync();
      marked.Should().BeEquivalentTo(new[] { withLedger, lotOnly });
      marked.Should().NotContain(neverCredited);
    });
  }

  private static async Task<(decimal Usable, int Lots, int Deposits)> Snapshot(PaymentRepositoryRaceTests.LocalOptions o, Guid id)
  {
    await using var c = PaymentRepositoryRaceTests.Ctx(o);
    var wallet = await c.Payments.AsNoTracking().Where(x => x.Id == id).Select(x => x.Wallet).SingleAsync();
    var lots = await c.WalletLots.CountAsync(l => l.PaymentId == id);
    var deposits = await c.Transactions.CountAsync(t => t.PaymentId == id);
    return (wallet.Usable, lots, deposits);
  }
}

// A real-repository webhook rig shared by the live evidence / webhook tests.
internal static class WebhookRig
{
  public const string Key = "live-webhook-key";

  public static string NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();

  public static AirwallexHmacCalculator Calc() =>
    new(
      Options.Create(
        new PaymentOption
        {
          Airwallex = new AirwallexOption
          {
            WebhookKey = Key,
            ApiKey = "",
            BaseAddress = "",
            ClientId = "",
          },
        }
      )
    );

  public static string SucceededJson(Guid paymentId, string eventId) =>
    "{\"id\":\"" + eventId + "\",\"name\":\"payment_intent.succeeded\",\"data\":{\"object\":{\"id\":\"int_"
    + paymentId.ToString("N") + "\",\"request_id\":\"" + paymentId
    + "\",\"amount\":40,\"captured_amount\":40,\"currency\":\"SGD\",\"status\":\"SUCCEEDED\","
    + "\"latest_payment_attempt\":{\"status\":\"PAID\",\"payment_method\":{\"type\":\"card\","
    + "\"card\":{\"brand\":\"visa\",\"last4\":\"4242\",\"fingerprint\":\"fp_1\"}}}}}}";

  public static async Task<Result<Unit>> Deliver(PaymentRepositoryRaceTests.LocalOptions o, Guid paymentId, string eventId)
  {
    await using var db = PaymentRepositoryRaceTests.Ctx(o);
    var payments = new PaymentService(
      new PaymentRepository(db, NullLogger<PaymentRepository>.Instance),
      new NoGateway(),
      new App.Modules.Wallets.Data.WalletRepository(
        db,
        NullLogger<App.Modules.Wallets.Data.WalletRepository>.Instance,
        Options.Create(new AppOption { WalletPiecesEnabled = true })
      ),
      new TransactionRepository(db, NullLogger<TransactionRepository>.Instance),
      new TransactionGenerator(),
      new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance),
      new App.Modules.Withdrawals.FeeCalculator(
        new App.Modules.Withdrawals.Data.FeeRepository(db, NullLogger<App.Modules.Withdrawals.Data.FeeRepository>.Instance)
      )
    );
    var calc = Calc();
    var webhook = new AirwallexWebhookService(
      payments,
      null!,
      new AirwallexEventAdapter(),
      calc,
      NullLogger<AirwallexWebhookService>.Instance,
      null
    );
    var json = SucceededJson(paymentId, eventId);
    var ts = NowMs();
    var sig = calc.Compute(ts, json).SuccessOrDefault()!;
    var evt = JsonSerializer.Deserialize<AirwallexEvent>(json)!;
    return await webhook.ProcessEvent(evt, ts, json, sig);
  }

  // production entry point: raw bytes -> signature -> window -> dedupe -> handle
  public static async Task<Result<Unit>> DeliverRaw(PaymentRepositoryRaceTests.LocalOptions o, string json)
  {
    await using var db = PaymentRepositoryRaceTests.Ctx(o);
    var web = Build(db);
    var raw = System.Text.Encoding.UTF8.GetBytes(json);
    var ts = NowMs();
    return await web.ProcessRawWebhook(ts, raw, Calc().Compute(ts, raw).SuccessOrDefault()!);
  }

  private static AirwallexWebhookService Build(MainDbContext db)
  {
    var payments = new PaymentService(
      new PaymentRepository(db, NullLogger<PaymentRepository>.Instance),
      new NoGateway(),
      new App.Modules.Wallets.Data.WalletRepository(
        db,
        NullLogger<App.Modules.Wallets.Data.WalletRepository>.Instance,
        Options.Create(new AppOption { WalletPiecesEnabled = true })
      ),
      new TransactionRepository(db, NullLogger<TransactionRepository>.Instance),
      new TransactionGenerator(),
      new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance),
      new App.Modules.Withdrawals.FeeCalculator(
        new App.Modules.Withdrawals.Data.FeeRepository(db, NullLogger<App.Modules.Withdrawals.Data.FeeRepository>.Instance)
      )
    );
    return new AirwallexWebhookService(
      payments,
      null!,
      new AirwallexEventAdapter(),
      Calc(),
      NullLogger<AirwallexWebhookService>.Instance,
      eventStore: new WebhookEventStore(db)
    );
  }

  public static async Task<int> Count(PaymentRepositoryRaceTests.LocalOptions o, string table, Guid paymentId)
  {
    await using var c = PaymentRepositoryRaceTests.Ctx(o);
    return table switch
    {
      "Transactions" => await c.Transactions.CountAsync(t => t.PaymentId == paymentId),
      _ => throw new ArgumentException(table),
    };
  }

  private sealed class NoGateway : IPaymentGateway
  {
    public Task<Result<(PaymentReference, PaymentRecord, PaymentSecret)>> Create(Guid id, decimal amount, string currency) =>
      throw new NotSupportedException();
  }
}
