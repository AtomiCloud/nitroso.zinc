using System.Text.Json;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;
using Domain.User;
using Domain.Wallet;
using FluentAssertions;

namespace UnitTest.Payments;

public class PaymentSyncServiceTests
{
  private static readonly Guid WalletA = Guid.NewGuid();
  private static readonly Guid WalletB = Guid.NewGuid();
  private static readonly Guid EmptyWallet = Guid.NewGuid();

  // in-memory store whose UpdateById runs the real status guard, like the repository
  private sealed class Store : IPaymentSyncRepository, IPaymentService
  {
    public readonly Dictionary<Guid, (Guid Wallet, PaymentPrincipal Row, bool Deposit)> Rows = [];
    public readonly List<(Guid Id, PaymentRecord Record)> Writes = [];

    public Guid Add(Guid wallet, string intent, string status, decimal captured, bool deposit)
    {
      var id = Guid.NewGuid();
      this.Rows[id] = (
        wallet,
        new PaymentPrincipal
        {
          Reference = new PaymentReference
          {
            Id = id,
            ExternalReference = intent,
            Gateway = "airwallex",
          },
          Record = new PaymentRecord
          {
            Amount = 30m,
            CapturedAmount = captured,
            Currency = "SGD",
            LastUpdated = DateTime.UtcNow.AddDays(-1),
            Status = status,
            AdditionalData = JsonDocument.Parse("{}"),
          },
          CreatedAt = DateTime.UtcNow.AddDays(-1),
          Statuses = new Dictionary<string, DateTime> { ["created"] = DateTime.UtcNow },
        },
        deposit
      );
      return id;
    }

    public PaymentRecord Record(Guid id) => this.Rows[id].Row.Record;

    public Task<Result<IEnumerable<SyncPaymentRow>>> ListForSync(Guid walletId) =>
      Task.FromResult(
        this
          .Rows.Values.Where(x => x.Wallet == walletId)
          .Select(x => new SyncPaymentRow { Payment = x.Row, HasDepositRow = x.Deposit })
          .ToArray()
          .AsEnumerable()
          .ToResult()
      );

    public Task<Result<IEnumerable<Guid>>> WalletIdsWithPayments() =>
      Task.FromResult(
        new[] { WalletA, WalletB }
          .Where(w => this.Rows.Values.Any(x => x.Wallet == w))
          .AsEnumerable()
          .ToResult()
      );

    public Task<Result<Payment?>> UpdateById(Guid id, PaymentRecord record)
    {
      this.Writes.Add((id, record));
      var cur = this.Rows[id];
      var c = cur.Row.Record;
      if (PaymentStatusGuard.ShouldApply(c.Status, c.CapturedAmount, record.Status, record.CapturedAmount))
        this.Rows[id] = (cur.Wallet, cur.Row with { Record = record }, cur.Deposit);
      var after = this.Rows[id];
      var payment = new Payment
      {
        Transaction = null,
        Principal = after.Row,
        Wallet = new WalletPrincipal
        {
          Id = after.Wallet,
          UserId = "u",
          Record = new WalletRecord { Usable = 0, WithdrawReserve = 0, BookingReserve = 0 },
        },
      }
          ;
      return Task.FromResult((Result<Payment?>)payment);
    }

    // the rest of the service is not used by the sync
    public Task<Result<IEnumerable<PaymentPrincipal>>> Search(PaymentSearch s) => throw new NotSupportedException();
    public Task<Result<IEnumerable<CapturedPayment>>> ListCaptured(CapturedPaymentsQuery q) => throw new NotSupportedException();
    public Task<Result<Payment?>> GetById(Guid id) => throw new NotSupportedException();
    public Task<Result<Payment?>> GetByRef(string id) => throw new NotSupportedException();
    public Task<Result<(PaymentPrincipal, PaymentSecret)>> Create(Guid w, decimal a, string c, Guid id) => throw new NotSupportedException();
    public Task<Result<Payment?>> UpdateByRef(string r, PaymentRecord rec) => throw new NotSupportedException();
    public Task<Result<Payment>> CompleteById(Guid id, PaymentRecord r) => throw new NotSupportedException();
    public Task<Result<Payment>> CompleteByRef(string r, PaymentRecord rec) => throw new NotSupportedException();
    public Task<Result<Unit?>> DeleteById(Guid id) => throw new NotSupportedException();
    public Task<Result<Unit?>> DeleteByRef(string r) => throw new NotSupportedException();
  }

  private sealed class FakeSource : IPaymentSyncSource
  {
    public Dictionary<string, GatewayIntentFact> Facts = [];
    public int Calls;
    public bool? LastFresh;

    public Task<IReadOnlyDictionary<string, GatewayIntentFact>> Fetch(
      Guid walletId,
      IReadOnlyCollection<string> intentIds,
      bool fresh,
      CancellationToken ct = default
    )
    {
      this.Calls++;
      this.LastFresh = fresh;
      IReadOnlyDictionary<string, GatewayIntentFact> r = this.Facts
        .Where(x => intentIds.Contains(x.Key))
        .ToDictionary(x => x.Key, x => x.Value);
      return Task.FromResult(r);
    }
  }

