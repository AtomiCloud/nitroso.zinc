using System.Text.Json;
using App.Modules.Common;
using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.Payment;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Payments;

public class DepositFailureTests
{
  [Theory]
  [InlineData("fraud_rejected", "risk_declined", DepositFailureReason.RiskBlocked)]
  [InlineData(null, "risk_declined", DepositFailureReason.RiskBlocked)]
  [InlineData("FRAUD_REJECTED", null, DepositFailureReason.RiskBlocked)]
  [InlineData("authorization_failed", "issuer_declined", DepositFailureReason.BankDeclined)]
  [InlineData(null, "insufficient_funds", DepositFailureReason.BankDeclined)]
  [InlineData(null, "do_not_honor", DepositFailureReason.BankDeclined)]
  [InlineData("authentication_failed", "issuer_declined", DepositFailureReason.AuthenticationFailed)]
  [InlineData(null, "authentication_declined", DepositFailureReason.AuthenticationFailed)]
  [InlineData(null, "3ds_cancelled", DepositFailureReason.AuthenticationFailed)]
  [InlineData("provider_unavailable", null, DepositFailureReason.Unknown)]
  [InlineData("authorization_failed", null, DepositFailureReason.Unknown)]
  [InlineData("capture_failed", null, DepositFailureReason.Unknown)]
  [InlineData(null, "some future code", DepositFailureReason.Unknown)]
  public void Maps_only_known_codes(string? failure, string? detail, DepositFailureReason expected)
  {
    var intent = Failed();
    intent.LatestPaymentAttempt!.FailureCode = failure;
    intent.LatestPaymentAttempt.FailureDetails = new() { Code = detail };
    AirwallexDepositFailure.Reason(intent).Should().Be(expected);
    AirwallexDepositFailure.NothingCharged(intent).Should().BeTrue();
  }

  [Theory]
  [InlineData("CANCELLED")]
  [InlineData("EXPIRED")]
  public void Cancelled_without_an_attempt(string status)
  {
    var intent = new AirwallexPaymentIntentRes { Status = status, CapturedAmount = 0m };
    AirwallexDepositFailure.Reason(intent).Should().Be(DepositFailureReason.Cancelled);
    AirwallexDepositFailure.NothingCharged(intent).Should().BeTrue();
  }

  [Theory]
  [InlineData("SUCCEEDED", "FAILED", 0)]
  [InlineData("REQUIRES_PAYMENT_METHOD", "PAID", 0)]
  [InlineData("REQUIRES_PAYMENT_METHOD", "SETTLED", 0)]
  [InlineData("REQUIRES_PAYMENT_METHOD", "FAILED", 1)]
  public void Money_evidence_overrides_old_failure_codes(string status, string attemptStatus, decimal captured)
  {
    var intent = Failed();
    intent.Status = status;
    intent.CapturedAmount = captured;
    intent.LatestPaymentAttempt!.Status = attemptStatus;
    AirwallexDepositFailure.NothingCharged(intent).Should().BeFalse();
    AirwallexDepositFailure.Reason(intent).Should().Be(DepositFailureReason.Unknown);
  }

  [Fact]
  public void Missing_capture_or_inflight_attempt_is_not_a_no_charge_promise()
  {
    var missing = JsonSerializer.Deserialize<AirwallexPaymentIntentRes>("""
      {"status":"REQUIRES_PAYMENT_METHOD","latest_payment_attempt":{"status":"FAILED","failure_code":"fraud_rejected",
       "failure_details":{"code":"risk_declined","message":"RAW PRIVATE TEXT","details":{"card":"PRIVATE"}}}}
      """)!;
    AirwallexDepositFailure.Reason(missing).Should().Be(DepositFailureReason.RiskBlocked);
    AirwallexDepositFailure.NothingCharged(missing).Should().BeFalse();
    var waiting = Failed();
    waiting.LatestPaymentAttempt!.Status = "AUTHORIZED";
    AirwallexDepositFailure.NothingCharged(waiting).Should().BeFalse();
  }

  [Fact]
  public async Task Existing_reader_gets_the_real_staging_shape_and_returns_only_safe_diagnosis()
  {
    var handler = new Handler();
    var client = new AirWallexClient(new Factory(handler), new Auth(), NullLogger<AirWallexClient>.Instance);
    var result = await new AirwallexPaymentIntentReader(client).Read("int_own");
    result.IsSuccess().Should().BeTrue();
    result.Get()!.FailureReason.Should().Be(DepositFailureReason.RiskBlocked);
    result.Get()!.NothingCharged.Should().BeTrue();
    handler.Calls.Should().Be(1);
  }

  private sealed class Handler : HttpMessageHandler
  {
    public int Calls;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
      Calls++;
      request.Method.Should().Be(HttpMethod.Get);
      request.RequestUri!.AbsolutePath.Should().Be("/api/v1/pa/payment_intents/int_own");
      return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
      {
        Content = new StringContent("""
          {"id":"int_own","status":"REQUIRES_PAYMENT_METHOD","captured_amount":0,
           "latest_payment_attempt":{"status":"FAILED","failure_code":"fraud_rejected",
             "failure_details":{"code":"risk_declined","message":"PRIVATE PROVIDER TEXT","details":{"card":"PRIVATE"}}}}
          """),
      });
    }
  }

  private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new(new AirwallexCallMeterHandler { InnerHandler = handler }, false)
      { BaseAddress = new Uri("https://gateway.test/") };
  }

  [Fact]
  public async Task An_exhausted_shared_budget_sends_no_provider_request()
  {
    var handler = new Handler();
    var client = new AirWallexClient(new Factory(handler), new Auth(), NullLogger<AirWallexClient>.Instance);
    var budget = new UnitTest.Withdrawals.AutoReconcileKit.Budget { Left = 0 };
    using var meter = GatewayCallMeter.Begin(new GatewayCallMeter(budget, 20, TimeSpan.FromSeconds(60)));
    var result = await new AirwallexPaymentIntentReader(client).Read("int_own");
    result.IsFailure().Should().BeTrue();
    handler.Calls.Should().Be(0);
  }

  private sealed class Auth : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() => Task.FromResult("test-token".ToResult());
  }

  private static AirwallexPaymentIntentRes Failed() => new()
  {
    Id = "int_test", Status = "REQUIRES_PAYMENT_METHOD", CapturedAmount = 0m,
    LatestPaymentAttempt = new() { Status = "FAILED", FailureCode = "fraud_rejected" },
  };
}
