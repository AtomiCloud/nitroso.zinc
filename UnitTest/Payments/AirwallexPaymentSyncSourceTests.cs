using System.Net;
using System.Text;
using App.Modules.Payments.Airwallex;
using CSharp_Result;
using FluentAssertions;
using UnitTest.Common;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Payments;

// The payment sync reads Airwallex GET-only, never throws, caches a wallet's
// facts for 60 s, and on a timeout / error hands back the LAST KNOWN facts
// flagged Verified=false instead of failing the whole sync.
public class AirwallexPaymentSyncSourceTests
{
  private static readonly Guid Wallet = Guid.NewGuid();

  private sealed class StubHandler : HttpMessageHandler
  {
    public List<(HttpMethod Method, string Path)> Requests { get; } = [];
    public bool Hang;
    public string ErrorBody = "";
    public Func<string, string?>? Body;
    public Func<string, HttpStatusCode> Status = _ => HttpStatusCode.OK;
    public TimeSpan? RetryAfter;

    protected override async Task<HttpResponseMessage> SendAsync(
      HttpRequestMessage request,
      CancellationToken ct
    )
    {
      lock (this.Requests)
        this.Requests.Add((request.Method, request.RequestUri!.PathAndQuery));
      if (this.Hang)
        await Task.Delay(Timeout.Infinite, ct);
      var path = request.RequestUri!.AbsolutePath;
      var body = path.Contains("payment_attempts")
        ? """{"has_more":false,"items":[{"id":"att_1","status":"PAID","captured_amount":30,"payment_method":{"type":"paynow"}}]}"""
        : path.Contains("refunds")
          ? """{"has_more":false,"items":[{"id":"rf_1","amount":10,"status":"SETTLED"},{"id":"rf_2","amount":5,"status":"FAILED"}]}"""
          : """{"id":"int_1","status":"CANCELLED","captured_amount":30}""";
      body = this.Body?.Invoke(path) ?? body;
      var status = this.Status(path);
      var response = new HttpResponseMessage(status)
      {
        Content = new StringContent(
          status == HttpStatusCode.OK ? body : this.ErrorBody,
          Encoding.UTF8,
          "application/json"
        ),
      };
      response.Headers.Add("x-request-id", "abc123abc123abc123abc123abc123ab");
      if (this.RetryAfter is { } ra)
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(ra);
      return response;
    }
  }

