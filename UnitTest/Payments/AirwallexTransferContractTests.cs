using System.Net;
using System.Text;
using System.Text.Json;
using App.Modules.Payments.Airwallex;
using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Payments;

// Contract for the PayNow payout call. The body below is the exact shape
// Airwallex's POST /transfers/validate accepted on the BB account under
// x-api-version 2024-09-27, 2026-02-27 and 2026-08-21 (2026-12-18). Without
// the version header (account default, older than 2024-09-27) the same body
// was rejected by transfers/create: "field [currency] is required".
public class AirwallexTransferContractTests
{
  private sealed class Recorder : HttpMessageHandler
  {
    public readonly List<(HttpMethod Method, string Path, string? Version, string? Body)> Calls = [];
    public string Response = """{"id":"tr_1","request_id":"r-1","status":"PROCESSING"}""";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
      var version = request.Headers.TryGetValues("x-api-version", out var v) ? v.Single() : null;
      var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
      this.Calls.Add((request.Method, request.RequestUri!.PathAndQuery, version, body));
      var path = request.RequestUri!.AbsolutePath;
      var res = path.StartsWith("/api/v1/transfers") && request.Method == HttpMethod.Get && request.RequestUri.Query.Contains("request_id")
        ? """{"items":[{"id":"tr_1","request_id":"r-1","status":"PAID"}]}"""
        : path.Contains("payment_intents") ? """{"id":"int_1","status":"SUCCEEDED","captured_amount":1}""" : this.Response;
      return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(res, Encoding.UTF8, "application/json") };
    }
  }

  private sealed class Factory(HttpMessageHandler h) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new(h, disposeHandler: false) { BaseAddress = new Uri("https://gateway.test/") };
  }

  private sealed class TokenAuth : IGatewayAuthenticator
  {
    public Task<Result<string>> GetToken() => Task.FromResult("token".ToResult());
  }

  private static (AirWallexClient Client, Recorder Rec) Make()
  {
    var rec = new Recorder();
    return (new AirWallexClient(new Factory(rec), new TokenAuth(), NullLogger<AirWallexClient>.Instance), rec);
  }

  private static AirwallexCreateTransferReq Request() =>
    AirwallexPayoutGateway.BuildRequest(new PayoutRequest
    {
      RequestId = "6cd344e4-73e0-40a9-9500-dc96697a467e-2",
      Amount = 1.00m,
      PayNowNumber = "+65 8000 0000",
      PayeeName = "TAN AH KOW",
      Reference = "BUNNYBOOKER WITHDRAWAL $1.00 MINUS 0% FEES 6cd344e4-73e0-40a9-9500-dc96697a467e",
      Remarks = "BUNNYBOOKER WITHDRAWAL $1.00 MINUS 0% FEES 6cd344e4-73e0-40a9-9500-dc96697a467e",
    });

  [Fact]
  public async Task Create_transfer_pins_the_api_version_and_sends_the_validated_body_exactly()
  {
    var (client, rec) = Make();
    (await client.CreateTransfer(Request())).IsSuccess().Should().BeTrue();

    var call = rec.Calls.Single();
    call.Method.Should().Be(HttpMethod.Post);
    call.Path.Should().Be("/api/v1/transfers/create");
    call.Version.Should().Be("2026-02-27");
    AirWallexClient.TransferApiVersion.Should().Be("2026-02-27");

    var expected = """
      {"request_id":"6cd344e4-73e0-40a9-9500-dc96697a467e-2","source_currency":"SGD","transfer_currency":"SGD",
       "transfer_amount":1.00,"transfer_method":"LOCAL","reason":"business_expenses",
       "remarks":"BUNNYBOOKER WITHDRAWAL $1.00 MINUS 0% FEES 6cd344e4-73e0-40a9-9500-dc96697a467e",
       "reference":"BUNNYBOOKER WITHDRAWAL $1.00 MINUS 0% FEES 6cd344e4-73e0-40a9-9500-dc96697a467e",
       "beneficiary":{"entity_type":"PERSONAL","bank_details":{"local_clearing_system":"FAST","account_name":"TAN AH KOW",
         "account_currency":"SGD","bank_country_code":"SG","account_routing_type1":"phone_number","account_routing_value1":"+65-80000000"}}}
      """;
    Canon(call.Body!).Should().Be(Canon(expected));
  }

  [Fact]
  public async Task Transfer_lookups_use_the_same_pinned_version()
  {
    var (client, rec) = Make();
    (await client.GetTransfer("tr_1")).IsSuccess().Should().BeTrue();
    (await client.GetTransferByRequestId("r-1")).IsSuccess().Should().BeTrue();
    rec.Calls.Should().HaveCount(2).And.OnlyContain(c => c.Version == "2026-02-27");
  }

  [Fact]
  public async Task Deposit_calls_keep_the_account_default_version()
  {
    var (client, rec) = Make();
    await client.GetPaymentIntent("int_1");
    rec.Calls.Should().NotBeEmpty().And.OnlyContain(c => c.Version == null);
  }

  [Theory]
  [InlineData("80000000")]
  [InlineData("+6580000000")]
  [InlineData("+65-80000000")]
  [InlineData("+65 8000 0000")]
  [InlineData("6580000000")]
  [InlineData(" 8000-0000 ")]
  public void PayNow_number_is_always_sent_as_plus65_dash_8_digits(string stored) =>
    AirwallexPayoutGateway.ToPayNowId(stored).Should().Be("+65-80000000");

  [Theory]
  [InlineData("53312345K")]
  [InlineData("T12AB3456C")]
  [InlineData("9123 4567 (mum)")]
  [InlineData("912345678")]
  [InlineData("1234567")]
  public void Anything_but_a_clean_SG_mobile_is_sent_unchanged_so_the_gateway_rejects_it(string stored) =>
    AirwallexPayoutGateway.ToPayNowId(stored).Should().Be(stored);

  [Fact]
  public async Task Refund_calls_keep_the_account_default_version()
  {
    var (client, rec) = Make();
    await client.GetRefund("rf_1");
    rec.Calls.Should().NotBeEmpty().And.OnlyContain(c => c.Version == null);
  }

  // property order and whitespace don't matter to Airwallex; values and names do
  private static string Canon(string json)
  {
    using var doc = JsonDocument.Parse(json);
    return Write(doc.RootElement);
    static string Write(JsonElement e) => e.ValueKind switch
    {
      JsonValueKind.Object => "{" + string.Join(",", e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
        .Select(p => JsonSerializer.Serialize(p.Name) + ":" + Write(p.Value))) + "}",
      JsonValueKind.Array => "[" + string.Join(",", e.EnumerateArray().Select(Write)) + "]",
      JsonValueKind.Number => e.GetDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture),
      JsonValueKind.String => JsonSerializer.Serialize(e.GetString(), new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
      _ => e.GetRawText(),
    };
  }
}
