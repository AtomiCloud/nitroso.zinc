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

  private sealed class FakeClock : TimeProvider
  {
    public DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => this.Now;
  }

  // in-memory store whose RestoreSucceeded makes the same checks as the repository
  private sealed class Store : IPaymentSyncRepository
  {
    public readonly Dictionary<Guid, (Guid Wallet, PaymentPrincipal Row, decimal? Deposit)> Rows = [];
    public readonly List<Guid> Restores = [];
    public CancellationToken LastListToken;

    // runs inside RestoreSucceeded, before it reads the row: a concurrent writer
    public Action<Guid>? BeforeRestore;

    public Guid Add(Guid wallet, string intent, string status, decimal captured, decimal? deposit)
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

    public Task<Result<IEnumerable<SyncPaymentRow>>> ListForSync(Guid walletId, CancellationToken ct = default)
    {
      this.LastListToken = ct;
      return Task.FromResult(
        this
          .Rows.Values.Where(x => x.Wallet == walletId)
          .Select(x => new SyncPaymentRow { Payment = x.Row, DepositAmount = x.Deposit })
          .ToArray()
          .AsEnumerable()
          .ToResult()
      );
    }

    public Task<Result<IReadOnlyList<Guid>>> WalletIdsWithPayments(
      Guid? after,
      int take,
      CancellationToken ct = default
    ) =>
      Task.FromResult(
        ((IReadOnlyList<Guid>)this
          .Rows.Values.Select(x => x.Wallet)
          .Distinct()
          .Where(w => after is null || w.CompareTo(after.Value) > 0)
          .OrderBy(w => w)
          .Take(take)
          .ToArray()).ToResult()
      );

    private IEnumerable<CreditedPaymentRow> Credited() =>
      this.Rows.Values
        .Where(x => x.Deposit is not null && !string.Equals(x.Row.Record.Status, "SUCCEEDED", StringComparison.OrdinalIgnoreCase))
        .OrderBy(x => x.Row.Reference.Id)
        .Select(x => new CreditedPaymentRow
        {
          WalletId = x.Wallet,
          Row = new SyncPaymentRow { Payment = x.Row, DepositAmount = x.Deposit },
        });

    // selected but deleted before the rows are read
    public HashSet<Guid> VanishBeforeRowRead = [];

    public Task<Result<CreditedCandidatePage>> CreditedCandidates(
      Guid? after,
      int take,
      CancellationToken ct = default
    )
    {
      var rows = this
        .Credited()
        .Where(x => after is null || x.Row.Payment.Reference.Id.CompareTo(after.Value) > 0)
        .Take(take)
        .ToArray();
      return Task.FromResult(
        new CreditedCandidatePage
        {
          Ids = rows.Select(x => x.Row.Payment.Reference.Id).ToArray(),
          Rows = rows.Where(x => !this.VanishBeforeRowRead.Contains(x.Row.Payment.Reference.Id)).ToArray(),
        }.ToResult()
      );
    }

    public Task<Result<int>> CountCreditedCandidates(CancellationToken ct = default) =>
      Task.FromResult(this.Credited().Count().ToResult());

    public Task<Result<PaymentRestoreResult>> RestoreSucceeded(
      Guid paymentId,
      string expectedStatus,
      decimal expectedCaptured,
      decimal newCaptured,
      CancellationToken ct = default
    )
    {
      this.BeforeRestore?.Invoke(paymentId);
      var cur = this.Rows[paymentId];
      var c = cur.Row.Record;
      if (
        c.Status != expectedStatus
        || c.CapturedAmount != expectedCaptured
        || cur.Deposit != newCaptured
        || !PaymentStatusGuard.ShouldApply(c.Status, c.CapturedAmount, "SUCCEEDED", newCaptured)
      )
        return Task.FromResult(PaymentRestoreResult.Skip().ToResult());
      this.Restores.Add(paymentId);
      this.Rows[paymentId] = (
        cur.Wallet,
        cur.Row with { Record = c with { Status = "SUCCEEDED", CapturedAmount = newCaptured } },
        cur.Deposit
      );
      return Task.FromResult(PaymentRestoreResult.Done().ToResult());
    }
  }

  private sealed class FakeSource : IPaymentSyncSource
  {
    public Dictionary<string, GatewayIntentFact> Facts = [];
    // intents the gateway answers 404 for
    public HashSet<string> NotFound = [];
    public List<string> Read = [];
    public int Calls;
    public bool? LastFresh;
    public CancellationToken LastToken;
    public Action<bool>? OnFetch;

    public Task<IReadOnlyDictionary<string, GatewayIntentFact>> Fetch(
      Guid walletId,
      IReadOnlyCollection<string> intentIds,
      bool fresh,
      CancellationToken ct = default
    )
    {
      this.Calls++;
      this.LastFresh = fresh;
      this.LastToken = ct;
      this.OnFetch?.Invoke(fresh);
      this.Read.AddRange(intentIds);
      IReadOnlyDictionary<string, GatewayIntentFact> r = this.Facts
        .Where(x => intentIds.Contains(x.Key))
        .ToDictionary(x => x.Key, x => x.Value);
      return Task.FromResult(r);
    }
  }

  private sealed class FakeSourceWithMisses(FakeSource inner) : IPaymentSyncSource
  {
    public Task<IReadOnlyDictionary<string, GatewayIntentFact>> Fetch(
      Guid walletId,
      IReadOnlyCollection<string> intentIds,
      bool fresh,
      CancellationToken ct = default
    ) => inner.Fetch(walletId, intentIds, fresh, ct);

    public async Task<GatewayFetch> FetchWithMisses(
      Guid walletId,
      IReadOnlyCollection<string> intentIds,
      bool fresh,
      CancellationToken ct = default
    ) =>
      new()
      {
        Facts = await inner.Fetch(walletId, intentIds, fresh, ct),
        NotFound = intentIds.Where(inner.NotFound.Contains).ToHashSet(StringComparer.Ordinal),
      };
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
    public Task<Result<WalletPrincipal?>> PrepareWithdraw(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Withdraw(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> CancelWithdraw(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Deposit(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Collect(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> BookStart(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> BookEnd(Guid id, decimal r, decimal c, WalletMutation? m = null) => throw new NotSupportedException();
  }


  private static GatewayIntentFact Paid(string intent, bool verified = true, decimal captured = 30m) =>
    new()
    {
      IntentId = intent,
      Status = "REQUIRES_PAYMENT_METHOD",
      CapturedAmount = captured,
      Attempts =
      [
        new GatewayAttemptFact
        {
          Status = "PAID",
          PaymentMethodType = "paynow",
          CapturedAmount = captured,
        },
      ],
      Verified = verified,
    };

  private static (PaymentSyncService Service, Store Store, FakeSource Source, FakeClock Clock) Make()
  {
    var store = new Store();
    var source = new FakeSource();
    var clock = new FakeClock();
    var service = new PaymentSyncService(
      store,
      new FakeSourceWithMisses(source),
      new FakeWallets("user-1", WalletA),
      clock
    );
    return (service, store, source, clock);
  }

  [Fact]
  public async Task Dry_run_reports_and_writes_nothing()
  {
    var (service, store, source, _) = Make();
    var id = store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");

    var r = (await service.Resync("all", dryRun: true, confirm: null)).Get();

    r.DryRun.Should().BeTrue();
    r.Repairs.Should().ContainSingle().Which.PaymentId.Should().Be(id);
    r.ConfirmToken.Should().NotBeNullOrEmpty();
    r.Applied.Should().Be(0);
    store.Restores.Should().BeEmpty();
    source.LastFresh.Should().BeFalse("a dry run may read the 60 s cache");
  }

  [Fact]
  public async Task Apply_with_the_dry_run_token_restores_the_row()
  {
    var (service, store, source, _) = Make();
    var id = store.Add(WalletA, "int_1", "REQUIRES_CUSTOMER_ACTION", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");
    var token = (await service.Resync("all", true, null)).Get().ConfirmToken;

    var r = (await service.Resync("all", dryRun: false, confirm: token)).Get();

    r.Applied.Should().Be(1);
    r.Skipped.Should().BeEmpty();
    store.Record(id).Status.Should().Be("SUCCEEDED");
    store.Record(id).CapturedAmount.Should().Be(30m);
    source.LastFresh.Should().BeTrue("applying must not act on a cached read");
  }

  [Fact]
  public async Task Applying_twice_changes_nothing_the_second_time()
  {
    var (service, store, source, _) = Make();
    var id = store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");
    var token = (await service.Resync("all", true, null)).Get().ConfirmToken;
    (await service.Resync("all", false, token)).Get().Applied.Should().Be(1);
    var after = store.Record(id);

    // same token again: the data moved on, so it is a stale diff and rejected
    var again = await service.Resync("all", false, token);
    again.FailureOrDefault().Should().BeOfType<ResyncConfirmMismatchException>();

    // a fresh dry run now finds nothing; applying ITS token writes nothing
    var dry = (await service.Resync("all", true, null)).Get();
    dry.Repairs.Should().BeEmpty();
    (await service.Resync("all", false, dry.ConfirmToken)).Get().Applied.Should().Be(0);

    store.Restores.Should().ContainSingle();
    store.Record(id).Should().Be(after);
  }

  [Fact]
  public async Task Wallet_sync_apply_is_idempotent()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");

    (await service.SyncWallet(WalletA, apply: true)).Get().Applied.Should().Be(1);
    var second = (await service.SyncWallet(WalletA, apply: true)).Get();

    second.Applied.Should().Be(0);
    second.Repairs.Should().BeEmpty();
    store.Restores.Should().ContainSingle();
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("deadbeef")]
  public async Task A_missing_or_wrong_confirm_token_is_rejected_and_writes_nothing(string? confirm)
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");

    var r = await service.Resync("all", dryRun: false, confirm);

    r.FailureOrDefault().Should().BeOfType<ResyncConfirmMismatchException>();
    store.Restores.Should().BeEmpty();
    source.Calls.Should().Be(0, "an unusable token is refused before any gateway read");
  }

  [Fact]
  public async Task A_token_from_a_different_scope_is_rejected()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");
    var allToken = (await service.Resync("all", true, null)).Get().ConfirmToken;

    var r = await service.Resync("user-1", false, allToken);

    r.FailureOrDefault().Should().BeOfType<ResyncConfirmMismatchException>();
    store.Restores.Should().BeEmpty();
  }

  [Fact]
  public async Task A_token_older_than_30_minutes_is_rejected()
  {
    var (service, store, source, clock) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");
    var token = (await service.Resync("all", true, null)).Get().ConfirmToken;

    clock.Now = clock.Now.AddMinutes(29);
    (await service.Resync("all", false, token)).IsSuccess().Should().BeTrue();

    store.Rows.Clear();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    var token2 = (await service.Resync("all", true, null)).Get().ConfirmToken;
    clock.Now = clock.Now.AddMinutes(31);
    var late = await service.Resync("all", false, token2);

    late.FailureOrDefault().Should().BeOfType<ResyncConfirmMismatchException>();
    store.Restores.Should().ContainSingle("only the in-time apply wrote");
  }

  [Fact]
  public async Task A_token_for_a_different_cursor_or_page_size_is_rejected()
  {
    var (service, store, source, _) = Make();
    for (var i = 0; i < 3; i++)
    {
      store.Add(Guid.NewGuid(), $"int_{i}", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
      source.Facts[$"int_{i}"] = Paid($"int_{i}");
    }
    var first = (await service.Resync("all", true, null, pageSize: 1)).Get();

    (await service.Resync("all", false, first.ConfirmToken, pageSize: 2))
      .FailureOrDefault()
      .Should()
      .BeOfType<ResyncConfirmMismatchException>("a different pageSize is a different page");
    (await service.Resync("all", false, first.ConfirmToken, cursor: first.NextCursor, pageSize: 1))
      .FailureOrDefault()
      .Should()
      .BeOfType<ResyncConfirmMismatchException>("a different cursor is a different page");
    store.Restores.Should().BeEmpty();
    (await service.Resync("all", false, first.ConfirmToken, pageSize: 1)).Get().Applied.Should().Be(1);
  }

  [Fact]
  public async Task A_token_goes_stale_when_the_data_changes_after_the_dry_run()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");
    var token = (await service.Resync("all", true, null)).Get().ConfirmToken;

    // another regressed payment shows up before the apply
    store.Add(WalletB, "int_2", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_2"] = Paid("int_2");

    var r = await service.Resync("all", false, token);
    r.FailureOrDefault().Should().BeOfType<ResyncConfirmMismatchException>();
    store.Restores.Should().BeEmpty();
  }

  [Fact]
  public async Task A_row_that_changed_between_dry_run_and_apply_is_skipped_not_overwritten()
  {
    var (service, store, source, _) = Make();
    var id = store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 40m);
    source.Facts["int_1"] = Paid("int_1", captured: 40m);
    var token = (await service.Resync("all", true, null)).Get().ConfirmToken;

    // a webhook commits SUCCEEDED/40 after the plan was made, before the write
    store.BeforeRestore = pid =>
    {
      var cur = store.Rows[pid];
      store.Rows[pid] = (
        cur.Wallet,
        cur.Row with { Record = cur.Row.Record with { Status = "SUCCEEDED", CapturedAmount = 40m } },
        cur.Deposit
      );
    };
    var r = (await service.Resync("all", false, token)).Get();

    r.Applied.Should().Be(0);
    var skipped = r.Skipped.Should().ContainSingle().Subject;
    skipped.PaymentId.Should().Be(id);
    skipped.Reason.Should().Be("changed since plan");
    store.Restores.Should().BeEmpty();
    store.Record(id).CapturedAmount.Should().Be(40m);
  }

  [Fact]
  public async Task Missed_credits_and_amount_mismatches_are_reported_but_never_written()
  {
    var (service, store, source, _) = Make();
    var missed = store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: null);
    var mismatch = store.Add(WalletA, "int_2", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 25m);
    source.Facts["int_1"] = Paid("int_1");
    source.Facts["int_2"] = Paid("int_2");

    var dry = (await service.Resync("all", true, null)).Get();
    dry.Repairs.Select(x => x.Kind)
      .Should()
      .BeEquivalentTo([PaymentRepairKind.MissedCredit, PaymentRepairKind.AmountMismatch]);
    var applied = (await service.Resync("all", false, dry.ConfirmToken)).Get();

    applied.Applied.Should().Be(0);
    store.Restores.Should().BeEmpty();
    store.Record(missed).Status.Should().Be("REQUIRES_PAYMENT_METHOD");
    store.Record(mismatch).CapturedAmount.Should().Be(0m);
  }

  [Fact]
  public async Task Unverified_facts_are_reported_and_never_applied()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1", verified: false);

    var dry = (await service.Resync("all", true, null)).Get();
    dry.Verified.Should().BeFalse();
    dry.Repairs.Should().ContainSingle().Which.Verified.Should().BeFalse();

    (await service.Resync("all", false, dry.ConfirmToken)).Get().Applied.Should().Be(0);
    store.Restores.Should().BeEmpty();
  }

  [Fact]
  public async Task An_intent_the_gateway_did_not_answer_makes_the_sync_unverified()
  {
    var (service, store, _, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);

    var r = (await service.SyncWallet(WalletA, apply: true)).Get();

    r.Verified.Should().BeFalse();
    r.Repairs.Should().BeEmpty();
    r.Applied.Should().Be(0);
    store.Restores.Should().BeEmpty();
  }

  [Fact]
  public async Task Wallet_sync_returns_refund_room_per_intent()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "SUCCEEDED", 30m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1") with
    {
      Status = "SUCCEEDED",
      Refunds = [new GatewayRefundFact { Amount = 12m, Status = "SETTLED" }],
    };

    var r = (await service.SyncWallet(WalletA, apply: false)).Get();

    r.Verified.Should().BeTrue();
    r.SyncedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromDays(365));
    r.RefundRoomByIntent["int_1"].Should().Be(18m);
  }

  [Fact]
  public async Task An_unknown_refund_room_makes_the_sync_unverified()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "SUCCEEDED", 30m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1", captured: 0m) with { Status = "SUCCEEDED" };

    var r = (await service.SyncWallet(WalletA, apply: false)).Get();

    r.Verified.Should().BeFalse();
    r.RefundRoomByIntent.Should().NotContainKey("int_1");
  }

  [Fact]
  public async Task Wallets_without_payments_are_skipped()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");

    var r = (await service.Resync("all", true, null)).Get();

    r.WalletsScanned.Should().Be(1);
    source.Calls.Should().Be(1);
  }

  [Fact]
  public async Task Scope_all_is_paged_by_wallet_and_covers_every_wallet_exactly_once()
  {
    var (service, store, source, _) = Make();
    var wallets = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
    for (var i = 0; i < wallets.Length; i++)
    {
      store.Add(wallets[i], $"int_{i}", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
      source.Facts[$"int_{i}"] = Paid($"int_{i}");
    }

    var seen = new List<string>();
    string? cursor = null;
    var pages = 0;
    do
    {
      var page = (await service.Resync("all", true, null, cursor, pageSize: 2)).Get();
      page.WalletsScanned.Should().BeLessThanOrEqualTo(2, "one page is bounded work");
      seen.AddRange(page.Repairs.Select(x => x.IntentId));
      cursor = page.NextCursor;
      pages++;
    } while (cursor is not null);

    pages.Should().Be(3);
    seen.Should().BeEquivalentTo(Enumerable.Range(0, 5).Select(i => $"int_{i}"));
    seen.Should().OnlyHaveUniqueItems();
  }

  [Fact]
  public async Task The_last_page_has_no_next_cursor()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");

    (await service.Resync("all", true, null, pageSize: 1)).Get().NextCursor.Should().BeNull();
  }

  [Theory]
  [InlineData(0)]
  [InlineData(201)]
  [InlineData(-1)]
  public async Task A_page_size_outside_1_to_200_is_refused(int size)
  {
    var (service, _, _, _) = Make();
    (await service.Resync("all", true, null, pageSize: size))
      .FailureOrDefault()
      .Should()
      .BeOfType<InvalidResyncRequestException>();
  }

  [Fact]
  public async Task A_garbage_cursor_or_a_cursor_on_a_user_scope_is_refused()
  {
    var (service, _, _, _) = Make();
    (await service.Resync("all", true, null, cursor: "!!!"))
      .FailureOrDefault()
      .Should()
      .BeOfType<InvalidResyncRequestException>();
    (await service.Resync("user-1", true, null, cursor: ResyncCursor.Encode(Guid.NewGuid())))
      .FailureOrDefault()
      .Should()
      .BeOfType<InvalidResyncRequestException>();
  }

  [Fact]
  public async Task Cancellation_reaches_the_repository_and_the_source_and_stops_the_work()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");

    using var live = new CancellationTokenSource();
    (await service.Resync("all", true, null, ct: live.Token)).IsSuccess().Should().BeTrue();
    store.LastListToken.Should().Be(live.Token);
    source.LastToken.Should().Be(live.Token);

    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    var act = () => service.Resync("all", true, null, ct: cancelled.Token);
    await act.Should().ThrowAsync<OperationCanceledException>();
  }

  [Fact]
  public async Task A_user_scope_covers_only_that_users_wallet()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    store.Add(WalletB, "int_2", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");
    source.Facts["int_2"] = Paid("int_2");

    var r = (await service.Resync("user-1", true, null)).Get();

    r.Repairs.Should().ContainSingle().Which.IntentId.Should().Be("int_1");
    r.NextCursor.Should().BeNull();
  }

  [Fact]
  public async Task An_unknown_user_scope_is_not_found()
  {
    var (service, _, _, _) = Make();
    var r = await service.Resync("nobody", true, null);
    r.FailureOrDefault().Should().BeOfType<NotFoundException>();
  }

  [Fact]
  public async Task A_resync_reads_the_gateway_only_for_rows_that_are_not_succeeded_yet()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_ok", "SUCCEEDED", 30m, deposit: 30m);
    store.Add(WalletB, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_ok"] = Paid("int_ok");
    source.Facts["int_1"] = Paid("int_1");

    var r = (await service.Resync("all", true, null)).Get();

    source.Calls.Should().Be(1, "the wallet holding only SUCCEEDED rows is not read");
    r.WalletsScanned.Should().Be(2);
    r.Repairs.Should().ContainSingle().Which.IntentId.Should().Be("int_1");
  }

  [Fact]
  public async Task A_token_that_expires_while_the_page_is_being_planned_is_not_applied()
  {
    var (service, store, source, clock) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");
    var token = (await service.Resync("all", true, null)).Get().ConfirmToken;

    clock.Now = clock.Now.AddMinutes(29);
    source.OnFetch = fresh =>
    {
      if (fresh)
        clock.Now = clock.Now.AddMinutes(2); // a slow fresh plan: 31 min in total
    };
    var r = await service.Resync("all", false, token);

    r.FailureOrDefault().Should().BeOfType<ResyncConfirmMismatchException>();
    store.Restores.Should().BeEmpty();
  }

  [Fact]
  public async Task Non_incident_rows_are_reported_never_written()
  {
    var (service, store, source, _) = Make();
    var cancelled = store.Add(WalletA, "int_1", "CANCELLED", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");

    var dry = (await service.Resync("all", true, null)).Get();
    dry.Repairs.Should().ContainSingle().Which.Kind.Should().Be(PaymentRepairKind.UnexpectedState);
    (await service.Resync("all", false, dry.ConfirmToken)).Get().Applied.Should().Be(0);

    store.Restores.Should().BeEmpty();
    store.Record(cancelled).Status.Should().Be("CANCELLED");
  }

  // ---- scope "credited" ----

  private static GatewayIntentFact Unpaid(string intent) =>
    new()
    {
      IntentId = intent,
      Status = "REQUIRES_PAYMENT_METHOD",
      CapturedAmount = 0m,
      Attempts = [new GatewayAttemptFact { Status = "FAILED", CapturedAmount = 0m }],
    };

  [Fact]
  public async Task Credited_reads_only_not_succeeded_payments_that_have_a_deposit()
  {
    var (service, store, source, _) = Make();
    var regressed = store.Add(WalletA, "int_credited", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    store.Add(WalletA, "int_succeeded", "SUCCEEDED", 30m, deposit: 30m);
    store.Add(WalletB, "int_no_deposit", "REQUIRES_PAYMENT_METHOD", 0m, deposit: null);
    store.Add(WalletB, "int_lower", "succeeded", 30m, deposit: 30m);
    source.Facts["int_credited"] = Paid("int_credited");
    source.Facts["int_no_deposit"] = Paid("int_no_deposit");

    var r = (await service.Resync("credited", true, null)).Get();

    source.Read.Should().Equal("int_credited");
    r.Scope.Should().Be("credited");
    r.WalletsScanned.Should().Be(1);
    var repair = r.Repairs.Should().ContainSingle().Subject;
    repair.PaymentId.Should().Be(regressed);
    repair.Kind.Should().Be(PaymentRepairKind.RestoreSucceeded);
    repair.NeedsHumanLook.Should().BeFalse();
    repair.HumanLookReason.Should().BeNull();
    (await service.CountCredited()).Get().Should().Be(1);
  }

  [Fact]
  public async Task Credited_dry_run_then_apply_restores_only_verified_matching_rows()
  {
    var (service, store, source, _) = Make();
    var restore = store.Add(WalletA, "int_ok", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    var mismatch = store.Add(WalletA, "int_mismatch", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    var missing = store.Add(WalletB, "int_404", "REQUIRES_CUSTOMER_ACTION", 0m, deposit: 25m);
    var unpaid = store.Add(WalletB, "int_unpaid", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 10m);
    var unread = store.Add(WalletB, "int_unread", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 10m);
    var cancelled = store.Add(WalletB, "int_cancelled", "CANCELLED", 0m, deposit: 30m);
    source.Facts["int_ok"] = Paid("int_ok");
    source.Facts["int_mismatch"] = Paid("int_mismatch", captured: 29m);
    source.NotFound.Add("int_404");
    source.Facts["int_unpaid"] = Unpaid("int_unpaid");
    source.Facts["int_cancelled"] = Paid("int_cancelled");
    // int_unread: no fact at all (timeout / error)

    var dry = (await service.Resync("credited", true, null, pageSize: 200)).Get();

    dry.Repairs.Should().HaveCount(6, "every candidate is reported");
    var byId = dry.Repairs.ToDictionary(x => x.PaymentId);
    byId[restore].NeedsHumanLook.Should().BeFalse();
    byId[mismatch].HumanLookReason.Should().Be("amount_mismatch");
    byId[missing].HumanLookReason.Should().Be("gateway_not_found");
    byId[missing].Kind.Should().Be(PaymentRepairKind.GatewayNotFound);
    byId[missing].KindName.Should().Be("gateway-not-found");
    byId[unpaid].HumanLookReason.Should().Be("gateway_not_paid");
    byId[unread].HumanLookReason.Should().Be("unverified");
    byId[unread].Verified.Should().BeFalse();
    byId[cancelled].HumanLookReason.Should().Be("unexpected_state");
    dry.Repairs.Where(x => x.NeedsHumanLook).Should().OnlyContain(x => !x.IsApplicable);
    dry.Verified.Should().BeFalse("two intents could not be read freshly");

    var applied = (await service.Resync("credited", false, dry.ConfirmToken, pageSize: 200)).Get();

    applied.Applied.Should().Be(1);
    store.Restores.Should().Equal(restore);
    store.Record(restore).Status.Should().Be("SUCCEEDED");
    store.Record(restore).CapturedAmount.Should().Be(30m);
    foreach (var id in new[] { mismatch, missing, unpaid, unread, cancelled })
      store.Record(id).Status.Should().NotBe("SUCCEEDED");
    source.LastFresh.Should().BeTrue("the apply reads fresh");
  }

  [Fact]
  public async Task Credited_pages_by_payment_id_with_a_cursor()
  {
    var (service, store, source, _) = Make();
    var ids = Enumerable.Range(0, 5)
      .Select(i =>
      {
        var intent = $"int_{i}";
        source.Facts[intent] = Paid(intent);
        return store.Add(i % 2 == 0 ? WalletA : WalletB, intent, "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
      })
      .OrderBy(x => x)
      .ToArray();

    var seen = new List<Guid>();
    string? cursor = null;
    var pages = 0;
    do
    {
      var page = (await service.Resync("credited", true, null, cursor, pageSize: 2)).Get();
      page.PageSize.Should().Be(2);
      page.Repairs.Count.Should().BeLessThanOrEqualTo(2);
      seen.AddRange(page.Repairs.Select(x => x.PaymentId).OrderBy(x => x));
      cursor = page.NextCursor;
      pages++;
    } while (cursor is not null && pages < 10);

    pages.Should().Be(3);
    seen.Should().Equal(ids);
  }

  [Theory]
  [InlineData(0)]
  [InlineData(201)]
  public async Task Credited_rejects_a_page_size_outside_1_to_200(int size)
  {
    var (service, _, _, _) = Make();
    (await service.Resync("credited", true, null, pageSize: size))
      .FailureOrDefault()
      .Should()
      .BeOfType<InvalidResyncRequestException>();
  }

  [Fact]
  public async Task A_credited_token_is_bound_to_the_exact_candidate_set_of_the_page()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");
    var token = (await service.Resync("credited", true, null)).Get().ConfirmToken;

    // a new candidate that needs a human (so the plan of writes is the same)
    // joins the page: the set changed, so the token is refused
    store.Add(WalletB, "int_new", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.NotFound.Add("int_new");

    var r = await service.Resync("credited", false, token);

    r.FailureOrDefault().Should().BeOfType<ResyncConfirmMismatchException>()
      .Which.Message.Should().Contain("set of credited payments");
    store.Restores.Should().BeEmpty();
  }

  [Fact]
  public async Task A_credited_token_is_refused_for_another_scope_cursor_or_page_size_and_vice_versa()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");
    var credited = (await service.Resync("credited", true, null, pageSize: 100)).Get().ConfirmToken;
    var all = (await service.Resync("all", true, null, pageSize: 100)).Get().ConfirmToken;
    var calls = source.Calls;

    (await service.Resync("all", false, credited, pageSize: 100)).FailureOrDefault()
      .Should().BeOfType<ResyncConfirmMismatchException>();
    (await service.Resync("credited", false, all, pageSize: 100)).FailureOrDefault()
      .Should().BeOfType<ResyncConfirmMismatchException>();
    (await service.Resync("credited", false, credited, pageSize: 50)).FailureOrDefault()
      .Should().BeOfType<ResyncConfirmMismatchException>();
    (await service.Resync("credited", false, credited, ResyncCursor.Encode(Guid.NewGuid()), 100))
      .FailureOrDefault().Should().BeOfType<ResyncConfirmMismatchException>();
    source.Calls.Should().Be(calls, "a mismatched token is refused before any gateway read");
    store.Restores.Should().BeEmpty();
  }

  [Fact]
  public async Task A_credited_token_older_than_30_minutes_is_refused()
  {
    var (service, store, source, clock) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");
    var token = (await service.Resync("credited", true, null)).Get().ConfirmToken;

    clock.Now = clock.Now.AddMinutes(31);

    (await service.Resync("credited", false, token)).FailureOrDefault()
      .Should().BeOfType<ResyncConfirmMismatchException>();
    store.Restores.Should().BeEmpty();
  }

  [Fact]
  public async Task A_credited_plan_that_changed_since_the_dry_run_is_refused()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1");
    var token = (await service.Resync("credited", true, null)).Get().ConfirmToken;

    // same candidate set, but the gateway's figure moved: the write would differ
    source.Facts["int_1"] = Paid("int_1", captured: 29m);

    (await service.Resync("credited", false, token)).FailureOrDefault()
      .Should().BeOfType<ResyncConfirmMismatchException>()
      .Which.Message.Should().Contain("fresh plan");
    store.Restores.Should().BeEmpty();
  }

  [Fact]
  public async Task An_unverified_restore_in_the_credited_scope_needs_a_human_and_is_not_written()
  {
    var (service, store, source, _) = Make();
    var id = store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1", verified: false);

    var dry = (await service.Resync("credited", true, null)).Get();
    var repair = dry.Repairs.Should().ContainSingle().Subject;
    repair.HumanLookReason.Should().Be("unverified");
    repair.IsApplicable.Should().BeFalse();

    (await service.Resync("credited", false, dry.ConfirmToken)).Get().Applied.Should().Be(0);
    store.Restores.Should().BeEmpty();
    store.Record(id).Status.Should().Be("REQUIRES_PAYMENT_METHOD");
  }

  [Fact]
  public async Task The_other_scopes_never_flag_rows_for_a_human()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    source.Facts["int_1"] = Paid("int_1", captured: 29m);

    var all = (await service.Resync("all", true, null)).Get();
    all.Repairs.Should().ContainSingle().Which.NeedsHumanLook.Should().BeFalse();
    var user = (await service.Resync("user-1", true, null)).Get();
    user.Repairs.Should().ContainSingle().Which.NeedsHumanLook.Should().BeFalse();
  }

  [Fact]
  public async Task A_candidate_deleted_mid_read_does_not_shorten_the_page_or_skip_the_next_one()
  {
    var (service, store, source, _) = Make();
    var ids = Enumerable.Range(0, 3)
      .Select(i =>
      {
        source.Facts[$"int_{i}"] = Paid($"int_{i}");
        return store.Add(WalletA, $"int_{i}", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
      })
      .OrderBy(x => x)
      .ToArray();
    // the last id of the first page vanishes between the id read and the row read
    store.VanishBeforeRowRead.Add(ids[1]);

    var first = (await service.Resync("credited", true, null, pageSize: 2)).Get();
    first.Repairs.Select(x => x.PaymentId).Should().Equal(ids[0]);
    first.NextCursor.Should().Be(ResyncCursor.Encode(ids[1]), "the boundary is the selected id page");

    var second = (await service.Resync("credited", true, null, first.NextCursor, 2)).Get();
    second.Repairs.Select(x => x.PaymentId).Should().Equal(ids[2]);
    second.NextCursor.Should().BeNull();
  }

  [Fact]
  public async Task A_404_wins_over_a_cached_paid_fact_in_the_credited_scope()
  {
    var (service, store, source, _) = Make();
    var id = store.Add(WalletA, "int_1", "REQUIRES_PAYMENT_METHOD", 0m, deposit: 30m);
    // last-known paid (unverified), and the fresh GET is a 404
    source.Facts["int_1"] = Paid("int_1", verified: false);
    source.NotFound.Add("int_1");

    var repair = (await service.Resync("credited", true, null)).Get().Repairs.Should().ContainSingle().Subject;

    repair.PaymentId.Should().Be(id);
    repair.Kind.Should().Be(PaymentRepairKind.GatewayNotFound);
    repair.NewStatus.Should().Be("REQUIRES_PAYMENT_METHOD");
    repair.Evidence.Should().Contain("404");
    repair.HumanLookReason.Should().Be("gateway_not_found");
  }
}