  private sealed class FakeWallets(string userId, Guid walletId) : IWalletRepository
  {
    public Task<Result<Wallet?>> GetByUserId(string id)
    {
      if (id != userId)
        return Task.FromResult((Result<Wallet?>)(Wallet?)null);
      var wallet = new Wallet
      {
        Principal = new WalletPrincipal
        {
          Id = walletId,
          UserId = userId,
          Record = new WalletRecord { Usable = 0, WithdrawReserve = 0, BookingReserve = 0 },
        },
        User = new UserPrincipal { Id = userId, Record = new UserRecord { Username = "t" } },
      };
      return Task.FromResult((Result<Wallet?>)wallet);
    }

    public Task<Result<IEnumerable<WalletPrincipal>>> Search(WalletSearch s) => throw new NotSupportedException();
    public Task<Result<Wallet?>> Get(Guid id, string? userId) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> PrepareWithdraw(Guid id, decimal a) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Withdraw(Guid id, decimal a) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> CancelWithdraw(Guid id, decimal a) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Deposit(Guid id, decimal a) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Collect(Guid id, decimal a) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> BookStart(Guid id, decimal a) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> BookEnd(Guid id, decimal r, decimal c) => throw new NotSupportedException();
  }

  private static GatewayIntentFact Paid(string intent, bool verified = true) =>
    new()
    {
      IntentId = intent,
      Status = "REQUIRES_PAYMENT_METHOD",
      CapturedAmount = 30m,
      Attempts = [new GatewayAttemptFact { Status = "PAID", PaymentMethodType = "paynow" }],
      Verified = verified,
    };

  private static (PaymentSyncService Service, Store Store, FakeSource Source) Make()
  {
    var store = new Store();
    var source = new FakeSource();
    var service = new PaymentSyncService(store, store, source, new FakeWallets("user-1", WalletA));
    return (service, store, source);
  }

  [Fact]
  public async Task Dry_run_reports_and_writes_nothing()
  {
    var (service, store, source) = Make();
    var id = store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: true);
    source.Facts["int_1"] = Paid("int_1");

    var r = (await service.Resync("all", dryRun: true, confirm: null)).Get();

