using System.Reflection;
using App.Modules.Admin.API.V1;
using App.StartUp.Registry;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;
using Domain.User;
using Domain.Wallet;
using Microsoft.AspNetCore.Authorization;

namespace UnitTest.Payments;

// POST api/v1/admin/payments/methods/backfill: modelled on payments/resync.
public class PaymentMethodBackfillTests
{
  private static readonly Guid WalletA = Guid.NewGuid();
  private static readonly Guid WalletB = Guid.NewGuid();

  private sealed class FakeClock : TimeProvider
  {
    public DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => this.Now;
  }

  // in-memory store whose conditional write makes the same checks as the repository
  private sealed class Store : IPaymentMethodBackfillRepository
  {
    public sealed class Row
    {
      public required Guid Wallet;
      public required string Intent;
      public string? Method;
      public string? Brand;
      public string? Last4;
      public string? Fingerprint;
      public bool Deposit = true;
      public string Status = "SUCCEEDED";
      public decimal Captured = 30m;
    }

    public readonly Dictionary<Guid, Row> Rows = [];
    public readonly List<Guid> Writes = [];
    public CancellationToken LastListToken;

    // runs inside the write, before it checks the row: a concurrent writer
    public Action<Guid>? BeforeWrite;

    public Guid Add(Guid wallet, string intent, string? method = null, bool deposit = true)
    {
      var id = Guid.NewGuid();
      this.Rows[id] = new Row
      {
        Wallet = wallet,
        Intent = intent,
        Method = method,
        Deposit = deposit,
      };
      return id;
    }

    private IEnumerable<KeyValuePair<Guid, Row>> Candidates =>
      this.Rows.Where(x => x.Value.Method is null && x.Value.Deposit);

    public Task<Result<IReadOnlyList<Guid>>> WalletIdsWithMethodCandidates(
      Guid? after,
      int take,
      CancellationToken ct = default
    ) =>
      Task.FromResult(
        ((IReadOnlyList<Guid>)this
          .Candidates.Select(x => x.Value.Wallet)
          .Distinct()
          .Where(w => after is null || w.CompareTo(after.Value) > 0)
          .OrderBy(w => w)
          .Take(take)
          .ToArray()).ToResult()
      );

    public Task<Result<IReadOnlyList<MethodBackfillRow>>> ListMethodCandidates(
      Guid walletId,
      CancellationToken ct = default
    )
    {
      this.LastListToken = ct;
      return Task.FromResult(
        ((IReadOnlyList<MethodBackfillRow>)this
          .Candidates.Where(x => x.Value.Wallet == walletId)
          .Select(x => new MethodBackfillRow { PaymentId = x.Key, IntentId = x.Value.Intent })
          .ToArray()).ToResult()
      );
    }

