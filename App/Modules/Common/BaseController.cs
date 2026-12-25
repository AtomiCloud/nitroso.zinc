using System.Net;
using App.Error;
using App.Error.Common;
using App.Error.V1;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Microsoft.AspNetCore.Mvc;

namespace App.Modules.Common;

public class AtomiControllerBase(IAuthHelper h) : ControllerBase
{
  protected ActionResult<T> Error<T>(HttpStatusCode code, IDomainProblem problem)
  {
    this.HttpContext.Items[Constants.ProblemContextKey] = problem;
    return this.StatusCode((int)code);
  }

  protected ActionResult Error(HttpStatusCode code, IDomainProblem problem)
  {
    this.HttpContext.Items[Constants.ProblemContextKey] = problem;
    return this.StatusCode((int)code);
  }

  // Error Mapping happens here
  private ActionResult MapException(Exception e)
  {
    return e switch
    {
      DomainProblemException d => d.Problem switch
      {
        EntityNotFound => this.Error(HttpStatusCode.NotFound, d.Problem),
        UnknownFileType unknownFileType => this.Error(
          HttpStatusCode.NotAcceptable,
          unknownFileType
        ),
        ValidationError validationError => this.Error(HttpStatusCode.BadRequest, validationError),
        Unauthorized unauthorizedError => this.Error(HttpStatusCode.Forbidden, unauthorizedError),
        Unauthenticated unauthenticatedError => this.Error(
          HttpStatusCode.Unauthorized,
          unauthenticatedError
        ),
        EntityConflict entityConflict => this.Error(HttpStatusCode.Conflict, entityConflict),
        MultipleEntityNotFound multipleEntityNotFound => this.Error(
          HttpStatusCode.NotFound,
          multipleEntityNotFound
        ),
        _ => this.Error(HttpStatusCode.BadRequest, d.Problem),
      },
      InvalidBookingOperationException iboe => this.Error(
        HttpStatusCode.BadRequest,
        new InvalidBookingOperation(iboe.Message, iboe.BookStatus, iboe.Operation)
      ),
      BookingPriceChangedException bpce => this.Error(
        HttpStatusCode.Conflict,
        new BookingPriceChanged(bpce.Message, bpce.Expected, bpce.Actual)
      ),
      RecoveryRetriesExhaustedException rree => this.Error(
        HttpStatusCode.Conflict,
        new RecoveryRetriesExhausted(
          rree.Message,
          rree.BookingId,
          rree.Retries,
          rree.MaxRetries,
          rree.Reason.ToString()
        )
      ),
      KtmbCheckRequiredException kcre => this.Error(
        HttpStatusCode.Conflict,
        new KtmbCheckRequired(kcre.Message, kcre.BookingId.ToString(), kcre.LastCheck?.ToString())
      ),
      PayoutRejectedException pre => this.Error(HttpStatusCode.BadRequest, new PayoutGatewayProblem(pre.Message)),
      PayoutUnconfirmedException pue => this.Error(HttpStatusCode.BadGateway, new PayoutGatewayProblem(pue.Message)),
      WithdrawalPiecesException wpe => this.Error(
        (HttpStatusCode)wpe.Status,
        new WithdrawalPiecesProblem(wpe.Code, wpe.Message,
          wpe.Quote == null ? null : App.Modules.Withdrawals.API.V1.WithdrawalPiecesMapper.ToRes(wpe.Quote), wpe.WithdrawalId,
          wpe.Available == null ? null : App.Modules.Withdrawals.API.V1.WithdrawalPiecesMapper.Money(wpe.Available.Value),
          wpe.LegacyWithdrawal)
      ),
      Domain.Roles.RoleGrantException rge => this.Error((HttpStatusCode)rge.Status, new RoleGrantProblem(rge.Code, rge.Message)),
      Domain.CashFloat.CashFloatException cfe => this.Error((HttpStatusCode)cfe.Status, new CashFloatProblem(cfe.Code, cfe.Message)),
      Domain.ServiceSwitch.ServiceSwitchException sse => this.Error((HttpStatusCode)sse.Status, new ServiceSwitchProblem(sse.Code, sse.Message)),
      PayeeNameException pne => this.Error(HttpStatusCode.BadRequest, new PayeeNameProblem(pne.Code, pne.Message)),
      PayNowApprovalRequiresAdminException pra => this.Error(HttpStatusCode.Forbidden, new PayNowRequiresAdmin(pra.Message)),
      InvalidWithdrawalOperationException iwoe => this.Error(
        HttpStatusCode.BadRequest,
        new InvalidWithdrawalOperation(iwoe.Message, iwoe.WithdrawStatus, iwoe.Operation)
      ),
      InvalidUserWipeOperationException iuwe => this.Error(
        HttpStatusCode.Conflict,
        new InvalidUserWipeOperation(iuwe.Message, iuwe.UserId, iuwe.Reason)
      ),
      TooManyOutstandingPaymentsException tmope => this.Error(
        HttpStatusCode.TooManyRequests,
        new TooManyOutstandingPayments(tmope.Message, tmope.Limit, tmope.Outstanding)
      ),
      InsufficientRefundablePoolException irpe => this.Error(
        HttpStatusCode.Conflict,
        new InsufficientRefundablePool(irpe.Message, irpe.Required, irpe.Available)
      ),
      RefundGatewayUnavailableException rgue => this.Error(
        HttpStatusCode.ServiceUnavailable,
        new RefundGatewayUnavailable(rgue.Message)
      ),
      InvalidResyncRequestException irre => this.Error(
        HttpStatusCode.BadRequest,
        new ValidationError(irre.Message, new Dictionary<string, string[]>())
      ),
      ResyncConfirmMismatchException rcme => this.Error(
        HttpStatusCode.Conflict,
        new EntityConflict(rcme.Message, typeof(Domain.Payment.Payment))
      ),
      FinancialEvidenceProtectedException fepe => this.Error(
        HttpStatusCode.Conflict,
        new EntityConflict(
          fepe.Message,
          fepe.Entity switch
          {
            "Payment" => typeof(Domain.Payment.Payment),
            "Withdrawal" => typeof(Domain.Withdrawal.Withdrawal),
            _ => typeof(Domain.Transaction.Transaction),
          }
        )
      ),
      UpgradeCancelConfirmMismatchException ucme => this.Error(
        HttpStatusCode.Conflict,
        new EntityConflict(ucme.Message, typeof(Domain.Withdrawal.Withdrawal))
      ),
      NotFoundException nfe => this.Error(
        HttpStatusCode.NotFound,
        new EntityNotFound(nfe.Message, nfe.Type, nfe.RequestIdentifier)
      ),
      _ => throw new AggregateException("Unhandled Exception", e),
    };
  }

