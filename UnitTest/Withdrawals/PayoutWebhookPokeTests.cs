using System.Text.Json;
using App.Modules.Payments.Airwallex;
using App.StartUp.Options;
using Domain.Withdrawal;
using FluentAssertions;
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
    string? signatureOverride = null
  )
  {
    var web = new AirwallexWebhookService(
      null!,
      service,
      new AirwallexEventAdapter(),
      Calc,
      logger ?? new CapturingLogger()
    );
    var evt = JsonSerializer.Deserialize<AirwallexEvent>(body)!;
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
    var (service, _, _, _, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    var result = await Send(service, name, Flat(w.Principal.Id, name, "X", $"{w.Principal.Id}-1"));
    result.IsSuccess().Should().BeTrue();
    gateway.LastLookup.Should().NotBeNull();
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
    var (service, _, _, _, gateway) = Make(w);
    gateway.LookupResult = Processing_;
    var requestId = string.Format(template, w.Principal.Id);
    var result = await Send(service, "payout.transfer.sent", Flat(w.Principal.Id, "payout.transfer.sent", "SENT", requestId, transferId: "unrelated-transfer"));
    result.IsSuccess().Should().BeTrue();
    gateway.LastLookup.Should().NotBeNull();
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
      .Should().Match<PayoutPokeBody>(b => b.TransferId == "t1" && b.RequestId == "r1");
    PayoutPokeBody.Parse("""{"id":"e","data":{"object":{"id":"t2","request_id":"r2"}}}""")
      .Should().Match<PayoutPokeBody>(b => b.TransferId == "t2" && b.RequestId == "r2");
    // an object at depth 3 is still searched ...
    PayoutPokeBody.Parse("""{"a":{"b":{"c":{"request_id":"deep3"}}}}""").RequestId.Should().Be("deep3");
    // ... one level deeper is not
    PayoutPokeBody.Parse("""{"a":{"b":{"c":{"d":{"request_id":"deep4"}}}}}""").RequestId.Should().BeNull();
    // shallowest wins; root id is the event id
    PayoutPokeBody.Parse("""{"id":"evt","data":{"object":{"id":"inner","beneficiary":{"id":"ben"}},"id":"outer"}}""")
      .TransferId.Should().Be("outer");
    PayoutPokeBody.Parse("""{"id":"evt"}""").TransferId.Should().BeNull();
  }

  [Theory]
  [InlineData("")]
  [InlineData("not json")]
  [InlineData("[1,2]")]
  [InlineData("null")]
  public void Parser_never_throws_on_junk(string payload)
  {
    var body = PayoutPokeBody.Parse(payload);
    body.RequestId.Should().BeNull();
    body.TransferId.Should().BeNull();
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
}
