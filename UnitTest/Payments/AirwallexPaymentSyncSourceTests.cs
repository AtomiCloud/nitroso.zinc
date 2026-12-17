using System.Net;
using System.Text;
using App.Modules.Payments.Airwallex;
using CSharp_Result;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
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
    public Func<string, HttpStatusCode> Status = _ => HttpStatusCode.OK;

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
        ? """{"has_more":false,"items":[{"id":"att_1","status":"PAID","payment_method":{"type":"paynow"}}]}"""
        : path.Contains("refunds")
          ? """{"has_more":false,"items":[{"id":"rf_1","amount":10,"status":"SETTLED"},{"id":"rf_2","amount":5,"status":"FAILED"}]}"""
          : """{"id":"int_1","status":"CANCELLED","captured_amount":30}""";
      return new HttpResponseMessage(this.Status(path))
      {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
      };
    }
  }

  private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) =>
      new(handler, disposeHandler: false) { BaseAddress = new Uri("https://gateway.test/") };
  }

  private sealed class StubAuthenticator : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() => Task.FromResult("token".ToResult());
  }

  private static AirwallexPaymentSyncSource Source(
    StubHandler handler,
    IMemoryCache? cache = null,
    TimeSpan? timeout = null
  ) =>
    new(
      new AirWallexClient(
        new StubFactory(handler),
        new StubAuthenticator(),
        NullLogger<AirWallexClient>.Instance
      ),
      cache ?? new MemoryCache(new MemoryCacheOptions()),
      NullLogger<AirwallexPaymentSyncSource>.Instance,
      timeout ?? TimeSpan.FromSeconds(2)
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
}
