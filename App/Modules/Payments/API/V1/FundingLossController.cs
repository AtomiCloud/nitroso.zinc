using System.Net.Mime;
using App.Modules.Common;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using Asp.Versioning;
using CSharp_Result;
using Domain.Payment;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Modules.Payments.API.V1;

public record FundingLossRes(
  Guid Id, string Kind, string GatewayObjectId, string PaymentIntentId, Guid? PaymentId, Guid? WalletId,
  decimal Amount, string Currency, string Status, string LastEventName, DateTime FirstSeenAt, DateTime LastSeenAt,
  bool Freezes, bool Active, DateTime? ResolvedAt, string? ResolvedBy, string? ResolutionNote);

public record ResolveFundingLossReq(string? Note);

// Review #3: refunds and disputes on deposits that zinc did not make. Each unresolved one freezes the
// withdrawals of the wallet behind it. Admin only: list them, and resolve one once it was handled
// (the loss was debited / recovered by hand, or confirmed harmless). Resolving moves no money.
[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/admin/funding-losses")]
public class FundingLossController(IFundingLossRepository losses, IAuthHelper auth) : AtomiControllerBase(auth)
{
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet]
  public async Task<ActionResult<IEnumerable<FundingLossRes>>> List(CancellationToken ct,
    [FromQuery] bool unresolvedOnly = true, [FromQuery] int limit = 100)
  {
    if (limit is < 1 or > 500) return BadRequest("limit must be between 1 and 500");
    var result = await losses.List(unresolvedOnly, limit, ct);
    return this.ReturnResult(result.Then(rows => rows.Select(ToRes), Errors.MapNone));
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/resolve")]
  public async Task<ActionResult<FundingLossRes>> Resolve(Guid id, [FromBody] ResolveFundingLossReq req, CancellationToken ct)
  {
    var note = req.Note?.Trim();
    if (string.IsNullOrEmpty(note) || note.Length > 4096) return BadRequest("A note (1-4096 characters) saying how the loss was handled is required");
    var result = await losses.Resolve(id, this.Sub() ?? string.Empty, note, ct);
    if (result.IsSuccess() && result.Get() == null) return NotFound();
    return this.ReturnResult(result.Then(r => ToRes(r!), Errors.MapNone));
  }

  public static FundingLossRes ToRes(FundingLoss f) => new(
    f.Id, f.Kind.ToString().ToLowerInvariant(), f.GatewayObjectId, f.PaymentIntentId, f.PaymentId, f.WalletId,
    f.Amount, f.Currency, f.Status, f.LastEventName, f.FirstSeenAt, f.LastSeenAt,
    f.Freezes, f.Active, f.ResolvedAt, f.ResolvedBy, f.ResolutionNote);
}
