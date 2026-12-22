using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using App.StartUp.Database;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain.Audit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace App.Modules.Admin.Data;

// Who is acting right now: the JWT subject and whether it is an admin, tin's machine identity, the
// owning user, or the service itself (no request).
public interface IAdminAuditActor
{
  (string Id, string Kind) Current();
}

public class HttpAdminAuditActor(IHttpContextAccessor accessor, IAuthHelper auth) : IAdminAuditActor
{
  public (string Id, string Kind) Current()
  {
    var user = accessor.HttpContext?.User;
    if (user?.Identity?.IsAuthenticated != true)
      return ("system", AdminAuditActorKinds.System);
    var id = user.Identity?.Name ?? "unknown";
    var roles = auth.FieldToScope(user, AuthRoles.Field).ToArray();
    // tin first: a token carrying tin is the machine, even alongside admin (same rule as approve)
    if (roles.Any(r => r.Equals(AuthRoles.Tin, StringComparison.OrdinalIgnoreCase)))
      return (id, AdminAuditActorKinds.Tin);
    if (roles.Any(r => r.Equals(AuthRoles.Admin, StringComparison.OrdinalIgnoreCase)))
      return (id, AdminAuditActorKinds.Admin);
    return (id, AdminAuditActorKinds.User);
  }
}

// The service itself, whatever request is running: for rows that are the system's own (the withdrawal email retry and its
// flags), so a failure that happens inside an admin's request is never attributed to that admin.
public class SystemAdminAuditActor : IAdminAuditActor
{
  public (string Id, string Kind) Current() => ("system", AdminAuditActorKinds.System);
}