  private ActionResult<T> MapException<T>(Exception e)
  {
    return this.MapException(e);
  }

  protected ActionResult ReturnUnitNullableResult(Result<Unit?> ent, EntityNotFound notFound)
  {
    if (ent.IsSuccess())
    {
      var suc = ent.Get();
      return suc == null ? this.Error(HttpStatusCode.NotFound, notFound) : this.NoContent();
    }

    var e = ent.FailureOrDefault();
    return this.MapException(e);
  }

  protected ActionResult ReturnUnitResult(Result<Unit> ent)
  {
    if (ent.IsSuccess())
      return this.NoContent();
    var e = ent.FailureOrDefault();
    return this.MapException(e);
  }

  protected ActionResult<T> ReturnNullableResult<T>(Result<T?> entity, EntityNotFound notFound)
  {
    if (entity.IsSuccess())
    {
      var suc = entity.Get();
      return suc == null ? this.Error<T>(HttpStatusCode.NotFound, notFound) : this.Ok(suc);
    }

    var e = entity.FailureOrDefault();
    return this.MapException<T>(e);
  }

  protected ActionResult<T> ReturnResult<T>(Result<T> entity)
  {
    return entity.IsSuccess()
      ? this.Ok(entity.Get())
      : this.MapException<T>(entity.FailureOrDefault());
  }

