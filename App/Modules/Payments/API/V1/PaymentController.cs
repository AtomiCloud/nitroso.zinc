using System.Net;
using System.Net.Mime;
using App.Error.V1;
using App.Modules.Common;
using App.Modules.Payments.Airwallex;
using App.Modules.ServiceSwitches;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain;
using Domain.Payment;
using Domain.ServiceSwitch;
using Domain.Wallet;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace App.Modules.Payments.API.V1;

[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/[controller]")]
public class PaymentController(
  IPaymentService service,
  IWalletService walletService,
  SearchPaymentQueryValidator searchPaymentQueryValidator,
  CreatePaymentReqValidator createPaymentReqValidator,
  AirwallexWebhookService webhookService,
  IAuthHelper authHelper
) : AtomiControllerBase(authHelper)
{
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet]
  public async Task<ActionResult<IEnumerable<PaymentPrincipalRes>>> Search(
    [FromQuery] SearchPaymentQuery query
  )
  {
    var x = await searchPaymentQueryValidator
      .ValidateAsyncResult(query, "Invalid SearchPaymentQuery")
      .ThenAwait(q => service.Search(q.ToDomain()))
      .Then(x => x.Select(u => u.ToRes()), Errors.MapNone);
    return this.ReturnResult(x);
  }

  // intent-level evidence rows for the admin Analysis page: which payment
  // intents captured money in the (inclusive SGT date) range, newest first,
  // capped at 100 rows
  // OWNER-ONLY MONEY (!A174): CapturedAmount is null unless the caller is an effective owner.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("captured")]
  public async Task<ActionResult<IEnumerable<CapturedPaymentRes>>> Captured(
    [FromQuery] CapturedPaymentsQueryReq query,
    [FromServices] CapturedPaymentsQueryReqValidator capturedValidator
  )
  {
    var owner = this.HasRoleIgnoreCase(AuthRoles.Owner);
    var x = await capturedValidator
      .ValidateAsyncResult(query, "Invalid CapturedPaymentsQueryReq")
      .ThenAwait(q => service.ListCaptured(q.ToDomain()))
      .Then(r => r.Select(p => p.ToRes(owner)), Errors.MapNone);
    return this.ReturnResult(x);
  }

  // Pull Airwallex's own fees (financial transactions) for money movements
  // in the (inclusive SGT date) range that have no fee rows yet: captured
  // intents, completed PayNow transfers and settled card-refund fragments.
  // Idempotent (upsert by financial transaction id); sources the gateway has
  // not posted fees for yet come back in missing — sync again later. Bounded
  // per call (hasMore = call again to continue).
  [Authorize(Policy = AuthPolicies.AdminOrTin), HttpPost("gateway-fees/sync")]
  public async Task<ActionResult<GatewayFeeSyncRes>> SyncGatewayFees(
    [FromQuery] GatewayFeeSyncQueryReq query,
    [FromServices] GatewayFeeSyncQueryReqValidator syncValidator,
    [FromServices] IGatewayFeeSyncService syncService
  )
  {
    var x = await syncValidator
      .ValidateAsyncResult(query, "Invalid GatewayFeeSyncQueryReq")
      .ThenAwait(q => syncService.Sync(q.ToDomain()))
      .Then(r => r.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("id/{id:guid}")]
  public async Task<ActionResult<PaymentRes>> GetById(Guid id)
  {
    var x = await service.GetById(id).Then(x => x?.ToRes(), Errors.MapNone);

    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Payment Not Found", typeof(PaymentPrincipal), id.ToString())
    );
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("reference/{reference}")]
  public async Task<ActionResult<PaymentRes>> GetByRef(string reference)
  {
    var x = await service.GetByRef(reference).Then(x => x?.ToRes(), Errors.MapNone);

    return this.ReturnNullableResult(
      x,
      new EntityNotFound("Payment Not Found", typeof(PaymentPrincipal), reference)
    );
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpDelete("id/{id:guid}")]
  public async Task<ActionResult<PaymentRes>> DelById(Guid id)
  {
    var x = await service.DeleteById(id);
    return this.ReturnUnitNullableResult(
      x,
      new EntityNotFound("Payment Not Found", typeof(PaymentPrincipal), id.ToString())
    );
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpDelete("reference/{reference}")]
  public async Task<ActionResult<PaymentRes>> DelByRef(string reference)
  {
    var x = await service.DeleteByRef(reference);
    return this.ReturnUnitNullableResult(
      x,
      new EntityNotFound("Payment Not Found", typeof(PaymentPrincipal), reference)
    );
  }

  // The hard and advertised method limits (default 5.00, staging lowers PayNow),
  // read by the Top up sheet so its instant check and chips agree with CreatePayment's validator.
  [Authorize, EnableRateLimiting(RateLimitPolicies.Read), HttpGet("limits")]
  public async Task<ActionResult<PaymentLimitsRes>> Limits(
    [FromServices] IOptionsSnapshot<PaymentOption> options,
    [FromServices] IServiceSwitchStore switches
  ) =>
    this.Ok(new PaymentLimitsRes(
      createPaymentReqValidator.MinDeposit,
      "SGD",
      createPaymentReqValidator.MinDepositCard,
      createPaymentReqValidator.MinDepositPayNow,
      await switches.DepositsOpen(options.Value)
    ));

  // A payment intent credits the wallet it is created on, so it is bound to the JWT subject:
  // the userId must BE the caller (no staff delegation — nothing needs it; the UI only ever
  // tops up the caller's own wallet) and the wallet must belong to them. A null userId can no
  // longer skip the owner filter of walletService.Get.
  [Authorize, EnableRateLimiting(RateLimitPolicies.Create), HttpPost("{walletId:guid}")]
  public async Task<ActionResult<CreatePaymentRes>> CreatePayment(
    Guid walletId,
    string userId,
    [FromBody] CreatePaymentReq req,
    [FromServices] IOptionsSnapshot<PaymentOption> options,
    [FromServices] IServiceSwitchStore switches
  )
  {
    // Pause switch: no NEW top-up of any kind (card, Google Pay, Apple Pay, PayNow all start here).
    // Config off is a hard floor; otherwise the pause button, read FRESH from the database (no cache), so
    // a pause holds at once. Checked first so a closed switch answers the same to everyone. Webhooks,
    // sync and auto-credit for earlier intents never come through this route.
    if (!await switches.DepositsOpen(options.Value))
      return this.Error<CreatePaymentRes>(HttpStatusCode.Conflict, ServiceClosed.Deposits());

    var p = await this.GuardAsync(userId)
      .ThenAwait(_ => createPaymentReqValidator.ValidateAsyncResult(req, "Invalid CreatePaymentReq"))
      .ThenAwait(r =>
        walletService
          .Get(walletId, userId)
          .NullToError(walletId.ToString())
          .ThenAwait(x => service.Create(x.Principal.Id, r.Amount, r.Currency, Guid.NewGuid()))
          .Then(x => x.Item1.ToRes(x.Item2), Errors.MapNone)
      );

    return this.ReturnResult(p);
  }

  // The body is read ONCE as raw bytes and never bound by MVC: the HMAC is
  // computed over the exact bytes Airwallex sent (a re-serialized body would
  // change key order / escapes / number formats), and only after it verifies
  // is the body parsed. A typed bind would also reject (400) any signed event
  // whose shape drifted from our model (live payout events already did), and a
  // 400 means the poke is lost; payout events are reduced to name + event id.
  // Beyond the signature the service enforces a timestamp window and drops
  // exact replays by unique event id (see AirwallexWebhookService).
  public const int MaxWebhookBodyBytes = 1024 * 1024;

  [HttpPost("webhook")]
  public async Task<ActionResult> Webhook()
  {
    this.Request.Headers.TryGetValue("x-timestamp", out var timestamp);
    this.Request.Headers.TryGetValue("x-signature", out var signature);

    this.Request.EnableBuffering();
    if (this.Request.Body.CanSeek)
      this.Request.Body.Seek(0, SeekOrigin.Begin);
    using var buffer = new MemoryStream();
    var chunk = new byte[16 * 1024];
    int read;
    while ((read = await this.Request.Body.ReadAsync(chunk)) > 0)
    {
      if (buffer.Length + read > MaxWebhookBodyBytes)
        return this.StatusCode(StatusCodes.Status413PayloadTooLarge);
      buffer.Write(chunk, 0, read);
    }

    var r = await webhookService.ProcessRawWebhook(
      timestamp.ToString(),
      buffer.ToArray(),
      signature.ToString()
    );

    return this.ReturnUnitResult(r);
  }
}
