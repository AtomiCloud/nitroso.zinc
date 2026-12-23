using System.Net;
using System.Text;
using System.Text.Json;
using App.Modules.Payments.Airwallex;
using App.Modules.Payments.Data;
using App.StartUp.Options;
using CSharp_Result;
using Domain;
using Domain.Payment;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Common;

namespace UnitTest.Payments;

// The payment method (and card) is captured from the payment_intent.succeeded
// webhook BEFORE the wallet is credited, because it decides the Deposit
// piece's lot source. A failed lookup never blocks the credit.
public class PaymentMethodCaptureTests
{
  private static readonly Guid PaymentId = Guid.NewGuid();

  // ---- payloads (shaped like Airwallex's payment_intent.succeeded) ----

  private static string Payload(string? attempt, string status = "SUCCEEDED") =>
    $$"""
    {
      "id": "evt_1", "name": "payment_intent.succeeded", "account_id": "acct_1",
      "created_at": "2026-12-01T10:00:00+0000",
      "data": { "object": {
        "id": "int_abc", "request_id": "{{PaymentId}}", "amount": 30, "captured_amount": 30,
        "currency": "SGD", "status": "{{status}}", "merchant_order_id": "{{PaymentId}}",
        "created_at": "2026-12-01T10:00:00+0000", "updated_at": "2026-12-01T10:00:05+0000"
        {{(attempt is null ? "" : ", \"latest_payment_attempt\": " + attempt)}}
      } }
    }
    """;

  private const string CardAttempt = """
    { "id": "att_1", "status": "PAID", "amount": 30, "captured_amount": 30, "currency": "SGD",
      "payment_method": { "id": "mtd_1", "type": "card",
        "card": { "brand": "visa", "last4": "4242", "fingerprint": "fp_card_abc", "bin": "424242",
                  "expiry_month": "12", "expiry_year": "2030", "issuer_country_code": "SG" } } }
    """;

  private const string PayNowAttempt = """
    { "id": "att_2", "status": "PAID", "captured_amount": 30,
      "payment_method": { "type": "paynow", "paynow": {} } }
    """;

  private const string FailedAttempt =
    "{\"id\":\"a0\",\"status\":\"FAILED\",\"payment_method\":{\"type\":\"card\"}}";

  private static AirwallexEvent Parse(string json) =>
    JsonSerializer.Deserialize<AirwallexEvent>(json)!;

  // ---- normalisation ----

