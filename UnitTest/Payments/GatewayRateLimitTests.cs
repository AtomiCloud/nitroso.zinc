using System.Net;
using System.Net.Http.Headers;
using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.Payment;
using FluentAssertions;

namespace UnitTest.Payments;

// The background jobs' gateway pacing: 429 classification, Retry-After,
// exponential backoff with a retry cap, early stop, spacing, and that a
// non-429 failure is passed through untouched.
public class GatewayRateLimitTests
{
  private sealed class Delays
  {
    public readonly List<TimeSpan> Waits = [];

    public Task Delay(TimeSpan t, CancellationToken ct)
    {
      this.Waits.Add(t);
      return Task.CompletedTask;
    }
  }

  private static readonly GatewayPacing Pacing = new()
  {
    Spacing = TimeSpan.FromMilliseconds(100),
    MaxRetries = 3,
    BaseBackoff = TimeSpan.FromSeconds(1),
    MaxRetryAfter = TimeSpan.FromSeconds(60),
  };

  private static (GatewayCallPacer Pacer, Delays Delays) Make(GatewayPacing? pacing = null)
  {
    var d = new Delays();
    return (new GatewayCallPacer(pacing ?? Pacing, d.Delay), d);
  }

  private static Func<Task<Result<int>>> Answers(params Func<Result<int>>[] answers)
  {
    var i = 0;
    return () => Task.FromResult(answers[Math.Min(i++, answers.Length - 1)]());
  }

  private static Result<int> TooMany(TimeSpan? retryAfter = null) =>
    new GatewayRateLimitedException("429", retryAfter);

  [Fact]
  public void Classification_matches_429_only()
  {
    GatewayRateLimit.IsRateLimited(new GatewayRateLimitedException("x")).Should().BeTrue();
    GatewayRateLimit
      .IsRateLimited(new HttpRequestException("x", null, HttpStatusCode.TooManyRequests))
      .Should()
      .BeTrue();
    GatewayRateLimit.IsRateLimited(new HttpRequestException("x", null, HttpStatusCode.InternalServerError)).Should().BeFalse();
    GatewayRateLimit.IsRateLimited(new HttpRequestException("x")).Should().BeFalse();
    GatewayRateLimit.IsRateLimited(new TimeoutException()).Should().BeFalse();
    GatewayRateLimit.IsRateLimited(null).Should().BeFalse();
  }

  [Fact]
  public void A_rate_limited_exception_is_still_an_HttpRequestException_with_status_429()
  {
    // callers that already handle HttpRequestException see no difference
    Exception e = new GatewayRateLimitedException("Airwallex refund lookup failed (429): x");
    e.Should().BeAssignableTo<HttpRequestException>();
    ((HttpRequestException)e).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    e.Message.Should().Be("Airwallex refund lookup failed (429): x");
  }

  [Fact]
  public void Retry_after_is_read_as_seconds_or_as_a_date()
  {
    var now = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
    var seconds = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
    seconds.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
    AirWallexClient.RetryAfterOf(seconds, now).Should().Be(TimeSpan.FromSeconds(7));

    var date = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
    date.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(12));
    AirWallexClient.RetryAfterOf(date, now).Should().Be(TimeSpan.FromSeconds(12));

    var past = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
    past.Headers.RetryAfter = new RetryConditionHeaderValue(now.AddSeconds(-5));
    AirWallexClient.RetryAfterOf(past, now).Should().Be(TimeSpan.Zero);

