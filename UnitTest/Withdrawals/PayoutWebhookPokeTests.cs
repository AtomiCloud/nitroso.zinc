using System.Text.Json;
using App.Modules.Payments.Airwallex;
using App.StartUp.Options;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static UnitTest.Withdrawals.WithdrawalServiceGuardTests;

namespace UnitTest.Withdrawals;

// Payout webhooks are a "poke": the body is only mined for a hint of WHICH
// withdrawal to re-check, and money state is settled solely from the GET of
// the transfer (WithdrawalService.Reconcile). These tests drive the real
// AirwallexWebhookService + WithdrawalService over the guard-test fakes.
public class PayoutWebhookPokeTests
{
  private const string Key = "poke-test-key";
  private const string Ts = "1700000000000";

  private static readonly AirwallexHmacCalculator Calc = new(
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

  private sealed class CapturingLogger : ILogger<AirwallexWebhookService>
  {
    public readonly List<string> Lines = [];

    public IDisposable? BeginScope<TState>(TState state)
      where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
      LogLevel logLevel,
      EventId eventId,
      TState state,
      Exception? exception,
      Func<TState, Exception?, string> formatter
    ) => Lines.Add(formatter(state, exception) + (exception is null ? "" : " " + exception.GetType().Name));
  }

  private static Withdrawal Processing(string? transferId = "transfer-9", int reconcileAttempts = 0) =>
    WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout
      {
        ConfirmationNumber = transferId,
        Fee = 4m,
        Attempt = 1,
        ReconcileAttempts = reconcileAttempts,
      }
    );

  private static async Task<CSharp_Result.Result<CSharp_Result.Unit>> Send(
    WithdrawalService service,
    string name,
    string body,
    CapturingLogger? logger = null,
    string? signatureOverride = null,
    IServiceScopeFactory? scopes = null,
    TimeSpan? budget = null
  )
  {
    var web = new AirwallexWebhookService(
      null!,
      service,
      new AirwallexEventAdapter(),
      Calc,
      logger ?? new CapturingLogger(),
      scopes
    )
    {
      SweepBudget = budget ?? TimeSpan.FromSeconds(8),
    };
    var evt = AirwallexEventAdapter.ParseWebhookEvent(body)!;
    var signature = signatureOverride ?? Calc.Compute(Ts, body).SuccessOrDefault()!;
    return await web.ProcessEvent(evt, Ts, body, signature);
  }

  private static string Flat(Guid id, string name, string status, string requestId, string transferId = "transfer-9") =>
    JsonSerializer.Serialize(new
    {
      id = "evt-1",
      name,
      data = new { id = transferId, request_id = requestId, status, amount = 96.5, payee_name = "Jane Tan" },
    });

  private static string Nested(string name, string status, string requestId, string transferId = "transfer-9") =>
    JsonSerializer.Serialize(new
    {
      id = "evt-1",
      name,
      data = new { @object = new { id = transferId, request_id = requestId, status } },
    });

  private static readonly PayoutStatus Paid = new() { Outcome = PayoutOutcome.Settled, ConfirmationNumber = "transfer-9", GatewayStatus = "PAID" };
  private static readonly PayoutStatus Processing_ = new() { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = "transfer-9", GatewayStatus = "PROCESSING" };
  private static readonly PayoutStatus Failed = new() { Outcome = PayoutOutcome.Failed, ConfirmationNumber = "transfer-9", GatewayStatus = "FAILED" };

  // ---- both layouts resolve the withdrawal, settlement comes from the GET ----

  [Theory]
  [InlineData("flat")]
  [InlineData("nested")]
  public async Task Both_layouts_poke_the_withdrawal_and_settle_from_the_GET(string layout)
  {
    var w = Processing();
    var (service, repo, wallet, _, gateway) = Make(w);
    gateway.LookupResult = Paid;
    var id = w.Principal.Id;
    var body = layout == "flat"
      ? Flat(id, "payout.transfer.paid", "PAID", $"{id}-1")
      : Nested("payout.transfer.paid", "PAID", $"{id}-1");

    var result = await Send(service, "payout.transfer.paid", body);

    result.IsSuccess().Should().BeTrue();
    gateway.LastLookup.Should().NotBeNull("the GET is what decides");
    repo.LastOpenLimit.Should().BeNull("resolved by request id, not by the sweep");
    gateway.LookupCount.Should().Be(1, "request id and transfer id name the same withdrawal: one re-check");
    repo.StatusWrites.Should().ContainSingle(s => s.Status == WithdrawStatus.Completed);
    wallet.WithdrawCalls.Should().Be(2);
  }

  [Theory]
  [InlineData("payout.transfer.scheduled")]
  [InlineData("payout.transfer.processing")]
  [InlineData("payout.transfer.sent")]
  [InlineData("payout.transfer.paid")]
  [InlineData("payout.transfer.failed")]
  [InlineData("payout.transfer.cancelled")]
  [InlineData("transfer.paid")]
  public async Task Every_non_funding_transfer_event_is_a_poke(string name)
  {
    var w = Processing();
    var (service, repo0, _, _, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    var result = await Send(service, name, Flat(w.Principal.Id, name, "X", $"{w.Principal.Id}-1"));
    result.IsSuccess().Should().BeTrue();
    gateway.LastLookup.Should().NotBeNull();
    gateway.LookupCount.Should().Be(1);
    repo0.LastOpenLimit.Should().BeNull();
  }

  [Theory]
  [InlineData("payout.transfer.funding.funded")]
  [InlineData("payout.transfer.funding.failed")]
  [InlineData("transfer.funding.funded")]
  public async Task Funding_events_are_acknowledged_and_do_nothing(string name)
  {
    var w = Processing();
    var (service, repo, wallet, _, gateway) = Make(w);
    gateway.LookupResult = Paid;
    var result = await Send(service, name, Flat(w.Principal.Id, name, "FUNDED", $"{w.Principal.Id}-1"));
    result.IsSuccess().Should().BeTrue();
    gateway.LastLookup.Should().BeNull("funding events must not even trigger a lookup");
    repo.UpdateCalls.Should().Be(0);
    wallet.WithdrawCalls.Should().Be(0);
  }

  // ---- request id forms ----

  [Theory]
  [InlineData("{0}-1")]
  [InlineData("{0}-7")]
  [InlineData("{0}-L2-1")]
  [InlineData("{0}-L10-3")]
  public async Task Our_request_id_forms_resolve_the_withdrawal_id(string template)
  {
    var w = Processing();
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    var requestId = string.Format(template, w.Principal.Id);
    var result = await Send(service, "payout.transfer.sent", Flat(w.Principal.Id, "payout.transfer.sent", "SENT", requestId, transferId: "unrelated-transfer"));
    result.IsSuccess().Should().BeTrue();
    gateway.LastLookup.Should().NotBeNull();
    gateway.LookupCount.Should().Be(1);
    repo.LastOpenLimit.Should().BeNull("found by request id, not the sweep");
    gateway.LookupCount.Should().Be(1, "request id and transfer id name the same withdrawal: one re-check");
  }

  [Theory]
  [InlineData("{0}-1", true)]
  [InlineData("{0}-L2-1", true)]
  [InlineData("{0}-L2", false)]
  [InlineData("{0}", false)]
  [InlineData("{0}-x", false)]
  [InlineData("manual-payout-1", false)]
  [InlineData("", false)]
  public void ParseOurWithdrawalId_accepts_only_our_forms(string template, bool ours)
  {
    var id = Guid.NewGuid();
    var parsed = PayoutPokeBody.ParseOurWithdrawalId(string.Format(template, id));
    parsed.Should().Be(ours ? id : null);
  }

  [Fact]
  public async Task Foreign_request_id_with_unknown_transfer_is_ignored_without_any_lookup()
  {
    var w = Processing();
    var (service, repo, wallet, _, gateway) = Make(w);
    gateway.LookupResult = Paid;
    var result = await Send(service, "payout.transfer.paid", Flat(w.Principal.Id, "payout.transfer.paid", "PAID", "dashboard-made-1", transferId: "someone-elses"));
    result.IsSuccess().Should().BeTrue();
    gateway.LastLookup.Should().BeNull();
    repo.UpdateCalls.Should().Be(0);
    wallet.WithdrawCalls.Should().Be(0);
  }

  [Fact]
  public async Task Transfer_id_alone_finds_the_withdrawal_by_its_payout_transfer()
  {
    var w = Processing("transfer-9");
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Paid;
    var body = JsonSerializer.Serialize(new { id = "evt-2", name = "payout.transfer.paid", data = new { @object = new { id = "transfer-9" } } });
    var result = await Send(service, "payout.transfer.paid", body);
    result.IsSuccess().Should().BeTrue();
    gateway.LastLookup!.Value.ConfirmationNumber.Should().Be("transfer-9");
    repo.FindByTransferCalls.Should().Be(1);
    repo.LastOpenLimit.Should().BeNull("found by transfer id, not the sweep");
    gateway.LookupCount.Should().Be(1);
    repo.StatusWrites.Should().ContainSingle(s => s.Status == WithdrawStatus.Completed);
  }

  [Fact]
  public async Task Unknown_layout_with_no_ids_rechecks_all_open_payouts_capped_at_50()
  {
    var w = Processing();
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Paid;
    var body = JsonSerializer.Serialize(new { id = "evt-3", name = "payout.transfer.paid", payload = new { transfer = new { state = "PAID" } } });
    var result = await Send(service, "payout.transfer.paid", body);
    result.IsSuccess().Should().BeTrue();
    repo.LastOpenLimit.Should().Be(50);
    repo.StatusWrites.Should().ContainSingle(s => s.Status == WithdrawStatus.Completed);
  }

  // Legacy card refunds in flight were never swept (the list was PayNow-only),
  // so one whose create response was lost sat in Processing. The open-payout
  // sweep now lists them and re-checks each with openPayoutSweep, never counting.
  public class SweepRecorder : System.Reflection.DispatchProxy
  {
    public IReadOnlyList<Guid> Open { get; set; } = [];
    public List<(Guid Id, bool Count, bool Sweep)> Rechecks { get; } = [];
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a)
    {
      switch (m!.Name)
      {
        case nameof(IWithdrawalService.OpenPayoutIds):
          return Task.FromResult<CSharp_Result.Result<IReadOnlyList<Guid>>>(new CSharp_Result.Result<IReadOnlyList<Guid>>(Open.Take((int)a![0]!).ToList()));
        case nameof(IWithdrawalService.FindIdByTransferId):
          return Task.FromResult<CSharp_Result.Result<Guid?>>((Guid?)null);
        case nameof(IWithdrawalService.Reconcile):
          var id = (Guid)a![0]!;
          Rechecks.Add((id, (bool)a[1]!, (bool)a[2]!));
          return Task.FromResult<CSharp_Result.Result<WithdrawalPrincipal>>(WithdrawalWith(WithdrawStatus.Processing,
            new WithdrawalPayout { ConfirmationNumber = null, Fee = 4m, Attempt = 1 }).Principal with { Id = id });
        default:
          throw new InvalidOperationException("Unexpected service call: " + m.Name);
      }
    }
  }

  [Fact]
  public async Task Open_payout_sweep_rechecks_legacy_card_refunds_without_counting()
  {
    var service = System.Reflection.DispatchProxy.Create<IWithdrawalService, SweepRecorder>();
    var recorder = (SweepRecorder)(object)service;
    var card = Guid.NewGuid();
    var payNow = Guid.NewGuid();
    recorder.Open = [payNow, card];
    var web = new AirwallexWebhookService(null!, service, new AirwallexEventAdapter(), Calc, new CapturingLogger())
    {
      SweepBudget = TimeSpan.FromSeconds(8),
    };
    var body = JsonSerializer.Serialize(new { id = "evt-9", name = "payout.transfer.paid", payload = new { transfer = new { state = "PAID" } } });
    var evt = AirwallexEventAdapter.ParseWebhookEvent(body)!;

    var result = await web.ProcessEvent(evt, Ts, body, Calc.Compute(Ts, body).SuccessOrDefault()!);

    result.IsSuccess().Should().BeTrue();
    recorder.Rechecks.Should().Equal((payNow, false, true), (card, false, true));
  }

  [Fact]
  public async Task Event_id_is_never_mistaken_for_the_transfer_id()
  {
    // only the root "id" (the event id) is present: no transfer hint at all
    var w = Processing("evt-4");
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    var body = JsonSerializer.Serialize(new { id = "evt-4", name = "payout.transfer.processing", data = new { status = "PROCESSING" } });
    await Send(service, "payout.transfer.processing", body);
    repo.LastOpenLimit.Should().Be(50, "no usable id means reconcile-all, not a lookup by event id");
  }

  // ---- body is never trusted ----

  [Fact]
  public async Task Body_says_PAID_but_GET_says_PROCESSING_does_not_settle()
  {
    var w = Processing();
    var (service, repo, wallet, txn, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    var id = w.Principal.Id;
    var result = await Send(service, "payout.transfer.paid", Flat(id, "payout.transfer.paid", "PAID", $"{id}-1"));
    result.IsSuccess().Should().BeTrue();
    repo.StatusWrites.Should().BeEmpty();
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  [Fact]
  public async Task Body_says_FAILED_but_GET_says_PAID_settles()
  {
    var w = Processing();
    var (service, repo, wallet, _, gateway) = Make(w);
    gateway.LookupResult = Paid;
    var id = w.Principal.Id;
    var result = await Send(service, "payout.transfer.failed", Flat(id, "payout.transfer.failed", "FAILED", $"{id}-1"));
    result.IsSuccess().Should().BeTrue();
    repo.StatusWrites.Should().ContainSingle(s => s.Status == WithdrawStatus.Completed);
    wallet.WithdrawCalls.Should().Be(2);
  }

  [Fact]
  public async Task Body_says_PAID_but_GET_says_FAILED_parks_and_collects_nothing()
  {
    var w = Processing();
    var (service, repo, wallet, _, gateway) = Make(w);
    gateway.LookupResult = Failed;
    var id = w.Principal.Id;
    await Send(service, "payout.transfer.paid", Flat(id, "payout.transfer.paid", "PAID", $"{id}-1"));
    repo.StatusWrites.Should().ContainSingle(s => s.Status == WithdrawStatus.RequireManualIntervention);
    wallet.WithdrawCalls.Should().Be(0);
  }

  // ---- never parks, never counts ----

  [Theory]
  [InlineData(PayoutOutcome.InFlight)]
  [InlineData(PayoutOutcome.NotFound)]
  public async Task Poke_never_increments_reconcile_attempts_or_parks(PayoutOutcome outcome)
  {
    var w = Processing(transferId: null, reconcileAttempts: WithdrawalService.MaxReconcileAttempts - 1);
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus { Outcome = outcome, ConfirmationNumber = null };
    var id = w.Principal.Id;
    for (var i = 0; i < 12; i++)
    {
      var result = await Send(service, "payout.transfer.processing", Flat(id, "payout.transfer.processing", "PROCESSING", $"{id}-1"));
      result.IsSuccess().Should().BeTrue();
    }
    gateway.LookupCount.Should().Be(12, "every poke really looked at the gateway");
    repo.StatusWrites.Should().BeEmpty("a poke must never park");
    (repo.LastPayoutWritten?.ReconcileAttempts ?? WithdrawalService.MaxReconcileAttempts - 1)
      .Should().Be(WithdrawalService.MaxReconcileAttempts - 1);
  }

  [Fact]
  public async Task Gateway_GET_failure_is_2xx_and_changes_no_state()
  {
    var w = Processing();
    var (service, repo, wallet, _, gateway) = Make(w);
    gateway.LookupResult = null; // transport error
    var id = w.Principal.Id;
    var result = await Send(service, "payout.transfer.paid", Flat(id, "payout.transfer.paid", "PAID", $"{id}-1"));
    result.IsSuccess().Should().BeTrue();
    gateway.LastLookup.Should().NotBeNull();
    repo.UpdateCalls.Should().Be(0, "not even display bookkeeping is written when the GET failed");
    repo.StatusWrites.Should().BeEmpty();
    wallet.WithdrawCalls.Should().Be(0);
  }

  [Fact]
  public async Task Our_own_db_failure_is_not_acknowledged_so_the_gateway_redelivers()
  {
    var w = Processing();
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Paid;
    repo.UpdateFailure = new InvalidOperationException("db down");
    var id = w.Principal.Id;
    var result = await Send(service, "payout.transfer.paid", Flat(id, "payout.transfer.paid", "PAID", $"{id}-1"));
    result.IsFailure().Should().BeTrue();
    result.FailureOrDefault().Should().BeOfType<PayoutPokeInfraException>("never a domain problem the API mapper would turn into a 4xx");
  }

  [Theory]
  [InlineData(WithdrawStatus.Pending)]
  [InlineData(WithdrawStatus.Rejected)]
  [InlineData(WithdrawStatus.Cancel)]
  public async Task Withdrawal_in_a_non_reconcilable_state_is_acknowledged(WithdrawStatus status)
  {
    var w = WithdrawalWith(status, new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = 4m, Attempt = 1 });
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Paid;
    var id = w.Principal.Id;
    var result = await Send(service, "payout.transfer.paid", Flat(id, "payout.transfer.paid", "PAID", $"{id}-1"));
    result.IsSuccess().Should().BeTrue();
    repo.StatusWrites.Should().BeEmpty();
  }

  [Fact]
  public async Task Unknown_withdrawal_id_is_acknowledged()
  {
    var (service, _, _, _, gateway) = Make(null);
    gateway.LookupResult = Paid;
    var id = Guid.NewGuid();
    var result = await Send(service, "payout.transfer.paid", Flat(id, "payout.transfer.paid", "PAID", $"{id}-1"));
    result.IsSuccess().Should().BeTrue();
  }

  // ---- manual / sweep reconcile still counts ----

  [Fact]
  public async Task The_sweep_and_manual_refresh_still_count_inconclusive_lookups()
  {
    var w = Processing(transferId: null);
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null };
    (await service.Reconcile(w.Principal.Id)).IsSuccess().Should().BeTrue();
    repo.LastPayoutWritten!.ReconcileAttempts.Should().Be(1);
  }

  // ---- logging: keys only ----

  [Fact]
  public async Task Logs_event_name_event_id_and_key_paths_but_never_values()
  {
    var w = Processing();
    var (service, _, _, _, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    var logger = new CapturingLogger();
    var id = w.Principal.Id;
    var body = JsonSerializer.Serialize(new
    {
      id = "evt-secret-id-1",
      name = "payout.transfer.processing",
      data = new
      {
        @object = new
        {
          id = "transfer-9",
          request_id = $"{id}-1",
          status = "PROCESSING",
          amount = 123.45,
          payee_name = "Jane Tan",
          beneficiary = new { account_number = "9123 4567", mobile = "+6591234567", items = new[] { new { memo = "secret memo" } } },
        },
      },
    });

    await Send(service, "payout.transfer.processing", body, logger);

    var all = string.Join("\n", logger.Lines);
    all.Should().Contain("payout.transfer.processing").And.Contain("evt-secret-id-1");
    all.Should().Contain("data.object.request_id").And.Contain("data.object.id")
      .And.Contain("data.object.beneficiary.items[].memo");
    foreach (var value in new[] { "123.45", "Jane Tan", "9123 4567", "+6591234567", "secret memo" })
      all.Should().NotContain(value);
  }

  [Fact]
  public void Key_path_logging_is_bounded()
  {
    var big = JsonSerializer.Serialize(new { data = Enumerable.Range(0, 500).ToDictionary(i => $"k{i}", i => (object)i) });
    PayoutPokeBody.Parse(big).KeyPaths.Count.Should().BeLessThanOrEqualTo(100);
  }

  // ---- parser: depth + shapes ----

  [Fact]
  public void Parser_finds_ids_in_both_layouts_and_other_shallow_nesting_but_not_beyond_depth_3()
  {
    PayoutPokeBody.Parse("""{"id":"e","data":{"id":"t1","request_id":"r1"}}""")
      .Should().Match<PayoutPokeBody>(b => b.TransferIds[0] == "t1" && b.RequestIds[0] == "r1");
    PayoutPokeBody.Parse("""{"id":"e","data":{"object":{"id":"t2","request_id":"r2"}}}""")
      .Should().Match<PayoutPokeBody>(b => b.TransferIds[0] == "t2" && b.RequestIds[0] == "r2");
    // an object at depth 3 is still searched ...
    PayoutPokeBody.Parse("""{"a":{"b":{"c":{"request_id":"deep3"}}}}""").RequestIds.Should().Equal("deep3");
    // ... one level deeper is not
    PayoutPokeBody.Parse("""{"a":{"b":{"c":{"d":{"request_id":"deep4"}}}}}""").RequestIds.Should().BeEmpty();
    // documented data.object.id first, then shallowest; root id is the event id
    PayoutPokeBody.Parse("""{"id":"evt","data":{"object":{"id":"inner","beneficiary":{"id":"ben"}},"id":"outer"}}""")
      .TransferIds.Should().Equal("inner", "outer", "ben");
    PayoutPokeBody.Parse("""{"id":"evt"}""").TransferIds.Should().BeEmpty();
  }

  [Theory]
  [InlineData("")]
  [InlineData("not json")]
  [InlineData("[1,2]")]
  [InlineData("null")]
  public void Parser_never_throws_on_junk(string payload)
  {
    var body = PayoutPokeBody.Parse(payload);
    body.RequestIds.Should().BeEmpty();
    body.TransferIds.Should().BeEmpty();
    body.KeyPaths.Should().BeEmpty();
  }

  // ---- signature verification unchanged ----

  [Fact]
  public async Task Bad_signature_is_rejected_before_anything_is_looked_up()
  {
    var w = Processing();
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Paid;
    var id = w.Principal.Id;
    var result = await Send(service, "payout.transfer.paid", Flat(id, "payout.transfer.paid", "PAID", $"{id}-1"), signatureOverride: "deadbeef");
    result.IsFailure().Should().BeTrue();
    gateway.LastLookup.Should().BeNull();
    repo.UpdateCalls.Should().Be(0);
  }

  // ---- review hardening ----

  [Fact]
  public async Task Poke_for_a_card_refund_withdrawal_touches_neither_gateway_nor_any_row()
  {
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "refund-1", Fee = 4m, Attempt = 1 }
    );
    w = w with { Principal = w.Principal with { Record = w.Principal.Record with { Method = WithdrawalMethod.CardRefund } } };
    var (service, repo, wallet, txn, gateway) = Make(w);
    gateway.LookupResult = Paid;
    var id = w.Principal.Id;
    var result = await Send(service, "payout.transfer.paid", Flat(id, "payout.transfer.paid", "PAID", $"{id}-1"));
    result.IsSuccess().Should().BeTrue("acknowledged");
    gateway.LookupCount.Should().Be(0);
    repo.UpdateCalls.Should().Be(0);
    repo.StatusWrites.Should().BeEmpty();
    wallet.WithdrawCalls.Should().Be(0);
    txn.Records.Should().BeEmpty();
  }

  [Fact]
  public async Task Thrown_gateway_lookup_is_acknowledged_without_any_write()
  {
    var w = Processing();
    var (service, repo, _, _, gateway) = Make(w);
    gateway.ThrowOnLookup = new NullReferenceException("status was null");
    var id = w.Principal.Id;
    var result = await Send(service, "payout.transfer.paid", Flat(id, "payout.transfer.paid", "PAID", $"{id}-1"));
    result.IsSuccess().Should().BeTrue();
    gateway.LookupCount.Should().Be(1);
    repo.UpdateCalls.Should().Be(0);
    repo.StatusWrites.Should().BeEmpty();
  }

  [Fact]
  public async Task Gateway_failure_text_never_reaches_the_logs()
  {
    var w = Processing();
    var (service, _, _, _, gateway) = Make(w);
    gateway.ThrowOnLookup = new HttpRequestException("body: beneficiary Jane Tan +6591234567");
    var logger = new CapturingLogger();
    var id = w.Principal.Id;
    await Send(service, "payout.transfer.paid", Flat(id, "payout.transfer.paid", "PAID", $"{id}-1"), logger);
    string.Join("\n", logger.Lines).Should().NotContain("Jane Tan").And.NotContain("6591234567");
  }

  [Fact]
  public async Task Sweep_gives_every_open_payout_its_own_scope_and_stops_when_the_budget_is_spent()
  {
    var w = Processing();
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    repo.OpenIdsRepeat = 5;
    var scopes = new CountingScopeFactory(service);
    var body = JsonSerializer.Serialize(new { id = "evt-5", name = "payout.transfer.sent", data = new { state = "SENT" } });

    (await Send(service, "payout.transfer.sent", body, scopes: scopes)).IsSuccess().Should().BeTrue();
    scopes.Created.Should().Be(5, "one fresh scope (EF context) per withdrawal");
    gateway.LookupCount.Should().Be(5);

    // budget spent: the first lookup always runs, no further one starts
    gateway.ResetCounts();
    scopes.Created = 0;
    (await Send(service, "payout.transfer.sent", body, scopes: scopes, budget: TimeSpan.Zero)).IsSuccess().Should().BeTrue();
    gateway.LookupCount.Should().Be(1);
  }

  private sealed class CountingScopeFactory(IWithdrawalService service) : IServiceScopeFactory
  {
    public int Created { get; set; }

    public IServiceScope CreateScope()
    {
      Created++;
      return new Scope(service);
    }

    private sealed class Scope(IWithdrawalService service) : IServiceScope
    {
      public IServiceProvider ServiceProvider { get; } = new Provider(service);

      public void Dispose() { }
    }

    private sealed class Provider(IWithdrawalService service) : IServiceProvider
    {
      public object? GetService(Type t) => t == typeof(IWithdrawalService) ? service : null;
    }
  }

  [Fact]
  public async Task Sweep_failure_of_one_withdrawal_does_not_stop_the_rest_but_is_reported()
  {
    var w = Processing();
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Paid;
    repo.OpenIdsRepeat = 3;
    repo.UpdateFailure = new InvalidOperationException("db down");
    var body = JsonSerializer.Serialize(new { id = "evt-6", name = "payout.transfer.paid", data = new { state = "PAID" } });
    var result = await Send(service, "payout.transfer.paid", body);
    result.IsFailure().Should().BeTrue("a redelivery could fix our own DB failure");
    gateway.LookupCount.Should().Be(3, "every selected withdrawal is still attempted");
  }

  [Fact]
  public async Task Generic_search_request_id_that_is_not_ours_does_not_prove_a_foreign_transfer()
  {
    // no documented payout field carries a request_id; a stray one elsewhere
    var w = Processing();
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    var body = JsonSerializer.Serialize(new { id = "evt-7", name = "payout.transfer.sent", meta = new { request_id = "something-else" } });
    (await Send(service, "payout.transfer.sent", body)).IsSuccess().Should().BeTrue();
    repo.LastOpenLimit.Should().Be(50, "falls through to the sweep");
  }

  [Fact]
  public async Task Our_request_id_wins_over_a_foreign_looking_shallower_one_even_when_unconfirmed_locally()
  {
    var w = Processing(transferId: null); // transfer id not persisted yet
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    var id = w.Principal.Id;
    var body = JsonSerializer.Serialize(new
    {
      id = "evt-8",
      name = "payout.transfer.processing",
      request_id = "envelope-foreign",
      data = new { @object = new { id = "transfer-new", request_id = $"{id}-1" } },
    });
    (await Send(service, "payout.transfer.processing", body)).IsSuccess().Should().BeTrue();
    gateway.LookupCount.Should().Be(1);
    repo.LastOpenLimit.Should().BeNull();
  }

  [Fact]
  public async Task Deeper_transfer_id_matches_even_when_a_shallower_id_is_unrelated()
  {
    var w = Processing("transfer-9");
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    var body = JsonSerializer.Serialize(new
    {
      id = "evt-9",
      name = "payout.transfer.processing",
      data = new { id = "unrelated", transfer = new { id = "transfer-9" } },
    });
    (await Send(service, "payout.transfer.processing", body)).IsSuccess().Should().BeTrue();
    repo.LastOpenLimit.Should().BeNull();
    gateway.LookupCount.Should().Be(1);
  }

  // ---- signed shape drift must never be a 400 ----

  [Theory]
  [InlineData("""{"id":"e","name":"payout.transfer.paid","data":{"request_id":{"v":1},"amount":"96.50","object":[1,2]}}""")]
  [InlineData("""{"id":"e","name":"payout.transfer.funding.funded","data":{"object":[{"x":1}],"id":123}}""")]
  [InlineData("""{"id":"e","name":"transfer.paid","data":"weird"}""")]
  [InlineData("""{"id":7,"name":"payout.transfer.sent"}""")]
  public void Drifted_payout_shapes_still_parse_to_an_event(string body)
  {
    var evt = AirwallexEventAdapter.ParseWebhookEvent(body);
    evt.Should().NotBeNull();
    AirwallexEventAdapter.IsTransferEvent(evt!).Should().BeTrue();
  }

  [Theory]
  [InlineData("not json")]
  [InlineData("[1]")]
  [InlineData("")]
  public void Non_object_bodies_are_rejected(string body) =>
    AirwallexEventAdapter.ParseWebhookEvent(body).Should().BeNull();

  [Fact]
  public void Payment_events_still_use_the_typed_model()
  {
    var evt = AirwallexEventAdapter.ParseWebhookEvent("""{"id":"e","name":"payment_intent.succeeded","data":{"object":{"request_id":"22a4d164-ce43-47de-b54d-d64d4c648c8c","status":"SUCCEEDED","amount":5}}}""");
    evt!.Data.Payload.Status.Should().Be("SUCCEEDED");
    evt.Data.Payload.Amount.Should().Be(5);
  }

  // ---- lookup by transfer id: nothing else is touched ----

  [Fact]
  public async Task Funding_event_with_drifted_shape_is_acknowledged()
  {
    var (service, repo, _, _, gateway) = Make(Processing());
    var body = """{"id":"e","name":"payout.transfer.funding.funded","data":{"object":[{"x":1}],"request_id":{"v":1}}}""";
    (await Send(service, "payout.transfer.funding.funded", body)).IsSuccess().Should().BeTrue();
    gateway.LookupCount.Should().Be(0);
    repo.UpdateCalls.Should().Be(0);
  }

  // ---- second review round ----

  [Theory]
  [InlineData(WithdrawStatus.Completed)]
  [InlineData(WithdrawStatus.RequireManualIntervention)]
  public async Task Failed_GET_for_a_completed_or_parked_payout_is_not_acknowledged_so_it_is_redelivered(WithdrawStatus status)
  {
    var w = WithdrawalWith(status, new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = 4m, Attempt = 1 });
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = null; // transport error
    var id = w.Principal.Id;
    var result = await Send(service, "payout.transfer.failed", Flat(id, "payout.transfer.failed", "RETURNED", $"{id}-1"));
    result.IsFailure().Should().BeTrue("nothing else ever re-checks these states");
    repo.UpdateCalls.Should().Be(0);
  }

  [Fact]
  public async Task Paid_answer_without_a_transfer_id_is_never_settled()
  {
    var w = Processing(transferId: null);
    var (service, repo, wallet, _, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = null, GatewayStatus = "PAID" };
    var id = w.Principal.Id;
    var result = await Send(service, "payout.transfer.paid", Flat(id, "payout.transfer.paid", "PAID", $"{id}-1"));
    result.IsSuccess().Should().BeTrue();
    repo.StatusWrites.Should().BeEmpty();
    wallet.WithdrawCalls.Should().Be(0);
  }

  [Fact]
  public async Task A_stale_request_id_candidate_does_not_mask_the_real_one()
  {
    var w = Processing();
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    var stale = Guid.NewGuid();
    var body = JsonSerializer.Serialize(new
    {
      id = "evt-10",
      name = "payout.transfer.processing",
      meta = new { request_id = $"{stale}-1" },
      data = new { @object = new { request_id = $"{w.Principal.Id}-1" } },
    });
    // the documented field comes first, but make the stale one come first too
    var body2 = JsonSerializer.Serialize(new
    {
      id = "evt-10",
      name = "payout.transfer.processing",
      data = new { request_id = $"{stale}-1", @object = new { request_id = $"{w.Principal.Id}-1" } },
    });
    foreach (var b in new[] { body, body2 })
    {
      gateway.ResetCounts();
      (await Send(service, "payout.transfer.processing", b)).IsSuccess().Should().BeTrue();
      gateway.LookupCount.Should().Be(1);
    }
  }

  [Fact]
  public void Envelope_keys_are_case_insensitive_and_null_data_is_still_a_400()
  {
    AirwallexEventAdapter.ParseWebhookEvent("""{"Id":"e","Name":"payout.transfer.paid","data":"x"}""")
      .Should().Match<AirwallexEvent>(e => e.Name == "payout.transfer.paid" && e.Id == "e");
    AirwallexEventAdapter.ParseWebhookEvent("""{"id":"e","name":"payment_intent.succeeded","data":null}""").Should().BeNull();
  }

  // ---- third review round ----

  [Fact]
  public async Task Blank_transfer_id_from_the_gateway_never_overwrites_the_stored_one()
  {
    var w = Processing("transfer-9");
    var (service, repo, wallet, _, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = "  ", GatewayStatus = "PAID" };
    var id = w.Principal.Id;
    (await Send(service, "payout.transfer.paid", Flat(id, "payout.transfer.paid", "PAID", $"{id}-1"))).IsSuccess().Should().BeTrue();
    wallet.WithdrawCalls.Should().Be(0);
    repo.StatusWrites.Should().BeEmpty();
    repo.LastPayoutWritten?.ConfirmationNumber.Should().Be("transfer-9");
  }

  [Fact]
  public async Task Failed_GET_is_acknowledged_when_no_later_GET_could_transition_the_row()
  {
    var id = Guid.NewGuid();
    // receipt-backed manual completion
    var receipt = WithdrawalWith(WithdrawStatus.Completed, new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = 4m, Attempt = 1 });
    receipt = receipt with { Principal = receipt.Principal with { Complete = new WithdrawalComplete { CompletedAt = DateTime.UtcNow, CompleterId = "admin", Note = "n", Receipt = "r" } } };
    // already flagged for post-settlement finance review
    var flagged = WithdrawalWith(WithdrawStatus.RequireManualIntervention, new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = 4m, Attempt = 1, PostSettlementFailure = true });
    foreach (var w in new[] { receipt, flagged })
    {
      var (service, _, _, _, gateway) = Make(w);
      gateway.LookupResult = null;
      var wid = w.Principal.Id;
      (await Send(service, "payout.transfer.failed", Flat(wid, "payout.transfer.failed", "RETURNED", $"{wid}-1"))).IsSuccess().Should().BeTrue();
    }
    // a permanent identity mismatch is not retried either
    var open = WithdrawalWith(WithdrawStatus.Completed, new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = 4m, Attempt = 1 });
    var (s2, _, _, _, g2) = Make(open);
    g2.ThrowOnLookup = new Domain.Exceptions.PayoutIdentityMismatchException("Airwallex returned a transfer that does not match this payout attempt");
    var oid = open.Principal.Id;
    (await Send(s2, "payout.transfer.failed", Flat(oid, "payout.transfer.failed", "RETURNED", $"{oid}-1"))).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task Every_request_id_candidate_is_rechecked_so_an_early_one_cannot_mask_the_real_one()
  {
    // both candidates are "ours" in shape; the fake only knows one withdrawal,
    // the other is unknown (NotFound -> ignored) and must not stop the scan
    var w = Processing();
    var (service, _, _, _, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    var body = JsonSerializer.Serialize(new
    {
      id = "evt-11",
      name = "payout.transfer.processing",
      data = new { @object = new { request_id = $"{w.Principal.Id}-1" }, other = new { request_id = $"{Guid.NewGuid()}-3" } },
    });
    (await Send(service, "payout.transfer.processing", body)).IsSuccess().Should().BeTrue();
    gateway.LookupCount.Should().Be(1);
  }

  [Fact]
  public async Task Envelope_and_payout_keys_match_case_insensitively()
  {
    var w = Processing();
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    var body = "{\"Id\":\"e\",\"Name\":\"payout.transfer.sent\",\"Data\":{\"Object\":{\"Id\":\"transfer-9\",\"Request_Id\":\"" + w.Principal.Id + "-1\"}}}";
    (await Send(service, "payout.transfer.sent", body)).IsSuccess().Should().BeTrue();
    gateway.LookupCount.Should().Be(1);
    repo.LastOpenLimit.Should().BeNull("resolved by request id, not the sweep");
  }

  // ---- fourth review round ----

  [Theory]
  [InlineData(400, false)]
  [InlineData(404, false)]
  [InlineData(401, true)]
  [InlineData(429, true)]
  [InlineData(503, true)]
  public async Task Only_transient_gateway_failures_are_redelivered_for_completed_payouts(int status, bool redelivered)
  {
    var w = WithdrawalWith(WithdrawStatus.Completed, new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = 4m, Attempt = 1 });
    var (service, _, _, _, gateway) = Make(w);
    gateway.ThrowOnLookup = new HttpRequestException("x", null, (System.Net.HttpStatusCode)status);
    var id = w.Principal.Id;
    var result = await Send(service, "payout.transfer.failed", Flat(id, "payout.transfer.failed", "RETURNED", $"{id}-1"));
    result.IsFailure().Should().Be(redelivered);
  }

  [Fact]
  public async Task Transfer_id_hint_is_checked_even_when_a_request_id_candidate_names_another_withdrawal()
  {
    var w = Processing("transfer-9");
    var (service, repo, _, _, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    var body = JsonSerializer.Serialize(new
    {
      id = "evt-12",
      name = "payout.transfer.failed",
      data = new { id = "transfer-9", request_id = $"{Guid.NewGuid()}-1" },
    });
    (await Send(service, "payout.transfer.failed", body)).IsSuccess().Should().BeTrue();
    repo.FindByTransferCalls.Should().Be(1);
    gateway.LookupCount.Should().Be(1, "the withdrawal that owns the transfer was re-checked");
    repo.LastOpenLimit.Should().BeNull();
  }

  [Fact]
  public async Task Local_lookup_infrastructure_failure_for_a_completed_payout_is_redelivered()
  {
    var w = WithdrawalWith(WithdrawStatus.Completed, new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = 4m, Attempt = 1 });
    var (service, _, _, _, gateway) = Make(w);
    gateway.ThrowOnLookup = new IOException("token cache unavailable");
    var id = w.Principal.Id;
    (await Send(service, "payout.transfer.failed", Flat(id, "payout.transfer.failed", "RETURNED", $"{id}-1")))
      .IsFailure().Should().BeTrue();
  }

  [Fact]
  public async Task Stale_failure_exception_does_not_carry_the_gateway_failure_text()
  {
    var w = WithdrawalWith(WithdrawStatus.Rejected, new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = 4m, Attempt = 1 });
    var (service, _, _, _, _) = Make(w);
    var r = await service.FailPayout(w.Principal.Id, "SECRET beneficiary Jane Tan account 123", 1);
    r.IsFailure().Should().BeTrue();
    r.FailureOrDefault()!.Message.Should().NotContain("SECRET").And.NotContain("Jane Tan");
  }
}
