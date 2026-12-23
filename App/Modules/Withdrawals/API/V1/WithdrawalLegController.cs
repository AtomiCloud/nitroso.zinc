using System.Net.Mime;
using App.StartUp.Registry;
using App.StartUp.Services;
using App.Utility;
using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace App.Modules.Withdrawals.API.V1;

public partial class WithdrawalController
{
  [Authorize, EnableRateLimiting(RateLimitPolicies.Create), HttpPost]
  public async Task<ActionResult<WithdrawalRes>> CreatePieces(
    [FromBody] CreateWithdrawalReq req, [FromServices] IWithdrawalLegService legs,
    [FromServices] IWithdrawalPiecesConfig config)
  {
    var user = this.Sub() ?? string.Empty;
    var replayed = false;
    Result<WithdrawalPrincipal> created;
    if (req.Source != null || req.Picks != null)
    {
      // contract v2.0: the flag first, then a picks body is refused, then { source, amount }
      if (!config.Enabled)
        created = new WithdrawalPiecesException(PiecesProblem.NotEnabled, 400, "Withdrawal by pieces is not enabled.");
      else if (req.Picks != null && (req.Source != null || req.Picks.Any(p => p == null) || req.ClientRequestId is null || req.ClientRequestId == Guid.Empty))
        created = new WithdrawalPiecesException(PiecesProblem.UseSources, 400, "Withdraw from one source: send source and amount, not picks.");
      else if (req.Picks != null)
      {
        // A v1 create whose answer was lost just before the upgrade must still replay on
        // retry (same clientRequestId + same body); a new picks withdrawal is refused.
        var outcome = await legs.CreateWithOutcome(user, new CreatePiecesWithdrawal(
          req.Picks.Select(p => new QuotePick(p.LotId, p.Amount)).ToArray(), req.QuoteHash,
          req.PayNowFullName, req.PayNowPhone, req.ClientRequestId) { ReplayOnly = true }, this.HttpContext.RequestAborted);
        replayed = outcome.IsSuccess() && outcome.Get().Replayed;
        created = outcome.Then(x => x.Principal, Errors.MapNone);
      }
      else
      {
        var outcome = await legs.CreateWithOutcome(user, CreatePiecesWithdrawal.FromSource(req.Source, req.Amount,
          req.QuoteHash, req.PayNowFullName, req.PayNowPhone, req.ClientRequestId), this.HttpContext.RequestAborted);
        replayed = outcome.IsSuccess() && outcome.Get().Replayed;
        created = outcome.Then(x => x.Principal, Errors.MapNone);
      }
    }
    else
    {
      // with pieces ON the service refuses the classic body (withdrawal_flow_upgraded) unless the
      // wallet's pieces cannot be built exactly (D1 legacy fallback)
      created = await createWithdrawalReqValidator.ValidateAsyncResult(req, "Invalid CreateWithdrawalReq")
        .ThenAwait(r => service.Create(user, r.ToDomain(), this.RefundWindowDays));
    }
    var response = await FullLegResponse(created);
    if (response.IsFailure()) return this.ReturnResult(response);
    if (replayed) return this.Ok(response.Get());
    return this.CreatedAtAction(nameof(Get), new { id = response.Get().Principal.Id, userId = user }, response.Get());
  }

  [Authorize, HttpPost("{id:guid}/cancel")]
  public async Task<ActionResult<WithdrawalRes>> CancelPieces(Guid id,
    [FromBody] CancelWithdrawalReq req, [FromServices] IWithdrawalLegService legs)
  {
    var result = await cancelWithdrawalReqValidator.ValidateAsyncResult(req, "Invalid CancelWithdrawalReq")
      .ThenAwait(_ => legs.Cancel(id, this.Sub() ?? string.Empty, req.Note));
    return this.ReturnResult(await FullLegResponse(result));
  }

