using App.StartUp.Services;
using System.Net.Mime;
using System.Text;
using App.Error.V1;
using App.Modules.Common;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Wallet;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace App.Modules.Withdrawals.API.V1;

[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/[controller]")]
[Route("api/v{version:apiVersion}/withdrawals")]
public partial class WithdrawalController(
  IWithdrawalService service,
  CreateWithdrawalReqValidator createWithdrawalReqValidator,
  RejectWithdrawalReqValidator rejectWithdrawalReqValidator,
  CancelWithdrawalReqValidator cancelWithdrawalReqValidator,
  SearchWithdrawalQueryValidator searchWithdrawalQueryValidator,
  ExportWithdrawalQueryValidator exportWithdrawalQueryValidator,
  SetWithdrawalSettingsReqValidator setWithdrawalSettingsReqValidator,
  IWithdrawalImageEnricher enrich,
  IWithdrawalExporter exporter,
  IFeeCalculator feeCalculator,
  IOptionsSnapshot<WithdrawalOption> withdrawalOptions,
  IAuthHelper h
) : AtomiControllerBase(h)
{
  private int RefundWindowDays => withdrawalOptions.Value.RefundWindowDays;
  private bool CanSeePayoutDiagnostics => h.FieldToScope(this.User, AuthRoles.Field)
    .Any(role => role.Equals(AuthRoles.Admin, StringComparison.OrdinalIgnoreCase)
      || role.Equals(AuthRoles.Owner, StringComparison.OrdinalIgnoreCase));

  // the effective owner: the claims transformation always adds the canonical lowercase "owner" role
  private bool IsOwner => h.FieldToScope(this.User, AuthRoles.Field)
    .Any(role => role.Equals(AuthRoles.Owner, StringComparison.OrdinalIgnoreCase));

  // The machine identity (tin's M2M token carries the tin role) — or anything
  // that is not plainly an admin. Fails closed: only an admin without the tin
  // role counts as a human approver.
  private bool IsMachineCaller
  {
    get
    {
      var roles = h.FieldToScope(this.User, AuthRoles.Field).ToArray();
      return roles.Any(r => r.Equals(AuthRoles.Tin, StringComparison.OrdinalIgnoreCase))
        || !roles.Any(r => r.Equals(AuthRoles.Admin, StringComparison.OrdinalIgnoreCase));
    }
  }

  // DEPRECATED: kept only so already-deployed frontends keep working during
  // rollout — use GET Fee/{type} instead, which also carries the flat
  // component. Returns the percentage as a rate, e.g. 0.04 = 4%.
  [Authorize, HttpGet("fee")]
  public async Task<ActionResult<FeeRes>> Fee()
  {
    var x = await feeCalculator
      .Current(FeeType.Withdrawal)
      .Then(s => new FeeRes(s.Percentage / 100m), Errors.MapNone);
    return this.ReturnResult(x);
  }

  // Withdrawal by pieces (contract: docs/withdrawal-pieces-api.md). Both
  // endpoints answer 400 pieces_not_enabled while App:WalletPiecesEnabled is
  // false and touch nothing. Own user, or staff acting for a user via userId.
  [Authorize, EnableRateLimiting(RateLimitPolicies.Read), HttpGet("pieces")]
  public async Task<ActionResult<WithdrawablePiecesRes>> Pieces(
    [FromQuery] string? userId,
    [FromServices] IWithdrawalPiecesService pieces
  )
  {
    var target = userId ?? this.Sub() ?? string.Empty;
    var x = await this.GuardOrAllAsync(target, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => pieces.Pieces(target, false, this.HttpContext.RequestAborted))
      .Then(v => v.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  // contract v2.0: where the money can go back to (one card per card, plus PayNow)
  [Authorize, EnableRateLimiting(RateLimitPolicies.Read), HttpGet("sources")]
  public async Task<ActionResult<WithdrawalSourcesRes>> Sources(
    [FromQuery] string? userId,
    [FromServices] IWithdrawalPiecesService pieces,
    [FromServices] IWithdrawalPiecesConfig config
  )
  {
    var target = userId ?? this.Sub() ?? string.Empty;
    var x = await this.GuardOrAllAsync(target, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => pieces.Sources(target, false, this.HttpContext.RequestAborted))
      .Then(v => v.ToRes() with { MinWithdrawalAmount = WithdrawalPiecesMapper.Money(config.MinWithdrawalAmount) }, Errors.MapNone);
    return this.ReturnResult(x);
  }

  // contract v2.0: { source, amount }. A v1 picks body is refused (use_sources).
  [Authorize, EnableRateLimiting(RateLimitPolicies.Read), HttpPost("quote")]
  public async Task<ActionResult<WithdrawalQuoteRes>> Quote(
    [FromBody] WithdrawalQuoteReq req,
    [FromServices] IWithdrawalPiecesService pieces,
    [FromServices] IWithdrawalPiecesConfig config
  )
  {
    var target = req.UserId ?? this.Sub() ?? string.Empty;
    var x = await this.GuardOrAllAsync(target, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => !config.Enabled
        ? Task.FromResult<Result<WithdrawalQuote>>(new WithdrawalPiecesException(PiecesProblem.NotEnabled, 400, "Withdrawal by pieces is not enabled."))
        : req.Picks != null
          ? Task.FromResult<Result<WithdrawalQuote>>(new WithdrawalPiecesException(PiecesProblem.UseSources, 400, "Withdraw from one source: send source and amount, not picks."))
          : pieces.QuoteSource(target, req.Source, req.Amount ?? 0m, false, this.HttpContext.RequestAborted))
      .Then(q => q.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  [Authorize, HttpGet]
  public async Task<ActionResult<IEnumerable<WithdrawalPrincipalRes>>> Search(
    [FromQuery] SearchWithdrawalQuery query
  )
  {
    var x = await this.GuardOrAllAsync(query.UserId, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ =>
        searchWithdrawalQueryValidator.ValidateAsyncResult(query, "Invalid SearchWithdrawalQuery")
      )
      .ThenAwait(q => service.Search(q.ToDomain()))
      .Then(x => x.Select(u => u.ToRes(this.CanSeePayoutDiagnostics)), Errors.MapNone)
      .ThenAwait(x => enrich.Enrich(x));

    return this.ReturnResult(x);
  }

  // Owner-only tax evidence export. TWO gates on purpose, matching the owner-gated
  // endpoints in UserController: the OnlyAdmin policy keeps ordinary customer JWTs
  // and tin's M2M token out of the action body entirely, and the owner check below
  // narrows that further to owners. Without the policy the in-method guard would be
  // the single thing between any authenticated caller and the full ledger, so a
  // refactor that dropped or reordered one line would fail open.
  //
  // The owner role is matched case-insensitively (Descope role casing is not
  // guaranteed); a missing role surfaces as the normal 403 domain problem.
  [Authorize(Policy = AuthPolicies.OnlyOwner), HttpGet("export")]
  [ProducesResponseType<string>(StatusCodes.Status200OK, "text/csv")]
  public async Task<ActionResult> Export([FromQuery] ExportWithdrawalQuery query)
  {
    var validated = await this.GuardRoleIgnoreCaseAsync(AuthRoles.Owner)
      .ThenAwait(_ =>
        exportWithdrawalQueryValidator.ValidateAsyncResult(query, "Invalid ExportWithdrawalQuery")
      );
    if (validated.IsFailure())
      return this.ReturnUnitResult((Result<Unit>)validated.FailureOrDefault());

    PreparedWithdrawalExport prepared;
    try
    {
      var preparedResult = await exporter.Prepare(
        validated.SuccessOrDefault().ToDomain(),
        this.HttpContext.RequestAborted
      );
      if (preparedResult.IsFailure())
        return this.ReturnUnitResult((Result<Unit>)preparedResult.FailureOrDefault());
      prepared = preparedResult.SuccessOrDefault();
    }
    catch (OperationCanceledException) when (this.HttpContext.RequestAborted.IsCancellationRequested)
    {
      this.HttpContext.Abort();
      return new EmptyResult();
    }

    this.Response.ContentType = "text/csv; charset=utf-8";
    this.Response.Headers.ContentDisposition =
      $"attachment; filename=\"{WithdrawalCsv.FileName(query.After, query.Before)}\"";
    this.Response.Headers["Access-Control-Expose-Headers"] = "Content-Disposition";
    this.Response.Headers.CacheControl = "no-store";

    try
    {
      Result<Unit> written;
      {
        await using var writer = new StreamWriter(
          this.Response.Body,
          new UTF8Encoding(false),
          bufferSize: 64 * 1024,
          leaveOpen: true
        );
        written = await exporter.Write(prepared, writer, this.HttpContext.RequestAborted);
        await writer.FlushAsync();
      }
      if (written.IsFailure())
        this.HttpContext.Abort();
    }
    catch (OperationCanceledException) when (this.HttpContext.RequestAborted.IsCancellationRequested)
    {
      this.HttpContext.Abort();
    }
    catch
    {
      this.HttpContext.Abort();
      throw;
    }

    return new EmptyResult();
  }

  // Owner-only historic-refund comb, phase 1: READ-ONLY. Lists every Airwallex
  // refund created in the window and reports which withdrawal each belongs to,
  // in four buckets — matched, ambiguous, unowned, already attached. Writes
  // NOTHING, so it is safe to run repeatedly while a human reads the ambiguous
  // bucket (refunds issued manually before WithdrawalMethod.CardRefund existed
  // sit on PayNow withdrawals with no evidence, and the gateway data alone
  // cannot always name their owner).
  //
  // Same two gates as Export, for the same reason: this walks the whole
  // withdrawal ledger of every affected user.
  [Authorize(Policy = AuthPolicies.OnlyOwner), HttpGet("reconcile-refunds")]
  public async Task<ActionResult<RefundReconciliationRes>> ReconcileRefundsReport(
    [FromQuery] ReconcileRefundsQuery query,
    [FromServices] ReconcileRefundsQueryValidator validator,
    [FromServices] RefundReconciliationRunner runner
  )
  {
    var x = await this.GuardRoleIgnoreCaseAsync(AuthRoles.Owner)
      .ThenAwait(_ => validator.ValidateAsyncResult(query, "Invalid ReconcileRefundsQuery"))
      .ThenAwait(q =>
      {
        var (from, to) = ReconcileWindow(q);
        return runner.Report(from, to, DateTime.UtcNow);
      })
      .Then(report => report.ToRes(), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // Phase 2: WRITES. Attaches a refund fragment for the confidently-matched
  // bucket only — the ambiguous bucket is never applied, by construction. The
  // match is re-derived from fresh gateway and database state inside the
  // runner, so this cannot be steered toward an assignment phase 1 would not
  // have offered. Idempotent: a refund that already has a fragment is skipped.
  [Authorize(Policy = AuthPolicies.OnlyOwner), HttpPost("reconcile-refunds")]
  public async Task<ActionResult<RefundReconciliationApplyRes>> ReconcileRefundsApply(
    [FromQuery] ReconcileRefundsQuery query,
    [FromServices] ReconcileRefundsQueryValidator validator,
    [FromServices] RefundReconciliationRunner runner
  )
  {
    var x = await this.GuardRoleIgnoreCaseAsync(AuthRoles.Owner)
      .ThenAwait(_ => validator.ValidateAsyncResult(query, "Invalid ReconcileRefundsQuery"))
      .ThenAwait(q =>
      {
        var (from, to) = ReconcileWindow(q);
        return runner.Apply(from, to, DateTime.UtcNow);
      })
      .Then(report => report.ToRes(), Errors.MapAll);
    return this.ReturnResult(x);
  }

  // Inclusive calendar days in the export's business timezone, so a window
  // asked for here covers the same rows the CSV would show for those dates.
  // An absent bound opens that end: the runner clamps the start to the
  // gateway's retention horizon and warns about what it had to drop.
  private static (DateTime From, DateTime To) ReconcileWindow(ReconcileRefundsQuery query)
  {
    var sgt = TimeZoneInfo.FindSystemTimeZoneById("Asia/Singapore");
    var from =
      query.After?.ToDate().ToZonedDateTime(TimeOnly.MinValue, sgt)
      ?? DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
    var to =
      query.Before?.ToDate().AddDays(1).ToZonedDateTime(TimeOnly.MinValue, sgt)
      ?? DateTime.UtcNow;
    return (from, to);
  }

  [Authorize, HttpGet("{id:guid}")]
  public async Task<ActionResult<WithdrawalRes>> Get(Guid id, string? userId)
  {
    var wallet = await this.GuardOrAllAsync(userId, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => service.Get(id, userId))
      .Then(x => x?.ToRes(this.CanSeePayoutDiagnostics), Errors.MapNone)
      .ThenAwait(x => Utility.Utils.ToNullableTaskResultOr(x, r => enrich.Enrich(r)));

    return this.ReturnNullableResult(
      wallet,
      new EntityNotFound("Wallet Not Found", typeof(Wallet), id.ToString())
    );
  }

  // ONE PDF receipt for a FINAL withdrawal, covering every leg (card refunds with their ARN, PayNow payouts,
  // money that went back to the wallet), old-style and new-style alike. Rendered on demand from the current
  // state, so an ARN published later shows up on the next download. Auth: the withdrawal's owner, or staff
  // (admin / owner role). Anyone else gets 404 (never 403: the id must not leak). 409 receipt_not_final while
  // the withdrawal is still open, 409 receipt_not_available when no money moved or a payout later failed.
  [Authorize, EnableRateLimiting(RateLimitPolicies.Read), HttpGet("{id:guid}/receipt")]
  [Produces("application/pdf")]
  public async Task<ActionResult> Receipt(Guid id, [FromServices] IWithdrawalReceiptService receipts)
  {
    // a caller without a user id can only ever match nothing (never "staff")
    var onlyUser = this.CanSeePayoutDiagnostics ? null : this.Sub() ?? string.Empty;
    var file = await receipts.Get(id, onlyUser);
    if (file.IsFailure())
      return this.ReturnUnitResult((Result<Unit>)file.FailureOrDefault());
    this.Response.Headers.CacheControl = "no-store";
    this.Response.Headers["Access-Control-Expose-Headers"] = "Content-Disposition";
    return this.File(file.SuccessOrDefault().Pdf, "application/pdf", file.SuccessOrDefault().FileName);
  }

  [Authorize, EnableRateLimiting(RateLimitPolicies.Create), HttpPost("{userId}")]
  public async Task<ActionResult<WithdrawalPrincipalRes>> Create(
    string userId,
    [FromBody] CreateWithdrawalReq req
  )
  {
    var withdrawal = await this.GuardOrAllAsync(userId, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ =>
        createWithdrawalReqValidator.ValidateAsyncResult(req, "Invalid CreateWithdrawalReq")
      )
      .ThenAwait(r => service.Create(userId, r.ToDomain(), this.RefundWindowDays))
      .Then(x => x.ToRes(this.CanSeePayoutDiagnostics), Errors.MapNone)
      .ThenAwait(x => enrich.Enrich(x));

    return this.ReturnResult(withdrawal);
  }

  [Authorize, HttpPost("{userId}/{id:guid}/cancel")]
  public async Task<ActionResult<WithdrawalPrincipalRes>> Cancel(
    Guid id,
    string userId,
    [FromBody] CancelWithdrawalReq req
  )
  {
    var withdrawal = await this.GuardOrAllAsync(userId, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ =>
        cancelWithdrawalReqValidator
          .ValidateAsyncResult(req, "Invalid CancelWithdrawalReq")
          .ThenAwait(r => service.Cancel(id, userId, r.Note))
          .Then(x => x.ToRes(this.CanSeePayoutDiagnostics), Errors.MapNone)
      )
      .ThenAwait(enrich.Enrich);

    return this.ReturnResult(withdrawal);
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/reject")]
  public async Task<ActionResult<WithdrawalPrincipalRes>> Reject(
    Guid id,
    [FromBody] RejectWithdrawalReq req
  )
  {
    var userId = this.Sub();
    var withdrawal = await rejectWithdrawalReqValidator
      .ValidateAsyncResult(req, "Invalid RejectWithdrawalReq")
      .ThenAwait(x => service.Reject(id, userId!, req.Note));

    return await OperationResponse(withdrawal);
  }

  // Initiates the automated Airwallex payout: Pending -> Processing; the
  // gateway webhooks complete (or fail/park) the withdrawal. PayNow creates
  // a transfer; CardRefund creates refunds against the payments that funded
  // the wallet. Callable by admins (argon Approve button) and by tin's
  // withdrawer sweep — but tin may approve CARD REFUNDS only: a PayNow
  // payout needs a human admin (403 paynow_requires_admin for tin).
  [Authorize(Policy = AuthPolicies.AdminOrTin), HttpPost("{id:guid}/approve")]
  public async Task<ActionResult<WithdrawalPrincipalRes>> Approve(
    Guid id,
    [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] ApproveWithdrawalReq? req = null)
  {
    // pieces approval is for a human admin only: refuse non-admins AND the
    // machine identity (a token carrying tin, even alongside admin)
    if (!this.CanSeePayoutDiagnostics || this.IsMachineCaller)
    {
      var current = await service.Get(id, null);
      if (current.IsFailure()) return await OperationResponse(current.FailureOrDefault()!);
      if (current.Get()?.Principal.Flow == WithdrawalFlow.Pieces)
        return this.ReturnUnitResult((Result<Unit>)new App.Error.V1.Unauthorized(
          "Pieces withdrawals require a human administrator to approve.", [], [new App.Error.Common.Scope(AuthRoles.Field, AuthRoles.Admin)]).ToException());
    }
    if (req?.ExpectedLegs?.Any(l => l == null) == true)
      return await OperationResponse(new WithdrawalPiecesException("legs_changed", 409,
        "The approval snapshot contains an invalid leg. Reload and review the current legs."));
    var x = await service
      .Approve(id, this.RefundWindowDays, req?.PayeeName, req?.ExpectedLegs?.Select(l => new ExpectedWithdrawalLeg(
        l.LegId, Enum.TryParse<WithdrawalLegStatus>(l.Status, out var status) && Enum.IsDefined(status) ? status : (WithdrawalLegStatus)(-1),
        l.Gross, l.Net, l.PayNow is { } beneficiary ? new ExpectedPayNow(beneficiary.FullName, beneficiary.Phone) : null)).ToArray(), this.IsMachineCaller);
    return await OperationResponse(x);
  }

  // The withdrawal settings in effect right now (defaults when never
  // configured). Readable by ANY authenticated caller: the create dialog
  // needs the method availability for regular users, and tin's sweep polls
  // SweepEnabled — plain [Authorize] admits tin's M2M token, since it is the
  // same JWT bearer authentication the AdminOrTin endpoints already pass
  // (the policy only ADDS a roles check on top).
  [Authorize, HttpGet("settings/current")]
  public async Task<ActionResult<WithdrawalSettingsRes>> GetSettings(
    [FromServices] IWithdrawalPiecesConfig config
  )
  {
    var x = await service.GetCurrentSettings().Then(s => s.ToRes() with { MinWithdrawalAmount = WithdrawalPiecesMapper.Money(config.MinWithdrawalAmount), PayByHandEnabled = config.PayByHandEnabled }, Errors.MapNone);
    return this.ReturnResult(x);
  }

  // Replace the withdrawal settings (insert-only latest, like PrioritySettings)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("settings")]
  public async Task<ActionResult<WithdrawalSettingsRes>> SetSettings(
    [FromBody] SetWithdrawalSettingsReq req,
    [FromServices] IWithdrawalPiecesConfig config
  )
  {
    var x = await setWithdrawalSettingsReqValidator
      .ValidateAsyncResult(req, "Invalid SetWithdrawalSettingsReq")
      .ThenAwait(r => service.CreateSettings(r.ToDomain()))
      .Then(s => s.Record.ToRes() with { MinWithdrawalAmount = WithdrawalPiecesMapper.Money(config.MinWithdrawalAmount), PayByHandEnabled = config.PayByHandEnabled }, Errors.MapNone);
    return this.ReturnResult(x);
  }

  // How much the user could withdraw via card refunds right now: captured
  // card payments inside the refund window, minus refunds already issued
  // against them. Owner-or-staff visibility, same as the withdrawal listing.
  [Authorize, EnableRateLimiting(RateLimitPolicies.Read), HttpGet("refundable/{userId}")]
  public async Task<ActionResult<RefundablePoolRes>> Refundable(string userId)
  {
    var x = await this.GuardOrAllAsync(userId, AuthRoles.Field, AuthRoles.Admin)
      .ThenAwait(_ => service.RefundableOverview(userId, this.RefundWindowDays)
        .ThenAwait(o => service.RefundRejectedByCard(userId)
          .Then(rejected => new RefundablePoolRes(o.Pool, this.RefundWindowDays, rejected, Math.Floor(o.PayNowRoom * 100m) / 100m), Errors.MapNone)));
    return this.ReturnResult(x);
  }

  // Admin escape hatch: finalize a confirmed Processing withdrawal whose
  // settled webhook was permanently lost, after checking the transfer on the
  // Airwallex dashboard. Idempotent — takes the same path the webhook would.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/complete-payout")]
  public async Task<ActionResult<WithdrawalPrincipalRes>> ForceCompletePayout(Guid id)
  {
    var userId = this.Sub();
    var x = await service
      .ForceCompletePayout(id, userId!);
    return await OperationResponse(x);
  }

  // Reconciliation sweep entry (tin every 6h, or an admin): looks the
  // transfer up at the gateway and settles/fails/parks accordingly
  [Authorize(Policy = AuthPolicies.AdminOrTin), HttpPost("{id:guid}/reconcile")]
  public async Task<ActionResult<WithdrawalPrincipalRes>> Reconcile(Guid id)
  {
    var x = await service
      .Reconcile(id);
    return await OperationResponse(x);
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/payout-receipt")]
  public async Task<ActionResult<WithdrawalPrincipalRes>> PayoutReceipt(Guid id,
    [FromServices] App.Modules.Withdrawals.Data.WithdrawalSettlementEffects effects,
    [FromServices] App.Modules.Withdrawals.Data.WithdrawalLegEffects legEffects)
  {
    var x = await service.Get(id, null).NullToError(id.ToString())
      .ThenAwait(w => w.Principal.Flow == WithdrawalFlow.Pieces ? legEffects.Regenerate(id) : effects.Regenerate(id))
      .ThenAwait(_ => service.Get(id, null).NullToError(id.ToString()))
      .Then(w => w.Principal, Errors.MapNone);
    return await OperationResponse(x);
  }

  // Admin resolution for a parked withdrawal: back to Pending for another
  // automated attempt (only after verifying no live transfer at the gateway)
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/requeue")]
  public async Task<ActionResult<WithdrawalPrincipalRes>> Requeue(Guid id)
  {
    var x = await service
      .Requeue(id)
      .Then(w => w.ToRes(this.CanSeePayoutDiagnostics), Errors.MapNone)
      .ThenAwait(enrich.Enrich);
    return this.ReturnResult(x);
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin)]
  [HttpPost("{id:guid}/complete")]
  [Consumes(MediaTypeNames.Multipart.FormData)]
  public async Task<ActionResult<WithdrawalPrincipalRes>> Complete(Guid id, IFormFile file,
    [FromForm] string? note, [FromForm] bool acknowledgeCardCashOut)
  {
    var userId = this.Sub();
    using var stream = new MemoryStream();

    await file.CopyToAsync(stream);
    var x = await service
      .Complete(id, userId!, "", stream,
        // a back-to-card withdrawal holds card money: owner only + acknowledgement + reason (the role is read from the claims)
        new HandPayment { PaidVia = HandPaidVia.PayNow, Note = note, AcknowledgeCardCashOut = acknowledgeCardCashOut, IsOwner = IsOwner })
      .Then(x => x.ToRes(this.CanSeePayoutDiagnostics), Errors.MapNone)
      .ThenAwait(enrich.Enrich);
    return this.ReturnResult(x);
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpDelete("{id:guid}")]
  public async Task<ActionResult<WithdrawalPrincipalRes>> Delete(Guid id)
  {
    var user = await service.Delete(id);
    return this.ReturnUnitNullableResult(
      user,
      new EntityNotFound("User Not Found", typeof(WithdrawalPrincipal), id.ToString())
    );
  }
}