    AirWallexClient.RetryAfterOf(new HttpResponseMessage(HttpStatusCode.TooManyRequests), now).Should().BeNull();
  }

  [Fact]
  public async Task A_429_backs_off_1_2_4_seconds_then_stops_and_fails_fast_after()
  {
    var (pacer, delays) = Make();
    var calls = 0;
    var r = await pacer.Call(() =>
    {
      calls++;
      return Task.FromResult(TooMany());
    });

    calls.Should().Be(4, "one call plus 3 retries");
    delays.Waits.Should().Equal(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
    GatewayRateLimit.IsRateLimited(r.FailureOrDefault()).Should().BeTrue();
    pacer.Exhausted.Should().BeTrue();

    // the rest of the run never reaches the gateway again
    var later = 0;
    var next = await pacer.Call(() =>
    {
      later++;
      return Task.FromResult((Result<int>)1);
    });
    later.Should().Be(0);
    GatewayRateLimit.IsRateLimited(next.FailureOrDefault()).Should().BeTrue();
    pacer.GatewayCalls.Should().Be(4);
  }

  [Fact]
  public async Task A_429_that_clears_on_retry_returns_the_answer()
  {
    var (pacer, delays) = Make();
    var r = await pacer.Call(Answers(() => TooMany(), () => TooMany(), () => 42));

    r.Get().Should().Be(42);
    delays.Waits.Should().Equal(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2));
    pacer.Exhausted.Should().BeFalse();
  }

  [Fact]
  public async Task Retry_after_is_honoured_instead_of_the_backoff()
  {
    var (pacer, delays) = Make();
    var r = await pacer.Call(Answers(() => TooMany(TimeSpan.FromSeconds(9)), () => 7));

    r.Get().Should().Be(7);
    delays.Waits.Should().Equal(TimeSpan.FromSeconds(9));
  }

  [Fact]
  public async Task A_retry_after_beyond_the_cap_stops_the_run_without_waiting()
  {
    var (pacer, delays) = Make();
    var calls = 0;
    var r = await pacer.Call(() =>
    {
      calls++;
      return Task.FromResult(TooMany(TimeSpan.FromMinutes(5)));
    });

    calls.Should().Be(1);
    delays.Waits.Should().BeEmpty();
    pacer.Exhausted.Should().BeTrue();
    GatewayRateLimit.IsRateLimited(r.FailureOrDefault()).Should().BeTrue();
  }

  [Fact]
  public async Task A_non_429_failure_is_returned_unchanged_and_not_retried()
  {
    var (pacer, delays) = Make();
    var boom = new HttpRequestException("boom", null, HttpStatusCode.InternalServerError);
    var calls = 0;
    var r = await pacer.Call(() =>
    {
      calls++;
      return Task.FromResult((Result<int>)boom);
    });

    calls.Should().Be(1);
    r.FailureOrDefault().Should().BeSameAs(boom);
    delays.Waits.Should().BeEmpty();
    pacer.Exhausted.Should().BeFalse();
  }

  [Fact]
  public async Task Sequential_lookups_are_spaced_but_the_first_is_not()
  {
    var (pacer, delays) = Make();
    for (var i = 0; i < 3; i++)
      (await pacer.Call(() => Task.FromResult((Result<int>)i))).IsSuccess().Should().BeTrue();

    delays.Waits.Should().Equal(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100));
  }

  [Fact]
  public async Task No_pacing_is_exactly_the_old_behaviour()
  {
    var (pacer, delays) = Make(GatewayPacing.None);
    var calls = 0;
    var r = await pacer.Call(() =>
    {
      calls++;
      return Task.FromResult(TooMany());
    });
    var next = await pacer.Call(() =>
    {
      calls++;
      return Task.FromResult((Result<int>)1);
    });

    calls.Should().Be(2, "no retry, and no fail-fast for the next call");
    delays.Waits.Should().BeEmpty();
    GatewayRateLimit.IsRateLimited(r.FailureOrDefault()).Should().BeTrue();
    next.Get().Should().Be(1);
    pacer.Exhausted.Should().BeFalse();
  }

  [Fact]
  public async Task A_zero_retry_after_still_waits_the_spacing_and_a_longer_one_is_kept()
  {
    var (pacer, delays) = Make();
    var r = await pacer.Call(Answers(() => TooMany(TimeSpan.Zero), () => TooMany(TimeSpan.FromSeconds(5)), () => 1));

    r.Get().Should().Be(1);
    delays.Waits.Should().Equal(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));
  }
}
