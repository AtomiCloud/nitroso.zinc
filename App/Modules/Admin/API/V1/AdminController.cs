using System.Net.Mime;
using App.Modules.Common;
using App.Modules.Wallets.API.V1;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain.Admin;
using Domain.Payment;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Modules.Admin.API.V1;

[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/[controller]")]
public class AdminController(
  IAdminService service,
  TransferReqValidator transferReqValidator,
  IAuthHelper h
) : AtomiControllerBase(h)
{
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("inflow/{userId}")]
  public async Task<ActionResult<WalletPrincipalRes>> TransferIn(
    string userId,
    [FromBody] TransferReq req
  )
  {
    var x = await transferReqValidator
      .ValidateAsyncResult(req, "Invalid TransferReq")
      .ThenAwait(q => service.TransferIn(userId, q.Amount, q.Desc))
      .Then(x => x.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("outflow/{userId}")]
  public async Task<ActionResult<WalletPrincipalRes>> TransferOut(
    string userId,
    [FromBody] TransferReq req
  )
  {
    var x = await transferReqValidator
      .ValidateAsyncResult(req, "Invalid TransferReq")
      .ThenAwait(q => service.TransferOut(userId, q.Amount, q.Desc))
      .Then(x => x.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("promo/{userId}")]
  public async Task<ActionResult<WalletPrincipalRes>> PromotionalCredit(
    string userId,
    [FromBody] TransferReq req
  )
  {
    var x = await transferReqValidator
      .ValidateAsyncResult(req, "Invalid TransferReq")
      .ThenAwait(q => service.Promo(userId, q.Amount, q.Desc))
      .Then(x => x.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  // Reconcile stored payments against Airwallex (GET only) and repair the
  // rows an out-of-order webhook regressed. dryRun (the default) returns the
  // diff plus a confirmToken; applying needs dryRun=false AND that token,
  // which must match a fresh dry run of the same scope — a stale diff can
  // never be applied. Only restore-succeeded repairs are ever written;
  // missed credits are reported, never auto-credited. JSON by default, CSV
  // with Accept: text/csv or ?format=csv (token in X-Confirm-Token).
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("payments/resync")]
  public async Task<ActionResult<ResyncPaymentsRes>> ResyncPayments(
    [FromBody] ResyncPaymentsReq req,
    [FromQuery] string? format,
    [FromServices] ResyncPaymentsReqValidator validator,
    [FromServices] IPaymentSyncService syncService
  )
  {
    var x = await validator
      .ValidateAsyncResult(req, "Invalid ResyncPaymentsReq")
      .ThenAwait(q => syncService.Resync(q.Scope, q.DryRun, q.Confirm))
      .Then(r => r.ToRes(), Errors.MapNone);

    var wantsCsv =
      string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase)
      || this.Request.Headers.Accept.Any(a =>
        a?.Contains("text/csv", StringComparison.OrdinalIgnoreCase) == true
      );
    var json = this.ReturnResult(x);
    if (wantsCsv && json.Result is OkObjectResult { Value: ResyncPaymentsRes res })
    {
      this.Response.Headers["X-Confirm-Token"] = res.ConfirmToken;
      return this.Content(res.ToCsv(), "text/csv");
    }
    return json;
  }
}