public class AdminAuditLog(
  MainDbContext db,
  IAdminAuditActor actor,
  IOptions<EncryptionOption> encryption,
  ILogger<AdminAuditLog> logger
) : IAdminAuditLog
{
  public const int MaxLimit = 200;

  public async Task<Result<Unit>> Record(AdminAuditEntry entry)
  {
    try
    {
      var (actorId, actorKind) = actor.Current();
      if (entry.StaffOnly && (actorKind is AdminAuditActorKinds.User or AdminAuditActorKinds.System
            || (entry.SelfServiceUserId != null && entry.SelfServiceUserId == actorId)))
        return new Unit();
      // Same-transaction rule: never write the trail on its own. A caller that is not inside the
      // action's transaction is a bug; failing here fails (and rolls back) the action instead.
      if (global::System.Transactions.Transaction.Current == null && db.Database.CurrentTransaction == null)
        return new InvalidOperationException(
          $"Admin audit '{entry.Type}' must be recorded inside the action's database transaction");

      var details = JsonSerializer.Serialize(entry.Details);
      var hash = BeneficiaryHash(entry.Beneficiaries);
      var reason = entry.Reason is { Length: > 4096 } r ? r[..4096] : entry.Reason;
      // raw INSERT: never flushes (or is flushed by) unrelated tracked entities, and runs on the
      // action's connection inside its transaction
      await db.Database.ExecuteSqlInterpolatedAsync($@"
        INSERT INTO ""AdminAuditEvents"" (""Id"", ""OccurredAt"", ""ActorId"", ""ActorKind"", ""Type"", ""Outcome"",
          ""WalletId"", ""UserId"", ""WithdrawalId"", ""LegId"", ""LedgerTransactionId"", ""SubjectId"", ""SubjectKind"",
          ""Amount"", ""Fee"", ""Direction"", ""Reason"", ""BeneficiaryHash"", ""Details"")
        VALUES ({Guid.NewGuid()}, {DateTime.UtcNow}, {Clip(actorId, 256)}, {actorKind}, {entry.Type}, {entry.Outcome},
          {entry.WalletId}, {entry.UserId}, {entry.WithdrawalId}, {entry.LegId}, {entry.LedgerTransactionId},
          {entry.SubjectId}, {entry.SubjectKind}, {entry.Amount}, {entry.Fee}, {entry.Direction}, {reason}, {hash},
          CAST({details} AS jsonb))");
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to record admin audit event {Type}", entry.Type);
      return e;
    }
  }

  public async Task<Result<AdminAuditPage>> Search(AdminAuditQuery query, CancellationToken ct = default)
  {
    try
    {
      var limit = Math.Clamp(query.Limit, 1, MaxLimit);
      var q = db.Set<AdminAuditEventData>().AsNoTracking().AsQueryable();
      if (query.WalletId is { } wallet) q = q.Where(x => x.WalletId == wallet);
      if (query.WithdrawalId is { } withdrawal) q = q.Where(x => x.WithdrawalId == withdrawal);
      if (!string.IsNullOrWhiteSpace(query.ActorId)) q = q.Where(x => x.ActorId == query.ActorId);
      if (query.Types is { Count: > 0 } types)
      {
        var wanted = types.ToArray();
        q = q.Where(x => wanted.Contains(x.Type));
      }
      if (query.From is { } from) q = q.Where(x => x.OccurredAt >= from);
      if (query.To is { } to) q = q.Where(x => x.OccurredAt < to);
      if (query.Cursor is { } cursor) q = q.Where(x => x.Seq < cursor);
      var rows = await q.OrderByDescending(x => x.Seq).Take(limit + 1).ToListAsync(ct);
      var page = rows.Take(limit).Select(ToDomain).ToArray();
      return new AdminAuditPage(page, rows.Count > limit ? page[^1].Seq : null);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to search admin audit events");
      return e;
    }
  }

  // Keyed (HMAC-SHA256 with the service secret), so the trail can show "same beneficiary / changed
  // beneficiary" without a phone number being recoverable by brute force. Distinct, sorted, comma-joined.
  private string? BeneficiaryHash(IReadOnlyList<PayNowBeneficiary> beneficiaries)
  {
    var hashes = beneficiaries
      .Where(b => !string.IsNullOrWhiteSpace(b.Name) || !string.IsNullOrWhiteSpace(b.Phone))
      .Select(b => Hmac(Normalize(b.Name) + "\n" + new string((b.Phone ?? "").Where(char.IsDigit).ToArray())))
      .Distinct().Order(StringComparer.Ordinal).ToArray();
    // 64 hex + comma each: at most 63 fit the column; more distinct payees in one action are counted, not dropped silently
    if (hashes.Length > 63) hashes = [.. hashes.Take(62), $"+{hashes.Length - 62}"];
    return hashes.Length == 0 ? null : string.Join(",", hashes);
  }

  private static string Normalize(string? name) =>
    string.Join(' ', (name ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

  private string Hmac(string value)
  {
    var key = SHA256.HashData(Encoding.UTF8.GetBytes("zinc-admin-audit-beneficiary:" + encryption.Value.Secret));
    return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
  }

  private static string Clip(string value, int max) => value.Length > max ? value[..max] : value;

  private static AdminAuditEvent ToDomain(AdminAuditEventData d) => new()
  {
    Id = d.Id, Seq = d.Seq, OccurredAt = DateTime.SpecifyKind(d.OccurredAt, DateTimeKind.Utc),
    ActorId = d.ActorId, ActorKind = d.ActorKind, Type = d.Type, Outcome = d.Outcome,
    WalletId = d.WalletId, UserId = d.UserId, WithdrawalId = d.WithdrawalId, LegId = d.LegId,
    LedgerTransactionId = d.LedgerTransactionId, SubjectId = d.SubjectId, SubjectKind = d.SubjectKind,
    Amount = d.Amount, Fee = d.Fee, Direction = d.Direction, Reason = d.Reason, BeneficiaryHash = d.BeneficiaryHash,
    Details = JsonSerializer.Deserialize<Dictionary<string, string?>>(d.Details) ?? new Dictionary<string, string?>(),
  };
}