    public Task<Result<MethodBackfillWriteResult>> WriteMethodIfNull(
      Guid paymentId,
      string intentId,
      CapturedMethod method,
      CancellationToken ct = default
    )
    {
      this.BeforeWrite?.Invoke(paymentId);
      var r = this.Rows[paymentId];
      if (r.Method is not null || !r.Deposit || r.Intent != intentId)
        return Task.FromResult(MethodBackfillWriteResult.Skip().ToResult());
      this.Writes.Add(paymentId);
      r.Method = method.Method;
      r.Brand ??= method.CardBrand;
      r.Last4 ??= method.CardLast4;
      r.Fingerprint ??= method.CardFingerprint;
      return Task.FromResult(MethodBackfillWriteResult.Done().ToResult());
    }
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
      IReadOnlyDictionary<string, GatewayIntentFact> r = this
        .Facts.Where(x => intentIds.Contains(x.Key))
        .ToDictionary(x => x.Key, x => x.Value);
      return Task.FromResult(r);
    }
  }

  private sealed class FakeWallets(string userId, Guid walletId) : IWalletRepository
  {
    public Task<Result<Wallet?>> GetByUserId(string id) =>
      Task.FromResult(
        (Result<Wallet?>)(
          id != userId
            ? null
            : new Wallet
            {
              Principal = new WalletPrincipal
              {
                Id = walletId,
                UserId = userId,
                Record = new WalletRecord { Usable = 0, WithdrawReserve = 0, BookingReserve = 0 },
              },
              User = new UserPrincipal { Id = userId, Record = new UserRecord { Username = "t" } },
            }
        )
      );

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

  private static GatewayAttemptFact Attempt(
    string status,
    string? type,
    string? brand = null,
    string? last4 = null,
    string? fp = null
  ) =>
    new()
    {
      Status = status,
      PaymentMethodType = type,
      CapturedAmount = 30m,
      CardBrand = brand,
      CardLast4 = last4,
      CardFingerprint = fp,
    };

  private static GatewayIntentFact Fact(
    string intent,
    bool verified = true,
    params GatewayAttemptFact[] attempts
  ) =>
    new()
    {
      IntentId = intent,
      Status = "SUCCEEDED",
      CapturedAmount = 30m,
      Attempts = attempts,
      Verified = verified,
    };

  private static GatewayIntentFact SingleCard(string intent) =>
    Fact(intent, true, Attempt("FAILED", "card"), Attempt("PAID", "card", "visa", "4242", "fp_1"));

  private static (PaymentMethodBackfillService Service, Store Store, FakeSource Source, FakeClock Clock) Make()
  {
    var store = new Store();
    var source = new FakeSource();
    var clock = new FakeClock();
    return (
      new PaymentMethodBackfillService(store, source, new FakeWallets("user-1", WalletA), clock),
      store,
      source,
      clock
    );
  }

  // ---- planner ----

  private static MethodBackfillItem PlanOne(GatewayIntentFact? fact)
  {
    var row = new MethodBackfillRow { PaymentId = Guid.NewGuid(), IntentId = "int_1" };
    var facts = new Dictionary<string, GatewayIntentFact>();
    if (fact is not null)
      facts["int_1"] = fact;
    return PaymentMethodBackfill.Plan([row], facts).Should().ContainSingle().Subject;
  }

  [Fact]
  public void A_single_paid_card_attempt_plans_a_write_with_the_card_details()
  {
    var i = PlanOne(SingleCard("int_1"));

    i.Kind.Should().Be(MethodBackfillKind.WillWrite);
    i.IsApplicable.Should().BeTrue();
    (i.Method, i.CardBrand, i.CardLast4, i.CardFingerprint).Should().Be(("card", "visa", "4242", "fp_1"));
  }

  [Theory]
  [InlineData("PAID")]
  [InlineData("SETTLED")]
  [InlineData("CAPTURE_REQUESTED")]
  public void Every_money_taking_status_counts_as_the_paying_attempt(string status) =>
    PlanOne(Fact("int_1", true, Attempt(status, "paynow"))).Method.Should().Be("pay_now");

  [Fact]
  public void No_money_taking_attempt_is_ambiguous_and_never_written()
  {
    var i = PlanOne(Fact("int_1", true, Attempt("FAILED", "card"), Attempt("CANCELLED", "paynow")));

    i.Kind.Should().Be(MethodBackfillKind.Ambiguous);
    i.IsApplicable.Should().BeFalse();
    i.Method.Should().BeNull();
    i.Evidence.Should().Contain("0 money-taking");
  }

  [Fact]
  public void An_intent_with_no_attempts_is_ambiguous() =>
    PlanOne(Fact("int_1")).Kind.Should().Be(MethodBackfillKind.Ambiguous);

  [Fact]
  public void Two_money_taking_attempts_are_ambiguous_even_when_they_agree()
  {
    var i = PlanOne(Fact("int_1", true, Attempt("PAID", "card", "visa", "4242", "fp_1"), Attempt("SETTLED", "card")));

    i.Kind.Should().Be(MethodBackfillKind.Ambiguous);
    i.IsApplicable.Should().BeFalse();
    i.Evidence.Should().Contain("2 money-taking");
  }

  [Fact]
  public void A_paid_attempt_with_no_method_type_is_ambiguous() =>
    PlanOne(Fact("int_1", true, Attempt("PAID", null))).Kind.Should().Be(MethodBackfillKind.Ambiguous);

  [Fact]
  public void A_failed_gateway_read_is_unavailable_and_never_written()
  {
    PlanOne(null).Kind.Should().Be(MethodBackfillKind.Unavailable);
    var stale = PlanOne(Fact("int_1", false, Attempt("PAID", "card")));
    stale.Kind.Should().Be(MethodBackfillKind.Unavailable, "last-known facts are never good enough to write");
    stale.IsApplicable.Should().BeFalse();
  }

  [Fact]
  public void A_row_that_already_holds_card_values_without_a_method_is_never_planned_for_a_write()
  {
    var row = new MethodBackfillRow { PaymentId = Guid.NewGuid(), IntentId = "int_1", HasStrayCardValues = true };

    var i = PaymentMethodBackfill.Plan(
      [row],
      new Dictionary<string, GatewayIntentFact> { ["int_1"] = SingleCard("int_1") }
    ).Single();

    i.Kind.Should().Be(MethodBackfillKind.Ambiguous);
    i.IsApplicable.Should().BeFalse();
    i.Evidence.Should().Contain("already holds card values");
  }

  [Fact]
  public void An_unknown_method_type_is_planned_lowercase_as_is() =>
    PlanOne(Fact("int_1", true, Attempt("PAID", "GrabPay"))).Method.Should().Be("grabpay");

  [Fact]
  public void The_plan_hash_changes_with_the_writes_only()
  {
    var a = PlanOne(SingleCard("int_1"));
    var ambiguous = a with { Kind = MethodBackfillKind.Ambiguous };

    PaymentMethodBackfill.PlanHash([a]).Should().Be(PaymentMethodBackfill.PlanHash([a]));
    PaymentMethodBackfill.PlanHash([a]).Should().NotBe(PaymentMethodBackfill.PlanHash([a with { Method = "pay_now" }]));
    PaymentMethodBackfill.PlanHash([ambiguous]).Should().Be(PaymentMethodBackfill.PlanHash([]));
  }

  // ---- service ----

  [Fact]
  public void The_plan_hash_has_unambiguous_field_boundaries()
  {
    var a = new MethodBackfillItem
    {
      Kind = MethodBackfillKind.WillWrite,
      PaymentId = Guid.Empty,
      IntentId = "i",
      Method = "card",
      CardBrand = "ab",
      CardLast4 = null,
      CardFingerprint = "c",
      Evidence = "",
    };
    var b = a with { CardBrand = "a", CardLast4 = null, CardFingerprint = "bc" };
    var c = a with { CardBrand = null, CardLast4 = "", CardFingerprint = "abc" };

    new[] { a, b, c }.Select(x => PaymentMethodBackfill.PlanHash([x])).Distinct().Should().HaveCount(3);
  }

  [Fact]
  public async Task Dry_run_reports_and_writes_nothing()
  {
    var (service, store, source, _) = Make();
    var id = store.Add(WalletA, "int_1");
    source.Facts["int_1"] = SingleCard("int_1");

    var r = (await service.Backfill("all", dryRun: true, confirm: null)).Get();

    r.DryRun.Should().BeTrue();
    r.Items.Should().ContainSingle().Which.PaymentId.Should().Be(id);
    r.ConfirmToken.Should().NotBeNullOrEmpty();
    r.Applied.Should().Be(0);
    store.Writes.Should().BeEmpty();
    store.Rows[id].Method.Should().BeNull();
    source.LastFresh.Should().BeFalse("a dry run may read the 60 s cache");
  }

  [Fact]
  public async Task Apply_with_the_dry_run_token_writes_only_the_single_attempt_rows()
  {
    var (service, store, source, _) = Make();
    var ok = store.Add(WalletA, "int_ok");
    var none = store.Add(WalletA, "int_none");
    var two = store.Add(WalletA, "int_two");
    var down = store.Add(WalletA, "int_down");
    source.Facts["int_ok"] = SingleCard("int_ok");
    source.Facts["int_none"] = Fact("int_none", true, Attempt("FAILED", "card"));
    source.Facts["int_two"] = Fact("int_two", true, Attempt("PAID", "card"), Attempt("PAID", "paynow"));
    // int_down: no facts at all (gateway read failed)

    var dry = (await service.Backfill("all", true, null)).Get();
    dry.Items.Select(x => x.KindName)
      .Should().BeEquivalentTo("will-write", "ambiguous", "ambiguous", "unavailable");
    dry.Verified.Should().BeFalse("one intent could not be read");
    var r = (await service.Backfill("all", dryRun: false, confirm: dry.ConfirmToken)).Get();

    r.Applied.Should().Be(1);
    r.Skipped.Should().BeEmpty();
    store.Writes.Should().Equal(ok);
    store.Rows[ok].Method.Should().Be("card");
    store.Rows[ok].Last4.Should().Be("4242");
    store.Rows[none].Method.Should().BeNull();
    store.Rows[two].Method.Should().BeNull();
    store.Rows[down].Method.Should().BeNull();
    source.LastFresh.Should().BeTrue("applying must not act on a cached read");
  }

  [Fact]
  public async Task Rows_without_a_deposit_or_with_a_method_are_not_candidates()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_nodeposit", deposit: false);
    store.Add(WalletA, "int_has", method: "card");
    source.Facts["int_nodeposit"] = SingleCard("int_nodeposit");
    source.Facts["int_has"] = SingleCard("int_has");

    var r = (await service.Backfill("all", true, null)).Get();

    r.Items.Should().BeEmpty();
    r.WalletsScanned.Should().Be(0);
    source.Calls.Should().Be(0);
  }

  [Fact]
  public async Task Applying_is_idempotent_the_second_run_changes_nothing()
  {
    var (service, store, source, _) = Make();
    var id = store.Add(WalletA, "int_1");
    source.Facts["int_1"] = SingleCard("int_1");
    var token = (await service.Backfill("all", true, null)).Get().ConfirmToken;
    (await service.Backfill("all", false, token)).Get().Applied.Should().Be(1);

    // the same token again: the data moved on, so it is a stale diff
    (await service.Backfill("all", false, token)).FailureOrDefault()
      .Should().BeOfType<ResyncConfirmMismatchException>();

    // a fresh dry run now finds nothing; applying ITS token writes nothing
    var dry = (await service.Backfill("all", true, null)).Get();
    dry.Items.Should().BeEmpty();
    var second = (await service.Backfill("all", false, dry.ConfirmToken)).Get();

    second.Applied.Should().Be(0);
    second.Items.Should().BeEmpty();
    store.Writes.Should().ContainSingle();
    store.Rows[id].Method.Should().Be("card");
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("deadbeef")]
  public async Task A_missing_or_wrong_confirm_token_is_rejected_before_any_gateway_read(string? confirm)
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1");
    source.Facts["int_1"] = SingleCard("int_1");

    var r = await service.Backfill("all", dryRun: false, confirm);

    r.FailureOrDefault().Should().BeOfType<ResyncConfirmMismatchException>();
    store.Writes.Should().BeEmpty();
    source.Calls.Should().Be(0);
  }

  [Fact]
  public async Task A_token_from_a_different_scope_cursor_or_page_size_is_rejected()
  {
    var (service, store, source, _) = Make();
    for (var i = 0; i < 3; i++)
    {
      store.Add(Guid.NewGuid(), $"int_{i}");
      source.Facts[$"int_{i}"] = SingleCard($"int_{i}");
    }
    store.Add(WalletA, "int_a");
    source.Facts["int_a"] = SingleCard("int_a");
    var first = (await service.Backfill("all", true, null, pageSize: 1)).Get();

    (await service.Backfill("all", false, first.ConfirmToken, pageSize: 2)).FailureOrDefault()
      .Should().BeOfType<ResyncConfirmMismatchException>("a different pageSize is a different page");
    (await service.Backfill("all", false, first.ConfirmToken, cursor: first.NextCursor, pageSize: 1))
      .FailureOrDefault().Should().BeOfType<ResyncConfirmMismatchException>("a different cursor is a different page");
    (await service.Backfill("user-1", false, first.ConfirmToken)).FailureOrDefault()
      .Should().BeOfType<ResyncConfirmMismatchException>("a different scope");
    store.Writes.Should().BeEmpty();
  }

  [Fact]
  public async Task A_token_goes_stale_when_the_data_changes_after_the_dry_run()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1");
    source.Facts["int_1"] = SingleCard("int_1");
    var token = (await service.Backfill("all", true, null)).Get().ConfirmToken;

    store.Add(WalletB, "int_2");
    source.Facts["int_2"] = SingleCard("int_2");

    (await service.Backfill("all", false, token)).FailureOrDefault()
      .Should().BeOfType<ResyncConfirmMismatchException>();
    store.Writes.Should().BeEmpty();
  }

  [Fact]
  public async Task A_token_older_than_30_minutes_is_rejected()
  {
    var (service, store, source, clock) = Make();
    store.Add(WalletA, "int_1");
    source.Facts["int_1"] = SingleCard("int_1");
    var token = (await service.Backfill("all", true, null)).Get().ConfirmToken;

    clock.Now = clock.Now.AddMinutes(31);

    (await service.Backfill("all", false, token)).FailureOrDefault()
      .Should().BeOfType<ResyncConfirmMismatchException>();
    store.Writes.Should().BeEmpty();
  }

  [Fact]
  public async Task A_resync_token_cannot_be_used_to_apply_a_backfill()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1");
    source.Facts["int_1"] = SingleCard("int_1");
    // an empty-plan resync token for the same scope / cursor / pageSize
    var resyncToken = ResyncToken.Issue(
      new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero),
      "all",
      "",
      100,
      PaymentSync.PlanHash([])
    );

    (await service.Backfill("all", false, resyncToken)).FailureOrDefault()
      .Should().BeOfType<ResyncConfirmMismatchException>();
    store.Writes.Should().BeEmpty();
  }

  [Fact]
  public async Task A_row_filled_by_a_webhook_between_dry_run_and_apply_is_skipped_not_overwritten()
  {
    var (service, store, source, _) = Make();
    var id = store.Add(WalletA, "int_1");
    source.Facts["int_1"] = SingleCard("int_1");
    var token = (await service.Backfill("all", true, null)).Get().ConfirmToken;

    store.BeforeWrite = pid => store.Rows[pid].Method = "pay_now";
    var r = (await service.Backfill("all", false, token)).Get();

    r.Applied.Should().Be(0);
    var skipped = r.Skipped.Should().ContainSingle().Subject;
    skipped.PaymentId.Should().Be(id);
    skipped.Reason.Should().Be("changed since plan");
    store.Writes.Should().BeEmpty();
    store.Rows[id].Method.Should().Be("pay_now");
  }

  [Fact]
  public async Task Paging_walks_wallets_with_a_cursor_and_the_user_scope_is_a_single_page()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_a");
    store.Add(WalletB, "int_b");
    source.Facts["int_a"] = SingleCard("int_a");
    source.Facts["int_b"] = SingleCard("int_b");

    var p1 = (await service.Backfill("all", true, null, pageSize: 1)).Get();
    p1.NextCursor.Should().NotBeNull();
    var p2 = (await service.Backfill("all", true, null, cursor: p1.NextCursor, pageSize: 1)).Get();
    p2.NextCursor.Should().BeNull();
    p1.Items.Concat(p2.Items).Select(x => x.IntentId).Should().BeEquivalentTo("int_a", "int_b");

    var user = (await service.Backfill("user-1", true, null)).Get();
    user.Items.Should().ContainSingle().Which.IntentId.Should().Be("int_a");
    (await service.Backfill("user-1", true, null, cursor: p1.NextCursor)).FailureOrDefault()
      .Should().BeOfType<InvalidResyncRequestException>();
    (await service.Backfill("nobody", true, null)).FailureOrDefault().Should().BeOfType<NotFoundException>();
    (await service.Backfill("all", true, null, pageSize: 0)).FailureOrDefault()
      .Should().BeOfType<InvalidResyncRequestException>();
  }

  [Fact]
  public async Task The_request_cancellation_token_reaches_the_reads()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "int_1");
    source.Facts["int_1"] = SingleCard("int_1");
    using var cts = new CancellationTokenSource();

    await service.Backfill("all", true, null, ct: cts.Token);

    store.LastListToken.Should().Be(cts.Token);
  }

  // ---- endpoint ----

  [Fact]
  public void Endpoint_is_admin_only_and_defaults_to_dry_run()
  {
    new BackfillPaymentMethodsReq().DryRun.Should().BeTrue();
    var action = typeof(AdminController).GetMethod(nameof(AdminController.BackfillPaymentMethods))!;
    action.GetCustomAttribute<AuthorizeAttribute>()!.Policy.Should().Be(AuthPolicies.OnlyAdmin);
    action.GetCustomAttribute<Microsoft.AspNetCore.Mvc.HttpPostAttribute>()!.Template
      .Should().Be("payments/methods/backfill");
  }

  [Fact]
  public async Task The_validator_requires_a_confirm_token_to_apply()
  {
    var v = new BackfillPaymentMethodsReqValidator();
    (await v.ValidateAsync(new BackfillPaymentMethodsReq { Scope = "all" })).IsValid.Should().BeTrue();
    (await v.ValidateAsync(new BackfillPaymentMethodsReq { Scope = "all", DryRun = false })).IsValid
      .Should().BeFalse();
    (await v.ValidateAsync(new BackfillPaymentMethodsReq { Scope = "all", DryRun = false, Confirm = "x" }))
      .IsValid.Should().BeTrue();
    (await v.ValidateAsync(new BackfillPaymentMethodsReq { Scope = "" })).IsValid.Should().BeFalse();
  }

  [Fact]
  public async Task The_csv_quotes_every_cell_and_guards_formulas()
  {
    var (service, store, source, _) = Make();
    store.Add(WalletA, "=int_1");
    source.Facts["=int_1"] = Fact("=int_1", true, Attempt("PAID", "card", "visa", "4242", "fp"));

    var res = (await service.Backfill("all", true, null)).Get().ToRes();
    var csv = res.ToCsv();

    csv.Split("\r\n")[0].Should().Be(string.Join(",", BackfillMethodMapper.CsvColumns.Select(c => $"\"{c}\"")));
    csv.Should().Contain("\"'=int_1\"").And.Contain("\"will-write\"").And.Contain("\"planned\"");
  }
}
