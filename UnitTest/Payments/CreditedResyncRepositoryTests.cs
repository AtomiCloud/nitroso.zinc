using App.Modules.Payments.Data;
using App.Modules.Transactions.Data;
using CSharp_Result;
using Domain.Payment;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Payments;

// The "credited" resync scope against a real PostgreSQL (opt-in:
// ZINC_TEST_POSTGRES_BIN): the candidate query, its count and paging, and an
// end-to-end dry run + apply through the real repository write.
public class CreditedResyncRepositoryTests
{
  private static async Task<Guid> Payment(
    PaymentRepositoryRaceTests.LocalOptions o,
    string status,
    TransactionType? ledger,
    decimal amount = 40m
  )
  {
    var id = await PaymentRepositoryRaceTests.SeedPending(o);
    await using var c = PaymentRepositoryRaceTests.Ctx(o);
    var row = await c.Payments.SingleAsync(x => x.Id == id);
    row.Status = status;
    if (status.Equals("SUCCEEDED", StringComparison.OrdinalIgnoreCase))
      row.CapturedAmount = amount;
    if (ledger is { } type)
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
          WalletId = row.WalletId,
          PaymentId = id,
        }
      );
    await c.SaveChangesAsync();
    return id;
  }

  private static PaymentRepository Repo(App.StartUp.Database.MainDbContext c) =>
    new(c, NullLogger<PaymentRepository>.Instance);

  [PaymentRacePostgresFact]
  public async Task Candidates_are_not_succeeded_payments_with_a_deposit_row_in_uuid_order()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var credited = new[]
      {
        await Payment(o, "REQUIRES_CUSTOMER_ACTION", TransactionType.Deposit),
        await Payment(o, "REQUIRES_PAYMENT_METHOD", TransactionType.Deposit),
        await Payment(o, "CANCELLED", TransactionType.Deposit),
        await Payment(o, "requires_capture", TransactionType.Deposit),
      };
      // excluded: succeeded (any case), no ledger row, a non-Deposit ledger row
      await Payment(o, "SUCCEEDED", TransactionType.Deposit);
      await Payment(o, "succeeded", TransactionType.Deposit);
      await Payment(o, "REQUIRES_PAYMENT_METHOD", null);
      await Payment(o, "REQUIRES_PAYMENT_METHOD", TransactionType.Transfer);

      await using var c = PaymentRepositoryRaceTests.Ctx(o);
      var repo = Repo(c);

      (await repo.CountCreditedCandidates()).Get().Should().Be(4);
      var allPage = (await repo.CreditedCandidates(null, 100)).Get();
      allPage.Ids.Should().Equal(allPage.Rows.Select(x => x.Row.Payment.Reference.Id));
      var all = allPage.Rows;
      all.Select(x => x.Row.Payment.Reference.Id).Should().BeEquivalentTo(credited);
      all.Should().OnlyContain(x => x.Row.DepositAmount == 40m);
      all.Should().OnlyContain(x => x.WalletId != Guid.Empty);

      // ascending in Postgres's own uuid order (what the cursor compares by)
      var pgOrder = await c
        .Database.SqlQuery<Guid>($"SELECT \"Id\" AS \"Value\" FROM \"Payments\" ORDER BY 1")
        .ToListAsync();
      var ordered = all.Select(x => x.Row.Payment.Reference.Id).ToArray();
      ordered.Should().Equal(pgOrder.Where(ordered.Contains));

      // paging: strictly after the cursor, no overlap, nothing lost
      var first = (await repo.CreditedCandidates(null, 3)).Get().Rows;
      first.Should().HaveCount(3);
      var second = (await repo.CreditedCandidates(first[^1].Row.Payment.Reference.Id, 3)).Get().Rows;
      second.Should().ContainSingle();
      first.Concat(second).Select(x => x.Row.Payment.Reference.Id).Should().Equal(ordered);
      (await repo.CreditedCandidates(second[^1].Row.Payment.Reference.Id, 3)).Get().Ids.Should().BeEmpty();
    });
  }

  private sealed class Source(Dictionary<string, GatewayIntentFact> facts, HashSet<string> notFound)
    : IPaymentSyncSource
  {
    public List<string> Read { get; } = [];

    public Task<IReadOnlyDictionary<string, GatewayIntentFact>> Fetch(
      Guid walletId,
      IReadOnlyCollection<string> intentIds,
      bool fresh,
      CancellationToken ct = default
    )
    {
      this.Read.AddRange(intentIds);
      return Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(
        facts.Where(x => intentIds.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value)
      );
    }

    public async Task<GatewayFetch> FetchWithMisses(
      Guid walletId,
      IReadOnlyCollection<string> intentIds,
      bool fresh,
      CancellationToken ct = default
    ) =>
      new()
      {
        Facts = await this.Fetch(walletId, intentIds, fresh, ct),
        NotFound = intentIds.Where(notFound.Contains).ToHashSet(StringComparer.Ordinal),
      };
  }

  private sealed class NoWallets : IWalletRepository
  {
    public Task<Result<Wallet?>> GetByUserId(string id) => throw new NotSupportedException();
    public Task<Result<IEnumerable<WalletPrincipal>>> Search(WalletSearch s) => throw new NotSupportedException();
    public Task<Result<Wallet?>> Get(Guid id, string? userId) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> PrepareWithdraw(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Withdraw(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> CancelWithdraw(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Deposit(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Collect(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> BookStart(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> BookEnd(Guid id, decimal r, decimal c, WalletMutation? m = null) => throw new NotSupportedException();
  }

  private static GatewayIntentFact Paid(string intent, decimal captured) =>
    new()
    {
      IntentId = intent,
      Status = "SUCCEEDED",
      CapturedAmount = captured,
      Attempts = [new GatewayAttemptFact { Status = "PAID", PaymentMethodType = "card", CapturedAmount = captured }],
    };

  [PaymentRacePostgresFact]
  public async Task Dry_run_and_apply_restore_only_the_verified_match_and_report_the_rest()
  {
    await PaymentRepositoryRaceTests.WithDatabase(async o =>
    {
      var restore = await Payment(o, "REQUIRES_CUSTOMER_ACTION", TransactionType.Deposit);
      var missing = await Payment(o, "REQUIRES_PAYMENT_METHOD", TransactionType.Deposit);
      var mismatch = await Payment(o, "REQUIRES_PAYMENT_METHOD", TransactionType.Deposit);
      var succeeded = await Payment(o, "SUCCEEDED", TransactionType.Deposit);
      string Intent(Guid id) => $"int_{id:N}";
      var source = new Source(
        new()
        {
          [Intent(restore)] = Paid(Intent(restore), 40m),
          [Intent(mismatch)] = Paid(Intent(mismatch), 39m),
          [Intent(succeeded)] = Paid(Intent(succeeded), 40m),
        },
        [Intent(missing)]
      );

      ResyncReport Run(bool dryRun, string? confirm)
      {
        using var c = PaymentRepositoryRaceTests.Ctx(o);
        return new PaymentSyncService(Repo(c), source, new NoWallets())
          .Resync("credited", dryRun, confirm, pageSize: 200)
          .GetAwaiter()
          .GetResult()
          .Get();
      }

      var dry = Run(true, null);
      source.Read.Should().NotContain(Intent(succeeded), "a SUCCEEDED payment is never read");
      dry.Repairs.Should().HaveCount(3);
      var byId = dry.Repairs.ToDictionary(x => x.PaymentId);
      byId[restore].NeedsHumanLook.Should().BeFalse();
      byId[missing].HumanLookReason.Should().Be(HumanLookReasons.GatewayNotFound);
      byId[mismatch].HumanLookReason.Should().Be(HumanLookReasons.AmountMismatch);

      var applied = Run(false, dry.ConfirmToken);
      applied.Applied.Should().Be(1);

      await using var check = PaymentRepositoryRaceTests.Ctx(o);
      var rows = await check.Payments.AsNoTracking().ToDictionaryAsync(x => x.Id);
      rows[restore].Status.Should().Be("SUCCEEDED");
      rows[restore].CapturedAmount.Should().Be(40m);
      rows[restore].Statuses.Statuses.Select(s => s.Status).Should().Contain("SUCCEEDED (resync)");
      rows[missing].Status.Should().Be("REQUIRES_PAYMENT_METHOD");
      rows[missing].CapturedAmount.Should().Be(0m);
      rows[mismatch].Status.Should().Be("REQUIRES_PAYMENT_METHOD");
      rows[mismatch].CapturedAmount.Should().Be(0m);
      // no money moved: the ledger is exactly what was seeded
      (await check.Transactions.CountAsync()).Should().Be(4);

      // the repaired row left the candidate set
      (await Repo(check).CountCreditedCandidates()).Get().Should().Be(2);
    });
  }
}
