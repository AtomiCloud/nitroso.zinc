using App.Modules.Payments.Airwallex;
using App.Modules.System;
using App.StartUp.Options;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;

namespace UnitTest;

public class UnitTest1(ITestOutputHelper output)
{
  [Fact]
  public void CheckEnryptor()
  {
    var option = new EncryptionOption { Secret = "1234567812345678" };

    var o = Options.Create(option);
    var encryptor = new Encryptor(o);

    var a = encryptor.Encrypt("we love the world");

    output.WriteLine(a);

    var d = encryptor.Decrypt(a);

    d.Should().Be("we love the world");
  }

  [Fact]
  public void CheckAirwallexHmacCalculator()
  {
    var option = new PaymentOption
    {
      Airwallex = new AirwallexOption
      {
        WebhookKey = "",
        ApiKey = "",
        BaseAddress = "",
        ClientId = "",
      },
    };

    var o = Options.Create(option);

    var calculator = new AirwallexHmacCalculator(o);

    var sig = calculator
      .Compute(
        "1704067200000",
        "{\"id\":\"evt_00000000000000000000000000\",\"name\":\"payment_intent.requires_payment_method\",\"account_id\":\"acct_0000000000000000000000\",\"accountId\":\"acct_0000000000000000000000\",\"data\":{\"object\":{\"amount\":5,\"base_amount\":5,\"base_currency\":\"SGD\",\"captured_amount\":0,\"created_at\":\"2024-01-01T00:00:00+0000\",\"currency\":\"SGD\",\"descriptor\":\"BunnyBooker\",\"id\":\"int_0000000000000000000\",\"merchant_order_id\":\"00000000-0000-0000-0000-000000000000\",\"request_id\":\"00000000-0000-0000-0000-000000000000\",\"status\":\"REQUIRES_PAYMENT_METHOD\",\"updated_at\":\"2024-01-01T00:00:00+0000\"}},\"created_at\":\"2024-01-01T00:00:00+0000\",\"createdAt\":\"2024-01-01T00:00:00+0000\",\"version\":\"2023-10-01\",\"sourceId\":\"int_0000000000000000000\"}"
      )
      .SuccessOrDefault();

    // HMAC-SHA256 of timestamp+payload with the empty WebhookKey configured
    // above (verified independently). The previous constant (b1955bb1…) could
    // only have been produced with a real webhook key that was later redacted
    // from this file, so the assertion could never pass as committed.
    sig.Should().Be("f64eb68d8d011517e5c3e37c5fe98162a625a067a0430dca5a5fd3cb974b821b");
  }
}
