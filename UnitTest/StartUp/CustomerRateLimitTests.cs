using System.Net;
using System.Reflection;
using App.Modules.Payments.API.V1;
using App.Modules.Withdrawals.API.V1;
using App.StartUp.Options;
using App.StartUp.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using System.Security.Claims;

namespace UnitTest.StartUp;

// Abuse review #12: a per-account request limit on the create / quote / sync endpoints. The
// real limiter wiring (AddCustomerRateLimiter) runs on a loopback Kestrel with a stand-in
// authentication step, and the money endpoints are checked to carry the policies.
public class CustomerRateLimitTests
{
  private sealed class Fixed(CustomerLimitsOption v) : IOptionsMonitor<CustomerLimitsOption>
  {
    public CustomerLimitsOption CurrentValue => v;
    public CustomerLimitsOption Get(string? name) => v;
    public IDisposable? OnChange(Action<CustomerLimitsOption, string?> listener) => null;
  }

  private static async Task<(WebApplication App, HttpClient Client)> Host(CustomerLimitsOption limits)
  {
    var builder = WebApplication.CreateBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Services.AddSingleton<IOptionsMonitor<CustomerLimitsOption>>(new Fixed(limits));
    builder.Services.AddCustomerRateLimiter();
    var app = builder.Build();
    // stand-in for JWT authentication: the caller is the X-User header
    app.Use((c, n) =>
    {
      var user = c.Request.Headers["X-User"].ToString();
      c.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, user)], "test"));
      return n();
    });
    app.UseRateLimiter();
    app.MapPost("/create", () => "ok").RequireRateLimiting(RateLimitPolicies.Create);
    app.MapGet("/read", () => "ok").RequireRateLimiting(RateLimitPolicies.Read);
    app.MapGet("/free", () => "ok");
    await app.StartAsync();
    var address = app.Urls.First();
    return (app, new HttpClient { BaseAddress = new Uri(address) });
  }

  private static async Task<HttpResponseMessage> Call(HttpClient c, string user, string path)
  {
    var req = new HttpRequestMessage(path == "/create" ? HttpMethod.Post : HttpMethod.Get, path);
    req.Headers.Add("X-User", user);
    return await c.SendAsync(req);
  }

  [Fact]
  public async Task One_account_is_limited_per_minute_and_other_accounts_are_not_affected()
  {
    var (app, client) = await Host(new CustomerLimitsOption { CreateRequestsPerMinute = 3, ReadRequestsPerMinute = 5 });
    await using var _ = app;
    for (var i = 0; i < 3; i++)
      (await Call(client, "user-A", "/create")).StatusCode.Should().Be(HttpStatusCode.OK);

    var limited = await Call(client, "user-A", "/create");
    limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    limited.Headers.RetryAfter.Should().NotBeNull();
    (await limited.Content.ReadAsStringAsync()).Should().Contain("rate_limited");

    (await Call(client, "user-B", "/create")).StatusCode.Should().Be(HttpStatusCode.OK);
  }

  [Fact]
  public async Task Create_and_read_budgets_are_separate_and_unmarked_endpoints_are_free()
  {
    var (app, client) = await Host(new CustomerLimitsOption { CreateRequestsPerMinute = 1, ReadRequestsPerMinute = 2 });
    await using var _ = app;
    (await Call(client, "user-A", "/create")).StatusCode.Should().Be(HttpStatusCode.OK);
    (await Call(client, "user-A", "/create")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    (await Call(client, "user-A", "/read")).StatusCode.Should().Be(HttpStatusCode.OK);
    (await Call(client, "user-A", "/read")).StatusCode.Should().Be(HttpStatusCode.OK);
    (await Call(client, "user-A", "/read")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    for (var i = 0; i < 20; i++)
      (await Call(client, "user-A", "/free")).StatusCode.Should().Be(HttpStatusCode.OK);
  }

  [Theory]
  [InlineData(typeof(PaymentController), "CreatePayment", RateLimitPolicies.Create)]
  [InlineData(typeof(WithdrawalController), "Create", RateLimitPolicies.Create)]
  [InlineData(typeof(WithdrawalController), "CreatePieces", RateLimitPolicies.Create)]
  [InlineData(typeof(WithdrawalController), "Quote", RateLimitPolicies.Read)]
  [InlineData(typeof(WithdrawalController), "Pieces", RateLimitPolicies.Read)]
  [InlineData(typeof(WithdrawalController), "Sources", RateLimitPolicies.Read)]
  [InlineData(typeof(WithdrawalController), "Refundable", RateLimitPolicies.Read)]
  public void The_customer_money_endpoints_carry_their_policy(Type controller, string action, string policy)
  {
    var method = controller.GetMethod(action, BindingFlags.Public | BindingFlags.Instance)!;
    method.GetCustomAttribute<EnableRateLimitingAttribute>()!.PolicyName.Should().Be(policy);
  }
}
