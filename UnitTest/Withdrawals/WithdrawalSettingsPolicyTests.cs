using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using Domain.Withdrawal;
using FluentAssertions;

namespace UnitTest.Withdrawals;

// The admin-configurable withdrawal method policy enforced at CREATE: the
// matrix of method x PayNowMode x pool coverage, the defaults when no
// settings row was ever written, and the settings read/write plumbing.
// The rails' money mechanics are covered by WithdrawalCardRefundTests and
// WithdrawalServiceGuardTests (both run with the policy wide open).
public class WithdrawalSettingsPolicyTests
{
  private const decimal Amount = 100m;

  private static readonly Guid WalletId = Guid.NewGuid();

  // ---- harness ----

  private sealed class Harness
  {
    public required WithdrawalService Service { get; init; }
    public required FakeWithdrawalSettingsRepository Settings { get; init; }
    public required FakeRefundRepository Refunds { get; init; }
    public required FakeWalletRepository Wallet { get; init; }
    public required FakeTransactionRepository Txn { get; init; }
    public required FakeWithdrawalRepository Repo { get; init; }

    // the wallet's non-promotional usable money (the classic PayNow rule works on money, not on the request)
    public void Holds(decimal usable) => Repo.Funding = new LegacyFunding(0m, usable, 0m, null);
  }

  private static Harness Make(WithdrawalSettingsRecord? settings)
  {
    var settingsRepo = new FakeWithdrawalSettingsRepository(settings);
    var refunds = new FakeRefundRepository();
    var wallet = new FakeWalletRepository();
    var txn = new FakeTransactionRepository();
    var repo = new FakeWithdrawalRepository();
    var service = new WithdrawalService(
      repo,
      wallet,
      txn,
      new TransactionGenerator(),
      new UnusedWithdrawalStorage(),
      new PassThroughTransactionManager(),
      new FourPercentFeeCalculator(),
      new UnusedPayoutGateway(),
      refunds,
      new UnusedRefundGateway(),
      settingsRepo,
      new SequentialRoomReader(repo, refunds)
    );
    return new Harness
    {
      Service = service,
      Settings = settingsRepo,
      Refunds = refunds,
      Wallet = wallet,
      Txn = txn,
      Repo = repo,
    };
  }

  private static WithdrawalSettingsRecord Settings(
    bool cardRefundEnabled = true,
    PayNowMode payNowMode = PayNowMode.Enabled,
    bool sweepEnabled = false
  ) =>
    new()
    {
      CardRefundEnabled = cardRefundEnabled,
      PayNowMode = payNowMode,
      SweepEnabled = sweepEnabled,
    };

  private static WithdrawalRecord Record(WithdrawalMethod method, decimal amount = Amount) =>
    new()
    {
      Amount = amount,
      Method = method,
      PayNowNumber = method == WithdrawalMethod.PayNow ? "91234567" : null,
      PayeeName = method == WithdrawalMethod.PayNow ? "Jane Tan" : null,
    };

  private static FundingPayment Payment(decimal captured, string? method = "card", int ageDays = 10) =>
    new()
    {
      PaymentId = Guid.NewGuid(),
      PaymentIntentId = $"int_{Guid.NewGuid():N}",
      CreatedAt = DateTime.UtcNow.AddDays(-ageDays),
      CapturedAmount = captured,
      // the legacy pool is card-only: a fixture payment is a card payment unless a test says otherwise
      Method = method,
    };

  private static Task<Result<WithdrawalPrincipal>> Create(Harness h, WithdrawalRecord record) =>
    h.Service.Create("user-1", record);

  private static void ShouldBeRejectedCreate(Result<WithdrawalPrincipal> result, string fragment)
  {
    result.IsSuccess().Should().BeFalse();
    var e = result
      .FailureOrDefault()
      .Should()
      .BeOfType<InvalidWithdrawalOperationException>()
      .Which;
    e.Operation.Should().Be(WithdrawalOperations.Create);
    e.Message.Should().Contain(fragment);
  }

