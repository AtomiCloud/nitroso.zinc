using System.Reflection;
using System.Text;
using App.Modules.Payments.API.V1;
using App.Modules.Payments.Airwallex;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Wallet;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Withdrawals;
using static UnitTest.Withdrawals.WithdrawalServiceGuardTests;

namespace UnitTest.Payments;

// Finding #11: the webhook HMAC is verified over the RAW bytes before anything
// is parsed, signed events older than the window are refused, an exact replay
// of a handled event id is dropped, and a refund id is only first-bound when
// request / intent / amount / currency match our fragment.
public class WebhookIngressTests
{
  private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

  private static string Ts(DateTimeOffset t) => t.ToUnixTimeMilliseconds().ToString();

  private static readonly AirwallexHmacCalculator Calc = new(
    Options.Create(
      new PaymentOption
      {
        Airwallex = new AirwallexOption { WebhookKey = "ingress-key", ApiKey = "", BaseAddress = "", ClientId = "" },
      }
    )
  );

  private static string Sign(string ts, byte[] raw) => Calc.Compute(ts, raw).SuccessOrDefault()!;

  // ---- rig: the real controller over the real webhook service ----

  private sealed class Rig
  {
    public required PaymentController Controller;
    public required FakePayoutGateway Gateway;
    public required MemoryEventStore Store;
    public required AirwallexWebhookService Service;
    public Guid WithdrawalId;

    public async Task<IActionResult> Post(string ts, byte[] raw, string? signature = null)
    {
      var ctx = new DefaultHttpContext();
      ctx.Request.Method = "POST";
      ctx.Request.Headers["x-timestamp"] = ts;
      ctx.Request.Headers["x-signature"] = signature ?? Sign(ts, raw);
      ctx.Request.Body = new MemoryStream(raw);
      ctx.Request.ContentLength = raw.Length;
      Controller.ControllerContext = new ControllerContext { HttpContext = ctx };
      return await Controller.Webhook();
    }
  }

