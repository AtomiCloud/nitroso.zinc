using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using App.StartUp;

namespace App.Modules.Payments.Airwallex;

// What a line or an exception says about a refused gateway call: the error code, the path of the field it is about and
// the request id. The response is free text, so a code or a path that is not known here is "other".
public static class GatewayError
{
  private static readonly HashSet<string> Codes = new(StringComparer.Ordinal)
  {
    "validation_failed", "validation_error", "field_required", "invalid_argument", "bad_request",
    "duplicate_request", "duplicate_request_id", "request_id_duplicate",
    "unauthorized", "credentials_invalid", "credentials_expired", "forbidden", "not_found", "resource_not_found",
    "too_many_requests", "rate_limited", "internal_error", "internal_server_error", "service_unavailable",
    "operation_not_supported", "configuration_error", "invalid_status_for_operation", "insufficient_funds",
    "amount_below_limit", "amount_above_limit", "refund_amount_exceeded",
  };

  // the names of the fields this client sends
  private static readonly HashSet<string> Fields = new(
    new[]
      {
        typeof(AirwallexCreateIntentReq), typeof(AirwallexCreateRefundReq), typeof(AirwallexCreateTransferReq),
        typeof(AirwallexTransferBeneficiary), typeof(AirwallexTransferBankDetails),
      }
      .SelectMany(x => x.GetProperties())
      .Select(x => x.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name)
      .OfType<string>(),
    StringComparer.Ordinal
  );

  public static Known Describe(HttpResponseMessage response, string? body)
  {
    var (code, field) = Read(body);
    return new($"code {code}, field {field}, request id {AirWallexClient.RequestIdOf(response) ?? "none"}");
  }

  private static (string Code, string Field) Read(string? body)
  {
    try
    {
      using var json = JsonDocument.Parse(body ?? string.Empty);
      return (
        Text(json.RootElement, "code", Codes.Contains),
        Text(json.RootElement, "source", x => x.Split('.').All(Fields.Contains))
      );
    }
    catch (Exception e) when (e is JsonException or InvalidOperationException)
    {
      return ("none", "none");
    }
  }

  private static string Text(JsonElement json, string name, Func<string, bool> known) =>
    !json.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ? "none"
    : value.GetString() is { } text && known(text) ? text
    : "other";
}
