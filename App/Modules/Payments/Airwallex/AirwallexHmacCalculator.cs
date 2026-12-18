using System.Security.Cryptography;
using System.Text;
using App.StartUp.Options;
using CSharp_Result;
using Microsoft.Extensions.Options;

namespace App.Modules.Payments.Airwallex;

public class AirwallexHmacCalculator(IOptions<PaymentOption> o)
{
  public Result<string> Compute(string timestamp, string payload) =>
    Compute(timestamp, Encoding.UTF8.GetBytes(payload));

  // Airwallex signs the x-timestamp value followed by the RAW request body
  // bytes, exactly as sent. Never feed this a re-serialized body: key order,
  // whitespace, escapes and number formats would change the digest.
  public Result<string> Compute(string timestamp, ReadOnlySpan<byte> rawBody)
  {
    var key = o.Value.Airwallex.WebhookKey;
    using var hmacsha256 = new HMACSHA256(Encoding.UTF8.GetBytes(key));
    var stamp = Encoding.UTF8.GetBytes(timestamp);
    var message = new byte[stamp.Length + rawBody.Length];
    stamp.CopyTo(message, 0);
    rawBody.CopyTo(message.AsSpan(stamp.Length));
    return Convert.ToHexString(hmacsha256.ComputeHash(message)).ToLower();
  }
}
