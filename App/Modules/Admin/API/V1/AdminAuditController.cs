using System.Net.Mime;
using App.Error.V1;
using App.Modules.Common;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Modules.Admin.API.V1;

public record AdminAuditQueryReq
{
  public Guid? WalletId { get; init; }
  public Guid? WithdrawalId { get; init; }
  public string? ActorId { get; init; }
  // comma-separated exact event types, e.g. "wallet.admin_inflow,wallet.promo" (max 100, each <= 64 chars)
  public string? Types { get; init; }
  // inclusive lower / exclusive upper bound on OccurredAt (UTC)
  public DateTime? From { get; init; }
  public DateTime? To { get; init; }
  // the previous page's nextCursor
  public long? Cursor { get; init; }
  // 1..200, default 50
  public int? Limit { get; init; }
}

public record AdminAuditEventRes(
  Guid Id,
  long Seq,
  DateTime OccurredAt,
  string ActorId,
  string ActorKind,
  string Type,
  string Outcome,
  Guid? WalletId,
  string? UserId,
  Guid? WithdrawalId,
  Guid? LegId,
  Guid? LedgerTransactionId,
  Guid? SubjectId,
  string? SubjectKind,
  decimal? Amount,
  decimal? Fee,
  string Direction,
  string? Reason,
  string? BeneficiaryHash,
  IReadOnlyDictionary<string, string?> Details
);

public record AdminAuditPageRes(IReadOnlyList<AdminAuditEventRes> Items, long? NextCursor);

public static class AdminAuditMapper
{
  public static AdminAuditEventRes ToRes(this AdminAuditEvent e) => new(
    e.Id, e.Seq, e.OccurredAt, e.ActorId, e.ActorKind, e.Type, e.Outcome, e.WalletId, e.UserId, e.WithdrawalId,
    e.LegId, e.LedgerTransactionId, e.SubjectId, e.SubjectKind, e.Amount, e.Fee, e.Direction, e.Reason,
    e.BeneficiaryHash, e.Details);

  public static AdminAuditPageRes ToRes(this AdminAuditPage p) => new(p.Items.Select(x => x.ToRes()).ToArray(), p.NextCursor);

  private static DateTime? Utc(DateTime? value) => value?.Kind switch
  {
    null => null,
    DateTimeKind.Utc => value,
    DateTimeKind.Local => value.Value.ToUniversalTime(),
    _ => DateTime.SpecifyKind(value!.Value, DateTimeKind.Utc),
  };

  public const int MaxTypes = 100;
  public const int MaxTypeLength = 64;

  // trimmed, empty entries dropped, de-duplicated (first spelling kept, case-sensitive: types are exact)
  public static IReadOnlyList<string> ParseTypes(string? types) =>
    string.IsNullOrWhiteSpace(types)
      ? []
      : types.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();

  public static AdminAuditQuery ToDomain(this AdminAuditQueryReq q) => new()
  {
    WalletId = q.WalletId, WithdrawalId = q.WithdrawalId, ActorId = q.ActorId,
    From = Utc(q.From), To = Utc(q.To), Cursor = q.Cursor, Limit = q.Limit ?? 50,
    Types = ParseTypes(q.Types) is { Count: > 0 } t ? t : null,
  };
}

// The append-only trail of admin money actions (!A162), newest first. OWNER only (!A174): the OnlyOwner
// policy (JWT owner or a zinc owner grant) keeps admins, customers and tin out; the inner owner check is
// defence in depth (same gates as Withdrawal/export and reconcile-refunds). There is no write, update or delete
// endpoint: rows are written only inside the audited actions, and the table refuses UPDATE / DELETE.
[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/admin/audit")]
public class AdminAuditController(IAdminAuditLog audit, IAuthHelper h) : AtomiControllerBase(h)
{
  [Authorize(Policy = AuthPolicies.OnlyOwner), HttpGet]
  public async Task<ActionResult<AdminAuditPageRes>> Search([FromQuery] AdminAuditQueryReq query)
  {
    var x = await this.GuardRoleIgnoreCaseAsync(AuthRoles.Owner)
      .ThenAwait(_ => Task.FromResult(Validate(query)))
      .ThenAwait(q => audit.Search(q.ToDomain(), this.HttpContext.RequestAborted))
      .Then(p => p.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  private static Result<AdminAuditQueryReq> Validate(AdminAuditQueryReq q)
  {
    var errors = new Dictionary<string, string[]>();
    if (q.Limit is < 1 or > App.Modules.Admin.Data.AdminAuditLog.MaxLimit) errors["Limit"] = ["Limit must be between 1 and 200"];
    if (q.Cursor is <= 0) errors["Cursor"] = ["Cursor must be a positive number from a previous page"];
    if (q.From != null && q.To != null && q.From >= q.To) errors["From"] = ["From must be before To"];
    if (q.ActorId is { Length: > 256 }) errors["ActorId"] = ["ActorId is too long"];
    var types = AdminAuditMapper.ParseTypes(q.Types);
    if (types.Count > AdminAuditMapper.MaxTypes) errors["Types"] = [$"Types can list at most {AdminAuditMapper.MaxTypes} event types"];
    else if (types.Any(t => t.Length > AdminAuditMapper.MaxTypeLength)) errors["Types"] = [$"Each type must be at most {AdminAuditMapper.MaxTypeLength} characters"];
    return errors.Count == 0 ? q : new ValidationError("Invalid AdminAuditQuery", errors).ToException();
  }
}

