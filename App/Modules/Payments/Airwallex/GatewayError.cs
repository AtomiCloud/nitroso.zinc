using System.Text.Json;
using System.Text.RegularExpressions;

namespace App.Modules.Payments.Airwallex;

// What a line or an exception says about a refused gateway call: the error code, the path of the field it is about and
// the request id. The response itself is free text and stays out.
public static partial class GatewayError
{
  public static string Describe(HttpResponseMessage response, string? body)
  {
    var (code, field) = Read(body);
    return $"code {code ?? "unknown"}, field {field ?? "none"}, request id {AirWallexClient.RequestIdOf(response) ?? "none"}";
  }

  private static (string? Code, string? Field) Read(string? body)
  {
    try
    {
      using var json = JsonDocument.Parse(body ?? string.Empty);
      return (Text(json.RootElement, "code", Code()), Text(json.RootElement, "source", Field()));
    }
    catch (Exception e) when (e is JsonException or InvalidOperationException)
    {
      return (null, null);
    }
  }

  private static string? Text(JsonElement json, string name, Regex shape) =>
    json.TryGetProperty(name, out var value)
    && value.ValueKind == JsonValueKind.String
    && value.GetString() is { Length: <= 128 } text
    && shape.IsMatch(text)
      ? text
      : null;

  // validation_failed
  [GeneratedRegex(@"\A[a-z]+[0-9]?(_[a-z]+[0-9]?)*\z")]
  private static partial Regex Code();

  // beneficiary.bank_details.account_routing_value1, items[0].amount
  [GeneratedRegex(@"\A[a-z]+[0-9]?(_[a-z]+[0-9]?)*(\[[0-9]{1,3}\])?(\.[a-z]+[0-9]?(_[a-z]+[0-9]?)*(\[[0-9]{1,3}\])?)*\z")]
  private static partial Regex Field();
}
