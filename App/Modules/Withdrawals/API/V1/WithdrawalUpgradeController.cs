using System.Net.Mime;
using App.Modules.Common;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using Asp.Versioning;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Modules.Withdrawals.API.V1;

// body of POST api/v1/admin/withdrawals/cancel-for-upgrade
public record CancelForUpgradeReq
{
  public IReadOnlyList<Guid> WithdrawalIds { get; init; } = [];

  // report only (default); false applies and needs Confirm
  public bool DryRun { get; init; } = true;

  // the confirmToken of a dry run of the same ids (at most 30 minutes old)
  public string? Confirm { get; init; }

  // owner rule: no customer email from this migration tool unless the owner asked for it. Default false: the cancel is applied,
  // nobody is emailed (a re-run never emails either).
  public bool NotifyCustomers { get; init; }
}

public record CancelForUpgradeEntryRes(
  Guid WithdrawalId,
  string Outcome,
  string? Status,
  decimal? Amount,
  bool UserEmailPresent,
  bool Eligible,
  string? Reason,
  string? Email,
  string? EmailError
);

public record CancelForUpgradeRes(bool DryRun, string ConfirmToken, IReadOnlyList<CancelForUpgradeEntryRes> Entries);

public static class WithdrawalUpgradeMapper
{
  public static CancelForUpgradeRes ToRes(this UpgradeCancelReport r) =>
    new(
      r.DryRun,
      r.ConfirmToken,
      r.Entries.Select(e => new CancelForUpgradeEntryRes(
        e.WithdrawalId,
        e.Outcome.ToString(),
        e.Status?.ToString(),
        e.Amount,
        e.UserEmailPresent,
        e.Eligible,
        e.Reason,
        e.Email?.ToString(),
        e.EmailError
      )).ToArray()
    );
}

[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/admin/withdrawals")]
public class WithdrawalUpgradeController(IWithdrawalUpgradeCancelService service, IAuthHelper h)
  : AtomiControllerBase(h)
{
  // One-off cut-over tool. dryRun (the default) lists each id with its status,
  // amount, whether the user has an email and whether it is eligible (Pending,
  // legacy flow), and returns a confirmToken. Applying needs dryRun=false AND
  // that token, issued for the same ids at most 30 minutes ago and matching a
  // FRESH plan: any change since the dry run is refused with 409. Each eligible
  // withdrawal goes through the normal Cancel service path (the reserve returns
  // to the same pieces); one failure does not stop the others; a re-run skips
  // what is already cancelled and never emails twice. NO customer email goes out unless the request has notifyCustomers: true (owner rule: no email from a migration tool unless asked for). Admin only; apply also
  // needs App:WalletPiecesEnabled.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("cancel-for-upgrade")]
  public async Task<ActionResult<CancelForUpgradeRes>> CancelForUpgrade(
    [FromBody] CancelForUpgradeReq req
  )
  {
    var x = await service.Run(req.WithdrawalIds.ToArray(), req.DryRun, req.Confirm, this.HttpContext.RequestAborted, req.NotifyCustomers)
      .Then(r => r.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }
}
