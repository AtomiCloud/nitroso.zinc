using System.Net.Mime;
using App.Modules.Common;
using App.Modules.Wallets.Data.Lots;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Modules.Wallets.API.V1;

[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/admin/wallet-pieces")]
public class WalletPiecesController(WalletPiecesBackfill backfill, WalletPiecesReader reader, IAuthHelper auth) : AtomiControllerBase(auth)
{
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("backfill")]
  public async Task<ActionResult<WalletPiecesBackfillReport>> Backfill(
    [FromBody] WalletPiecesBackfillRequest request, CancellationToken ct)
  {
    return this.ReturnResult(await backfill.Run(request, ct));
  }
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("/api/v{version:apiVersion}/admin/wallets/{walletId:guid}/pieces")]
  public async Task<ActionResult<WalletPiecesDetails>> Pieces(Guid walletId, CancellationToken ct,
    [FromQuery] int skip = 0, [FromQuery] int limit = 100)
  {
    if (skip < 0 || limit is < 1 or > 500) return BadRequest("skip must be nonnegative and limit must be between 1 and 500");
    var result = await reader.Get(walletId, skip, limit, ct);
    return result == null ? NotFound() : Ok(result);
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("verify")]
  public async Task<ActionResult<WalletPiecesVerifyReport>> Verify(
    [FromBody] WalletPiecesVerifyRequest request, CancellationToken ct)
  {
    if (request.Skip < 0 || request.Limit is < 1 or > 500) return BadRequest("skip must be nonnegative and limit must be between 1 and 500");
    return Ok(await reader.Verify(request, ct));
  }
}
