using System.Net.Mime;
using App.Modules.Common;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using Asp.Versioning;
using CSharp_Result;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Modules.Ops.API.V1;

public record KtmbWalletLowReq
{
  // when the refusals started (UTC); omit for "now"
  public DateTime? FirstRefusalAt { get; init; }

  // true = prefix the subject with [TEST]
  public bool? Test { get; init; }
}

public record KtmbWalletLowRes(int Recipients);

[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/[controller]")]
public class OpsController(IKtmbWalletAlertService service, IAuthHelper h) : AtomiControllerBase(h)
{
  // tin calls this ONCE per episode when KTMB refuses a payment for an empty wallet
  [Authorize(Policy = AuthPolicies.AdminOrTin), HttpPost("ktmb-wallet-low")]
  public async Task<ActionResult<KtmbWalletLowRes>> KtmbWalletLow([FromBody] KtmbWalletLowReq req)
  {
    var r = await service.Alert(
      new KtmbWalletLowSpec { FirstRefusalAt = req.FirstRefusalAt, Test = req.Test ?? false }
    );
    return this.ReturnResult(r.Then(n => new KtmbWalletLowRes(n), Errors.MapNone));
  }
}
