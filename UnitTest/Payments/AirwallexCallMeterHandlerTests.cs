using System.Net;
using App.Modules.Common;
using App.Modules.Payments.Airwallex;
using UnitTest.Withdrawals;

namespace UnitTest.Payments;

// The handler on the Airwallex HttpClient: inert outside a meter; inside one every call takes a token from the
// shared budget first (none left = the call is not made) and a 429 pauses the worker for Retry-After (capped).
public class AirwallexCallMeterHandlerTests
{
  private sealed class Stub(HttpStatusCode code, TimeSpan? retryAfter = null) : HttpMessageHandler
  {
    public int Sent;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
      this.Sent++;
      var r = new HttpResponseMessage(code);
      if (retryAfter is { } d) r.Headers.RetryAfter = new global::System.Net.Http.Headers.RetryConditionHeaderValue(d);
      return Task.FromResult(r);
    }
  }

  private static HttpClient Client(Stub stub) =>
    new(new AirwallexCallMeterHandler { InnerHandler = stub }) { BaseAddress = new Uri("https://example.invalid/") };

  [Fact]
  public async Task Outside_a_meter_calls_are_never_metered()
  {
    var stub = new Stub(HttpStatusCode.OK);
    (await Client(stub).GetAsync("x")).StatusCode.Should().Be(HttpStatusCode.OK);
    stub.Sent.Should().Be(1);
  }

  [Fact]
  public async Task Each_call_takes_a_token_and_none_left_means_the_call_is_not_made()
  {
    var stub = new Stub(HttpStatusCode.OK);
    var budget = new AutoReconcileKit.Budget { Left = 1 };
    var meter = new GatewayCallMeter(budget, 20, TimeSpan.FromMinutes(15));
    using (GatewayCallMeter.Begin(meter))
    {
      (await Client(stub).GetAsync("x")).StatusCode.Should().Be(HttpStatusCode.OK);
      var second = () => Client(stub).GetAsync("y");
      await second.Should().ThrowAsync<GatewayBudgetExhaustedException>();
    }
    (stub.Sent, meter.Calls, meter.Refused).Should().Be((1, 1, true));
  }

  [Theory]
  [InlineData(30, 30)]
  [InlineData(86400, 900)]
  public async Task A_429_pauses_the_worker_for_retry_after_up_to_the_cap(int retryAfterSeconds, int pausedSeconds)
  {
    var stub = new Stub((HttpStatusCode)429, TimeSpan.FromSeconds(retryAfterSeconds));
    var budget = new AutoReconcileKit.Budget();
    var meter = new GatewayCallMeter(budget, 20, TimeSpan.FromSeconds(900));
    using (GatewayCallMeter.Begin(meter))
      ((int)(await Client(stub).GetAsync("x")).StatusCode).Should().Be(429);
    budget.Pauses.Should().Equal(TimeSpan.FromSeconds(pausedSeconds));
    meter.RateLimited.Should().BeTrue();
    // nothing more from this look
    using (GatewayCallMeter.Begin(meter))
      await ((Func<Task>)(() => Client(stub).GetAsync("y"))).Should().ThrowAsync<GatewayBudgetExhaustedException>();
    stub.Sent.Should().Be(1);
  }

  [Fact]
  public async Task A_429_without_retry_after_pauses_for_a_minute()
  {
    var budget = new AutoReconcileKit.Budget();
    using (GatewayCallMeter.Begin(new GatewayCallMeter(budget, 20, TimeSpan.FromSeconds(900))))
      await Client(new Stub((HttpStatusCode)429)).GetAsync("x");
    budget.Pauses.Should().Equal(TimeSpan.FromSeconds(60));
  }
}