  [Authorize, HttpPut("{id:guid}/paynow-details")]
  public async Task<ActionResult<WithdrawalRes>> PayNowDetails(Guid id,
    [FromBody] PayNowDetailsReq req, [FromServices] IWithdrawalLegService legs,
    [FromQuery] string? userId = null)
  {
    var target = userId ?? this.Sub() ?? string.Empty;
    var result = await this.GuardOrAllAsync(target, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => legs.SetPayNowDetails(id, target, req.PayNowFullName, req.PayNowPhone));
    return this.ReturnResult(await FullLegResponse(result));
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/sync")]
  public async Task<ActionResult<WithdrawalRes>> SyncPieces(Guid id, [FromServices] IWithdrawalLegService legs) =>
    this.ReturnResult(await FullLegResponse(await legs.Sync(id)));

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/legs/{legId:guid}/switch-to-paynow")]
  // OWNER only, with a typed reason (body {note}): it turns card money into a PayNow payout
  public async Task<ActionResult<WithdrawalRes>> SwitchLegToPayNow(Guid id, Guid legId,
    [FromServices] IWithdrawalLegService legs, [FromBody] LegNoteReq? req = null) =>
    this.ReturnResult(await FullLegResponse(await legs.SwitchToPayNow(id, legId, IsOwner, req?.Note)));

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/legs/{legId:guid}/mark-paid")]
  [Consumes(MediaTypeNames.Multipart.FormData)]
  public async Task<ActionResult<WithdrawalRes>> MarkLegPaid(Guid id, Guid legId, IFormFile file,
    [FromForm] string? paidVia, [FromForm] string? note, [FromForm] bool acknowledgeCardCashOut,
    [FromServices] IWithdrawalLegService legs)
  {
    using var stream = new MemoryStream();
    await file.CopyToAsync(stream);
    stream.Position = 0;
    // a CARD part is card money paid out as cash: owner only + acknowledgement + reason (paidVia paynow | bank); the role is read
    // from the claims, never the body. A PayNow part ignores all three.
    var cashOut = new HandPayment { PaidVia = paidVia ?? string.Empty, Note = note, AcknowledgeCardCashOut = acknowledgeCardCashOut, IsOwner = IsOwner };
    return this.ReturnResult(await FullLegResponse(await legs.MarkPaid(id, legId, this.Sub()!, stream, cashOut)));
  }

  // An admin paid ONE pending part outside Airwallex and uploads its receipt (multipart: file, paidVia, note,
  // acknowledgeCardCashOut, refundId). No Airwallex call, except ONE read to verify a card refund made by hand.
  // Paying CARD money out as PayNow / bank cash is OWNER only (the service reads the role, never the body).
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/legs/{legId:guid}/pay-by-hand")]
  [Consumes(MediaTypeNames.Multipart.FormData)]
  public async Task<ActionResult<WithdrawalRes>> PayLegByHand(Guid id, Guid legId, IFormFile file,
    [FromForm] string paidVia, [FromForm] string? note, [FromForm] bool acknowledgeCardCashOut, [FromForm] string? refundId,
    [FromServices] IWithdrawalLegService legs)
  {
    using var stream = new MemoryStream();
    await file.CopyToAsync(stream);
    stream.Position = 0;
    var payment = new HandPayment
    {
      PaidVia = paidVia, Note = note, AcknowledgeCardCashOut = acknowledgeCardCashOut, RefundId = refundId, IsOwner = IsOwner,
    };
    return this.ReturnResult(await FullLegResponse(await legs.PayByHand(id, legId, this.Sub()!, payment, stream)));
  }

  // Step 1 of paying a part by hand, BEFORE paying anything: zinc reads Airwallex once for a stuck / failed part and then
  // holds the part for this admin (Approve, cancel, reject, the automatic return and other admins are refused meanwhile).
  // Round 4 (8): the body carries how the admin will pay (paidVia, REQUIRED: paynow | bank | card_manual_refund) and, for a cash-out of card money
  // (owner only), the acknowledgement and a typed reason. The query paidVia of the older client is still read when the body names none.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/legs/{legId:guid}/pay-by-hand/start")]
  public async Task<ActionResult<WithdrawalRes>> StartLegPayByHand(Guid id, Guid legId, [FromServices] IWithdrawalLegService legs, [FromQuery] string? paidVia = null,
    [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] StartLegPayByHandReq? body = null) =>
    this.ReturnResult(await FullLegResponse(await legs.StartHandPay(id, legId, this.Sub() ?? string.Empty, new HandStart
    {
      PaidVia = body?.PaidVia ?? paidVia, AcknowledgeCardCashOut = body?.AcknowledgeCardCashOut ?? false, Note = body?.Note, IsOwner = IsOwner,
    })));

  // Gives the part back: the holder, or an owner (audited). Approve may send it again; a cancel / reject is possible.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/legs/{legId:guid}/pay-by-hand/release")]
  public async Task<ActionResult<WithdrawalRes>> ReleaseLegPayByHand(Guid id, Guid legId, [FromServices] IWithdrawalLegService legs) =>
    this.ReturnResult(await FullLegResponse(await legs.ReleaseHandPay(id, legId, this.Sub() ?? string.Empty, IsOwner)));

  // #13: claim a failed single-source card leg for manual resolution BEFORE paying it by hand (OWNER only: it exists to pay card money as cash)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/legs/{legId:guid}/claim-manual")]
  public async Task<ActionResult<WithdrawalRes>> ClaimLegManual(Guid id, Guid legId, [FromBody] LegNoteReq req,
    [FromServices] IWithdrawalLegService legs) =>
    this.ReturnResult(await FullLegResponse(await legs.ClaimManualResolution(id, legId, this.Sub() ?? string.Empty, req.Note ?? string.Empty, IsOwner)));

  // OWNER only (body {note}): a held PayNow part that Airwallex PAID after it had failed is parked for finance; this closes it, proving
  // the transfer PAID with one fresh read, and completes the part as paid
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/legs/{legId:guid}/resolve-paid-after-failure")]
  public async Task<ActionResult<WithdrawalRes>> ResolvePaidAfterFailure(Guid id, Guid legId, [FromBody] LegNoteReq req,
    [FromServices] IWithdrawalLegService legs) =>
    this.ReturnResult(await FullLegResponse(await legs.ResolvePaidAfterFailure(id, legId, this.Sub() ?? string.Empty, req.Note ?? string.Empty, IsOwner)));

  // gives the leg back to the automatic return to the wallet
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/legs/{legId:guid}/release-manual")]
  public async Task<ActionResult<WithdrawalRes>> ReleaseLegManual(Guid id, Guid legId,
    [FromServices] IWithdrawalLegService legs) =>
    this.ReturnResult(await FullLegResponse(await legs.ReleaseManualResolution(id, legId, this.Sub() ?? string.Empty, IsOwner)));

  // #14: closes the finance incident of a refund that settled after its leg went back to the wallet
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/legs/{legId:guid}/resolve-late-settlement")]
  public async Task<ActionResult<WithdrawalRes>> ResolveLateSettlement(Guid id, Guid legId, [FromBody] ResolveLateReq req,
    [FromServices] IWithdrawalLegService legs) =>
    this.ReturnResult(await FullLegResponse(await legs.ResolveLateSettlement(id, legId, this.Sub() ?? string.Empty, req.Note ?? string.Empty, IsOwner, req.OverrideRequestKey)));

  private Task<Result<WithdrawalRes>> FullLegResponse(Result<WithdrawalPrincipal> principal) =>
    principal.ToAsyncResult().ThenAwait(p => service.Get(p.Id, null).NullToError(p.Id.ToString()))
      .Then(w => w.ToRes(this.CanSeePayoutDiagnostics), Errors.MapNone).ThenAwait(enrich.Enrich);

  private async Task<ActionResult<WithdrawalPrincipalRes>> OperationResponse(Result<WithdrawalPrincipal> result)
  {
    if (result.IsSuccess() && result.Get().Flow == WithdrawalFlow.Pieces)
    {
      var full = await FullLegResponse(result);
      if (full.IsFailure()) return this.ReturnUnitResult((Result<Unit>)full.FailureOrDefault());
      return this.Ok(full.Get());
    }
    return this.ReturnResult(await result.Then(p => p.ToRes(this.CanSeePayoutDiagnostics), Errors.MapNone)
      .ToAsyncResult().ThenAwait(enrich.Enrich));
  }
}
