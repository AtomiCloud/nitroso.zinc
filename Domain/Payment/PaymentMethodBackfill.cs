using System.Security.Cryptography;
using System.Text;

namespace Domain.Payment;

// One stored Payments row that is a backfill candidate: Method is null and the
// payment has a Deposit ledger row (the wallet was credited, so the wallet
// pieces need its source).
public record MethodBackfillRow
{
  public required Guid PaymentId { get; init; }

  // the gateway's intent id (Payments.ExternalReference)
  public required string IntentId { get; init; }

  // the row has no method but already holds card values: never merged, left
  // for a human
  public bool HasStrayCardValues { get; init; }
}

public enum MethodBackfillKind
{
  // exactly one money-taking attempt with a method type: written on apply
  WillWrite,

  // zero or several money-taking attempts, or the one attempt states no method
  // type. REPORT ONLY — never written.
  Ambiguous,

  // the gateway read failed (or only a last-known, unverified read exists).
  // REPORT ONLY — never written.
  Unavailable,
}

public record MethodBackfillItem
{
  public required MethodBackfillKind Kind { get; init; }

  public required Guid PaymentId { get; init; }

  public required string IntentId { get; init; }

  // the planned values (WillWrite only)
  public string? Method { get; init; }

  public string? CardBrand { get; init; }

  public string? CardLast4 { get; init; }

  public string? CardFingerprint { get; init; }

  // human-readable gateway facts that justify the decision
  public required string Evidence { get; init; }

  public string KindName =>
    this.Kind switch
    {
      MethodBackfillKind.WillWrite => "will-write",
      MethodBackfillKind.Ambiguous => "ambiguous",
      MethodBackfillKind.Unavailable => "unavailable",
      _ => this.Kind.ToString(),
    };

  public bool IsApplicable => this.Kind == MethodBackfillKind.WillWrite && this.Method is not null;
}

// Pure planning of the payment-method backfill. The method of a payment is the
// method of the SINGLE attempt that took money (PaymentSync.AttemptTookMoney);
// anything else is reported, never guessed and never written.
public static class PaymentMethodBackfill
{
  public static IReadOnlyList<MethodBackfillItem> Plan(
    IEnumerable<MethodBackfillRow> rows,
    IReadOnlyDictionary<string, GatewayIntentFact> facts
  )
  {
    var items = new List<MethodBackfillItem>();
    foreach (var row in rows.OrderBy(x => x.IntentId, StringComparer.Ordinal).ThenBy(x => x.PaymentId))
    {
      if (!facts.TryGetValue(row.IntentId, out var fact) || !fact.Verified)
      {
        items.Add(
          Item(
            MethodBackfillKind.Unavailable,
            row,
            fact is null ? "gateway read failed" : "gateway read failed (last-known only)"
          )
        );
        continue;
      }

      if (row.HasStrayCardValues)
      {
        items.Add(
          Item(
            MethodBackfillKind.Ambiguous,
            row,
            "the row has no method but already holds card values: set it by hand"
          )
        );
        continue;
      }

      var paid = fact.Attempts.Where(a => PaymentSync.AttemptTookMoney(a.Status)).ToArray();
      if (paid.Length != 1)
      {
        items.Add(
          Item(
            MethodBackfillKind.Ambiguous,
            row,
            $"{paid.Length} money-taking attempts (intent={fact.Status}, attempts={Describe(fact)})"
          )
        );
        continue;
      }

      var method = PaymentMethods.From(
        paid[0].PaymentMethodType,
        paid[0].CardBrand,
        paid[0].CardLast4,
        paid[0].CardFingerprint
      );
      if (method is null)
      {
        items.Add(
          Item(
            MethodBackfillKind.Ambiguous,
            row,
            $"the money-taking attempt states no payment method type (attempts={Describe(fact)})"
          )
        );
        continue;
      }

      items.Add(
        Item(
          MethodBackfillKind.WillWrite,
          row,
          $"attempt {paid[0].Status} type={paid[0].PaymentMethodType}",
          method
        )
      );
    }

    return items;
  }

  private static MethodBackfillItem Item(
    MethodBackfillKind kind,
    MethodBackfillRow row,
    string evidence,
    CapturedMethod? method = null
  ) =>
    new()
    {
      Kind = kind,
      PaymentId = row.PaymentId,
      IntentId = row.IntentId,
      Method = method?.Method,
      CardBrand = method?.CardBrand,
      CardLast4 = method?.CardLast4,
      CardFingerprint = method?.CardFingerprint,
      Evidence = evidence,
    };

  private static string Describe(GatewayIntentFact fact) =>
    fact.Attempts.Count == 0
      ? "none"
      : string.Join(
        ",",
        fact.Attempts.Select(a => $"{a.Status}({a.PaymentMethodType ?? "?"})")
      );

  // A hash of exactly the writes a dry run would make. Any change in the data
  // (a new candidate, a different method, a row already filled) changes it, so
  // a stale diff can never be applied. Prefixed so a resync token's hash can
  // never equal a backfill's.
  public static string PlanHash(IEnumerable<MethodBackfillItem> items)
  {
    var sb = new StringBuilder("method-backfill\n");
    // every field is length-prefixed (null distinct from empty), so no value can
    // shift a boundary and make two different plans serialise to the same bytes
    static void Field(StringBuilder sb, string? v) =>
      sb.Append(v is null ? "-" : v.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + v).Append(';');
    foreach (var i in items.Where(x => x.IsApplicable).OrderBy(x => x.PaymentId))
    {
      Field(sb, i.PaymentId.ToString());
      Field(sb, i.IntentId);
      Field(sb, i.Method);
      Field(sb, i.CardBrand);
      Field(sb, i.CardLast4);
      Field(sb, i.CardFingerprint);
      sb.Append('\n');
    }
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
    return Convert.ToHexString(hash)[..32].ToLowerInvariant();
  }
}
