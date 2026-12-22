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

// body of POST api/v1/admin/withdrawals/remake-as-pieces
public record RemakeAsPiecesReq
{
  public IReadOnlyList<Guid> WithdrawalIds { get; init; } = [];

  // report only (default); false applies and needs Confirm
  public bool DryRun { get; init; } = true;

  // the confirmToken of a dry run of the same ids (at most 30 minutes old)
  public string? Confirm { get; init; }

  // false (the default): the customers get NO email. Only an explicit true sends the "your withdrawal was upgraded"
  // notice (owner rule: no customer email from a migration unless the owner approved the email and its wording).
  // The notice is never retried automatically.
  public bool NotifyCustomers { get; init; } = false;
}

public record RemakeLegRes(string? Brand, string? Last4, string? Via, decimal Gross, decimal Fee, decimal Net,
  DateTime? TopUpAt, bool AbsorbedByFee);

public record RemakePlanRes(
  decimal CardAmount,
  IReadOnlyList<RemakeLegRes> Legs,
  decimal Fee,
  decimal Net,
  decimal Remainder,
  IReadOnlyList<string> RemainderReasons,
  string? CardRefusal,
  bool Verified
);

public record RemakeEntryRes(
  Guid WithdrawalId,
  string Outcome,
  string? Status,
  decimal? Amount,
  bool UserEmailPresent,
  bool Eligible,
  string? Reason,
  RemakePlanRes? Plan,
  Guid? NewWithdrawalId,
  string? Email,
  string? EmailError
);

public record RemakeAsPiecesRes(bool DryRun, string ConfirmToken, IReadOnlyList<RemakeEntryRes> Entries);

public static class WithdrawalRemakeMapper
{
  public static RemakeAsPiecesRes ToRes(this RemakeReport r) =>
    new(r.DryRun, r.ConfirmToken, r.Entries.Select(e => new RemakeEntryRes(
      e.WithdrawalId, Snake(e.Outcome.ToString()), e.Status?.ToString(), e.Amount, e.UserEmailPresent, e.Eligible, e.Reason,
      e.Plan == null ? null : new RemakePlanRes(
        e.Plan.CardAmount,
        e.Plan.Legs.Select(l => new RemakeLegRes(l.Brand, l.Last4, l.Via, l.Gross, l.Fee, l.Net, l.TopUpAt, l.AbsorbedByFee)).ToArray(),
        e.Plan.Fee, e.Plan.Net, e.Plan.Remainder, e.Plan.RemainderReasons, e.Plan.CardRefusal, e.Plan.Verified),
      e.NewWithdrawalId, e.Email?.ToString(), e.EmailError)).ToArray());

  // WouldRemake -> would_remake (the outcome words the owner reads)
  private static string Snake(string pascal) =>
    string.Concat(pascal.Select((c, i) => char.IsUpper(c) && i > 0 ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
}

[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/admin/withdrawals")]
public class WithdrawalRemakeController(IWithdrawalRemakeService service, IAuthHelper h) : AtomiControllerBase(h)
{
  // Re-makes legacy Pending card withdrawals as new-style ones on the customer's behalf. dryRun (the default)
  // plans each id WITHOUT writing (what the card source would take of that money, its legs, fee and net, and
  // what stays in the wallet) and returns a confirmToken. Applying needs dryRun=false AND that token, issued
  // for the same ids at most 30 minutes ago and matching a FRESH plan: any change since the dry run is refused
  // with 409. Per id: cancel the old withdrawal (normal legacy cancel), create ONE card withdrawal for the card
  // part (deterministic clientRequestId, so a re-run replays), one notice email ONLY when notifyCustomers is true (default false: no customer is emailed). One failure does not stop the
  // others. Admin only; apply also needs App:WalletPiecesEnabled.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPost("remake-as-pieces")]
  public async Task<ActionResult<RemakeAsPiecesRes>> RemakeAsPieces([FromBody] RemakeAsPiecesReq req)
  {
    var x = await service.Run(req.WithdrawalIds.ToArray(), req.DryRun, req.Confirm, this.HttpContext.RequestAborted, req.NotifyCustomers)
      .Then(r => r.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }
}