    r.DryRun.Should().BeTrue();
    r.Repairs.Should().ContainSingle().Which.PaymentId.Should().Be(id);
    r.ConfirmToken.Should().NotBeNullOrEmpty();
    r.Applied.Should().Be(0);
    store.Writes.Should().BeEmpty();
    source.LastFresh.Should().BeFalse("a dry run may read the 60 s cache");
  }

  [Fact]
  public async Task Apply_with_the_dry_run_token_restores_the_row()
  {
    var (service, store, source) = Make();
    var id = store.Add(WalletA, "int_1", "REQUIRES_CUSTOMER_ACTION", 0m, deposit: true);
    source.Facts["int_1"] = Paid("int_1");
    var token = (await service.Resync("all", true, null)).Get().ConfirmToken;

    var r = (await service.Resync("all", dryRun: false, confirm: token)).Get();

    r.Applied.Should().Be(1);
    store.Record(id).Status.Should().Be("SUCCEEDED");
    store.Record(id).CapturedAmount.Should().Be(30m);
    source.LastFresh.Should().BeTrue("applying must not act on a cached read");
  }

  [Fact]
  public async Task Applying_twice_changes_nothing_the_second_time()
  {
    var (service, store, source) = Make();
    var id = store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: true);
    source.Facts["int_1"] = Paid("int_1");
    var token = (await service.Resync("all", true, null)).Get().ConfirmToken;
    (await service.Resync("all", false, token)).Get().Applied.Should().Be(1);
    var writesAfterFirst = store.Writes.Count;
    var after = store.Record(id);

    // same token again: the data moved on, so it is a stale diff and rejected
    var again = await service.Resync("all", false, token);
    again.IsSuccess().Should().BeFalse();
    again.FailureOrDefault().Should().BeOfType<ResyncConfirmMismatchException>();

    // a fresh dry run now finds nothing; applying ITS token writes nothing
    var dry = (await service.Resync("all", true, null)).Get();
    dry.Repairs.Should().BeEmpty();
    (await service.Resync("all", false, dry.ConfirmToken)).Get().Applied.Should().Be(0);

    store.Writes.Should().HaveCount(writesAfterFirst);
    store.Record(id).Should().Be(after);
  }

  [Fact]
  public async Task Wallet_sync_apply_is_idempotent()
  {
    var (service, store, source) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: true);
    source.Facts["int_1"] = Paid("int_1");

    (await service.SyncWallet(WalletA, apply: true)).Get().Applied.Should().Be(1);
    var second = (await service.SyncWallet(WalletA, apply: true)).Get();

    second.Applied.Should().Be(0);
    second.Repairs.Should().BeEmpty();
    store.Writes.Should().ContainSingle();
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("deadbeef")]
  public async Task A_missing_or_wrong_confirm_token_is_rejected_and_writes_nothing(string? confirm)
  {
    var (service, store, source) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: true);
    source.Facts["int_1"] = Paid("int_1");

    var r = await service.Resync("all", dryRun: false, confirm);

    r.IsSuccess().Should().BeFalse();
    r.FailureOrDefault().Should().BeOfType<ResyncConfirmMismatchException>();
    store.Writes.Should().BeEmpty();
  }

  [Fact]
  public async Task A_token_from_a_different_scope_is_rejected()
  {
    var (service, store, source) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: true);
    source.Facts["int_1"] = Paid("int_1");
    var allToken = (await service.Resync("all", true, null)).Get().ConfirmToken;

    var r = await service.Resync("user-1", false, allToken);

    r.FailureOrDefault().Should().BeOfType<ResyncConfirmMismatchException>();
    store.Writes.Should().BeEmpty();
  }

  [Fact]
  public async Task A_token_goes_stale_when_the_data_changes_after_the_dry_run()
  {
    var (service, store, source) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: true);
    source.Facts["int_1"] = Paid("int_1");
    var token = (await service.Resync("all", true, null)).Get().ConfirmToken;

    // another regressed payment shows up before the apply
    store.Add(WalletB, "int_2", "REQUIRES_PAYMENT_METHOD", 0m, deposit: true);
    source.Facts["int_2"] = Paid("int_2");

    var r = await service.Resync("all", false, token);
    r.FailureOrDefault().Should().BeOfType<ResyncConfirmMismatchException>();
    store.Writes.Should().BeEmpty();
  }

  [Fact]
  public async Task Missed_credits_are_reported_but_never_written()
  {
    var (service, store, source) = Make();
    var id = store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: false);
    source.Facts["int_1"] = Paid("int_1");

    var dry = (await service.Resync("all", true, null)).Get();
    dry.Repairs.Should().ContainSingle().Which.Kind.Should().Be(PaymentRepairKind.MissedCredit);
    var applied = (await service.Resync("all", false, dry.ConfirmToken)).Get();

    applied.Applied.Should().Be(0);
    store.Writes.Should().BeEmpty();
    store.Record(id).Status.Should().Be("REQUIRES_PAYMENT_METHOD");
  }

  [Fact]
  public async Task Unverified_facts_are_reported_and_never_applied()
  {
    var (service, store, source) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: true);
    source.Facts["int_1"] = Paid("int_1", verified: false);

    var dry = (await service.Resync("all", true, null)).Get();
    dry.Verified.Should().BeFalse();
    dry.Repairs.Should().ContainSingle().Which.Verified.Should().BeFalse();

    (await service.Resync("all", false, dry.ConfirmToken)).Get().Applied.Should().Be(0);
    store.Writes.Should().BeEmpty();
  }

  [Fact]
  public async Task An_intent_the_gateway_did_not_answer_makes_the_sync_unverified()
  {
    var (service, store, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: true);

    var r = (await service.SyncWallet(WalletA, apply: true)).Get();

    r.Verified.Should().BeFalse();
    r.Repairs.Should().BeEmpty();
    r.Applied.Should().Be(0);
    store.Writes.Should().BeEmpty();
  }

  [Fact]
  public async Task Wallet_sync_returns_refund_room_per_intent()
  {
    var (service, store, source) = Make();
    store.Add(WalletA, "int_1", "SUCCEEDED", 30m, deposit: true);
    source.Facts["int_1"] = Paid("int_1") with
    {
      Status = "SUCCEEDED",
      Refunds = [new GatewayRefundFact { Amount = 12m, Status = "SETTLED" }],
    };

    var r = (await service.SyncWallet(WalletA, apply: false)).Get();

    r.Verified.Should().BeTrue();
    r.SyncedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5));
    r.RefundRoomByIntent["int_1"].Should().Be(18m);
  }

  [Fact]
  public async Task Wallets_without_payments_are_skipped()
  {
    var (service, store, source) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: true);
    source.Facts["int_1"] = Paid("int_1");

    var r = (await service.Resync("all", true, null)).Get();

    r.WalletsScanned.Should().Be(1);
    source.Calls.Should().Be(1);
  }

  [Fact]
  public async Task A_user_scope_covers_only_that_users_wallet()
  {
    var (service, store, source) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: true);
    store.Add(WalletB, "int_2", "REQUIRES_PAYMENT_METHOD", 0m, deposit: true);
    source.Facts["int_1"] = Paid("int_1");
    source.Facts["int_2"] = Paid("int_2");

    var r = (await service.Resync("user-1", true, null)).Get();

    r.Repairs.Should().ContainSingle().Which.IntentId.Should().Be("int_1");
  }

  [Fact]
  public async Task An_unknown_user_scope_is_not_found()
  {
    var (service, _, _) = Make();
    var r = await service.Resync("nobody", true, null);
    r.FailureOrDefault().Should().BeOfType<NotFoundException>();
  }
}
