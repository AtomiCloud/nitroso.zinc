using System.Text.Json;
using System.Text.RegularExpressions;

namespace App.Modules.Payments.Airwallex;

// A payout (transfer) webhook is only a "poke": it tells us to go and look at
// the gateway. Money state is settled exclusively from a GET of the transfer
// (WithdrawalService.Reconcile), never from anything in the event body. So
// this parser is deliberately best-effort and its output is only ever used to
// decide WHICH withdrawal(s) to re-check; a wrong or missing hint can at worst
// cause a harmless extra gateway lookup.
//
// Live deliveries do not always follow the documented layout (the transfer
// may sit in data.object.* or flat in data.*, and ids have come through
// empty), so the ids are searched for rather than read from fixed paths.
public sealed record PayoutPokeBody(
  IReadOnlyList<string> RequestIds,
  IReadOnlyList<string> TransferIds,
  IReadOnlyList<string> KeyPaths,
  // data.object.request_id / data.request_id: the documented payout fields.
  // Only a value found THERE can prove a transfer is foreign; a request_id
  // found by the generic search proves nothing about ownership.
  string? ReliableRequestId = null
)
{
  // Objects deeper than this (root object = depth 0, so root.data.object.x
  // is depth 3) are never searched for ids. data.object.request_id (object at
  // depth 2) and data.request_id (depth 1) are both well inside it.
  public const int MaxSearchDepth = 3;

  // Bounds for the keys-only log line: depth of the walk and number of paths
  private const int MaxLogDepth = 6;
  private const int MaxLogPaths = 100;

  // At most this many candidate values are kept per key
  private const int MaxCandidates = 8;

  public static readonly PayoutPokeBody Empty = new([], [], []);

  // Parse the (signature-verified) raw body. Never throws: anything
  // unparseable yields no ids and no key paths, which routes the poke to the
  // reconcile-all path.
  public static PayoutPokeBody Parse(string? payload)
  {
    if (string.IsNullOrWhiteSpace(payload))
      return Empty;
    try
    {
      using var doc = JsonDocument.Parse(payload);
      var root = doc.RootElement;
      if (root.ValueKind != JsonValueKind.Object)
        return Empty;
      var paths = new List<string>();
      CollectKeyPaths(root, "", 0, paths);
      var reliableRequest = Reliable(root, "request_id");
      var reliableId = Reliable(root, "id");
      return new PayoutPokeBody(
        Prioritise(reliableRequest, FindStrings(root, "request_id", skipRootKey: false)),
        // the root-level "id" is the EVENT id, never the transfer id
        Prioritise(reliableId, FindStrings(root, "id", skipRootKey: true)),
        paths,
        reliableRequest
      );
    }
    catch (JsonException)
    {
      return Empty;
    }
  }

  // The documented payout locations: data.object.<key>, else flat data.<key>
  private static string? Reliable(JsonElement root, string key)
  {
    // keys match case-insensitively, as the typed MVC binder did
    if (!TryGetCI(root, "data", out var data) || data.ValueKind != JsonValueKind.Object)
      return null;
    foreach (var holder in new[] { TryGetCI(data, "object", out var o) ? o : default, data })
      if (
        holder.ValueKind == JsonValueKind.Object
        && TryGetCI(holder, key, out var v)
        && v.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(v.GetString())
      )
        return v.GetString()!.Trim();
    return null;
  }

  private static bool TryGetCI(JsonElement obj, string key, out JsonElement value)
  {
    foreach (var prop in obj.EnumerateObject())
      if (prop.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
      {
        value = prop.Value;
        return true;
      }
    value = default;
    return false;
  }

  private static IReadOnlyList<string> Prioritise(string? first, IReadOnlyList<string> rest) =>
    first == null ? rest : [first, .. rest.Where(x => x != first)];

  // Every distinct non-empty string value for the key, breadth-first (so the
  // shallowest comes first), capped. ALL candidates are kept — not just the
  // first — because an early shallow "request_id"/"id" can belong to
  // something else while the real one sits deeper; the caller tries each
  // against what only we can recognise (our request id format, our stored
  // transfer ids). Only objects are traversed.
  private static IReadOnlyList<string> FindStrings(JsonElement root, string key, bool skipRootKey)
  {
    var found = new List<string>();
    var level = new List<JsonElement> { root };
    for (var depth = 0; depth <= MaxSearchDepth && level.Count > 0; depth++)
    {
      var next = new List<JsonElement>();
      foreach (var obj in level)
      {
        foreach (var prop in obj.EnumerateObject())
        {
          if (
            !(skipRootKey && depth == 0)
            && prop.Name.Equals(key, StringComparison.OrdinalIgnoreCase)
            && prop.Value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(prop.Value.GetString())
          )
          {
            var v = prop.Value.GetString()!.Trim();
            if (found.Count < MaxCandidates && !found.Contains(v))
              found.Add(v);
          }
          if (prop.Value.ValueKind == JsonValueKind.Object)
            next.Add(prop.Value);
        }
      }
      level = next;
    }
    return found;
  }

  // JSON key paths only — NEVER values — so we can learn the real payload
  // layout without logging amounts, names, phone numbers or account details.
  // Array elements are folded into "key[]".
  private static void CollectKeyPaths(JsonElement el, string prefix, int depth, List<string> paths)
  {
    if (depth > MaxLogDepth || paths.Count >= MaxLogPaths)
      return;
    switch (el.ValueKind)
    {
      case JsonValueKind.Object:
        foreach (var prop in el.EnumerateObject())
        {
          if (paths.Count >= MaxLogPaths)
            return;
          var path = prefix.Length == 0 ? prop.Name : $"{prefix}.{prop.Name}";
          paths.Add(path);
          CollectKeyPaths(prop.Value, path, depth + 1, paths);
        }
        break;
      case JsonValueKind.Array:
        foreach (var item in el.EnumerateArray())
          if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            CollectKeyPaths(item, prefix + "[]", depth + 1, paths);
        break;
    }
  }

  // payout.transfer.* / transfer.* events (including the *.funding.* ones;
  // use IsFundingEvent to tell them apart)
  public static bool IsFundingEvent(string eventName) =>
    eventName.Split('.').Any(s => s.Equals("funding", StringComparison.OrdinalIgnoreCase));

  // Our payout request ids: "{withdrawalId}-{attempt}", or the upcoming leg
  // form "{withdrawalId}-L{legNo}-{attempt}". Only the withdrawal id is
  // taken; the rest is checked for shape and ignored (the reconcile decides
  // which attempt is current). Anything else is not ours.
  private static readonly Regex OurRequestId = new(
    @"^(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})-(?:L\d+-)?\d+$",
    RegexOptions.Compiled | RegexOptions.CultureInvariant
  );

  public static Guid? ParseOurWithdrawalId(string? requestId)
  {
    if (string.IsNullOrWhiteSpace(requestId))
      return null;
    var m = OurRequestId.Match(requestId.Trim());
    return m.Success && Guid.TryParseExact(m.Groups["id"].Value, "D", out var id) ? id : null;
  }
}
