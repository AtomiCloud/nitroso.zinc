using System.Text.Json;
using App.Modules.Payments.Data;
using App.Modules.Transactions.Data;
using CSharp_Result;
using Domain.Payment;
using Domain.Transaction;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Payments;

// Provider-backed tests of the payment-method writes on a throwaway Unix-socket
// PostgreSQL (opt-in: ZINC_TEST_POSTGRES_BIN): the backfill's conditional
// UPDATE, its candidate queries, and the repository's no-overwrite rule.
public class PaymentMethodBackfillRepositoryTests
{
  private static PaymentRepository Repo(App.StartUp.Database.MainDbContext c) =>
    new(c, NullLogger<PaymentRepository>.Instance);

  private static async Task Credit(PaymentRepositoryRaceTests.LocalOptions o, Guid paymentId, TransactionType type = TransactionType.Deposit)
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
        Amount = 40m,
        From = "gateway",
        To = "wallet",
        WalletId = wallet,
        PaymentId = paymentId,
      }
    );
    await c.SaveChangesAsync();
  }

  private static async Task<PaymentData> Read(PaymentRepositoryRaceTests.LocalOptions o, Guid id)
  {
    await using var c = PaymentRepositoryRaceTests.Ctx(o);
    return await c.Payments.AsNoTracking().SingleAsync(x => x.Id == id);
  }

  private static async Task SetMethod(PaymentRepositoryRaceTests.LocalOptions o, Guid id, string method, string? brand = null)
  {
    await using var c = PaymentRepositoryRaceTests.Ctx(o);
    var row = await c.Payments.SingleAsync(x => x.Id == id);
    row.Method = method;
    row.CardBrand = brand;
    await c.SaveChangesAsync();
  }

  private static string IntentOf(Guid id) => $"int_{id:N}";

  private static readonly CapturedMethod Visa = new("card", "visa", "4242", "fp_1");

  [PaymentRacePostgresFact]
  public async Task The_write_sets_method_and_card_and_nothing_else_then_is_a_no_op()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await Credit(o, id);
      var before = await Read(o, id);

      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
      {
        var first = await Repo(c).WriteMethodIfNull(id, IntentOf(id), Visa);
        first.Get().Written.Should().BeTrue();
      }

      var after = await Read(o, id);
      (after.Method, after.CardBrand, after.CardLast4, after.CardFingerprint).Should().Be(("card", "visa", "4242", "fp_1"));
      // status, amounts, timestamps and history are untouched
      after.Status.Should().Be(before.Status);
      after.Amount.Should().Be(before.Amount);
      after.CapturedAmount.Should().Be(before.CapturedAmount);
      after.LastUpdated.Should().Be(before.LastUpdated);
      after.Statuses.Statuses.Should().BeEquivalentTo(before.Statuses.Statuses);
      after.ExternalReference.Should().Be(before.ExternalReference);

      // a second run, even with different values, changes nothing
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
      {
        var second = await Repo(c).WriteMethodIfNull(id, IntentOf(id), new CapturedMethod("pay_now"));
        second.Get().Written.Should().BeFalse();
        second.Get().Reason.Should().Be("changed since plan");
      }
      (await Read(o, id)).Method.Should().Be("card");
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_row_without_a_deposit_or_with_a_method_is_never_written()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var noDeposit = await PaymentRepositoryRaceTests.SeedPending(o);
      var otherLedger = await PaymentRepositoryRaceTests.SeedPending(o);
      await Credit(o, otherLedger, TransactionType.Transfer);
      var hasMethod = await PaymentRepositoryRaceTests.SeedPending(o);
      await Credit(o, hasMethod);
      await SetMethod(o, hasMethod, "pay_now");

      await using var c = PaymentRepositoryRaceTests.Ctx(o);
      foreach (var id in new[] { noDeposit, otherLedger, hasMethod })
        (await Repo(c).WriteMethodIfNull(id, IntentOf(id), Visa)).Get().Written.Should().BeFalse();

      (await Read(o, noDeposit)).Method.Should().BeNull();
      (await Read(o, otherLedger)).Method.Should().BeNull();
      (await Read(o, hasMethod)).Method.Should().Be("pay_now");
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_write_planned_for_another_intent_is_refused()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await Credit(o, id);

      await using var c = PaymentRepositoryRaceTests.Ctx(o);
      (await Repo(c).WriteMethodIfNull(id, "int_other", Visa)).Get().Written.Should().BeFalse();
      (await Read(o, id)).Method.Should().BeNull();
    });
  }

  [PaymentRacePostgresFact]
  public async Task An_existing_card_value_is_kept_and_null_card_fields_pass_through()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await Credit(o, id);
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
      {
        var row = await c.Payments.SingleAsync(x => x.Id == id);
        row.CardBrand = "mastercard";
        await c.SaveChangesAsync();
      }

      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        (await Repo(c).WriteMethodIfNull(id, IntentOf(id), new CapturedMethod("card", "visa", null, null))).Get().Written
          .Should().BeTrue();

      var row2 = await Read(o, id);
      row2.CardBrand.Should().Be("mastercard");
      row2.CardLast4.Should().BeNull();
      row2.CardFingerprint.Should().BeNull();
    });
  }

  [PaymentRacePostgresFact]
  public async Task Candidate_queries_return_only_credited_rows_without_a_method()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var candidate = await PaymentRepositoryRaceTests.SeedPending(o);
      await Credit(o, candidate);
      var filled = await PaymentRepositoryRaceTests.SeedPending(o);
      await Credit(o, filled);
      await SetMethod(o, filled, "card");
      var uncredited = await PaymentRepositoryRaceTests.SeedPending(o);

      await using var c = PaymentRepositoryRaceTests.Ctx(o);
      var repo = Repo(c);
      var wallets = (await repo.WalletIdsWithMethodCandidates(null, 10)).Get();
      var walletOf = async (Guid id) =>
        await c.Payments.AsNoTracking().Where(x => x.Id == id).Select(x => x.WalletId).SingleAsync();
      wallets.Should().ContainSingle().Which.Should().Be(await walletOf(candidate));
      (await repo.WalletIdsWithMethodCandidates(wallets[0], 10)).Get().Should().BeEmpty("strictly after the cursor");

      var rows = (await repo.ListMethodCandidates(wallets[0])).Get();
      rows.Should().ContainSingle().Which.PaymentId.Should().Be(candidate);
      (await repo.ListMethodCandidates(await walletOf(uncredited))).Get().Should().BeEmpty();
      (await repo.ListMethodCandidates(await walletOf(filled))).Get().Should().BeEmpty();
    });
  }

  [PaymentRacePostgresFact]
  public async Task The_full_service_dry_run_then_apply_then_second_run_on_a_real_database()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await Credit(o, id);
      var intent = (await Read(o, id)).ExternalReference;
      var source = new FixedSource(
        new GatewayIntentFact
        {
          IntentId = intent,
          Status = "SUCCEEDED",
          CapturedAmount = 40m,
          Attempts =
          [
            new GatewayAttemptFact
            {
              Status = "PAID",
              PaymentMethodType = "paynow",
              CapturedAmount = 40m,
            },
          ],
        }
      );
      await using var c = PaymentRepositoryRaceTests.Ctx(o);
      var service = new PaymentMethodBackfillService(Repo(c), source, null!);

      var dry = (await service.Backfill("all", true, null)).Get();
      dry.Items.Should().ContainSingle().Which.Method.Should().Be("pay_now");
      (await Read(o, id)).Method.Should().BeNull("a dry run writes nothing");

      (await service.Backfill("all", false, dry.ConfirmToken)).Get().Applied.Should().Be(1);
      (await Read(o, id)).Method.Should().Be("pay_now");

      var again = (await service.Backfill("all", true, null)).Get();
      again.Items.Should().BeEmpty();
      (await service.Backfill("all", false, again.ConfirmToken)).Get().Applied.Should().Be(0);
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_webhook_for_a_row_with_a_method_cannot_change_it_but_still_applies_the_status()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      await SetMethod(o, id, "card", "visa");

      var incoming = new PaymentRecord
      {
        Amount = 40m,
        CapturedAmount = 40m,
        Currency = "SGD",
        LastUpdated = DateTime.UtcNow,
        Status = "SUCCEEDED",
        AdditionalData = JsonDocument.Parse("{}"),
        Method = "pay_now",
        CardBrand = "amex",
      };
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        (await Repo(c).UpdateById(id, incoming)).IsSuccess().Should().BeTrue();

      var row = await Read(o, id);
      row.Status.Should().Be("SUCCEEDED");
      row.CapturedAmount.Should().Be(40m);
      row.Method.Should().Be("card", "a stale lot source must not silently change");
      row.CardBrand.Should().Be("visa");
    });
  }

  [PaymentRacePostgresFact]
  public async Task A_webhook_fills_a_null_method_and_a_later_event_without_one_keeps_it()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var id = await PaymentRepositoryRaceTests.SeedPending(o);
      PaymentRecord Event(string? method) =>
        new()
        {
          Amount = 40m,
          CapturedAmount = 40m,
          Currency = "SGD",
          LastUpdated = DateTime.UtcNow,
          Status = "SUCCEEDED",
          AdditionalData = JsonDocument.Parse("{}"),
          Method = method,
          CardBrand = method == "card" ? "visa" : null,
          CardLast4 = method == "card" ? "4242" : null,
        };

      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        (await Repo(c).UpdateById(id, Event("card"))).IsSuccess().Should().BeTrue();
      await using (var c = PaymentRepositoryRaceTests.Ctx(o))
        (await Repo(c).UpdateById(id, Event(null))).IsSuccess().Should().BeTrue();

      var row = await Read(o, id);
      (row.Method, row.CardBrand, row.CardLast4).Should().Be(("card", "visa", "4242"));
    });
  }

  private sealed class FixedSource(GatewayIntentFact fact) : IPaymentSyncSource
  {
    public Task<IReadOnlyDictionary<string, GatewayIntentFact>> Fetch(
      Guid walletId,
      IReadOnlyCollection<string> intentIds,
      bool fresh,
      CancellationToken ct = default
    ) =>
      Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(
        intentIds.Contains(fact.IntentId)
          ? new Dictionary<string, GatewayIntentFact> { [fact.IntentId] = fact }
          : new Dictionary<string, GatewayIntentFact>()
      );
  }
}
