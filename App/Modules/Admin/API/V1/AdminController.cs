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
  // Scope "credited" is the cheap targeted repair: only payments that are NOT
  // SUCCEEDED but have a Deposit ledger row, paged by payment id (same cursor /
  // pageSize / confirm mechanics; the token also binds the page's exact
  // candidate set). Every row it cannot safely restore carries
  // needsHumanLook=true + needsHumanLookReason and is never written.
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

  // Fill Payments.Method (and card brand / last4 / fingerprint) on credited
  // payments that never had it captured (the wallet pieces need it for the
  // Deposit lot source). Candidates: Method is null AND the payment has a
  // Deposit ledger row. Run BEFORE the wallet-pieces backfill. GET-only on
  // Airwallex; same contract as payments/resync: dryRun (default) returns the
  // plan plus a confirmToken; applying needs dryRun=false AND that token for
  // the same scope / cursor / pageSize, at most 30 minutes old, matching a
  // FRESH plan of that page. The method comes from the payment's SINGLE
  // money-taking attempt; zero or several such attempts, or an unreadable
  // intent, are reported (ambiguous / unavailable) and never written. Apply
  // only sets Method/Card* on rows that are STILL null (one atomic conditional
  // UPDATE) and never touches status, amounts, wallets or the ledger. JSON by
  // default, CSV with Accept: text/csv or ?format=csv (token in
  // X-Confirm-Token, next page in X-Next-Cursor).
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("payments/methods/backfill")]
  public async Task<ActionResult<BackfillPaymentMethodsRes>> BackfillPaymentMethods(
    [FromBody] BackfillPaymentMethodsReq req,
    [FromQuery] string? format,
    [FromServices] BackfillPaymentMethodsReqValidator validator,
    [FromServices] IPaymentMethodBackfillService backfillService
  )
  {
    var x = await validator
      .ValidateAsyncResult(req, "Invalid BackfillPaymentMethodsReq")
      .ThenAwait(q => backfillService.Backfill(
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
    if (wantsCsv && json.Result is OkObjectResult { Value: BackfillPaymentMethodsRes res })
    {
      this.Response.Headers["X-Confirm-Token"] = res.ConfirmToken;
      if (res.NextCursor is not null)
        this.Response.Headers["X-Next-Cursor"] = res.NextCursor;
      return this.Content(res.ToCsv(), "text/csv");
    }
    return json;
  }

  // Owner only. For a legacy card-refund withdrawal that was ALREADY rejected
  // or cancelled after its card refund failed (its money is back in the
  // wallet): re-GET each failed refund of its last attempt at Airwallex and,
  // only if every one answers FAILED / CANCELLED, record the card refusals so
  // the money stops being offered to that card and becomes PayNow-able. No
  // money moves. Idempotent (a repeat records nothing new); refused (409) when
  // the gateway does not say FAILED.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("card-refund-refusals")]
  public async Task<ActionResult<RecordCardRefundRefusalsRes>> RecordCardRefundRefusals(
    [FromBody] RecordCardRefundRefusalsReq req,
    [FromServices] Domain.Withdrawal.IWithdrawalService withdrawals
  )
  {
    var actor = this.Sub() ?? "unknown";
    var x = await this.GuardRoleIgnoreCaseAsync(AuthRoles.Owner)
      .ThenAwait(_ => withdrawals.RecordCardRefundRefusals(req.WithdrawalId, actor, req.NotifyCustomer))
      .Then(o => new RecordCardRefundRefusalsRes(
        o.Withdrawal.Id,
        o.Withdrawal.Status.Status.ToString(),
        o.Recorded,
        o.NotificationRequested,
        o.Refusals.Select(r => new CardRefundRefusalRes(r.Id, r.WithdrawalId, r.FragmentId, r.PaymentIntentId,
          r.Amount, r.ReturnedAmount, r.GatewayRefundId, r.ProvenAt, r.Source)).ToList()), Errors.MapNone);
    return this.ReturnResult(x);
  }

  // Read-only: how many payments the "credited" resync scope would examine
  // (not SUCCEEDED, with a Deposit ledger row). DB only, no gateway call.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("payments/resync/credited/count")]
  public async Task<ActionResult<ResyncCreditedCountRes>> CountCreditedResync(
    [FromServices] IPaymentSyncService syncService
  )
  {
    var x = await syncService
      .CountCredited(this.HttpContext.RequestAborted)
      .Then(n => new ResyncCreditedCountRes(n), Errors.MapNone);
    return this.ReturnResult(x);
  }
}
