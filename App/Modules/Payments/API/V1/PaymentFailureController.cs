using App.Error.V1;
using App.Modules.Common;
using App.Modules.Withdrawals;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services;
using App.StartUp.Services.Auth;
using Asp.Versioning;
using CSharp_Result;
using Domain.Payment;
using Domain.Withdrawal;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace App.Modules.Payments.API.V1;

public record PaymentFailureRes(string Reason, bool NothingCharged);

[ApiVersion(1.0)]
[ApiController]
[Route("api/v{version:apiVersion}/Payment")]
public class PaymentFailureController(
  IPaymentService payments,
  IPaymentIntentReader reader,
  IGatewayCallBudget budget,
  IOptionsMonitor<AppOption> app,
  IAuthHelper auth
) : AtomiControllerBase(auth)
{
  // Ownership is checked BEFORE spending any gateway budget. No data is changed.
  [Authorize, EnableRateLimiting(RateLimitPolicies.Read), HttpGet("id/{id:guid}/failure")]
  [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
  public async Task<ActionResult<PaymentFailureRes>> Failure(Guid id, CancellationToken ct)
  {
    var found = await payments.GetById(id);
    if (found.IsFailure()) return this.ReturnResult(found.Then(_ => new PaymentFailureRes("Unknown", false), Errors.MapNone));
    var payment = found.Get();
    if (payment is null || (!this.HasRoleIgnoreCase(AuthRoles.Admin)
      && (this.Sub() is not { Length: > 0 } sub || sub != payment.Wallet.UserId)))
      return this.NotFound();

    var stored = payment.Principal;
    if (payment.Transaction is not null || stored.Record.CapturedAmount > 0m
      || string.Equals(stored.Record.Status, "SUCCEEDED", StringComparison.OrdinalIgnoreCase)
      || stored.Statuses.Keys.Any(s => string.Equals(s, "SUCCEEDED", StringComparison.OrdinalIgnoreCase))
      || stored.Reference.Gateway != "Airwallex")
      return this.Ok(new PaymentFailureRes("Unknown", false));

    var o = ReconcileWorker.Settings(app.CurrentValue.AutoReconcile);
    var meter = new GatewayCallMeter(budget, o.MaxGatewayCallsPerMinute, TimeSpan.FromSeconds(o.MaxPauseSeconds));
    using var scope = GatewayCallMeter.Begin(meter);
    var read = await reader.Read(stored.Reference.ExternalReference, ct);
    // Includes timeouts, gateway 404, exhausted shared budget and 429. No raw error escapes.
    if (read.IsFailure() || read.Get() is not { } intent
      || intent.IntentId != stored.Reference.ExternalReference
      || intent.CapturedAmount > 0m
      || string.Equals(intent.Status, "SUCCEEDED", StringComparison.OrdinalIgnoreCase))
      return this.Ok(new PaymentFailureRes("Unknown", false));
    return this.Ok(new PaymentFailureRes(intent.FailureReason.ToString(), intent.NothingCharged));
  }
}