  private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) =>
      new(handler, disposeHandler: false) { BaseAddress = new Uri("https://gateway.test/") };
  }

  private sealed class StubAuthenticator : IGatewayAuthenticator
  {
    // blocks the calling thread (not awaitable) until the test lets it go: a token fetch that hangs. Backed by a
    // TaskCompletionSource, which is never disposed: a worker that enters late (after a failed test already released the
    // gate) still passes straight through instead of waiting on a disposed event.
    public TaskCompletionSource? Hold;
    public volatile bool Entered;
    // the blocked call has really been let go and left
    public volatile bool Left;

    public Task<Result<string>> GetToken()
    {
      if (this.Hold is { } hold)
      {
        this.Entered = true;
        hold.Task.Wait();
        this.Left = true;
      }
      return Task.FromResult("token".ToResult());
    }
  }

  private sealed class CapturingLogger<T> : ILogger<T>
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
    )
    {
      lock (this.Lines)
        this.Lines.Add(formatter(state, exception) + (exception is null ? "" : " " + exception));
    }
  }

  private sealed class FakeClock : TimeProvider
  {
    public DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => this.Now;
  }

  private static AirwallexPaymentSyncSource Source(
    StubHandler handler,
    IMemoryCache? cache = null,
    TimeSpan? timeout = null,
    ILogger<AirwallexPaymentSyncSource>? logger = null,
    IGatewayAuthenticator? authenticator = null,
    TimeProvider? clock = null
  ) =>
    new(
      new AirWallexClient(
        new StubFactory(handler),
        authenticator ?? new StubAuthenticator(),
        NullLogger<AirWallexClient>.Instance
      ),
      cache ?? new MemoryCache(new MemoryCacheOptions()),
      logger ?? NullLogger<AirwallexPaymentSyncSource>.Instance,
      timeout ?? TimeSpan.FromSeconds(2),
      clock
    );

  [Fact]
  public async Task Reads_intent_attempts_and_refunds_with_GET_only()
  {
    var handler = new StubHandler();
    var r = await Source(handler).Fetch(Wallet, ["int_1"], fresh: false);

    var fact = r["int_1"];
    fact.Verified.Should().BeTrue();
    fact.Status.Should().Be("CANCELLED");
    fact.CapturedAmount.Should().Be(30m);
    fact.Attempts.Should().ContainSingle().Which.Status.Should().Be("PAID");
    fact.Attempts[0].CapturedAmount.Should().Be(30m);
    fact.Attempts[0].PaymentMethodType.Should().Be("paynow");
    fact.Refunds.Should().HaveCount(2);
    handler.Requests.Should().OnlyContain(x => x.Method == HttpMethod.Get);
    handler.Requests.Select(x => x.Path).Should().BeEquivalentTo(
      "/api/v1/pa/payment_intents/int_1",
      "/api/v1/pa/payment_attempts?payment_intent_id=int_1&page_num=0&page_size=100",
      "/api/v1/pa/refunds?payment_intent_id=int_1&page_num=0&page_size=100"
    );
  }

  [Fact]
  public async Task A_wallets_facts_are_cached_and_fresh_bypasses_the_cache()
  {
    var handler = new StubHandler();
    var source = Source(handler);

    await source.Fetch(Wallet, ["int_1"], fresh: false);
    var after1 = handler.Requests.Count;
    await source.Fetch(Wallet, ["int_1"], fresh: false);
    handler.Requests.Count.Should().Be(after1, "the second read is served from the 60 s cache");

    await source.Fetch(Wallet, ["int_1"], fresh: true);
    handler.Requests.Count.Should().Be(after1 * 2);
  }

  [Fact]
  public async Task A_timeout_returns_last_known_facts_flagged_unverified()
  {
    var handler = new StubHandler();
    var cache = new MemoryCache(new MemoryCacheOptions());
    var good = await Source(handler, cache, TimeSpan.FromMilliseconds(300))
      .Fetch(Wallet, ["int_1"], fresh: false);
    good["int_1"].Verified.Should().BeTrue();

    handler.Hang = true;
    var r = await Source(handler, cache, TimeSpan.FromMilliseconds(100))
      .Fetch(Wallet, ["int_1"], fresh: true);

    r["int_1"].Verified.Should().BeFalse();
    r["int_1"].Status.Should().Be("CANCELLED", "the last known data is returned, not dropped");
    r["int_1"].Attempts.Should().ContainSingle();
  }

  [Fact]
  public async Task A_timeout_with_no_prior_data_omits_the_intent_and_does_not_throw()
  {
    var handler = new StubHandler { Hang = true };

    var r = await Source(handler, timeout: TimeSpan.FromMilliseconds(100))
      .Fetch(Wallet, ["int_1"], fresh: true);

    r.Should().BeEmpty();
  }

  [Fact]
  public async Task A_gateway_error_falls_back_to_last_known_unverified()
  {
    var handler = new StubHandler();
    var cache = new MemoryCache(new MemoryCacheOptions());
    await Source(handler, cache).Fetch(Wallet, ["int_1"], fresh: false);

    handler.Status = path =>
      path.Contains("refunds") ? HttpStatusCode.InternalServerError : HttpStatusCode.OK;
    var r = await Source(handler, cache).Fetch(Wallet, ["int_1"], fresh: true);

    r["int_1"].Verified.Should().BeFalse();
  }

  [Fact]
  public async Task One_failing_intent_does_not_sink_the_others()
  {
    var handler = new StubHandler
    {
      Status = path =>
        path.EndsWith("/int_bad") ? HttpStatusCode.InternalServerError : HttpStatusCode.OK,
    };

    var r = await Source(handler).Fetch(Wallet, ["int_bad", "int_ok"], fresh: true);

    r.Should().ContainKey("int_ok").WhoseValue.Verified.Should().BeTrue();
    r.Should().NotContainKey("int_bad");
  }

  [Fact]
  public async Task The_cache_expiry_is_absolute_a_later_read_does_not_extend_it()
  {
    var clock = new FakeClock();
#pragma warning disable CS0618
    var cache = new MemoryCache(new MemoryCacheOptions { Clock = new TestSystemClock(clock) });
#pragma warning restore CS0618
    var handler = new StubHandler();
    var source = Source(handler, cache);

    await source.Fetch(Wallet, ["int_1"], fresh: false);
    var afterFirst = handler.Requests.Count;

    clock.Now = clock.Now.AddSeconds(40);
    await source.Fetch(Wallet, ["int_1"], fresh: false);
    handler.Requests.Count.Should().Be(afterFirst, "40 s old: still cached");

    clock.Now = clock.Now.AddSeconds(25); // 65 s after the read; 25 s after the last cache hit
    await source.Fetch(Wallet, ["int_1"], fresh: false);
    handler.Requests.Count.Should().Be(afterFirst * 2, "60 s after the READ the entry is gone");
  }

#pragma warning disable CS0618
  private sealed class TestSystemClock(FakeClock clock) : Microsoft.Extensions.Internal.ISystemClock
  {
    public DateTimeOffset UtcNow => clock.Now;
  }
