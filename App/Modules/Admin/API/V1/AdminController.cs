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
  // issued for the same scope / cursor / pageSize at most 30 minutes ago and
  // matching a FRESH plan of that page — a stale diff can never be applied.
  // The token is integrity + freshness, not authentication (this endpoint is
  // admin-only). Scope "all" is paged by wallet: pass the response's nextCursor
  // back as cursor (pageSize 1..200, default 100); a user id scope is one page.
  // Only restore-succeeded repairs are ever written, and only when the gateway's
  // captured amount equals the Deposit ledger row; missed credits and amount
  // mismatches are reported, never auto-credited. The row is re-checked under
  // a lock at write time; a row that moved is reported in skipped. JSON by
  // default, CSV with Accept: text/csv or ?format=csv (token in
  // X-Confirm-Token, next page in X-Next-Cursor).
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
      .ThenAwait(q => syncService.Resync(
          q.Scope,
          q.DryRun,
          q.Confirm,
          q.Cursor,
          q.PageSize,
          this.HttpContext.RequestAborted
        ))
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
      if (res.NextCursor is not null)
        this.Response.Headers["X-Next-Cursor"] = res.NextCursor;
      return this.Content(res.ToCsv(), "text/csv");
    }
    return json;
  }
}