  [Theory]
  [InlineData("card", "card")]
  [InlineData("CARD", "card")]
  [InlineData("paynow", "pay_now")]
  [InlineData("googlepay", "googlepay")]
  [InlineData("applepay", "card")]
  [InlineData("grabpay", "grabpay")]
  [InlineData("  AliPayHK ", "alipayhk")]
  [InlineData("bank_transfer", "bank_transfer")]
  public void Gateway_types_are_normalised_to_the_stored_value(string type, string stored) =>
    PaymentMethods.Normalise(type).Should().Be(stored);

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("   ")]
  public void A_missing_type_is_no_method(string? type) =>
    PaymentMethods.Normalise(type).Should().BeNull();

  [Fact]
  public void An_overlong_type_is_unknown_not_truncated()
  {
    PaymentMethods.Normalise(new string('x', 32)).Should().HaveLength(32);
    PaymentMethods.Normalise(new string('x', 33)).Should().BeNull();
  }

  [Fact]
  public void A_database_safe_unicode_type_is_kept_lowercase() =>
    PaymentMethods.Normalise("Café").Should().Be("café");

  [Fact]
  public void Card_details_are_sanitised_to_the_column_sizes()
  {
    var m = PaymentMethods.From("card", new string('b', 50), "42424", new string('f', 300))!;
    m.CardBrand.Should().HaveLength(32);
    m.CardLast4.Should().BeNull("a last4 that is not exactly four digits is dropped");
    m.CardFingerprint.Should().HaveLength(256);
    PaymentMethods.From("card", "visa", "4242", "fp")!.CardLast4.Should().Be("4242");
  }

  [Theory]
  [InlineData("card", LotSource.Card)]
  [InlineData("googlepay", LotSource.Card)]
  [InlineData("pay_now", LotSource.PayNow)]
  [InlineData("grabpay", LotSource.Unknown)]
  public void Stored_methods_map_to_the_expected_lot_source(string stored, LotSource source) =>
    PaymentSource.FromMethod(stored).Source.Should().Be(source);

  [Theory]
  [InlineData("applepay", LotSource.Card)]
  [InlineData("card", LotSource.Card)]
  [InlineData("paynow", LotSource.PayNow)]
  [InlineData("googlepay", LotSource.Card)]
  [InlineData("grabpay", LotSource.Unknown)]
  public void Gateway_types_end_to_end_give_the_right_lot_source(string gateway, LotSource source) =>
    PaymentSource.FromMethod(PaymentMethods.Normalise(gateway)).Source.Should().Be(source);

  // ---- adapter extraction ----

  [Fact]
  public void A_card_succeeded_event_yields_method_and_card_details()
  {
    var (id, record, complete) = new AirwallexEventAdapter().ProcessEvent(Parse(Payload(CardAttempt)));

    id.Should().Be(PaymentId);
    complete.Should().BeTrue();
    record.Method.Should().Be("card");
    record.CardBrand.Should().Be("visa");
    record.CardLast4.Should().Be("4242");
    record.CardFingerprint.Should().Be("fp_card_abc");
    record.Status.Should().Be("SUCCEEDED");
    record.CapturedAmount.Should().Be(30m);
  }

  [Fact]
  public void A_paynow_succeeded_event_yields_pay_now_and_no_card()
  {
    var (_, record, _) = new AirwallexEventAdapter().ProcessEvent(Parse(Payload(PayNowAttempt)));

    record.Method.Should().Be("pay_now");
    record.CardBrand.Should().BeNull();
    record.CardLast4.Should().BeNull();
    record.CardFingerprint.Should().BeNull();
  }

  [Fact]
  public void An_event_without_latest_payment_attempt_has_no_method()
  {
    var (_, record, complete) = new AirwallexEventAdapter().ProcessEvent(Parse(Payload(null)));

    complete.Should().BeTrue();
    record.Method.Should().BeNull();
  }

  [Fact]
  public void A_failed_attempt_is_never_recorded_as_the_method()
  {
    const string failed = """{ "id": "att_x", "status": "FAILED", "payment_method": { "type": "card" } }""";
    new AirwallexEventAdapter().ProcessEvent(Parse(Payload(failed))).Item2.Method.Should().BeNull();
  }

  [Fact]
  public void The_method_is_only_taken_from_the_event_that_captured_the_money()
  {
    // requires_payment_method after a declined card: the latest attempt is the failed one
    var (_, record, complete) = new AirwallexEventAdapter().ProcessEvent(
      Parse(Payload(CardAttempt, status: "REQUIRES_PAYMENT_METHOD"))
    );

    complete.Should().BeFalse();
    record.Method.Should().BeNull();
  }

  [Theory]
  [InlineData("\"not an object\"")]
  [InlineData("[1,2,3]")]
  [InlineData("{ \"status\": 5, \"payment_method\": 7 }")]
  [InlineData("{ \"captured_amount\": \"lots\" }")]
  public void A_malformed_attempt_never_breaks_the_event(string attempt)
  {
    var evt = Parse(Payload(attempt));

    var (_, record, complete) = new AirwallexEventAdapter().ProcessEvent(evt);

    complete.Should().BeTrue();
    record.Method.Should().BeNull();
  }

  // ---- webhook: fallback GET, never blocks the credit ----

  private sealed class FakeLookup(CapturedMethod? result = null, bool throws = false) : IPaymentMethodLookup
  {
    public readonly List<string> Calls = [];

    public Task<CapturedMethod?> ForIntent(string intentId, CancellationToken ct = default)
    {
      this.Calls.Add(intentId);
      if (throws)
        throw new HttpRequestException("gateway down");
      return Task.FromResult(result);
    }
  }

  private sealed class Rig
  {
    public readonly FakeRepo Repo = new();
    public readonly Wallets Wallet = new();
    public readonly AirwallexWebhookService Webhook;

    public Rig(IPaymentMethodLookup? lookup, ILogger<AirwallexWebhookService>? logger = null)
    {
      var payments = new PaymentService(
        this.Repo,
        new NoGateway(),
        this.Wallet,
        new Ledger(),
        new TransactionGenerator(),
        new PassThrough(),
        new App.Modules.Withdrawals.FeeCalculator(new NoFees())
      );
      this.Webhook = new AirwallexWebhookService(
        payments,
        null!,
        new AirwallexEventAdapter(),
        Calc(),
        logger ?? NullLogger<AirwallexWebhookService>.Instance,
        methodLookup: lookup
      );
    }

    public async Task<Result<CSharp_Result.Unit>> Deliver(string payload)
    {
      const string ts = "1700000000000";
      var calc = Calc();
      var sig = calc.Compute(ts, payload).SuccessOrDefault()!;
      return await this.Webhook.ProcessEvent(Parse(payload), ts, payload, sig);
    }
  }

  private static AirwallexHmacCalculator Calc() =>
    new(
      Options.Create(
        new PaymentOption
        {
          Airwallex = new AirwallexOption
          {
            WebhookKey = "test-webhook-key",
            ApiKey = "",
            BaseAddress = "",
            ClientId = "",
          },
        }
      )
    );

  [Fact]
  public async Task A_card_payload_credits_with_a_card_lot_source_and_no_extra_get()
  {
    var lookup = new FakeLookup();
    var rig = new Rig(lookup);

    (await rig.Deliver(Payload(CardAttempt))).IsSuccess().Should().BeTrue();

    rig.Repo.Completed.Method.Should().Be("card");
    rig.Wallet.Source.Should().Be(LotSource.Card);
    lookup.Calls.Should().BeEmpty("the payload already carried the attempt");
  }

  [Fact]
  public async Task A_paynow_payload_credits_with_a_paynow_lot_source()
  {
    var rig = new Rig(new FakeLookup());

    (await rig.Deliver(Payload(PayNowAttempt))).IsSuccess().Should().BeTrue();

    rig.Repo.Completed.Method.Should().Be("pay_now");
    rig.Wallet.Source.Should().Be(LotSource.PayNow);
  }

  [Fact]
  public async Task A_missing_attempt_does_one_extra_get_and_the_method_is_known_before_the_credit()
  {
    var lookup = new FakeLookup(new CapturedMethod("pay_now"));
    var rig = new Rig(lookup);

    (await rig.Deliver(Payload(null))).IsSuccess().Should().BeTrue();

    lookup.Calls.Should().Equal("int_abc");
    rig.Repo.Completed.Method.Should().Be("pay_now");
    rig.Wallet.Source.Should().Be(LotSource.PayNow, "the lookup ran before CreditOnce");
  }

  [Fact]
  public async Task A_lookup_that_throws_still_credits_with_a_null_method_and_a_warning()
  {
    var logger = new Capture<AirwallexWebhookService>();
    var rig = new Rig(new FakeLookup(throws: true), logger);

    (await rig.Deliver(Payload(null))).IsSuccess().Should().BeTrue();

    rig.Wallet.Deposited.Should().Be(30m, "money is never blocked on the lookup");
    rig.Repo.Completed.Method.Should().BeNull();
    rig.Wallet.Source.Should().Be(LotSource.Unknown);
    logger.Warnings.Should().ContainSingle().Which.Should().Contain("credited without a payment method");
  }

  [Fact]
  public async Task A_lookup_that_finds_nothing_still_credits_with_a_warning()
  {
    var logger = new Capture<AirwallexWebhookService>();
    var rig = new Rig(new FakeLookup(), logger);

    (await rig.Deliver(Payload(null))).IsSuccess().Should().BeTrue();

    rig.Wallet.Deposited.Should().Be(30m);
    rig.Repo.Completed.Method.Should().BeNull();
    logger.Warnings.Should().ContainSingle();
  }

  [Fact]
  public async Task Non_terminal_events_never_trigger_a_lookup()
  {
    var lookup = new FakeLookup(new CapturedMethod("card"));
    var rig = new Rig(lookup);

    (await rig.Deliver(Payload(null, status: "REQUIRES_CUSTOMER_ACTION"))).IsSuccess().Should().BeTrue();

    lookup.Calls.Should().BeEmpty();
    rig.Wallet.Deposited.Should().BeNull();
  }

  // ---- the gateway lookup itself (GET only) ----

  private sealed class Stub : HttpMessageHandler
  {
    public readonly List<(HttpMethod Method, string Path)> Requests = [];
    public Func<string, (HttpStatusCode, string)> Reply = _ => (HttpStatusCode.OK, "{}");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
    {
      this.Requests.Add((r.Method, r.RequestUri!.PathAndQuery));
      var (status, body) = this.Reply(r.RequestUri!.AbsolutePath);
      return Task.FromResult(
        new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
      );
    }
  }

  private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) =>
      new(h, disposeHandler: false) { BaseAddress = new Uri("https://gateway.test/") };
  }

  private sealed class Token : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() => Task.FromResult("token".ToResult());
  }

  private static AirwallexPaymentMethodLookup Lookup(Stub stub) =>
    new(
      new AirWallexClient(new Factory(stub), new Token(), NullLogger<AirWallexClient>.Instance),
      NullLogger<AirwallexPaymentMethodLookup>.Instance,
      TimeSpan.FromSeconds(2)
    );

  [Fact]
  public async Task The_lookup_reads_the_intents_latest_attempt_with_one_GET()
  {
    var stub = new Stub
    {
      Reply = _ => (HttpStatusCode.OK, $$"""{ "id":"int_abc","status":"SUCCEEDED","latest_payment_attempt": {{CardAttempt}} }"""),
    };

    var m = await Lookup(stub).ForIntent("int_abc");

    m.Should().Be(new CapturedMethod("card", "visa", "4242", "fp_card_abc"));
    stub.Requests.Should().ContainSingle().Which.Should().Be((HttpMethod.Get, "/api/v1/pa/payment_intents/int_abc"));
  }

  [Fact]
  public async Task The_lookup_is_unknown_when_the_latest_attempt_is_not_the_paying_one_and_never_lists_attempts()
  {
    var stub = new Stub
    {
      Reply = _ => (HttpStatusCode.OK, "{ \"id\":\"int_abc\",\"status\":\"SUCCEEDED\",\"latest_payment_attempt\": " + FailedAttempt + " }"),
    };

    (await Lookup(stub).ForIntent("int_abc")).Should().BeNull("the backfill decides these");
    stub.Requests.Should().ContainSingle("only ever ONE GET");
  }

  [Fact]
  public async Task The_lookup_is_null_for_a_gateway_error_or_an_unknown_intent()
  {
    var err = new Stub { Reply = _ => (HttpStatusCode.InternalServerError, "boom") };
    (await Lookup(err).ForIntent("int_abc")).Should().BeNull();
    err.Requests.Should().ContainSingle();
    (await Lookup(new Stub { Reply = _ => (HttpStatusCode.NotFound, "{}") }).ForIntent("int_abc")).Should().BeNull();
    (await Lookup(new Stub { Reply = _ => (HttpStatusCode.OK, "not json") }).ForIntent("int_abc")).Should().BeNull();
  }

  [Fact]
  public async Task A_stalled_token_fetch_cannot_hold_the_lookup_past_its_timeout()
  {
    // VIRTUAL time: the token fetch blocks a thread and cannot be cancelled; the 150 ms timeout only moves when the test advances it
    var time = new ControllableTime();
    var gate = new GatedToken();
    var stub = new Stub { Reply = _ => (HttpStatusCode.OK, "{}") };
    var lookup = new AirwallexPaymentMethodLookup(
      new AirWallexClient(new Factory(stub), gate, NullLogger<AirWallexClient>.Instance),
      NullLogger<AirwallexPaymentMethodLookup>.Instance,
      TimeSpan.FromMilliseconds(150),
      time
    );
    await ControllableTime.Until(() => AirwallexPaymentMethodLookup.FreeSlots == AirwallexPaymentMethodLookup.MaxInFlight);
    try
    {
      var found = lookup.ForIntent("int_abc");
      await ControllableTime.Until(() => gate.Entered == 1 && time.ArmedTimers == 2); // call deadline + wait on the call
      time.Advance(TimeSpan.FromMilliseconds(149));
      await Task.Yield();
      found.IsCompleted.Should().BeFalse("one tick before the timeout it is still waiting");
      time.ArmedTimers.Should().Be(2);

      time.Advance(TimeSpan.FromMilliseconds(1));

      (await found.WaitAsync(TimeSpan.FromMinutes(1))).Should().BeNull("a stalled token fetch cannot hold the lookup past its timeout");
      stub.Requests.Should().BeEmpty();
    }
    finally
    {
      gate.Release.Set();
    }
    await ControllableTime.Until(() => AirwallexPaymentMethodLookup.FreeSlots == AirwallexPaymentMethodLookup.MaxInFlight);
  }

  [Fact]
  public async Task A_lookup_that_cannot_build_its_deadline_gives_its_slot_back()
  {
    await ControllableTime.Until(() => AirwallexPaymentMethodLookup.FreeSlots == AirwallexPaymentMethodLookup.MaxInFlight);
    var stub = new Stub { Reply = _ => (HttpStatusCode.OK, "{}") };
    // the 1st timer (the slot wait) is real; the 2nd (the call deadline) cannot be created: that happens AFTER the slot was taken
    var lookup = new AirwallexPaymentMethodLookup(
      new AirWallexClient(new Factory(stub), new Token(), NullLogger<AirWallexClient>.Instance),
      NullLogger<AirwallexPaymentMethodLookup>.Instance,
      TimeSpan.FromSeconds(4),
      new FailingTimers(failOn: 2)
    );

    var act = () => lookup.ForIntent("int_abc");

    await act.Should().ThrowAsync<InvalidOperationException>();
    await ControllableTime.Until(() => AirwallexPaymentMethodLookup.FreeSlots == AirwallexPaymentMethodLookup.MaxInFlight);
  }

  // a clock whose Nth timestamp read throws: the 1st read starts the lookup, the 2nd is the remaining-budget calculation made AFTER the slot was taken
  private sealed class ThrowingElapsedClock : TimeProvider
  {
    private int reads;

    public override long GetTimestamp()
    {
      if (Interlocked.Increment(ref this.reads) == 2)
        throw new InvalidOperationException("synthetic remaining-budget failure");
      return base.GetTimestamp();
    }
  }

  [Fact]
  public async Task A_lookup_whose_remaining_budget_calculation_throws_gives_its_slot_back()
  {
    await ControllableTime.Until(() => AirwallexPaymentMethodLookup.FreeSlots == AirwallexPaymentMethodLookup.MaxInFlight);
    var stub = new Stub { Reply = _ => (HttpStatusCode.OK, "{}") };
    var lookup = new AirwallexPaymentMethodLookup(
      new AirWallexClient(new Factory(stub), new Token(), NullLogger<AirWallexClient>.Instance),
      NullLogger<AirwallexPaymentMethodLookup>.Instance,
      TimeSpan.FromSeconds(4),
      new ThrowingElapsedClock()
    );

    var act = () => lookup.ForIntent("int_abc");

    await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("synthetic remaining-budget failure");
    AirwallexPaymentMethodLookup.FreeSlots.Should().Be(AirwallexPaymentMethodLookup.MaxInFlight);
    stub.Requests.Should().BeEmpty();
  }

  [Fact]
  public async Task Malformed_card_metadata_never_breaks_the_shared_attempt_reads()
  {
    var stub = new Stub
    {
      Reply = _ => (HttpStatusCode.OK, "{ \"has_more\": false, \"items\": [ "
        + "{\"id\":\"a1\",\"status\":\"PAID\",\"captured_amount\":30,\"payment_method\":{\"type\":\"card\",\"card\":\"oops\"}}, "
        + "{\"id\":\"a2\",\"status\":\"PAID\",\"payment_method\":{\"type\":\"card\",\"card\":{\"brand\":5,\"last4\":[1],\"fingerprint\":null}}} ] }"),
    };
    var client = new AirWallexClient(new Factory(stub), new Token(), NullLogger<AirWallexClient>.Instance);

    var attempts = (await client.ListPaymentAttemptsByPaymentIntent("int_abc")).Get();

    attempts.Should().HaveCount(2);
    attempts.Select(a => a.PaymentMethod!.Type).Should().AllBe("card");
    attempts.Select(a => AirwallexMethodExtractor.FromAttempt(a)).Should().AllSatisfy(m =>
    {
      m!.Method.Should().Be("card");
      m.CardBrand.Should().BeNull();
      m.CardLast4.Should().BeNull();
    });
  }

  [Theory]
  [InlineData("car\u0000d")]
  [InlineData("pay now")]
  [InlineData("a|b")]
  [InlineData("ca\trd")]
  [InlineData("ca\nrd")]
  [InlineData("ab\ud800cd")]
  public void A_type_Postgres_or_the_plan_hash_cannot_hold_is_no_method(string type) =>
    PaymentMethods.Normalise(type).Should().BeNull();

  [Fact]
  public void Card_details_with_unsafe_characters_are_dropped_not_stored()
  {
    var m = PaymentMethods.From("card", "vi\u0000sa", "4242", "fp|x")!;
    m.Method.Should().Be("card");
    m.CardBrand.Should().BeNull();
    m.CardFingerprint.Should().BeNull();
    m.CardLast4.Should().Be("4242");
  }

  // ---- Google Pay / Apple Pay carry their card under <type>.tokenized_card ----

  private const string GooglePayAttempt = """
    { "id": "att_g", "status": "PAID", "captured_amount": 30,
      "payment_method": { "type": "googlepay",
        "googlepay": { "tokenized_card": { "brand": "mastercard", "last4": "1111", "fingerprint": "fp_g" } } } }
    """;

  private const string ApplePayAttempt = """
    { "id": "att_a", "status": "PAID", "captured_amount": 30,
      "payment_method": { "type": "applepay",
        "applepay": { "tokenized_card": { "brand": "visa", "last4": "2222", "fingerprint": "fp_a" } } } }
    """;

  [Fact]
  public void Wallet_payments_keep_their_card_details_and_the_right_method()
  {
    var adapter = new AirwallexEventAdapter();

    var g = adapter.ProcessEvent(Parse(Payload(GooglePayAttempt))).Item2;
    (g.Method, g.CardBrand, g.CardLast4, g.CardFingerprint).Should().Be(("googlepay", "mastercard", "1111", "fp_g"));

    var a = adapter.ProcessEvent(Parse(Payload(ApplePayAttempt))).Item2;
    (a.Method, a.CardBrand, a.CardLast4, a.CardFingerprint).Should().Be(("card", "visa", "2222", "fp_a"));
    PaymentSource.FromMethod(a.Method).Source.Should().Be(LotSource.Card);
    PaymentSource.FromMethod(g.Method).Source.Should().Be(LotSource.Card);
  }

  [Fact]
  public async Task Wallet_card_details_reach_the_backfill_facts_through_the_shared_attempt_read()
  {
    var stub = new Stub
    {
      Reply = path =>
        path.Contains("payment_attempts")
          ? (HttpStatusCode.OK, "{ \"has_more\": false, \"items\": [ " + GooglePayAttempt + " ] }")
          : (HttpStatusCode.OK, "{ \"id\":\"int_abc\",\"status\":\"SUCCEEDED\",\"captured_amount\":30 }"),
    };
    var source = new AirwallexPaymentSyncSource(
      new AirWallexClient(new Factory(stub), new Token(), NullLogger<AirWallexClient>.Instance),
      new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
      NullLogger<AirwallexPaymentSyncSource>.Instance
    );

    var fact = (await source.Fetch(Guid.NewGuid(), ["int_abc"], fresh: true))["int_abc"];

    var a = fact.Attempts.Should().ContainSingle().Subject;
    (a.PaymentMethodType, a.CardBrand, a.CardLast4, a.CardFingerprint).Should().Be(("googlepay", "mastercard", "1111", "fp_g"));
  }

  [Fact]
  public async Task One_undecodable_card_field_keeps_the_other_evidence_end_to_end()
  {
    // an escaped unpaired surrogate cannot be decoded: only THAT field is lost
    const string corrupt = """
      { "id": "att_c", "status": "PAID", "captured_amount": 30,
        "payment_method": { "type": "card",
          "card": { "brand": "visa", "last4": "4242", "fingerprint": "fp\ud800x" } } }
      """;

    var viaWebhook = new AirwallexEventAdapter().ProcessEvent(Parse(Payload(corrupt))).Item2;
    (viaWebhook.Method, viaWebhook.CardBrand, viaWebhook.CardLast4, viaWebhook.CardFingerprint)
      .Should().Be(("card", "visa", "4242", null));

    var stub = new Stub
    {
      Reply = path =>
        path.Contains("payment_attempts")
          ? (HttpStatusCode.OK, "{ \"has_more\": false, \"items\": [ " + corrupt + " ] }")
          : (HttpStatusCode.OK, "{ \"id\":\"int_abc\",\"status\":\"SUCCEEDED\",\"captured_amount\":30 }"),
    };
    var source = new AirwallexPaymentSyncSource(
      new AirWallexClient(new Factory(stub), new Token(), NullLogger<AirWallexClient>.Instance),
      new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
      NullLogger<AirwallexPaymentSyncSource>.Instance
    );
    var fact = (await source.Fetch(Guid.NewGuid(), ["int_abc"], fresh: true))["int_abc"];
    fact.Verified.Should().BeTrue("the read as a whole survives");
    var a = fact.Attempts.Should().ContainSingle().Subject;
    (a.Status, a.CapturedAmount, a.PaymentMethodType, a.CardBrand, a.CardFingerprint)
      .Should().Be(("PAID", 30m, "card", "visa", null));
  }

  private sealed class GatedToken : IGatewayAuthenticator
  {
    public readonly ManualResetEventSlim Release = new(false);
    private int entered;
    public int Entered => Volatile.Read(ref this.entered);

    public Task<Result<string>> GetToken()
    {
      Interlocked.Increment(ref this.entered);
      this.Release.Wait();
      return Task.FromResult("token".ToResult());
    }
  }

  [Fact]
  public async Task Stalled_lookups_are_capped_process_wide_and_extra_ones_are_skipped_not_queued()
  {
    // VIRTUAL time: the 100 ms deadline only moves when the test advances it (no sleeping, no thresholds)
    var time = new ControllableTime();
    var gate = new GatedToken();
    var stub = new Stub { Reply = _ => (HttpStatusCode.OK, "{}") };
    AirwallexPaymentMethodLookup Make() =>
      new(
        new AirWallexClient(new Factory(stub), gate, NullLogger<AirWallexClient>.Instance),
        NullLogger<AirwallexPaymentMethodLookup>.Instance,
        TimeSpan.FromMilliseconds(100),
        time
      );
    // earlier tests of this process may still hold slots of the shared cap: start from all of them free
    await ControllableTime.Until(() => AirwallexPaymentMethodLookup.FreeSlots == AirwallexPaymentMethodLookup.MaxInFlight);
    try
    {
      // MaxInFlight calls stall inside the token fetch; each returns unknown at its deadline
      var stalled = Enumerable.Range(0, AirwallexPaymentMethodLookup.MaxInFlight).Select(_ => Make().ForIntent("int_abc")).ToArray();
      // each stalled lookup has TWO virtual timers: its call deadline and the wait on the call (a lookup that waited without the clock would
      // arm one only and sit on a real timer instead)
      await ControllableTime.Until(() => gate.Entered == AirwallexPaymentMethodLookup.MaxInFlight && time.ArmedTimers == 2 * AirwallexPaymentMethodLookup.MaxInFlight);
      time.Advance(TimeSpan.FromMilliseconds(99));
      await Task.Yield();
      stalled.Should().OnlyContain(t => !t.IsCompleted, "one tick before their deadline they are still waiting");
      time.ArmedTimers.Should().Be(2 * AirwallexPaymentMethodLookup.MaxInFlight, "neither timer of any stalled lookup has fired at 99 ms");
      time.Advance(TimeSpan.FromMilliseconds(1));
      (await Task.WhenAll(stalled).WaitAsync(TimeSpan.FromMinutes(1))).Should().AllBeEquivalentTo((CapturedMethod?)null);

      // their slots are still held (the calls have not really ended): the next
      // lookup waits for one only within its own deadline, then is unknown
      var extra = Make().ForIntent("int_abc");
      await ControllableTime.Until(() => time.ArmedTimers == 1); // its slot-wait deadline (the stalled ones' timers have all fired)
      time.Advance(TimeSpan.FromMilliseconds(99));
      await Task.Yield();
      extra.IsCompleted.Should().BeFalse("it is still waiting for a slot one tick before its own deadline");
      time.ArmedTimers.Should().Be(1, "the slot deadline has not fired at 99 ms");
      time.Advance(TimeSpan.FromMilliseconds(1));
      (await extra.WaitAsync(TimeSpan.FromMinutes(1))).Should().BeNull();
      gate.Entered.Should().Be(AirwallexPaymentMethodLookup.MaxInFlight, "the extra lookup was skipped, never queued into a call");
    }
    finally
    {
      gate.Release.Set();
    }
    // once the stalled calls really end the slots come back and nothing was ever sent
    await ControllableTime.Until(() => AirwallexPaymentMethodLookup.FreeSlots == AirwallexPaymentMethodLookup.MaxInFlight);
    stub.Requests.Should().BeEmpty("calls abandoned past their deadline never send the GET");
    var free = new Stub { Reply = _ => (HttpStatusCode.OK, "{ \"id\":\"i\",\"latest_payment_attempt\": " + CardAttempt + " }") };
    // on the virtual clock too: no real 2 s deadline can expire on a busy runner (a real watchdog bounds a hang)
    var again = new AirwallexPaymentMethodLookup(
      new AirWallexClient(new Factory(free), new Token(), NullLogger<AirWallexClient>.Instance),
      NullLogger<AirwallexPaymentMethodLookup>.Instance,
      TimeSpan.FromSeconds(2),
      time
    );
    PaymentMethods.Normalise("x").Should().Be("x");
    var got = await again.ForIntent("int_abc").WaitAsync(TimeSpan.FromMinutes(1));
    got!.Method.Should().Be("card", "capacity is restored once the stalled calls end");
  }

  // each GET takes `delay` of VIRTUAL time: it ends only when the test advances the clock
  private sealed class SlowStub(TimeSpan delay, TimeProvider time) : HttpMessageHandler
  {
    private int armed;
    // GETs whose delay timer exists (so Advance reaches them)
    public int Armed => Volatile.Read(ref this.armed);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
    {
      var wait = Task.Delay(delay, time, ct);
      Interlocked.Increment(ref this.armed);
      await wait;
      return new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent(
          "{ \"id\":\"i\",\"status\":\"SUCCEEDED\",\"latest_payment_attempt\": " + PayNowAttempt + " }",
          Encoding.UTF8,
          "application/json"
        ),
      };
    }
  }

  [Fact]
  public async Task A_healthy_burst_larger_than_the_slot_cap_still_gets_every_method()
  {
    // 12 overlapping lookups, each GET takes 150 ms (healthy), cap is 4: they queue inside the one 4 s deadline instead of being skipped.
    // VIRTUAL time: the waves are advanced by the test, so a busy runner can neither expire the deadline nor skip a lookup.
    var time = new ControllableTime();
    // the slot cap is process-wide: start from all of them free (earlier tests may still be draining theirs)
    await ControllableTime.Until(() => AirwallexPaymentMethodLookup.FreeSlots == AirwallexPaymentMethodLookup.MaxInFlight);
    var handler = new SlowStub(TimeSpan.FromMilliseconds(150), time);
    var lookups = Enumerable.Range(0, 12).Select(_ =>
      new AirwallexPaymentMethodLookup(
        new AirWallexClient(new Factory(handler), new Token(), NullLogger<AirWallexClient>.Instance),
        NullLogger<AirwallexPaymentMethodLookup>.Instance,
        TimeSpan.FromSeconds(4),
        time
      ).ForIntent("int_abc")
    ).ToArray();
    var all = Task.WhenAll(lookups);

    var cap = AirwallexPaymentMethodLookup.MaxInFlight;
    for (var wave = 1; wave <= (12 + cap - 1) / cap; wave++)
    {
      await ControllableTime.Until(() => handler.Armed >= Math.Min(12, cap * wave));
      time.Advance(TimeSpan.FromMilliseconds(150));
    }
    var results = await all.WaitAsync(TimeSpan.FromMinutes(1));

    results.Should().OnlyContain(m => m != null && m.Method == "pay_now");
  }

  [Fact]
  public void Ordinary_logs_never_carry_card_identifiers()
  {
    var log = Incoming("card", "visa", "4242").ForLog();
    log.Should().Contain("card").And.NotContain("4242").And.NotContain("visa");
    (Incoming("card") with { CardFingerprint = "fp_secret" }).ForLog().Should().NotContain("fp_secret");
  }

  // ---- no-overwrite rule ----

  private static PaymentData Row(string? method, string? brand = null, string? last4 = null) =>
    new()
    {
      Id = PaymentId,
      ExternalReference = "int_abc",
      Gateway = "Airwallex",
      Currency = "SGD",
      Status = "REQUIRES_CUSTOMER_ACTION",
      Method = method,
      CardBrand = brand,
      CardLast4 = last4,
    };

  private static PaymentRecord Incoming(string? method, string? brand = null, string? last4 = null) =>
    new()
    {
      Amount = 30m,
      CapturedAmount = 30m,
      Currency = "SGD",
      LastUpdated = DateTime.UtcNow,
      Status = "SUCCEEDED",
      AdditionalData = JsonDocument.Parse("{}"),
      Method = method,
      CardBrand = brand,
      CardLast4 = last4,
    };

  [Fact]
  public void A_recorded_method_is_never_overwritten_by_a_different_one()
  {
    var row = Row("card", "visa", "4242");
    var incoming = Incoming("pay_now");

    PaymentMapper.MethodConflicts(row, incoming).Should().BeTrue();
    row.UpdateData(incoming);

    row.Method.Should().Be("card");
    row.CardBrand.Should().Be("visa");
    row.CardLast4.Should().Be("4242");
  }

  [Fact]
  public void A_different_methods_card_details_are_dropped_with_it()
  {
    var row = Row("pay_now");
    row.UpdateData(Incoming("card", "visa", "4242"));

    row.Method.Should().Be("pay_now");
    row.CardBrand.Should().BeNull();
    row.CardLast4.Should().BeNull();
  }

  [Fact]
  public void A_null_method_is_filled_and_a_repeat_or_absent_one_changes_nothing()
  {
    var row = Row(null);
    row.UpdateData(Incoming("card", "visa", "4242"));
    row.Method.Should().Be("card");
    row.CardBrand.Should().Be("visa");

    row.UpdateData(Incoming("CARD"));
    PaymentMapper.MethodConflicts(row, Incoming("CARD")).Should().BeFalse();
    row.Method.Should().Be("card");

    row.UpdateData(Incoming(null));
    row.Method.Should().Be("card");
    row.CardLast4.Should().Be("4242");
  }

  // ---- fakes ----

  private sealed class Capture<T> : ILogger<T>
  {
    public readonly List<string> Warnings = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> f)
    {
      if (level == LogLevel.Warning)
        this.Warnings.Add(f(state, e));
    }
  }

  private sealed class FakeRepo : IPaymentRepository
  {
    public Task<Result<int>> CountOutstanding(Guid walletId, DateTime since) => throw new NotSupportedException();
    public PaymentRecord Completed = null!;

    public Task<Result<Payment?>> UpdateById(Guid id, PaymentRecord record)
    {
      this.Completed = record;
      return Task.FromResult<Result<Payment?>>(
        new Payment
        {
          Transaction = null,
          Principal = new PaymentPrincipal
          {
            Reference = new PaymentReference { Id = id, ExternalReference = "int_abc", Gateway = "Airwallex" },
            Record = record,
            CreatedAt = DateTime.UtcNow,
            Statuses = [],
          },
          Wallet = new WalletPrincipal
          {
            Id = Guid.NewGuid(),
            UserId = "u",
            Record = new WalletRecord { Usable = 0m, WithdrawReserve = 0m, BookingReserve = 0m },
          },
        }
      );
    }

    public Task<Result<IEnumerable<PaymentPrincipal>>> Search(PaymentSearch s) => throw new NotSupportedException();
    public Task<Result<IEnumerable<CapturedPayment>>> ListCaptured(CapturedPaymentsQuery q) => throw new NotSupportedException();
    // the webhook checks the payment is ours first: it is
    public Task<Result<Payment?>> GetById(Guid id)
    {
      var kept = this.Completed;
      var r = this.UpdateById(id, kept ?? new PaymentRecord
      {
        Amount = 40m, CapturedAmount = 0m, Currency = "SGD", Status = "REQUIRES_PAYMENT_METHOD", LastUpdated = DateTime.UtcNow,
        AdditionalData = global::System.Text.Json.JsonDocument.Parse("{}"),
      });
      this.Completed = kept;
      return r;
    }
    public Task<Result<Payment?>> GetByRef(string id) => throw new NotSupportedException();
    public Task<Result<PaymentPrincipal>> Create(Guid w, PaymentReference r, PaymentRecord rec) => throw new NotSupportedException();
    public Task<Result<Payment?>> UpdateByRef(string r, PaymentRecord rec) => throw new NotSupportedException();
    public Task<Result<bool>> TryMarkCredited(Guid paymentId, Guid walletId, decimal amount) =>
      Task.FromResult<Result<bool>>(true);

    public Task<Result<Unit?>> DeleteById(Guid id) => throw new NotSupportedException();
    public Task<Result<Unit?>> DeleteByRef(string r) => throw new NotSupportedException();
  }

  private sealed class Wallets : IWalletRepository
  {
    public decimal? Deposited;
    public LotSource? Source;

    public Task<Result<WalletPrincipal?>> Deposit(Guid id, decimal a, WalletMutation? m = null)
    {
      this.Deposited = a;
      this.Source = m?.Source;
      return Task.FromResult<Result<WalletPrincipal?>>(
        new WalletPrincipal
        {
          Id = id,
          UserId = "u",
          Record = new WalletRecord { Usable = a, WithdrawReserve = 0m, BookingReserve = 0m },
        }
      );
    }

    public Task<Result<IEnumerable<WalletPrincipal>>> Search(WalletSearch s) => throw new NotSupportedException();
    public Task<Result<Wallet?>> Get(Guid id, string? userId) => throw new NotSupportedException();
    public Task<Result<Wallet?>> GetByUserId(string userId) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> PrepareWithdraw(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Withdraw(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> CancelWithdraw(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Collect(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> BookStart(Guid id, decimal a, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> BookEnd(Guid id, decimal r, decimal c, WalletMutation? m = null) => throw new NotSupportedException();
  }

  private sealed class Ledger : ITransactionRepository
  {
    public Task<Result<TransactionPrincipal>> Create(Guid walletId, TransactionRecord record, Guid? paymentId = null) =>
      Task.FromResult<Result<TransactionPrincipal>>(
        new TransactionPrincipal { Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow, Record = record }
      );

    public Task<Result<IEnumerable<TransactionPrincipal>>> Search(TransactionSearch s) => throw new NotSupportedException();
    public Task<Result<Domain.Transaction.Transaction?>> Get(Guid id, string? userId) => throw new NotSupportedException();
    public Task<Result<Unit?>> Delete(Guid id) => throw new NotSupportedException();
  }

  private sealed class NoGateway : IPaymentGateway
  {
    public Task<Result<(PaymentReference, PaymentRecord, PaymentSecret)>> Create(Guid id, decimal amount, string currency) =>
      throw new NotSupportedException();
  }

  private sealed class NoFees : IFeeRepository
  {
    public Task<Result<FeeChange?>> GetCurrent(FeeType type) => Task.FromResult<Result<FeeChange?>>((FeeChange?)null);
    public Task<Result<IEnumerable<FeeChange>>> GetUpcoming(FeeType type) =>
      Task.FromResult<Result<IEnumerable<FeeChange>>>(Array.Empty<FeeChange>());
    public Task<Result<FeeChange>> Add(FeeType type, decimal p, decimal f, decimal? cap, DateTime? at) => throw new NotSupportedException();
    public Task<Result<FeeChange?>> CancelUpcoming(Guid id) => throw new NotSupportedException();
  }

  private sealed class PassThrough : ITransactionManager
  {
    public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) => func();
  }
}
