using System.Net;
using System.Security.Claims;
using App.StartUp.Options;
using App.StartUp.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace UnitTest.StartUp;

// A browser app (argon) can only read a response header the CORS policy exposes. Retry-After is how a 429
// (the customer rate limit) says when to come back, so every policy exposes it. The real wiring runs on a
// loopback Kestrel in the same order as Server.cs: CORS, authentication, rate limiter.
public class CorsExposedHeadersTests
{
  private sealed class Fixed(CustomerLimitsOption v) : IOptionsMonitor<CustomerLimitsOption>
  {
    public CustomerLimitsOption CurrentValue => v;
    public CustomerLimitsOption Get(string? name) => v;
    public IDisposable? OnChange(Action<CustomerLimitsOption, string?> listener) => null;
  }

  private static async Task<(WebApplication App, HttpClient Client)> Host(CorsOption cors)
  {
    var builder = WebApplication.CreateBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Services.AddSingleton<IOptionsMonitor<CustomerLimitsOption>>(new Fixed(new CustomerLimitsOption { CreateRequestsPerMinute = 1, ReadRequestsPerMinute = 1 }));
    builder.Services.AddCustomerRateLimiter();
    builder.Services.AddCorsService([cors]);
    var app = builder.Build();
    app.UseCors(cors.Name);
    app.Use((c, n) =>
    {
      c.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "user-A")], "test"));
      return n();
    });
    app.UseRateLimiter();
    app.MapGet("/read", () => "ok").RequireRateLimiting(RateLimitPolicies.Read);
    await app.StartAsync();
    return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
  }

  private static Task<HttpResponseMessage> Read(HttpClient c)
  {
    var req = new HttpRequestMessage(HttpMethod.Get, "/read");
    req.Headers.Add("Origin", "https://argon.example");
    return c.SendAsync(req);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task A_429_to_a_browser_origin_exposes_Retry_After(bool restrictedPolicy)
  {
    var cors = restrictedPolicy
      ? new CorsOption { Name = "Argon", Origins = ["https://argon.example"], Headers = ["authorization", "content-type"], Methods = ["GET"] }
      : new CorsOption { Name = "AllowAll", PreflightMaxAge = 600 };
    var (app, client) = await Host(cors);
    await using var _ = app;

    (await Read(client)).StatusCode.Should().Be(HttpStatusCode.OK);
    var limited = await Read(client);

    limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    limited.Headers.RetryAfter.Should().NotBeNull();
    limited.Headers.TryGetValues("Access-Control-Allow-Origin", out var origin).Should().BeTrue("the 429 is a CORS response");
    origin.Should().NotBeEmpty();
    limited.Headers.TryGetValues("Access-Control-Expose-Headers", out var exposed).Should().BeTrue();
    string.Join(",", exposed!).Split(',', StringSplitOptions.TrimEntries).Should().Contain("Retry-After", "argon reads it to wait out the limit");
  }

  [Fact]
  public async Task Retry_After_is_exposed_on_a_successful_response_too()
  {
    var (app, client) = await Host(new CorsOption { Name = "AllowAll" });
    await using var _ = app;

    var ok = await Read(client);

    ok.StatusCode.Should().Be(HttpStatusCode.OK);
    ok.Headers.GetValues("Access-Control-Expose-Headers").SelectMany(h => h.Split(',', StringSplitOptions.TrimEntries))
      .Should().Contain("Retry-After");
  }
}