  // ---- defaults (no settings row) ----

  [Fact]
  public async Task Defaults_match_the_deployed_reality()
  {
    WithdrawalSettingsRecord.Default.CardRefundEnabled.Should().BeTrue();
    WithdrawalSettingsRecord.Default.PayNowMode.Should().Be(PayNowMode.FallbackOnly);
    WithdrawalSettingsRecord.Default.SweepEnabled.Should().BeFalse();

    var h = Make(null);
    var current = await h.Service.GetCurrentSettings();
    current.IsSuccess().Should().BeTrue();
    current.SuccessOrDefault().Should().Be(WithdrawalSettingsRecord.Default);
  }

  [Fact]
  public async Task No_row_card_refund_is_allowed()
  {
    var h = Make(null);
    h.Refunds.FundingPayments = [Payment(200m)];

    var result = await Create(h, Record(WithdrawalMethod.CardRefund));

    result.IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task No_row_paynow_is_fallback_only()
  {
    var h = Make(null);
    // the cards can take all 200 the wallet holds, so under the default FallbackOnly PayNow is refused
    h.Holds(200m);
    h.Refunds.FundingPayments = [Payment(200m)];

    var result = await Create(h, Record(WithdrawalMethod.PayNow));

    ShouldBeRejectedCreate(result, "fallback");
  }

  // ---- CardRefund x CardRefundEnabled ----

  [Fact]
  public async Task Card_refund_disabled_rejects_before_any_money_moves()
  {
    var h = Make(Settings(cardRefundEnabled: false));
    h.Refunds.FundingPayments = [Payment(200m)];

    var result = await Create(h, Record(WithdrawalMethod.CardRefund));

    ShouldBeRejectedCreate(result, "disabled");
    h.Wallet.PrepareWithdrawCalls.Should().Be(0);
    h.Txn.Records.Should().BeEmpty();
    h.Refunds.PoolQueries.Should().Be(0, "the policy rejects before the pool is computed");
  }

  [Fact]
  public async Task Card_refund_enabled_passes_the_policy()
  {
    var h = Make(Settings(cardRefundEnabled: true, payNowMode: PayNowMode.Disabled));
    h.Refunds.FundingPayments = [Payment(200m)];

    var result = await Create(h, Record(WithdrawalMethod.CardRefund));

    result.IsSuccess().Should().BeTrue();
    h.Wallet.PrepareWithdrawCalls.Should().Be(1);
  }

  [Fact]
  public async Task Card_refund_enabled_still_requires_a_covering_pool()
  {
    var h = Make(Settings(cardRefundEnabled: true));
    h.Refunds.FundingPayments = [Payment(10m)];

    var result = await Create(h, Record(WithdrawalMethod.CardRefund));

    result.IsSuccess().Should().BeFalse();
    result.FailureOrDefault().Should().BeOfType<InsufficientRefundablePoolException>();
  }

  // ---- PayNow x PayNowMode x pool ----

  [Theory]
  [InlineData(true)] // pool covers the amount
  [InlineData(false)] // pool does not
  public async Task Paynow_enabled_is_accepted_regardless_of_the_pool(bool poolCovers)
  {
    var h = Make(Settings(payNowMode: PayNowMode.Enabled));
    h.Refunds.FundingPayments = poolCovers ? [Payment(200m)] : [];

    var result = await Create(h, Record(WithdrawalMethod.PayNow));

    result.IsSuccess().Should().BeTrue();
    h.Refunds.PoolQueries.Should().Be(0, "Enabled never needs the pool");
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task Paynow_disabled_is_rejected_regardless_of_the_pool(bool poolCovers)
  {
    var h = Make(Settings(payNowMode: PayNowMode.Disabled));
    h.Refunds.FundingPayments = poolCovers ? [Payment(200m)] : [];

    var result = await Create(h, Record(WithdrawalMethod.PayNow));

    ShouldBeRejectedCreate(result, "disabled");
    h.Wallet.PrepareWithdrawCalls.Should().Be(0);
    h.Txn.Records.Should().BeEmpty();
    h.Refunds.PoolQueries.Should().Be(0, "Disabled never needs the pool");
  }

  [Fact]
  public async Task Paynow_fallback_with_covering_pool_is_rejected_with_a_distinguishable_message()
  {
    var h = Make(Settings(payNowMode: PayNowMode.FallbackOnly));
    h.Holds(Amount);
    h.Refunds.FundingPayments = [Payment(Amount)];

    var result = await Create(h, Record(WithdrawalMethod.PayNow));

    ShouldBeRejectedCreate(result, "fallback");
    h.Wallet.PrepareWithdrawCalls.Should().Be(0);
    h.Refunds.PoolQueries.Should().Be(2, "the pool is computed exactly once: one payments list before the gateway reads, one after the snapshot (F2 of the third review)");
  }

  [Fact]
  public async Task Paynow_fallback_accepts_up_to_the_money_the_cards_cannot_take()
  {
    var h = Make(Settings(payNowMode: PayNowMode.FallbackOnly));
    // the wallet holds 199: the cards can take 99 of it, so PayNow may carry the other 100
    h.Holds(2 * Amount - 1m);
    h.Refunds.FundingPayments = [Payment(Amount - 1m)];

    var result = await Create(h, Record(WithdrawalMethod.PayNow));

    result.IsSuccess().Should().BeTrue();
    h.Wallet.PrepareWithdrawCalls.Should().Be(1);
    h.Refunds.PoolQueries.Should().BeGreaterThan(0, "the pool is part of the rule");
  }

  // review M1 of #141: a pool a little SHORTER than the request used to open PayNow for the whole amount, card money included
  [Fact]
  public async Task Paynow_fallback_refuses_a_request_that_reaches_into_card_money_even_when_the_pool_is_short()
  {
    var h = Make(Settings(payNowMode: PayNowMode.FallbackOnly));
    h.Holds(Amount); // 100 held, the cards can take 99: only 1 is non-card money
    h.Refunds.FundingPayments = [Payment(Amount - 1m)];

    var result = await Create(h, Record(WithdrawalMethod.PayNow));

    ShouldBeRejectedCreate(result, "PayNow can carry up to SGD 1.00");
    h.Wallet.PrepareWithdrawCalls.Should().Be(0);
  }

  [Fact]
  public async Task Paynow_fallback_card_100_plus_paynow_5_asks_105_refused_asks_5_ok()
  {
    var h = Make(Settings(payNowMode: PayNowMode.FallbackOnly));
    h.Holds(105m);
    h.Refunds.FundingPayments = [Payment(100m, "card"), Payment(5m, "pay_now")];

    ShouldBeRejectedCreate(await Create(h, Record(WithdrawalMethod.PayNow, 105m)), "PayNow can carry up to SGD 5.00");
    (await Create(h, Record(WithdrawalMethod.PayNow, 5m))).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task Paynow_fallback_counts_card_refunds_still_waiting_for_their_plan()
  {
    var h = Make(Settings(payNowMode: PayNowMode.FallbackOnly));
    // card 100 + PayNow 20. A Pending card refund of 60 (net 57.60 + fee 2.40 at 4%) already took its money out of the usable 60:
    // the pool still says 100, but only 40 of it is left for cards (the fee was paid with card money too)
    h.Holds(60m);
    h.Refunds.FundingPayments = [Payment(100m, "card"), Payment(20m, "pay_now")];
    h.Refunds.Candidates.Add(OpenCardWithdrawal(WithdrawStatus.Pending, 60m, fee: null, attached: 0m));

    // 20 is non-card money (60 - 40)
    ShouldBeRejectedCreate(await Create(h, Record(WithdrawalMethod.PayNow, 21m)), "PayNow can carry up to SGD 20.00");
    (await Create(h, Record(WithdrawalMethod.PayNow, 20m))).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task Paynow_fallback_blocks_recent_unknown_method_money_and_frees_it_when_old()
  {
    var h = Make(Settings(payNowMode: PayNowMode.FallbackOnly));
    h.Holds(Amount);
    // no method recorded and young: may be card money, so it is not PayNow-able
    h.Refunds.FundingPayments = [Payment(Amount, null, ageDays: 10)];
    ShouldBeRejectedCreate(await Create(h, Record(WithdrawalMethod.PayNow)), "PayNow can carry up to SGD 0.00");

    // inside the 180 day refund window but past the 177 day card rail: a card piece would go PayNow too
    h.Refunds.FundingPayments = [Payment(Amount, null, ageDays: 178)];
    (await Create(h, Record(WithdrawalMethod.PayNow))).IsSuccess().Should().BeTrue();

    // an old card payment (past the window) is not in the pool at all
    h.Refunds.FundingPayments = [Payment(Amount, "card", ageDays: 200)];
    (await Create(h, Record(WithdrawalMethod.PayNow))).IsSuccess().Should().BeTrue();
  }

  private static WithdrawalCandidate OpenCardWithdrawal(WithdrawStatus status, decimal amount, decimal? fee, decimal attached) =>
    new()
    {
      Id = Guid.NewGuid(), WalletId = WalletId, UserId = "user-1", Method = WithdrawalMethod.CardRefund, Status = status,
      Amount = amount, Fee = fee, CreatedAt = DateTime.UtcNow, CompletedAt = null, AttachedRefundTotal = attached,
    };

  [Fact]
  public async Task Paynow_fallback_compares_the_pool_against_the_requested_amount()
  {
    var h = Make(Settings(payNowMode: PayNowMode.FallbackOnly));
    // the wallet holds the amount and the pool exactly equals it -> card refunds can cover it
    h.Holds(Amount);
    h.Refunds.FundingPayments = [Payment(Amount)];

    var rejected = await Create(h, Record(WithdrawalMethod.PayNow));
    ShouldBeRejectedCreate(rejected, "fallback");
  }

  // ---- the legacy pool is CARD payments only (PayNow and no-method payments are not refundable to a card) ----

  [Fact]
  public async Task Paynow_fallback_treats_a_paynow_top_up_as_money_the_cards_cannot_take()
  {
    var h = Make(Settings(payNowMode: PayNowMode.FallbackOnly));
    h.Holds(200m);
    h.Refunds.FundingPayments = [Payment(200m, "pay_now")];

    var result = await Create(h, Record(WithdrawalMethod.PayNow));

    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    h.Wallet.PrepareWithdrawCalls.Should().Be(1);
  }

  // no / unrecognised method and young: may be card money, so it is not PayNow-able (the pieces engine's rule)
  [Theory]
  [InlineData(null)]
  [InlineData("bank_transfer")]
  public async Task Paynow_fallback_blocks_a_young_top_up_whose_method_is_unknown(string? method)
  {
    var h = Make(Settings(payNowMode: PayNowMode.FallbackOnly));
    h.Holds(200m);
    h.Refunds.FundingPayments = [Payment(200m, method)];

    ShouldBeRejectedCreate(await Create(h, Record(WithdrawalMethod.PayNow)), "PayNow can carry up to SGD 0.00");
    h.Wallet.PrepareWithdrawCalls.Should().Be(0);
  }

  [Theory]
  [InlineData("card")]
  [InlineData("googlepay")]
  [InlineData("applepay")]
  public async Task Paynow_fallback_still_counts_a_card_or_phone_wallet_payment_as_card_cover(string method)
  {
    var h = Make(Settings(payNowMode: PayNowMode.FallbackOnly));
    h.Holds(Amount);
    h.Refunds.FundingPayments = [Payment(Amount, method)];

    var result = await Create(h, Record(WithdrawalMethod.PayNow));

    ShouldBeRejectedCreate(result, "fallback");
  }

  [Theory]
  [InlineData("pay_now")]
  [InlineData(null)]
  public async Task Card_refund_create_is_short_when_the_only_payments_are_not_card(string? method)
  {
    var h = Make(Settings(cardRefundEnabled: true, payNowMode: PayNowMode.FallbackOnly));
    h.Refunds.FundingPayments = [Payment(200m, method)];

    var result = await Create(h, Record(WithdrawalMethod.CardRefund));

    var error = result.FailureOrDefault().Should().BeOfType<InsufficientRefundablePoolException>().Subject;
    error.Available.Should().Be(0m);
    h.Wallet.PrepareWithdrawCalls.Should().Be(0, "a hopeless request never locks the user's funds");
  }

  [Fact]
  public async Task Mixed_wallet_pool_is_the_card_money_only()
  {
    var h = Make(Settings(cardRefundEnabled: true));
    h.Refunds.FundingPayments =
    [
      Payment(10m, "card"), Payment(500m, "pay_now"), Payment(7m, "googlepay"), Payment(300m, null), Payment(3m, "applepay"),
    ];

    var pool = await h.Service.RefundablePool("user-1");

    pool.Get().Should().Be(20m);
  }

  // ---- settings read/write plumbing ----

  [Fact]
  public async Task GetCurrentSettings_returns_the_newest_row()
  {
    var written = Settings(
      cardRefundEnabled: false,
      payNowMode: PayNowMode.Enabled,
      sweepEnabled: true
    );
    var h = Make(written);

    var current = await h.Service.GetCurrentSettings();

    current.IsSuccess().Should().BeTrue();
    current.SuccessOrDefault().Should().Be(written);
  }

  [Fact]
  public async Task CreateSettings_inserts_and_becomes_current()
  {
    var h = Make(null);
    var next = Settings(
      cardRefundEnabled: false,
      payNowMode: PayNowMode.Disabled,
      sweepEnabled: true
    );

    var created = await h.Service.CreateSettings(next);

    created.IsSuccess().Should().BeTrue();
    created.SuccessOrDefault().Record.Should().Be(next);
    h.Settings.Created.Should().ContainSingle().Which.Should().Be(next);
    (await h.Service.GetCurrentSettings()).SuccessOrDefault().Should().Be(next);
  }

  // ---- payee legal name at create (PayNow requires it; card refund ignores it) ----

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("   \t ")]
  public async Task Paynow_create_without_a_payee_name_is_payee_name_required_before_reserving(string? name)
  {
    var h = Make(Settings());

    var result = await Create(h, Record(WithdrawalMethod.PayNow) with { PayeeName = name });

    result.FailureOrDefault().Should().BeOfType<PayeeNameException>()
      .Which.Code.Should().Be("payee_name_required");
    h.Wallet.PrepareWithdrawCalls.Should().Be(0, "a rejected request must not lock funds");
    h.Txn.Records.Should().BeEmpty();
  }

  [Theory]
  [InlineData("J")]
  [InlineData("Jane Tan 2")]
  [InlineData("Jane 😀 Tan")]
  [InlineData("Jane / Tan")]
  [InlineData("...")]
  public async Task Paynow_create_with_an_invalid_payee_name_is_payee_name_invalid_before_reserving(string name)
  {
    var h = Make(Settings());

    var result = await Create(h, Record(WithdrawalMethod.PayNow) with { PayeeName = name });

    result.FailureOrDefault().Should().BeOfType<PayeeNameException>()
      .Which.Code.Should().Be("payee_name_invalid");
    h.Wallet.PrepareWithdrawCalls.Should().Be(0);
    h.Txn.Records.Should().BeEmpty();
  }

  [Fact]
  public async Task Paynow_create_with_an_overlong_payee_name_is_payee_name_invalid()
  {
    var h = Make(Settings());

    var result = await Create(h, Record(WithdrawalMethod.PayNow) with { PayeeName = new string('A', 141) });

    result.FailureOrDefault().Should().BeOfType<PayeeNameException>()
      .Which.Code.Should().Be("payee_name_invalid");
  }

  [Theory]
  [InlineData("  Jane    Ann\tTan  ", "Jane Ann Tan")]
  [InlineData("Nguyễn Văn An", "Nguyễn Văn An")]
  [InlineData("陈伟", "陈伟")]
  [InlineData("O'Neil-Smith, J.", "O'Neil-Smith, J.")]
  [InlineData("José Tan", "José Tan")]
  public async Task Paynow_create_stores_the_normalized_payee_name(string name, string stored)
  {
    var h = Make(Settings());

    var result = await Create(h, Record(WithdrawalMethod.PayNow) with { PayeeName = name });

    result.IsSuccess().Should().BeTrue();
    result.SuccessOrDefault().Record.PayeeName.Should().Be(stored);
    h.Wallet.PrepareWithdrawCalls.Should().Be(1);
  }

  [Theory]
  [InlineData(null)]
  [InlineData("Jane Tan")]
  [InlineData("not a valid name 123")]
  public async Task Card_refund_create_ignores_any_payee_name(string? name)
  {
    var h = Make(Settings());
    h.Refunds.FundingPayments = [Payment(200m)];

    var result = await Create(h, Record(WithdrawalMethod.CardRefund) with { PayeeName = name });

    result.IsSuccess().Should().BeTrue();
    result.SuccessOrDefault().Record.PayeeName.Should().BeNull();
  }

  // ---- fakes (create-path only; everything else is never touched) ----

  private sealed class PassThroughTransactionManager : ITransactionManager
  {
    public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) => func();
  }

  private sealed class FourPercentFeeCalculator : IFeeCalculator
  {
    public Task<Result<FeeSpec>> Current(FeeType type) =>
      Task.FromResult<Result<FeeSpec>>(new FeeSpec { Percentage = 4m, FlatAmount = 0m });

    public Task<Result<decimal>> Compute(FeeType type, decimal amount) =>
      Task.FromResult<Result<decimal>>(Math.Round(amount * 0.04m, 2, MidpointRounding.ToEven));
  }

  private sealed class FakeRefundRepository : IWithdrawalRefundRepository
  {
    public List<FundingPayment> FundingPayments { get; set; } = [];

    public int PoolQueries { get; private set; }

    public Task<Result<List<FundingPayment>>> ListFundingPayments(Guid walletId, DateTime since)
    {
      PoolQueries++;
      return Task.FromResult<Result<List<FundingPayment>>>(
        FundingPayments.Where(p => p.CreatedAt >= since).OrderBy(p => p.CreatedAt).ToList()
      );
    }

    public Task<Result<List<WithdrawalRefundFragment>>> ListActiveRefundsByPayment(
      IEnumerable<Guid> paymentIds
    ) => Task.FromResult<Result<List<WithdrawalRefundFragment>>>(new List<WithdrawalRefundFragment>());

    public Task<Result<WithdrawalRefundFragment?>> RecordGatewayProgress(
      Guid id,
      string gatewayStatus,
      DateTime checkedAt,
      string? acquirerReferenceNumber
    ) => throw new NotImplementedException();

    public Task<Result<WithdrawalRefundFragment?>> RecordCreateError(Guid id, string error) =>
      throw new NotImplementedException();

    public Task<Result<List<WithdrawalRefundFragment>>> ListByWithdrawal(Guid withdrawalId) =>
      throw new NotImplementedException();

    public Task<Result<WithdrawalRefundFragment?>> GetByRequestId(string requestId) =>
      throw new NotImplementedException();

    public Task<Result<List<WithdrawalRefundFragment>>> CreateMany(
      IEnumerable<WithdrawalRefundFragment> fragments
    ) => throw new NotImplementedException();

    public Task<Result<List<WithdrawalRefundFragment>>> ListSettledMissingArn(
      DateTime createdOnOrAfter,
      IEnumerable<Guid> excludeIds,
      int max
    ) => throw new NotImplementedException();

    public Task<Result<List<WithdrawalRefundFragment>>> ListByAirwallexRefundIds(
      IEnumerable<string> refundIds
    ) => throw new NotImplementedException();

    public Task<Result<List<PaymentIntentOwner>>> ListPaymentIntentOwners(
      IEnumerable<string> paymentIntentIds
    ) => throw new NotImplementedException();

    public List<WithdrawalCandidate> Candidates { get; } = [];

    public Task<Result<List<WithdrawalCandidate>>> ListCandidatesByWallets(
      IEnumerable<Guid> walletIds
    ) => Task.FromResult<Result<List<WithdrawalCandidate>>>(Candidates.ToList());

    public Task<Result<int>> CountUnbackfillableArn(DateTime createdBefore) =>
      throw new NotImplementedException();

    public Task<Result<WithdrawalRefundFragment?>> Update(
      Guid id,
      RefundFragmentStatus? status,
      string? airwallexRefundId,
      DateTime? settledAt,
      string? acquirerReferenceNumber
    ) => throw new NotImplementedException();
  }

  private sealed class FakeWithdrawalRepository : IWithdrawalRepository
  {
    public Task<Result<WithdrawalPrincipal>> Create(Guid walletId, WithdrawalRecord record, Guid? id = null) =>
      Task.FromResult<Result<WithdrawalPrincipal>>(
        new WithdrawalPrincipal
        {
          Id = Guid.NewGuid(),
          CreatedAt = DateTime.UtcNow,
          Status = new WithdrawalStatus { Status = WithdrawStatus.Pending },
          Record = record,
          Complete = null,
          Payout = null,
        }
      );

    public Task<Result<IEnumerable<WithdrawalPrincipal>>> Search(WithdrawalSearch search) =>
      throw new NotImplementedException();

    public Task<Result<Withdrawal?>> Get(Guid id, string? userId) =>
      throw new NotImplementedException();

    public Task<Result<WithdrawalPrincipal?>> Update(
      string? userId,
      Guid id,
      WithdrawalRecord? record,
      WithdrawalStatus? status,
      WithdrawalComplete? complete,
      WithdrawalPayout? payout = null
    ) => throw new NotImplementedException();

    public Task<Result<Unit?>> Delete(Guid id) => throw new NotImplementedException();

    public Task<Result<Guid?>> FindIdByTransferId(string transferId) =>
      throw new NotImplementedException();

    public Task<Result<IReadOnlyList<Guid>>> OpenPayoutIds(int limit) =>
      throw new NotImplementedException();

    public Task<Result<int>> TouchGatewayCheckedAt(Guid id, int attempt) => Task.FromResult<Result<int>>(0);
    public Task<Result<int>> MarkCardRefundEmailDue(Guid id) => Task.FromResult<Result<int>>(0);
    public LegacyFunding Funding { get; set; } = new(0m, 1_000_000m, 0m, null);
    public Task<Result<LegacyFunding>> LegacyFunding(Guid walletId, Guid? withdrawalId) =>
      Task.FromResult<Result<LegacyFunding>>(Funding);

    public Task<Result<int>> ClearReconcileAttempts(Guid id, int attempt) =>
      throw new NotImplementedException();
  }

  private sealed class FakeWalletRepository : IWalletRepository
  {
    public int PrepareWithdrawCalls { get; private set; }

    private static WalletPrincipal Wallet() =>
      new()
      {
        Id = WalletId,
        UserId = "user-1",
        Record = new WalletRecord
        {
          Usable = 500m,
          WithdrawReserve = 0m,
          BookingReserve = 0m,
        },
      };

    public Task<Result<Wallet?>> GetByUserId(string userId) =>
      Task.FromResult<Result<Wallet?>>(
        new Wallet
        {
          Principal = Wallet(),
          User = new UserPrincipal
          {
            Id = "user-1",
            Record = new UserRecord { Username = "tester" },
          },
        }
      );

    public Task<Result<WalletPrincipal?>> PrepareWithdraw(Guid id, decimal amount, WalletMutation? mutation = null)
    {
      PrepareWithdrawCalls++;
      return Task.FromResult<Result<WalletPrincipal?>>(Wallet());
    }

    public Task<Result<IEnumerable<WalletPrincipal>>> Search(WalletSearch search) =>
      throw new NotImplementedException();

    public Task<Result<Wallet?>> Get(Guid id, string? userId) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> Deposit(Guid id, decimal amount, WalletMutation? mutation = null) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> Collect(Guid id, decimal amount, WalletMutation? mutation = null) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> Withdraw(Guid id, decimal amount, WalletMutation? mutation = null) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> CancelWithdraw(Guid id, decimal amount, WalletMutation? mutation = null) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> BookStart(Guid id, decimal amount, WalletMutation? mutation = null) =>
      throw new NotImplementedException();

    public Task<Result<WalletPrincipal?>> BookEnd(Guid id, decimal revert, decimal collect, WalletMutation? mutation = null) =>
      throw new NotImplementedException();
  }

  private sealed class FakeTransactionRepository : ITransactionRepository
  {
    public List<TransactionRecord> Records { get; } = [];

    public Task<Result<TransactionPrincipal>> Create(
      Guid walletId,
      TransactionRecord record,
      Guid? paymentId = null
    )
    {
      Records.Add(record);
      return Task.FromResult<Result<TransactionPrincipal>>(
        new TransactionPrincipal
        {
          Id = Guid.NewGuid(),
          CreatedAt = DateTime.UtcNow,
          Record = record,
        }
      );
    }

    public Task<Result<IEnumerable<TransactionPrincipal>>> Search(TransactionSearch search) =>
      throw new NotImplementedException();

    public Task<Result<Transaction?>> Get(Guid id, string? userId) =>
      throw new NotImplementedException();

    public Task<Result<Unit?>> Delete(Guid id) => throw new NotImplementedException();
  }

  private sealed class UnusedWithdrawalStorage : IWithdrawalStorage
  {
    public Task<Result<string>> Save(Stream stream) => throw new NotImplementedException();

    public Task<Result<string>> Get(string key) => throw new NotImplementedException();

    public Task<Result<string>> Get(string key, TimeSpan expiry) =>
      throw new NotImplementedException();
  }

  private sealed class UnusedPayoutGateway : IPayoutGateway
  {
    public Task<Result<PayoutConfirmation>> CreatePayout(PayoutRequest request) =>
      throw new NotImplementedException();

    public Task<Result<PayoutStatus>> GetPayoutStatus(
      string requestId,
      string? confirmationNumber
    ) => throw new NotImplementedException();
  }

  private sealed class UnusedRefundGateway : IRefundGateway
  {
    public Task<Result<RefundConfirmation>> CreateRefund(RefundRequest request) =>
      throw new NotImplementedException();

    public Task<Result<RefundStatus>> GetRefundStatus(string refundId) =>
      throw new NotImplementedException();

    public Task<Result<List<GatewayRefund>>> ListRefunds(DateTime fromUtc, DateTime toUtc) =>
      throw new NotImplementedException();

    // the pool asks the gateway for every intent; no refunds exist there
    public Task<Result<List<GatewayRefund>>> ListRefundsByPaymentIntent(string paymentIntentId) =>
      Task.FromResult<Result<List<GatewayRefund>>>(new List<GatewayRefund>());
  }
}
