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
      response.Headers.Add("x-request-id", "0123456789abcdef0123456789abcdef");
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

    lines.Should().Contain("validation_failed").And.Contain("beneficiary.bank_details.account_routing_value1").And.Contain("0123456789abcdef0123456789abcdef");
    failure.Should().NotBeNull();
    (lines + failure + (failure as RefundCreateFailedException)?.Diagnostic).Should().NotContain("field-");
  }

  [Fact]
  public async Task A_refused_transfer_keeps_its_classification()
  {
    var (refused, _) = await Call("transfer", HttpStatusCode.BadRequest, Refusal);
    refused.Should().BeOfType<PayoutRejectedException>().Which.Message.Should().Be(
      "Airwallex rejected the transfer (400): code validation_failed, field beneficiary.bank_details.account_routing_value1, request id 0123456789abcdef0123456789abcdef");

    var (unclear, _) = await Call("transfer", HttpStatusCode.InternalServerError, "field-note");
    unclear.Should().BeOfType<HttpRequestException>().Which.Message.Should().Be(
      "Airwallex transfer creation failed (500): code none, field none, request id 0123456789abcdef0123456789abcdef");
  }

  [Fact]
  public async Task A_refused_refund_says_the_same_in_its_diagnostic()
  {
    var (refused, _) = await Call("refund", HttpStatusCode.BadRequest, Refusal);
    refused.Should().BeOfType<RefundCreateFailedException>().Which.Diagnostic.Should().Be(
      "Airwallex rejected the refund (HTTP 400): code validation_failed, field beneficiary.bank_details.account_routing_value1, request id 0123456789abcdef0123456789abcdef");
  }

  [Theory]
  [InlineData("field-note", "code none, field none")]
  [InlineData("[]", "code none, field none")]
  [InlineData("""{"code":11,"source":{"x":1}}""", "code none, field none")]
  [InlineData("""{"code":"field_note","source":"field.note"}""", "code other, field other")]
  [InlineData("""{"code":"80000000","source":"beneficiary.field"}""", "code other, field other")]
  [InlineData("""{"code":"validation_failed","source":"transfer_amount"}""", "code validation_failed, field transfer_amount")]
  [InlineData("""{"code":"validation_failed","source":"amount.reason.remarks"}""", "code validation_failed, field other")]
  public void A_code_or_a_path_that_is_not_known_is_left_out(string body, string expected)
  {
    using var response = new HttpResponseMessage(HttpStatusCode.BadRequest);
    response.Headers.Add("x-request-id", "8123456781234567");
    var error = GatewayError.Describe(response, body);
    // the request id is for the console and the exception, not for the export
    error.Text.Should().Be(expected);
    error.ToString().Should().Be($"{expected}, request id 8123456781234567");
  }
}