#pragma warning restore CS0618

  [Fact]
  public async Task A_failed_refresh_never_leaves_a_verified_entry_behind()
  {
    var handler = new StubHandler();
    var cache = new MemoryCache(new MemoryCacheOptions());
    var source = Source(handler, cache);
    (await source.Fetch(Wallet, ["int_1"], fresh: false))["int_1"].Verified.Should().BeTrue();

    handler.Status = _ => HttpStatusCode.InternalServerError;
    (await source.Fetch(Wallet, ["int_1"], fresh: true))["int_1"].Verified.Should().BeFalse();

    // gateway still down: a plain (cache-allowed) read must not be handed the old verified entry
    var again = await source.Fetch(Wallet, ["int_1"], fresh: false);
    again["int_1"].Verified.Should().BeFalse();

    // gateway back: verified again
    handler.Status = _ => HttpStatusCode.OK;
    (await source.Fetch(Wallet, ["int_1"], fresh: false))["int_1"].Verified.Should().BeTrue();
  }

  [Fact]
  public async Task Concurrent_fetches_for_one_wallet_read_the_gateway_once()
  {
    var handler = new StubHandler();
    var source = Source(handler);

    var results = await Task.WhenAll(
      Enumerable.Range(0, 6).Select(_ => source.Fetch(Wallet, ["int_1"], fresh: false))
    );

    results.Should().OnlyContain(r => r["int_1"].Verified);
    handler.Requests.Should().HaveCount(3, "one intent + attempts + refunds read, the rest hit the cache");
  }

  [Fact]
  public async Task A_token_fetch_that_blocks_is_cut_off_by_the_call_timeout()
  {
    // VIRTUAL time: nothing sleeps and no real timer races a busy runner. The token fetch hangs until released; the 150 ms
    // call timeout is only moved by Advance: one tick short it is still waiting, on the tick it is cut off.
    var handler = new StubHandler();
    var time = new ControllableTime();
    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var auth = new StubAuthenticator { Hold = hold };
    var source = Source(handler, timeout: TimeSpan.FromMilliseconds(150), authenticator: auth, clock: time);
    try
    {
      var fetch = source.Fetch(Wallet, ["int_1"], fresh: true);
      // both clocks are armed: the call deadline (cancellation) and the wait timer
      await ControllableTime.Until(() => auth.Entered && time.ArmedTimers >= 2);

      time.Advance(TimeSpan.FromMilliseconds(149));
      await Task.Yield();
      fetch.IsCompleted.Should().BeFalse("one tick before the call timeout it is still waiting");
      time.ArmedTimers.Should().Be(2, "neither the call deadline nor the wait timer has fired yet");
      handler.Requests.Should().BeEmpty();

      time.Advance(TimeSpan.FromMilliseconds(1));
      var r = await fetch.WaitAsync(TimeSpan.FromMinutes(1));

      r.Should().BeEmpty();
      handler.Requests.Should().BeEmpty();
    }
    finally
    {
      hold.TrySetResult(); // a worker that enters later passes straight through: nothing is disposed under it
      await ControllableTime.Until(() => !auth.Entered || auth.Left);
    }
  }

  [Fact]
  public async Task A_call_that_cannot_build_its_deadline_gives_its_permit_back()
  {
    await ControllableTime.Until(() => AirwallexPaymentSyncSource.FreeGateSlots == AirwallexPaymentSyncSource.MaxInFlight);
    // the very first timer (the call deadline) cannot be created: that happens AFTER the permit was taken
    var source = Source(new StubHandler(), clock: new FailingTimers(failOn: 1));

    var r = await source.Fetch(Wallet, ["int_1"], fresh: true);

    r.Should().BeEmpty("the call failed");
    await ControllableTime.Until(() => AirwallexPaymentSyncSource.FreeGateSlots == AirwallexPaymentSyncSource.MaxInFlight);
  }

  [Fact]
  public async Task A_cancelled_request_cancels_the_fetch()
  {
    var source = Source(new StubHandler());
    using var cts = new CancellationTokenSource();
    cts.Cancel();

    var act = () => source.Fetch(Wallet, ["int_1"], fresh: true, cts.Token);
    await act.Should().ThrowAsync<OperationCanceledException>();
  }

  [Fact]
  public async Task Failures_log_the_status_and_request_id_but_never_the_provider_body()
  {
    var handler = new StubHandler
    {
      Status = _ => HttpStatusCode.InternalServerError,
      ErrorBody = """{"message":"SECRET-PROVIDER-TEXT card 4242424242424242"}""",
    };
    var logger = new CapturingLogger<AirwallexPaymentSyncSource>();

    await Source(handler, logger: logger).Fetch(Wallet, ["int_1"], fresh: true);

    var logged = string.Join("\n", logger.Lines);
    logged.Should().Contain("500").And.Contain("abc123abc123abc123abc123abc123ab");
    logged.Should().NotContain("SECRET-PROVIDER-TEXT").And.NotContain("4242");
  }

  [Fact]
  public async Task An_attempt_list_that_says_has_more_but_is_empty_is_incomplete_not_all()
  {
    var handler = new StubHandler
    {
      Body = path =>
        path.Contains("payment_attempts") ? """{"has_more":true,"items":[]}""" : null,
    };

    var r = await Source(handler).Fetch(Wallet, ["int_1"], fresh: true);

    r.Should().BeEmpty("an incomplete attempt list must never count as a verified read");
  }

  [Fact]
  public async Task A_failed_attempt_listing_logs_status_and_request_id_not_the_body()
  {
    var handler = new StubHandler
    {
      Status = path => path.Contains("payment_attempts") ? HttpStatusCode.BadRequest : HttpStatusCode.OK,
      ErrorBody = """{"message":"SECRET-ATTEMPT-BODY"}""",
    };
    var clientLogger = new CapturingLogger<AirWallexClient>();
    var source = new AirwallexPaymentSyncSource(
      new AirWallexClient(new StubFactory(handler), new StubAuthenticator(), clientLogger),
      new MemoryCache(new MemoryCacheOptions()),
      NullLogger<AirwallexPaymentSyncSource>.Instance,
      TimeSpan.FromSeconds(2)
    );

    await source.Fetch(Wallet, ["int_1"], fresh: true);

    var logged = string.Join("\n", clientLogger.Lines);
    logged.Should().Contain("400").And.Contain("abc123abc123abc123abc123abc123ab");
    logged.Should().NotContain("SECRET-ATTEMPT-BODY");
  }

  [Fact]
  public async Task A_refund_list_that_says_has_more_but_is_empty_is_incomplete_not_all()
  {
    var handler = new StubHandler
    {
      Body = path => path.Contains("refunds") ? """{"has_more":true,"items":[]}""" : null,
    };

    var r = await Source(handler).Fetch(Wallet, ["int_1"], fresh: true);

    r.Should().BeEmpty("incomplete refunds would overstate the refund room");
  }

  // ---- 404 vs failed read; 429 classification ----

  [Fact]
  public async Task A_404_intent_is_reported_as_not_found_and_a_500_is_not()
  {
    var handler = new StubHandler
    {
      Status = path =>
        path.EndsWith("/int_gone") ? HttpStatusCode.NotFound
        : path.EndsWith("/int_broken") ? HttpStatusCode.InternalServerError
        : HttpStatusCode.OK,
    };

    var r = await Source(handler).FetchWithMisses(Wallet, ["int_gone", "int_broken", "int_1"], fresh: true);

    r.NotFound.Should().BeEquivalentTo(["int_gone"]);
    r.Facts.Keys.Should().BeEquivalentTo(["int_1"], "neither a 404 nor a 500 yields facts");
    (await Source(handler).Fetch(Wallet, ["int_gone", "int_1"], fresh: true))
      .Keys.Should().BeEquivalentTo(["int_1"], "Fetch is unchanged");
  }

  [Fact]
  public async Task Client_GETs_return_a_rate_limited_exception_with_retry_after_on_429()
  {
    var handler = new StubHandler
    {
      Status = _ => HttpStatusCode.TooManyRequests,
      RetryAfter = TimeSpan.FromSeconds(5),
    };
    var client = new AirWallexClient(new StubFactory(handler), new StubAuthenticator(), NullLogger<AirWallexClient>.Instance);

    foreach (var failure in new Exception?[]
    {
      (await client.GetPaymentIntent("int_1")).FailureOrDefault(),
      (await client.GetRefund("rf_1")).FailureOrDefault(),
      (await client.ListFinancialTransactionsBySource("int_1")).FailureOrDefault(),
      (await client.ListFinancialTransactionsByType("FEE", DateTime.UtcNow.AddDays(-1), DateTime.UtcNow)).FailureOrDefault(),
      (await client.ListIssuingTransactions(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow)).FailureOrDefault(),
    })
    {
      var limited = failure.Should().BeOfType<Domain.Payment.GatewayRateLimitedException>().Subject;
      limited.RetryAfter.Should().Be(TimeSpan.FromSeconds(5));
      limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    // a non-429 failure keeps its old type
    handler.Status = _ => HttpStatusCode.BadGateway;
    (await client.GetRefund("rf_1")).FailureOrDefault().Should().BeOfType<HttpRequestException>();
    (await client.GetPaymentIntent("int_1")).FailureOrDefault().Should().BeOfType<HttpRequestException>()
      .Which.StatusCode.Should().Be(HttpStatusCode.BadGateway);
  }
}
