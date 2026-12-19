using System.Globalization;
using System.Text.Json;
using Domain.Booking;
using Domain.Cost;
using Domain.Discount;

namespace Domain.Audit;

// Audit rows for pricing configuration changes (costs, cost policies, discounts, priority settings, KTMB cost
// and FX): what every later customer is charged. Built from the record the admin saved, so the trail shows
// the exact numbers. Names and ids only: no passenger or contact data. For update / delete the row also
// carries the values it replaced (`before.*`), so a change is readable without the row before it.
public static class PricingAudit
{
  private static string N(decimal v) => AdminAuditEntry.Money(v);
  private static string? D(DateTime? v) => v?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
  private static string? D(DateOnly? v) => v?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
  private static string? D(TimeOnly? v) => v?.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

  private static AdminAuditEntry Entry(string type, string outcome, Guid? subjectId, string subjectKind,
    IReadOnlyDictionary<string, string?> details, IReadOnlyDictionary<string, string?>? before = null,
    decimal? amount = null, string? userId = null)
  {
    var all = new Dictionary<string, string?>(details);
    foreach (var (k, v) in before ?? new Dictionary<string, string?>()) all["before." + k] = v;
    return new AdminAuditEntry
    {
      Type = type, Outcome = outcome, SubjectId = subjectId, SubjectKind = subjectKind, Amount = amount,
      UserId = userId, Details = all,
    };
  }

  // ---- base cost
  public static AdminAuditEntry CostCreated(CostPrincipal c) =>
    Entry(AdminAuditTypes.PricingCostCreate, "created", c.Id, "Cost",
      new Dictionary<string, string?> { ["cost"] = N(c.Record.Cost) }, amount: c.Record.Cost);

  // ---- cost policies
  public static IReadOnlyDictionary<string, string?> PolicyFields(CostPolicyRecord r) => new Dictionary<string, string?>
  {
    ["name"] = r.Name, ["enabled"] = r.Enabled ? "true" : "false", ["amount"] = N(r.Amount),
    ["isPercentage"] = r.IsPercentage ? "true" : "false", ["matchDate"] = D(r.MatchDate), ["matchTime"] = D(r.MatchTime),
    ["matchDayOfWeek"] = r.MatchDayOfWeek?.ToString(), ["matchDirection"] = r.MatchDirection?.ToString(),
    ["leadTimeUnderHours"] = r.LeadTimeUnderHours?.ToString(CultureInfo.InvariantCulture),
    ["effectiveAt"] = D(r.EffectiveAt), ["expiresAt"] = D(r.ExpiresAt),
  };

  public static AdminAuditEntry PolicyCreated(CostPolicyPrincipal p) =>
    Entry(AdminAuditTypes.PricingCostPolicyCreate, "created", p.Id, "CostPolicy", PolicyFields(p.Record));

  public static AdminAuditEntry PolicyUpdated(CostPolicyPrincipal p, CostPolicyRecord? before) =>
    Entry(AdminAuditTypes.PricingCostPolicyUpdate, "updated", p.Id, "CostPolicy", PolicyFields(p.Record),
      before == null ? null : PolicyFields(before));

  public static AdminAuditEntry PolicyDeleted(Guid id, CostPolicyRecord? before) =>
    Entry(AdminAuditTypes.PricingCostPolicyDelete, "deleted", id, "CostPolicy",
      new Dictionary<string, string?>(), before == null ? null : PolicyFields(before));

  // ---- discounts
  public static IReadOnlyDictionary<string, string?> DiscountFields(DiscountPrincipal d) => new Dictionary<string, string?>
  {
    ["name"] = d.Record.Name, ["type"] = d.Record.Type.ToString(), ["amount"] = N(d.Record.Amount),
    ["disabled"] = d.Status.Disabled ? "true" : "false", ["matchMode"] = d.Target.MatchMode.ToString(),
    ["matches"] = string.Join(",", d.Target.Matches.Select(m => $"{m.Type}:{m.Value}")),
    ["matchDate"] = D(d.Record.MatchDate), ["matchTime"] = D(d.Record.MatchTime),
    ["matchDayOfWeek"] = d.Record.MatchDayOfWeek?.ToString(), ["matchDirection"] = d.Record.MatchDirection?.ToString(),
    ["leadTimeAtLeastHours"] = d.Record.LeadTimeAtLeastHours?.ToString(CultureInfo.InvariantCulture),
    ["effectiveAt"] = D(d.Record.EffectiveAt), ["expiresAt"] = D(d.Record.ExpiresAt),
  };