  private static Rig NewRig(Func<DateTimeOffset>? clock = null, MemoryEventStore? store = null)
  {
    var w = WithdrawalWith(
      WithdrawStatus.Processing,
      new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = 4m, Attempt = 1 }
    );
    var (service, _, _, _, gateway) = Make(w);
    gateway.LookupResult = new PayoutStatus
    {
      Outcome = PayoutOutcome.InFlight,
      ConfirmationNumber = "transfer-9",
      GatewayStatus = "PROCESSING",
    };
    store ??= new MemoryEventStore();
    var web = new AirwallexWebhookService(
      null!,
      service,
      new AirwallexEventAdapter(),
      Calc,
      NullLogger<AirwallexWebhookService>.Instance,
      eventStore: store
    )
    {
      UtcNow = clock ?? (() => Now),
    };
    return new Rig
    {
      Controller = new PaymentController(null!, null!, null!, null!, web, null!),
      Gateway = gateway,
      Store = store,
      Service = web,
      WithdrawalId = w.Principal.Id,
    };
  }

  // a transfer poke: the only observable effect is the gateway GET count
  private static byte[] Poke(Guid id, string eventId = "evt-poke-1") =>
    Encoding.UTF8.GetBytes(
      "{\"id\":\"" + eventId + "\",\"name\":\"payout.transfer.paid\",\"data\":{\"id\":\"transfer-9\",\"request_id\":\""
      + id + "-1\",\"status\":\"PAID\"}}"
    );

  private static void Ok(IActionResult r) => r.Should().BeOfType<NoContentResult>();

  private static void Status(IActionResult r, int code) =>
    r.Should().BeAssignableTo<StatusCodeResult>().Which.StatusCode.Should().Be(code);

  // ---------------------------------------------------------------- raw bytes

  [Fact]
  public async Task A_body_with_reordered_keys_spacing_escapes_and_number_formats_verifies_over_the_raw_bytes()
  {
    var rig = NewRig();
    // signed exactly as sent: keys reordered, odd whitespace, \u escapes, 1.0E2 / 9.50 number forms.
    // Re-serializing this JSON would change every one of those bytes.
    var raw = Encoding.UTF8.GetBytes(
      "{ \"data\" : { \"status\":\"\\u0050AID\",  \"amount\": 1.0E2, \"fee\": 9.50 ,\"request_id\":\"" + rig.WithdrawalId
      + "-1\", \"id\":\"transfer-9\" },\n\t\"name\":\"payout.transfer.paid\" , \"id\" : \"evt-raw-1\" }"
    );

    Ok(await rig.Post(Ts(Now), raw));

    rig.Gateway.LookupCount.Should().Be(1, "the verified body was parsed and handled");
  }

  [Fact]
  public async Task A_signature_over_a_reserialized_body_does_not_verify()
  {
    var rig = NewRig();
    var raw = Encoding.UTF8.GetBytes(
      "{ \"name\":\"payout.transfer.paid\", \"id\":\"evt-raw-2\", \"data\":{ \"id\":\"transfer-9\",\"request_id\":\"" + rig.WithdrawalId + "-1\" } }"
    );
    var compact = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(raw).Replace(" ", ""));

    Status(await rig.Post(Ts(Now), raw, Sign(Ts(Now), compact)), 403);

    rig.Gateway.LookupCount.Should().Be(0, "nothing is handled before the signature verifies");
    rig.Store.Claims.Should().BeEmpty("nothing is persisted before the signature verifies");
  }

  [Fact]
  public async Task A_tampered_body_or_timestamp_or_missing_headers_never_reach_the_handler()
  {
    var rig = NewRig();
    var raw = Poke(rig.WithdrawalId);
    var sig = Sign(Ts(Now), raw);
    var tampered = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(raw).Replace("PAID", "FAILED"));

    Status(await rig.Post(Ts(Now), tampered, sig), 403);
    Status(await rig.Post(Ts(Now.AddSeconds(1)), raw, sig), 403);
    Status(await rig.Post(Ts(Now), raw, ""), 403);
    rig.Gateway.LookupCount.Should().Be(0);
  }

  [Fact]
  public async Task A_body_that_is_not_json_after_a_valid_signature_is_a_400_and_is_not_recorded()
  {
    var rig = NewRig();
    var raw = Encoding.UTF8.GetBytes("not json");
    Status(await rig.Post(Ts(Now), raw), 400);
    var bad = new byte[] { 0xFF, 0xFE, 0x7B, 0x7D };
    Status(await rig.Post(Ts(Now), bad), 400);
    rig.Store.Claims.Should().BeEmpty();
  }

  // ---------------------------------------------------------------- timestamp window

  [Fact]
  public async Task A_correctly_signed_but_old_event_is_refused_and_a_recent_one_is_accepted()
  {
    var rig = NewRig();
    var raw = Poke(rig.WithdrawalId);

    Status(await rig.Post(Ts(Now - TimeSpan.FromDays(8)), raw), 403);
    rig.Gateway.LookupCount.Should().Be(0, "a captured week-old body + signature must not replay");

    Ok(await rig.Post(Ts(Now - TimeSpan.FromDays(3)), raw));
    rig.Gateway.LookupCount.Should().Be(1, "a retry inside the provider's ~3 day horizon is still accepted");
  }

  [Theory]
  [InlineData("0")]
  [InlineData("not-a-number")]
  [InlineData("")]
  [InlineData("-5")]
  [InlineData("99999999999999999999")]
  public async Task A_signed_event_with_an_unusable_timestamp_is_refused(string ts)
  {
    var rig = NewRig();
    var raw = Poke(rig.WithdrawalId);
    Status(await rig.Post(ts, raw), 403);
    rig.Gateway.LookupCount.Should().Be(0);
  }

  [Fact]
  public async Task A_timestamp_far_in_the_future_is_refused_but_small_clock_skew_is_tolerated()
  {
    var rig = NewRig();
    var raw = Poke(rig.WithdrawalId);
    Status(await rig.Post(Ts(Now.AddHours(2)), raw), 403);
    Ok(await rig.Post(Ts(Now.AddMinutes(2)), raw));
    rig.Gateway.LookupCount.Should().Be(1);
  }

  // ---------------------------------------------------------------- replay fence

  [Fact]
  public async Task An_exact_replay_of_a_handled_event_id_is_dropped_idempotently()
  {
    var rig = NewRig();
    var raw = Poke(rig.WithdrawalId);

    Ok(await rig.Post(Ts(Now), raw));
    Ok(await rig.Post(Ts(Now), raw)); // exact replay
    rig.Gateway.LookupCount.Should().Be(1, "the replay must not trigger another gateway lookup");

    // the same event id redelivered later with a fresh timestamp/signature is the same event
    Ok(await rig.Post(Ts(Now.AddMinutes(1)), raw));
    rig.Gateway.LookupCount.Should().Be(1);

    // a DIFFERENT event id is handled
    Ok(await rig.Post(Ts(Now), Poke(rig.WithdrawalId, "evt-poke-2")));
    rig.Gateway.LookupCount.Should().Be(2);
  }

  [Fact]
  public async Task An_event_without_an_id_is_fenced_by_a_hash_of_its_timestamp_and_bytes()
  {
    var rig = NewRig();
    var raw = Encoding.UTF8.GetBytes(
      "{\"name\":\"payout.transfer.paid\",\"data\":{\"id\":\"transfer-9\",\"request_id\":\"" + rig.WithdrawalId + "-1\"}}"
    );
    Ok(await rig.Post(Ts(Now), raw));
    Ok(await rig.Post(Ts(Now), raw));
    rig.Gateway.LookupCount.Should().Be(1);
    rig.Store.Claims.Single().Should().StartWith("sha256:");
  }

  [Fact]
  public async Task A_failed_handling_is_not_marked_processed_so_the_redelivery_runs_again()
  {
    var flaky = DispatchProxy.Create<IWithdrawalService, FlakyReconcileProxy>();
    var proxy = (FlakyReconcileProxy)(object)flaky;
    var store = new MemoryEventStore();
    var web = new AirwallexWebhookService(null!, flaky, new AirwallexEventAdapter(), Calc,
      NullLogger<AirwallexWebhookService>.Instance, eventStore: store) { UtcNow = () => Now };
    var raw = Poke(Guid.NewGuid());
    var ts = Ts(Now);

    proxy.FailNext = true;
    var first = await web.ProcessRawWebhook(ts, raw, Sign(ts, raw));
    first.IsFailure().Should().BeTrue("our own infra failure must surface so the gateway redelivers");
    proxy.Calls.Should().Be(1);

    (await web.ProcessRawWebhook(ts, raw, Sign(ts, raw))).IsSuccess().Should().BeTrue();
    proxy.Calls.Should().Be(2, "the failed attempt did not consume the event id");
    (await web.ProcessRawWebhook(ts, raw, Sign(ts, raw))).IsSuccess().Should().BeTrue();
    proxy.Calls.Should().Be(2, "but once it succeeded the id is spent");
  }

  public class FlakyReconcileProxy : DispatchProxy
  {
    public bool FailNext;
    public int Calls;

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
      switch (targetMethod!.Name)
      {
        case nameof(IWithdrawalService.FindIdByTransferId):
          return Task.FromResult<Result<Guid?>>((Guid?)null);
        case nameof(IWithdrawalService.Reconcile):
          Calls++;
          if (FailNext)
          {
            FailNext = false;
            return Task.FromResult<Result<WithdrawalPrincipal>>(new InvalidOperationException("db down"));
          }
          return Task.FromResult<Result<WithdrawalPrincipal>>(
            WithdrawalWith(WithdrawStatus.Processing, new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = 4m, Attempt = 1 }).Principal);
        default:
          throw new InvalidOperationException("Unexpected call " + targetMethod.Name);
      }
    }
  }

  [Fact]
  public async Task A_delivery_that_arrives_while_the_same_event_is_in_flight_is_told_to_retry()
  {
    var store = new MemoryEventStore { ForceInProgress = true };
    var rig = NewRig(store: store);
    var raw = Poke(rig.WithdrawalId);
    var ts = Ts(Now);

    var r = await rig.Service.ProcessRawWebhook(ts, raw, Sign(ts, raw));

    r.IsFailure().Should().BeTrue("a 5xx makes the gateway retry once the other delivery finished");
    rig.Gateway.LookupCount.Should().Be(0);
  }

  internal sealed class MemoryEventStore : IWebhookEventStore
  {
    private readonly Dictionary<string, string> state = new();
    public bool ForceInProgress;
    public List<string> Claims { get; } = [];

    public Task<WebhookClaim> Claim(string eventId, string name)
    {
      if (ForceInProgress) return Task.FromResult(WebhookClaim.InProgress);
      if (!state.TryGetValue(eventId, out var s))
      {
        state[eventId] = "processing";
        Claims.Add(eventId);
        return Task.FromResult(WebhookClaim.Fresh);
      }
      if (s == "failed") { state[eventId] = "processing"; return Task.FromResult(WebhookClaim.Fresh); }
      return Task.FromResult(s == "processed" ? WebhookClaim.Duplicate : WebhookClaim.InProgress);
    }

    public Task Complete(string eventId) { state[eventId] = "processed"; return Task.CompletedTask; }
    public Task Fail(string eventId) { state[eventId] = "failed"; return Task.CompletedTask; }
  }

  // ---------------------------------------------------------------- refund evidence at first binding

  private static readonly Guid Wid = Guid.NewGuid();
  private static readonly string LegacyRequest = $"{Wid}-1-0";
  private const string Intent = "int_fund_1";

  private static WithdrawalRefundFragment Fragment(string? boundRefundId = null, string requestId = "", decimal amount = 12.34m) =>
    new()
    {
      Id = Guid.NewGuid(),
      WithdrawalId = Wid,
      PaymentId = PaymentRowId,
      PaymentIntentId = Intent,
      AirwallexRefundId = boundRefundId,
      RequestId = requestId == "" ? LegacyRequest : requestId,
      Amount = amount,
      Status = RefundFragmentStatus.Created,
      CreatedAt = Now.UtcDateTime,
      SettledAt = null,
    };

  private static readonly Guid PaymentRowId = Guid.NewGuid();

  private static string RefundEvent(string requestId, string? intent = Intent, decimal? amount = 12.34m, string? currency = "SGD", string name = "refund.settled", string status = "SETTLED", string id = "rf_1") =>
    "{\"id\":\"evt-r-" + Guid.NewGuid().ToString("N") + "\",\"name\":\"" + name + "\",\"data\":{\"object\":{\"id\":\"" + id + "\",\"request_id\":\"" + requestId + "\""
    + (intent == null ? "" : ",\"payment_intent_id\":\"" + intent + "\"")
    + (amount == null ? "" : ",\"amount\":" + amount.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))
    + (currency == null ? "" : ",\"currency\":\"" + currency + "\"")
    + ",\"status\":\"" + status + "\"}}}";

  private sealed class Evidence
  {
    public required AirwallexWebhookService Web;
    public required SpyWithdrawalProxy Spy;
    public required RefundGatewayStub Gateway;
    public required FakeFundingLosses Losses;
  }

  private static Evidence NewEvidence(WithdrawalRefundFragment? fragment, RefundStatus? lookup = null, bool lookupFails = false,
    HashSet<string>? ourIntents = null)
  {
    var spy = DispatchProxy.Create<IWithdrawalService, SpyWithdrawalProxy>();
    var gw = new RefundGatewayStub { Lookup = lookup, Fails = lookupFails };
    var losses = new FakeFundingLosses { OurIntents = ourIntents };
    var web = new AirwallexWebhookService(
      new PaymentLookup(),
      spy,
      new AirwallexEventAdapter(),
      Calc,
      NullLogger<AirwallexWebhookService>.Instance,
      refundRepo: new FragmentRepo(fragment),
      refundGateway: gw,
      fundingLoss: losses
    );
    return new Evidence { Web = web, Spy = (SpyWithdrawalProxy)(object)spy, Gateway = gw, Losses = losses };
  }

  private static Task<Result<Unit>> Deliver(Evidence e, string json) =>
    e.Web.ProcessEvent(AirwallexEventAdapter.ParseWebhookEvent(json)!, "1", json, Sign("1", Encoding.UTF8.GetBytes(json)));

  [Fact]
  public async Task A_refund_event_matching_request_intent_amount_and_currency_binds_without_a_gateway_lookup()
  {
    var e = NewEvidence(Fragment());
    (await Deliver(e, RefundEvent(LegacyRequest))).IsSuccess().Should().BeTrue();
    e.Spy.Calls.Should().ContainSingle(c => c == "SettleRefundFragment");
    e.Gateway.Lookups.Should().Be(0, "a complete event needs no GET");
  }

  [Theory]
  [InlineData("other_intent", 12.34, "SGD")]
  [InlineData(Intent, 99.99, "SGD")]
  [InlineData(Intent, 12.33, "SGD")]
  [InlineData(Intent, 12.34, "USD")]
  public async Task A_refund_event_with_the_wrong_intent_amount_or_currency_is_never_bound(string intent, double amount, string currency)
  {
    var e = NewEvidence(Fragment());
    var r = await Deliver(e, RefundEvent(LegacyRequest, intent, (decimal)amount, currency));
    r.IsSuccess().Should().BeTrue("acknowledged: a redelivery cannot fix it");
    e.Spy.Calls.Should().BeEmpty("nothing is settled or bound from a mismatching refund");
    e.Losses.Recorded.Should().ContainSingle("a real refund that contradicts our fragment is a funding loss to review (#3b)")
      .Which.PaymentIntentId.Should().Be(intent);
  }

  [Fact]
  public async Task A_failed_event_for_a_mismatching_refund_is_not_applied_either()
  {
    var e = NewEvidence(Fragment());
    await Deliver(e, RefundEvent(LegacyRequest, amount: 1m, name: "refund.failed", status: "FAILED"));
    e.Spy.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task An_event_lacking_fields_is_checked_with_a_GET_and_binds_when_the_gateway_agrees()
  {
    var e = NewEvidence(Fragment(), Good());
    (await Deliver(e, RefundEvent(LegacyRequest, intent: null, amount: null, currency: null))).IsSuccess().Should().BeTrue();
    e.Gateway.Lookups.Should().Be(1);
    e.Spy.Calls.Should().ContainSingle(c => c == "SettleRefundFragment");
  }

  [Fact]
  public async Task An_event_lacking_fields_is_not_bound_when_the_gateway_names_another_amount_or_intent()
  {
    foreach (var bad in new[] { Good() with { Amount = 50m }, Good() with { PaymentIntentId = "int_other" }, Good() with { Currency = "USD" }, Good() with { RequestId = "someone-elses-request" } })
    {
      var e = NewEvidence(Fragment(), bad);
      (await Deliver(e, RefundEvent(LegacyRequest, intent: null, amount: null, currency: null))).IsSuccess().Should().BeTrue();
      e.Spy.Calls.Should().BeEmpty();
      e.Losses.Recorded.Should().ContainSingle().Which.PaymentIntentId.Should().Be(bad.PaymentIntentId, "the gateway's own intent is frozen");
    }
  }

  [Fact]
  public async Task An_event_for_a_refund_the_gateway_does_not_know_is_not_bound()
  {
    var e = NewEvidence(Fragment(), new RefundStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null, AcquirerReferenceNumber = null });
    (await Deliver(e, RefundEvent(LegacyRequest, amount: null))).IsSuccess().Should().BeTrue();
    e.Spy.Calls.Should().BeEmpty();
    e.Losses.Recorded.Should().BeEmpty("the gateway says no such refund: no money moved");
  }

  [Fact]
  public async Task A_failing_evidence_lookup_fails_the_delivery_so_the_gateway_retries_and_binds_nothing()
  {
    var e = NewEvidence(Fragment(), lookupFails: true);
    var r = await Deliver(e, RefundEvent(LegacyRequest, amount: null));
    r.IsFailure().Should().BeTrue();
    e.Spy.Calls.Should().BeEmpty();
    e.Losses.Recorded.Should().BeEmpty();
  }

  [Fact]
  public async Task A_refund_id_is_not_rebound_once_the_fragment_holds_a_different_one()
  {
    var e = NewEvidence(Fragment(boundRefundId: "rf_original"));
    (await Deliver(e, RefundEvent(LegacyRequest, id: "rf_attacker"))).IsSuccess().Should().BeTrue();
    e.Spy.Calls.Should().BeEmpty();
    e.Losses.Recorded.Should().ContainSingle(o => o.GatewayObjectId == "rf_attacker");
  }

  [Fact]
  public async Task An_event_for_the_already_bound_refund_flows_through_without_a_lookup()
  {
    var e = NewEvidence(Fragment(boundRefundId: "rf_1"));
    (await Deliver(e, RefundEvent(LegacyRequest, intent: null, amount: null, currency: null))).IsSuccess().Should().BeTrue();
    e.Spy.Calls.Should().ContainSingle(c => c == "SettleRefundFragment");
    e.Gateway.Lookups.Should().Be(0);
  }

  [Fact]
  public async Task The_same_check_guards_the_canonical_leg_key_form()
  {
    var legKey = $"{Wid}-L1-1";
    var e = NewEvidence(Fragment(requestId: legKey));
    // legService is null in this rig: reaching the leg handler would fail the result
    var r = await Deliver(e, RefundEvent(legKey, amount: 77m));
    r.IsSuccess().Should().BeTrue("a mismatching leg refund is acknowledged before any handler");
    e.Losses.Recorded.Should().ContainSingle();
  }

  [Fact]
  public async Task A_refund_we_did_not_mint_is_recorded_as_a_funding_loss_and_never_bound()
  {
    // review #3b: a refund made outside zinc (dashboard, support) is a loss of the deposit's funding:
    // it is recorded (freezing the wallet) and never bound to or settled on a withdrawal
    var e = NewEvidence(null);
    (await Deliver(e, RefundEvent("hand-made-in-dashboard"))).IsSuccess().Should().BeTrue();
    e.Spy.Calls.Should().BeEmpty();
    e.Losses.Recorded.Should().ContainSingle(o => o.Kind == FundingLossKind.Refund && o.GatewayObjectId == "rf_1" && o.PaymentIntentId == Intent);
  }

  [Theory]
  [InlineData("leg")]
  [InlineData("legacy")]
  public async Task A_refund_whose_request_id_only_looks_like_ours_is_a_funding_loss_not_routed_to_a_withdrawal(string form)
  {
    // review #3b: ownership is the committed fragment, never the shape of the request id
    var requestId = form == "leg" ? $"{Guid.NewGuid()}-L1-1" : $"{Guid.NewGuid()}-1-0";
    var e = NewEvidence(null);
    // legService is null in this rig: reaching the leg handler would fail the result
    (await Deliver(e, RefundEvent(requestId))).IsSuccess().Should().BeTrue();
    e.Spy.Calls.Should().BeEmpty();
    e.Losses.Recorded.Should().ContainSingle(o => o.GatewayObjectId == "rf_1" && o.PaymentIntentId == Intent);
  }

  [Fact]
  public async Task A_sparse_unowned_refund_is_recorded_with_the_gateways_intent_and_amount()
  {
    // e.g. a hand-made refund later reconciled under a synthetic request id: the loss row must carry the
    // gateway's amount and intent so the reconciled-fragment exemption can match it
    var e = NewEvidence(null, Good());
    (await Deliver(e, RefundEvent("original-gateway-request", intent: null, amount: null, currency: null))).IsSuccess().Should().BeTrue();
    e.Gateway.Lookups.Should().Be(1);
    e.Spy.Calls.Should().BeEmpty();
    e.Losses.Recorded.Should().ContainSingle(o => o.GatewayObjectId == "rf_1" && o.PaymentIntentId == Intent && o.Amount == 12.34m && o.Currency == "SGD");
  }

  [Fact]
  public async Task An_unowned_refund_event_naming_its_intent_and_amount_is_recorded_without_a_GET_even_without_currency()
  {
    // review R5: a signed event that names intent + amount is recorded as it is; a lagging / 404 GET must never drop it
    var e = NewEvidence(null, new RefundStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null, AcquirerReferenceNumber = null });
    (await Deliver(e, RefundEvent("dashboard-refund", intent: Intent, amount: 12.34m, currency: null))).IsSuccess().Should().BeTrue();
    e.Gateway.Lookups.Should().Be(0);
    e.Spy.Calls.Should().BeEmpty();
    e.Losses.Recorded.Should().ContainSingle(o => o.GatewayObjectId == "rf_1" && o.PaymentIntentId == Intent && o.Amount == 12.34m);
  }

  [Fact]
  public async Task A_mismatching_sparse_refund_whose_gateway_record_lacks_the_amount_is_retried_after_one_GET()
  {
    // review R5: the evidence check already read the refund; recording the loss must not read it a second time
    var partial = Good() with { PaymentIntentId = "int_other", Amount = null };
    var e = NewEvidence(Fragment(), partial);
    (await Deliver(e, RefundEvent(LegacyRequest, intent: null, amount: null, currency: null))).IsFailure().Should().BeTrue("never recorded blind or at zero");
    e.Gateway.Lookups.Should().Be(1);
    e.Spy.Calls.Should().BeEmpty();
    e.Losses.Recorded.Should().BeEmpty();
  }

  private static RefundStatus Good() =>
    new()
    {
      Outcome = PayoutOutcome.Settled,
      ConfirmationNumber = "rf_1",
      AcquirerReferenceNumber = null,
      GatewayStatus = "SETTLED",
      RequestId = LegacyRequest,
      PaymentIntentId = Intent,
      Amount = 12.34m,
      Currency = "SGD",
    };

  // ---- fakes ----

  public class SpyWithdrawalProxy : DispatchProxy
  {
    public List<string> Calls { get; } = [];

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
      Calls.Add(targetMethod!.Name);
      return targetMethod.Name switch
      {
        nameof(IWithdrawalService.SettleRefundFragment) or nameof(IWithdrawalService.FailRefundFragment) =>
          Task.FromResult<Result<WithdrawalPrincipal>>(new StalePayoutEventException("spy")),
        nameof(IWithdrawalService.RecordRefundProgress) => Task.FromResult<Result<Unit>>(new Unit()),
        _ => throw new InvalidOperationException("Unexpected call " + targetMethod.Name),
      };
    }
  }

  private sealed class RefundGatewayStub : IRefundGateway
  {
    public RefundStatus? Lookup;
    public bool Fails;
    public int Lookups;

    public Task<Result<RefundStatus>> GetRefundStatus(string refundId)
    {
      Lookups++;
      if (Fails || Lookup == null)
        return Task.FromResult<Result<RefundStatus>>(new HttpRequestException("gateway down"));
      return Task.FromResult<Result<RefundStatus>>(Lookup);
    }

    public Task<Result<RefundConfirmation>> CreateRefund(RefundRequest request) => throw new NotSupportedException();
    public Task<Result<List<GatewayRefund>>> ListRefunds(DateTime fromUtc, DateTime toUtc) => throw new NotSupportedException();
    public Task<Result<List<GatewayRefund>>> ListRefundsByPaymentIntent(string paymentIntentId) => throw new NotSupportedException();
  }

  private sealed class FragmentRepo(WithdrawalRefundFragment? fragment) : IWithdrawalRefundRepository
  {
    public Task<Result<WithdrawalRefundFragment?>> GetByRequestId(string requestId) =>
      Task.FromResult<Result<WithdrawalRefundFragment?>>(
        fragment != null && fragment.RequestId == requestId ? fragment : null
      );

    public Task<Result<List<FundingPayment>>> ListFundingPayments(Guid walletId, DateTime since) => throw new NotSupportedException();
    public Task<Result<List<WithdrawalRefundFragment>>> ListActiveRefundsByPayment(IEnumerable<Guid> paymentIds) => throw new NotSupportedException();
    public Task<Result<List<WithdrawalRefundFragment>>> ListByWithdrawal(Guid withdrawalId) => throw new NotSupportedException();
    public Task<Result<List<WithdrawalRefundFragment>>> CreateMany(IEnumerable<WithdrawalRefundFragment> fragments) => throw new NotSupportedException();
    public Task<Result<List<WithdrawalRefundFragment>>> ListSettledMissingArn(DateTime createdOnOrAfter, IEnumerable<Guid> excludeIds, int max) => throw new NotSupportedException();
    // a refund id already on a fragment (pay by hand attaches the refund of a hand-paid card leg this way)
    public Task<Result<List<WithdrawalRefundFragment>>> ListByAirwallexRefundIds(IEnumerable<string> refundIds) =>
      Task.FromResult<Result<List<WithdrawalRefundFragment>>>(
        new List<WithdrawalRefundFragment>(fragment?.AirwallexRefundId is { } id && refundIds.Contains(id) ? [fragment] : []));
    public Task<Result<List<PaymentIntentOwner>>> ListPaymentIntentOwners(IEnumerable<string> paymentIntentIds) => throw new NotSupportedException();
    public Task<Result<List<WithdrawalCandidate>>> ListCandidatesByWallets(IEnumerable<Guid> walletIds) => throw new NotSupportedException();
    public Task<Result<int>> CountUnbackfillableArn(DateTime createdBefore) => throw new NotSupportedException();
    public Task<Result<WithdrawalRefundFragment?>> RecordCreateError(Guid id, string error) => throw new NotSupportedException();
    public Task<Result<WithdrawalRefundFragment?>> RecordGatewayProgress(Guid id, string gatewayStatus, DateTime checkedAt, string? acquirerReferenceNumber) => throw new NotSupportedException();
    public Task<Result<WithdrawalRefundFragment?>> Update(Guid id, RefundFragmentStatus? status, string? airwallexRefundId, DateTime? settledAt, string? acquirerReferenceNumber) => throw new NotSupportedException();
  }

  private sealed class PaymentLookup : IPaymentService
  {
    public Task<Result<Payment?>> GetById(Guid id) =>
      Task.FromResult<Result<Payment?>>(
        new Payment
        {
          Transaction = null,
          Principal = new PaymentPrincipal
          {
            Reference = new PaymentReference { Id = id, ExternalReference = Intent, Gateway = "Airwallex" },
            Record = new PaymentRecord
            {
              Amount = 40m,
              CapturedAmount = 40m,
              Currency = "SGD",
              LastUpdated = DateTime.UtcNow,
              Status = "SUCCEEDED",
              AdditionalData = System.Text.Json.JsonDocument.Parse("{}"),
            },
            CreatedAt = DateTime.UtcNow,
            Statuses = [],
          },
          Wallet = new WalletPrincipal
          {
            Id = Guid.NewGuid(),
            UserId = "u",
            Record = new WalletRecord { Usable = 0, WithdrawReserve = 0, BookingReserve = 0 },
          },
        }
      );

    public Task<Result<IEnumerable<PaymentPrincipal>>> Search(PaymentSearch search) => throw new NotSupportedException();
    public Task<Result<IEnumerable<CapturedPayment>>> ListCaptured(CapturedPaymentsQuery query) => throw new NotSupportedException();
    public Task<Result<Payment?>> GetByRef(string id) => throw new NotSupportedException();
    public Task<Result<(PaymentPrincipal, PaymentSecret)>> Create(Guid walletId, decimal amount, string currency, Guid id) => throw new NotSupportedException();
    public Task<Result<Payment?>> UpdateById(Guid id, PaymentRecord record) => throw new NotSupportedException();
    public Task<Result<Payment?>> UpdateByRef(string reference, PaymentRecord record) => throw new NotSupportedException();
    public Task<Result<Payment>> CompleteById(Guid id, PaymentRecord record) => throw new NotSupportedException();
    public Task<Result<Payment>> CompleteByRef(string reference, PaymentRecord record) => throw new NotSupportedException();
    public Task<Result<Unit?>> DeleteById(Guid id) => throw new NotSupportedException();
    public Task<Result<Unit?>> DeleteByRef(string reference) => throw new NotSupportedException();
  }

  // ---- staging and production share ONE Airwallex account: each receives the other's events. An event whose
  // intent / refund / transfer is not ours is acknowledged (2xx, debug log), so Airwallex stops retrying it.

  [Fact]
  public async Task A_refund_on_an_intent_that_is_not_ours_is_acknowledged_and_records_nothing()
  {
    var e = NewEvidence(null, ourIntents: ["int_ours"]);
    (await Deliver(e, RefundEvent("other-side-request", intent: "int_theirs"))).IsSuccess().Should().BeTrue();
    e.Losses.Recorded.Should().BeEmpty("the other environment's deposit: no loss of ours");
    e.Spy.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task A_refund_on_our_intent_without_a_fragment_is_still_a_funding_loss()
  {
    var e = NewEvidence(null, ourIntents: [Intent]);
    (await Deliver(e, RefundEvent("dashboard-refund", intent: Intent))).IsSuccess().Should().BeTrue();
    e.Losses.Recorded.Should().ContainSingle().Which.PaymentIntentId.Should().Be(Intent);
  }

  [Fact]
  public async Task A_dispute_on_an_intent_that_is_not_ours_is_acknowledged_and_records_nothing()
  {
    var e = NewEvidence(null, ourIntents: ["int_ours"]);
    var json = RefundEvent("x", intent: "int_theirs", name: "payment_dispute.requires_response", status: "REQUIRES_RESPONSE", id: "dsp_1");
    (await Deliver(e, json)).IsSuccess().Should().BeTrue();
    e.Losses.Recorded.Should().BeEmpty();
  }

  public class NoPaymentsProxy : DispatchProxy
  {
    public List<string> Calls { get; } = [];

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
      this.Calls.Add(targetMethod!.Name);
      return targetMethod.Name == nameof(IPaymentService.GetById)
        ? Task.FromResult<Result<Payment?>>((Payment?)null)
        : throw new InvalidOperationException("Unexpected call " + targetMethod.Name);
    }
  }

  private static string PaymentEvent(string requestId) =>
    "{\"id\":\"evt-p-" + Guid.NewGuid().ToString("N") + "\",\"name\":\"payment_intent.succeeded\",\"data\":{\"object\":{\"id\":\"int_theirs\",\"request_id\":\""
    + requestId + "\",\"amount\":5,\"captured_amount\":5,\"currency\":\"SGD\",\"status\":\"SUCCEEDED\"}}}";

  [Theory]
  [InlineData("not-a-guid")]
  [InlineData("")]
  [InlineData("8d4c1b44-0f1e-4c38-9a59-3f8f2f0d9a11")]
  public async Task A_payment_event_for_a_payment_that_is_not_ours_is_acknowledged_and_credits_nothing(string requestId)
  {
    var payments = DispatchProxy.Create<IPaymentService, NoPaymentsProxy>();
    var web = new AirwallexWebhookService(payments, DispatchProxy.Create<IWithdrawalService, SpyWithdrawalProxy>(), new AirwallexEventAdapter(),
      Calc, NullLogger<AirwallexWebhookService>.Instance);
    var json = PaymentEvent(requestId);
    (await web.ProcessEvent(AirwallexEventAdapter.ParseWebhookEvent(json)!, "1", json, Sign("1", Encoding.UTF8.GetBytes(json))))
      .IsSuccess().Should().BeTrue("2xx: Airwallex must stop redelivering the other environment's event");
    ((NoPaymentsProxy)(object)payments).Calls.Should().BeSubsetOf([nameof(IPaymentService.GetById)], "never a completion or an update");
  }
}
