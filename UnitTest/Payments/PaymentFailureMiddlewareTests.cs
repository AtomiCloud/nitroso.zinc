using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using App.Modules.Payments.API.V1;
using App.Modules.Payments;
using App.StartUp.Options;
using App.StartUp.Services;
using App.StartUp.Services.Auth;
using Domain.Payment;
using Domain.Withdrawal;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UnitTest.Withdrawals;

namespace UnitTest.Payments;

// Real Kestrel, MVC routing, authorization and rate limiter. Only the identity source and
// money/provider dependencies are fakes; calling an action directly cannot test these gates.
[Collection("deposit diagnosis slots")]
public class PaymentFailureMiddlewareTests
{
  private sealed class HeaderAuth(IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
  {
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
      var sub = Request.Headers["X-User"].ToString();
      if (string.IsNullOrEmpty(sub)) return Task.FromResult(AuthenticateResult.NoResult());
      return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
        new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, sub)], "test")), "test")));
    }
  }

  private static async Task<(WebApplication App, HttpClient Client, Guid Id, AutoReconcileKit.Budget Worker)> Host(
    PaymentFailureEndpointTests.CreditEvidence? credits = null, DepositDiagnosisTestRig? rig = null)
  {
    var b = WebApplication.CreateBuilder();
    b.WebHost.UseUrls("http://127.0.0.1:0");
    b.Services.AddControllers().AddApplicationPart(typeof(PaymentFailureController).Assembly);
    b.Services.AddApiVersioning();
    b.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, HeaderAuth>("test", _ => {});
    b.Services.AddAuthorization();
    b.Services.AddSingleton<IOptionsMonitor<CustomerLimitsOption>>(new AutoReconcileKit.Monitor<CustomerLimitsOption>(new() { ReadRequestsPerMinute = 100 }));
    b.Services.AddCustomerRateLimiter();
    var payment = PaymentFailureEndpointTests.Stored();
    var worker = new AutoReconcileKit.Budget();
    b.Services.AddSingleton<IPaymentService>(new PaymentFailureEndpointTests.Payments(payment));
    rig ??= new DepositDiagnosisTestRig();
    b.Services.AddSingleton<IDepositFailureDiagnosis>(rig.Diagnosis);
    b.Services.AddSingleton<IPaymentCreditEvidence>(credits ?? new PaymentFailureEndpointTests.CreditEvidence());
    b.Services.AddSingleton<IGatewayCallBudget>(worker);
    b.Services.AddSingleton<IOptionsMonitor<AppOption>>(new AutoReconcileKit.Monitor<AppOption>(new()));
    b.Services.AddSingleton<IAuthHelper>(new PaymentFailureEndpointTests.Auth("customer"));
    var app = b.Build();
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseRateLimiter();
    app.MapControllers();
    await app.StartAsync();
    return (app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) }, payment.Principal.Reference.Id, worker);
  }

  private static Task<HttpResponseMessage> Get(HttpClient client, Guid id, string? user = "user-A")
  {
    var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1.0/Payment/id/{id}/failure");
    if (user is not null) request.Headers.Add("X-User", user);
    return client.SendAsync(request);
  }

  [Fact]
  public async Task Diagnosis_requests_never_take_a_worker_token()
  {
    var (app, client, id, worker) = await Host();
    await using var _ = app;
    using var response = await Get(client, id);
    response.StatusCode.Should().Be(HttpStatusCode.OK);
    worker.Takes.Should().Be(0);
  }

  [Fact]
  public async Task A_user_has_only_two_diagnosis_requests_a_minute()
  {
    var (app, client, id, _) = await Host();
    await using var host = app;
    (await Get(client, id)).StatusCode.Should().Be(HttpStatusCode.OK);
    (await Get(client, id)).StatusCode.Should().Be(HttpStatusCode.OK);
    (await Get(client, id)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
  }

  [Fact]
  public async Task Real_authorization_rejects_unsigned_and_cross_customer_requests()
  {
    var rig = new DepositDiagnosisTestRig();
    var (app, client, id, worker) = await Host(rig: rig);
    await using var _ = app;
    (await Get(client, id, null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    (await Get(client, id, "user-B")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    worker.Takes.Should().Be(0);
    rig.Gateway.Requests.Should().BeEmpty();
  }

  [Fact]
  public async Task A_credit_added_after_the_first_request_overrides_a_cached_diagnosis_via_MVC()
  {
    var credits = new PaymentFailureEndpointTests.CreditEvidence();
    var rig = new DepositDiagnosisTestRig();
    var (app, client, id, _) = await Host(credits, rig);
    await using var host = app;
    var first = await Get(client, id);
    (await first.Content.ReadAsStringAsync()).Should().Contain("\"nothingCharged\":true");
    credits.Credited = true;
    var next = await Get(client, id);
    (await next.Content.ReadAsStringAsync()).Should().Contain("\"nothingCharged\":false");
    rig.Gateway.Requests.Should().HaveCount(2);
  }
}