  public static AdminAuditEntry DiscountCreated(DiscountPrincipal d) =>
    Entry(AdminAuditTypes.PricingDiscountCreate, "created", d.Id, "Discount", DiscountFields(d));

  public static AdminAuditEntry DiscountUpdated(DiscountPrincipal d, DiscountPrincipal? before) =>
    Entry(AdminAuditTypes.PricingDiscountUpdate, "updated", d.Id, "Discount", DiscountFields(d),
      before == null ? null : DiscountFields(before));

  public static AdminAuditEntry DiscountDeleted(Guid id, DiscountPrincipal? before) =>
    Entry(AdminAuditTypes.PricingDiscountDelete, "deleted", id, "Discount",
      new Dictionary<string, string?>(), before == null ? null : DiscountFields(before));

  // ---- priority queue configuration
  private static readonly JsonSerializerOptions Compact = new()
  {
    WriteIndented = false,
    Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
  };

  public static IReadOnlyDictionary<string, string?> PriorityFields(PrioritySettingsRecord r) => new Dictionary<string, string?>
  {
    ["policyCount"] = r.Policies.Count.ToString(CultureInfo.InvariantCulture),
    // the whole ordered rule list, exactly as saved (names, targeting, fees, caps)
    ["policies"] = JsonSerializer.Serialize(r.Policies, Compact),
  };

  public static AdminAuditEntry PrioritySettingsSet(PrioritySettingsPrincipal s, PrioritySettingsRecord? before) =>
    Entry(AdminAuditTypes.PricingPrioritySettings, "set", s.Id, "PrioritySettings", PriorityFields(s.Record),
      before == null ? null : PriorityFields(before));

  public static AdminAuditEntry PriorityAccessAdded(string userId) =>
    Entry(AdminAuditTypes.PricingPriorityAccessAdd, "added", null, "PriorityAccess",
      new Dictionary<string, string?>(), userId: userId);

  public static AdminAuditEntry PriorityAccessRemoved(string userId) =>
    Entry(AdminAuditTypes.PricingPriorityAccessRemove, "removed", null, "PriorityAccess",
      new Dictionary<string, string?>(), userId: userId);

  // ---- admin-granted roles (discount / priority targeting)
  public static AdminAuditEntry ExtraRoleGranted(string userId, string role) =>
    Entry(AdminAuditTypes.PricingExtraRoleGrant, "granted", null, "UserExtraRole",
      new Dictionary<string, string?> { ["role"] = role }, userId: userId);

  public static AdminAuditEntry ExtraRoleRemoved(string userId, string role) =>
    Entry(AdminAuditTypes.PricingExtraRoleRemove, "removed", null, "UserExtraRole",
      new Dictionary<string, string?> { ["role"] = role }, userId: userId);

  // ---- KTMB cost and FX
  public static AdminAuditEntry KtmbCostQueued(KtmbCostChange c) =>
    Entry(AdminAuditTypes.PricingKtmbCost, "queued", c.Id, "KtmbCost",
      new Dictionary<string, string?>
      {
        ["direction"] = c.Direction.ToString(), ["cost"] = N(c.Cost), ["effectiveAt"] = D(c.EffectiveAt),
      }, amount: c.Cost);

  public static AdminAuditEntry KtmbFxQueued(KtmbFxRateChange c) =>
    Entry(AdminAuditTypes.PricingKtmbFx, "queued", c.Id, "KtmbFxRate",
      new Dictionary<string, string?>
      {
        ["rate"] = c.Rate.ToString("0.0#######", CultureInfo.InvariantCulture), ["effectiveAt"] = D(c.EffectiveAt),
      });
}
