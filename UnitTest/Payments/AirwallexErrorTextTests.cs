using System.Net;
using System.Text;
using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.Exceptions;
using Microsoft.Extensions.Logging;
using UnitTest.Telemetry;

namespace UnitTest.Payments;

// A refused call is described by status, error code, field path and request id; the response is free text and stays out
// of the lines and of the returned error.
public class AirwallexErrorTextTests
{
  internal const string Refusal =
    """{"code":"validation_failed","message":"field-name at field-number","source":"beneficiary.bank_details.account_routing_value1","details":{"x":"field-note"}}""";

  private sealed class Answer(HttpStatusCode status, string body) : HttpMessageHandler, IHttpClientFactory, IGatewayAuthenticator
  {
    public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("https://gateway.test/") };

    public Task<Result<string>> GetToken() => Task.FromResult("token".ToResult());

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
      response.Headers.Add("x-request-id", "request-1");
      return Task.FromResult(response);
    }
  }

  private static async Task<(Exception? Failure, string Lines)> Call(string call, HttpStatusCode status, string body)
  {
    using var capture = new LogCapture();
    using var factory = LoggerFactory.Create(x => x.AddProvider(capture));
    var failure = await Refused(call, status, body, factory);
    return (failure, string.Join('\n', capture.Lines.Select(x => x.Text)));
  }

  internal static async Task<Exception?> Refused(string call, HttpStatusCode status, string body, ILoggerFactory factory)
  {
    using var answer = new Answer(status, body);
    var client = new AirWallexClient(answer, answer, factory.CreateLogger<AirWallexClient>());
    try
    {
      return call switch
      {
        "transfer" => (await client.CreateTransfer(new() { RequestId = "r-1" })).FailureOrDefault(),
        "refund" => (await client.CreateRefund(new() { RequestId = "r-1", PaymentIntentId = "i-1", Amount = 1, Reason = "r" })).FailureOrDefault(),
        "intent" => (await client.CreateIntent(new() { RequestId = Guid.Empty, Amount = 1, Currency = "SGD", MerchantOrderId = Guid.Empty })).FailureOrDefault(),
        "refund lookup" => (await client.GetRefund("r-1")).FailureOrDefault(),
        "balances" => (await client.GetCurrentBalances()).FailureOrDefault(),
        _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
      };
    }
    catch (HttpRequestException e)
    {
      return e;
    }
  }

  [Theory]
  [InlineData("transfer")]
  [InlineData("refund")]
  [InlineData("intent")]
  [InlineData("refund lookup")]
  [InlineData("balances")]
  public async Task A_refused_call_names_the_code_and_not_the_response(string call)
  {
    var (failure, lines) = await Call(call, HttpStatusCode.BadRequest, Refusal);

    lines.Should().Contain("validation_failed").And.Contain("beneficiary.bank_details.account_routing_value1").And.Contain("request-1");
    failure.Should().NotBeNull();
    (lines + failure + (failure as RefundCreateFailedException)?.Diagnostic).Should().NotContain("field-");
  }

  [Fact]
  public async Task A_refused_transfer_keeps_its_classification()
  {
    var (refused, _) = await Call("transfer", HttpStatusCode.BadRequest, Refusal);
    refused.Should().BeOfType<PayoutRejectedException>().Which.Message.Should().Be(
      "Airwallex rejected the transfer (400): code validation_failed, field beneficiary.bank_details.account_routing_value1, request id request-1");

    var (unclear, _) = await Call("transfer", HttpStatusCode.InternalServerError, "field-note");
    unclear.Should().BeOfType<HttpRequestException>().Which.Message.Should().Be(
      "Airwallex transfer creation failed (500): code unknown, field none, request id request-1");
  }

  [Fact]
  public async Task A_refused_refund_says_the_same_in_its_diagnostic()
  {
    var (refused, _) = await Call("refund", HttpStatusCode.BadRequest, Refusal);
    refused.Should().BeOfType<RefundCreateFailedException>().Which.Diagnostic.Should().Be(
      "Airwallex rejected the refund (HTTP 400): code validation_failed, field beneficiary.bank_details.account_routing_value1, request id request-1");
  }

  [Theory]
  [InlineData("field-note")]
  [InlineData("[]")]
  [InlineData("""{"code":"Field Note","source":"+65 80000000"}""")]
  [InlineData("""{"code":"80000000","source":"field-mail@example.invalid"}""")]
  [InlineData("""{"code":11,"source":{"x":1}}""")]
  public void Anything_that_is_not_a_code_or_a_path_is_left_out(string body)
  {
    using var response = new HttpResponseMessage(HttpStatusCode.BadRequest);
    GatewayError.Describe(response, body).Should().Be("code unknown, field none, request id none");
  }
}
