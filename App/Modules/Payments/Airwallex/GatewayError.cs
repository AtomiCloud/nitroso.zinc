using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using App.StartUp;

namespace App.Modules.Payments.Airwallex;

// What a line or an exception says about a refused gateway call: the error code and the path of the field it is about.
// The response is free text, so a code or a path that is not known here is "other". The request id of the gateway is in
// the console and in the exception, for a support ticket; it is not exported.
public sealed class GatewayError : SafeText
{
  private readonly string? requestId;

  private GatewayError(string code, string field, string? requestId) : base($"code {code}, field {field}") => this.requestId = requestId;

  public override string ToString() => $"{this.Text}, request id {this.requestId ?? "none"}";

  private static readonly HashSet<string> Codes = new(StringComparer.Ordinal)
  {
    "validation_failed", "validation_error", "field_required", "invalid_argument", "bad_request",
    "duplicate_request", "duplicate_request_id", "request_id_duplicate",
    "unauthorized", "credentials_invalid", "credentials_expired", "forbidden", "not_found", "resource_not_found",
    "too_many_requests", "rate_limited", "internal_error", "internal_server_error", "service_unavailable",
    "operation_not_supported", "configuration_error", "invalid_status_for_operation", "insufficient_funds",
    "amount_below_limit", "amount_above_limit", "refund_amount_exceeded",
  };

  // the paths of the fields this client sends
  private static readonly HashSet<string> Fields = new(
    new[] { typeof(AirwallexCreateIntentReq), typeof(AirwallexCreateRefundReq), typeof(AirwallexCreateTransferReq) }.SelectMany(x => Paths(x, "")),
    StringComparer.Ordinal
  );

  private static IEnumerable<string> Paths(Type type, string parent) =>
    type.GetProperties()
      .Select(x => (x.PropertyType, Name: x.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name))
      .Where(x => x.Name != null)
      .SelectMany(x => x.PropertyType.Namespace == type.Namespace
        ? Paths(x.PropertyType, $"{parent}{x.Name}.").Prepend(parent + x.Name)
        : [parent + x.Name]);

  public static GatewayError Describe(HttpResponseMessage response, string? body)
  {
    var (code, field) = Read(body);
    return new(code, field, AirWallexClient.RequestIdOf(response));
  }

  private static (string Code, string Field) Read(string? body)
  {
    try
    {
      using var json = JsonDocument.Parse(body ?? string.Empty);
      return (
        Listed(json.RootElement, "code", Codes),
        Listed(json.RootElement, "source", Fields)
      );
    }
    catch (Exception e) when (e is JsonException or InvalidOperationException)
    {
      return ("none", "none");
    }
  }

  private static string Listed(JsonElement json, string name, HashSet<string> known) =>
    !json.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ? "none"
    : value.GetString() is { } text && known.Contains(text) ? text
    : "other";
}