  protected Result<Unit> Guard(string? target)
  {
    if (target != null && this.Sub() == target)
      return new Unit();
    return new Unauthorized(
      "You are not authorized to access this resource",
      [new("sub", this.Sub() ?? "none")],
      [new("sub", target ?? "none")]
    ).ToException();
  }

  protected Task<Result<Unit>> GuardAsync(string? target)
  {
    return Task.FromResult(this.Guard(target));
  }

  protected Result<Unit> GuardOrAll(string? target, string field, params string[] value)
  {
    if ((target != null && this.Sub() == target) || h.HasAll(this.HttpContext.User, field, value))
      return new Unit().ToResult();
    h.Logger.LogInformation(
      "Auth Failed (All): Sub: {Sub}, Field: {Field}, Value: {@Value}, Target Pass: {TargetPass}, Field Pass: {FieldPass}",
      this.Sub(),
      field,
      value,
      target != null && this.Sub() == target,
      h.HasAny(this.HttpContext.User, field, value)
    );
    return new Unauthorized(
      "You are not authorized to access this resource",
      h.FieldToScope(this.HttpContext.User, field).Select(x => new Scope(field, x)).ToArray(),
      value.Select(x => new Scope(field, x)).ToArray()
    ).ToException();
  }

  protected Task<Result<Unit>> GuardOrAllAsync(string? target, string field, params string[] value)
  {
    return Task.FromResult(this.GuardOrAll(target, field, value));
  }

  protected Result<Unit> GuardOrAny(string? target, string field, params string[] value)
  {
    if ((target != null && this.Sub() == target) || h.HasAny(this.HttpContext.User, field, value))
      return new Unit().ToResult();

    h.Logger.LogInformation(
      "Auth Failed (Any): Sub: {Sub}, Field: {Field}, Value: {@Value}, Target Pass: {TargetPass}, Field Pass: {FieldPass}",
      this.Sub(),
      field,
      value,
      target != null && this.Sub() == target,
      h.HasAny(this.HttpContext.User, field, value)
    );
    return new Unauthorized(
      "You are not authorized to access this resource",
      h.FieldToScope(this.HttpContext.User, field).Select(x => new Scope(field, x)).ToArray(),
      value.Select(x => new Scope(field, x)).ToArray()
    ).ToException();
  }

  protected Task<Result<Unit>> GuardOrAnyAsync(string? target, string field, params string[] value)
  {
    return Task.FromResult(this.GuardOrAny(target, field, value));
  }

  protected Result<Unit> GuardRoleIgnoreCase(string role)
  {
    if (this.HasRoleIgnoreCase(role))
      return new Unit().ToResult();

    var tokenRoles = h.FieldToScope(this.HttpContext.User, AuthRoles.Field).ToArray();
    h.Logger.LogInformation(
      "Auth Failed (case-insensitive role): Role: {Role}, Token: {@TokenRoles}",
      role,
      tokenRoles
    );
    return new Unauthorized(
      "You are not authorized to access this resource",
      tokenRoles.Select(x => new Scope(AuthRoles.Field, x)).ToArray(),
      [new Scope(AuthRoles.Field, role)]
    ).ToException();
  }

  protected Task<Result<Unit>> GuardRoleIgnoreCaseAsync(string role)
  {
    return Task.FromResult(this.GuardRoleIgnoreCase(role));
  }

  protected string? Sub() => this.HttpContext.User?.Identity?.Name;

  // case-insensitive JWT role probe (legacy/manual Descope role casing is
  // not guaranteed) — used for data scoping and explicit secondary role
  // gates layered on top of endpoint authorization policies
  protected bool HasRoleIgnoreCase(string role) =>
    h.FieldToScope(this.HttpContext.User, AuthRoles.Field)
      .Any(r => string.Equals(r, role, StringComparison.OrdinalIgnoreCase));
}
