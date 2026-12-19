using App.Modules.Common;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using Asp.Versioning;
using CSharp_Result;
using Domain.Payment;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Modules.Payments.API.V1;

public record PaymentSyncRes(Guid PaymentId, string Outcome, string? GatewayStatus, string StatusBefore, decimal? CreditedAmount);

// An admin re-reads ONE deposit's intent at Airwallex now and settles it through the payment_intent
// webhook's own path (the same as the automatic reconcile worker): a SUCCEEDED intent whose webhook
// never arrived is credited exactly once; anything else is written through the webhook's status path.
// Audited as payment.sync with the admin as actor, in the same transaction as any write.
[ApiVersion(1.0)]
[ApiController]
[Route("api/v{version:apiVersion}/admin/payments")]
public class PaymentSyncController(IPaymentReconcileService reconcile, IAuthHelper auth) : AtomiControllerBase(auth)
{
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("{id:guid}/sync")]
  public async Task<ActionResult<PaymentSyncRes>> Sync(Guid id, CancellationToken ct)
  {
    var result = await reconcile.SyncOne(id, audited: true, ct);
    return this.ReturnResult(result.Then(r => new PaymentSyncRes(id, Outcome(r.Outcome), r.GatewayStatus, r.StatusBefore, r.CreditedAmount), Errors.MapNone));
  }

  public static string Outcome(PaymentSyncOutcome o) => o switch
  {
    PaymentSyncOutcome.Credited => "credited",
    PaymentSyncOutcome.AlreadyCredited => "already_credited",
    PaymentSyncOutcome.Updated => "updated",
    PaymentSyncOutcome.Unchanged => "unchanged",
    _ => "not_found_at_gateway",
  };
}
