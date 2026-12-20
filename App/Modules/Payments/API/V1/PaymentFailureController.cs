using App.Error.V1;
using App.Modules.Common;
using App.StartUp.Registry;
using App.StartUp.Services;
using App.StartUp.Services.Auth;
using Asp.Versioning;
using CSharp_Result;
using Domain.Payment;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace App.Modules.Payments.API.V1;

public record PaymentFailureRes(string Reason, bool NothingCharged);

[ApiVersion(1.0)]
[ApiController]
[Route("api/v{version:apiVersion}/Payment")]
public class PaymentFailureController(
  IPaymentService payments,
  IDepositFailureDiagnosis diagnosis,
  IPaymentCreditEvidence credits,
  IAuthHelper auth
) : AtomiControllerBase(auth)
{
  // Ownership and immutable wallet credit evidence precede even a cached diagnosis.
  [Authorize, EnableRateLimiting(RateLimitPolicies.DepositDiagnosis), HttpGet("id/{id:guid}/failure")]
  [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
  public async Task<ActionResult<PaymentFailureRes>> Failure(Guid id, CancellationToken ct)
  {
    var found = await payments.GetById(id);
    if (found.IsFailure()) return this.ReturnResult(found.Then(_ => DepositFailureCache.Unknown, Errors.MapNone));
    var payment = found.Get();
    if (payment is null || (!this.HasRoleIgnoreCase(AuthRoles.Admin)
      && (this.Sub() is not { Length: > 0 } sub || sub != payment.Wallet.UserId)))
      return this.NotFound();

    var stored = payment.Principal;
    if (payment.Transaction is not null || stored.Record.CapturedAmount > 0m
      || string.Equals(stored.Record.Status, "SUCCEEDED", StringComparison.OrdinalIgnoreCase)
      || stored.Statuses.Keys.Any(s => string.Equals(s, "SUCCEEDED", StringComparison.OrdinalIgnoreCase))
      || stored.Reference.Gateway != "Airwallex")
      return this.Ok(DepositFailureCache.Unknown);

    try
    {
      if (await credits.HasCredit(id, ct)) return this.Ok(DepositFailureCache.Unknown);
      var result = await diagnosis.Read(id, stored.Reference.ExternalReference, this.Sub() ?? "", ct);
      // Credit may have committed while the provider was being read. Never reuse a cached no-charge
      // answer over the immutable marker, even when the linked ledger row was subsequently removed.
      if (result.NothingCharged && await credits.HasCredit(id, ct)) return this.Ok(DepositFailureCache.Unknown);
      return this.Ok(result);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      return this.Ok(DepositFailureCache.Unknown);
    }
  }
}
