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
public class WalletPiecesController(WalletPiecesBackfill backfill, IAuthHelper auth) : AtomiControllerBase(auth)
{
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("backfill")]
  public async Task<ActionResult<WalletPiecesBackfillReport>> Backfill(
    [FromBody] WalletPiecesBackfillRequest request, CancellationToken ct)
  {
    return this.ReturnResult(await backfill.Run(request, ct));
  }
}
