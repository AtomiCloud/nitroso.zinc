using System.Net.Mime;
using App.Error.V1;
using App.Modules.Common;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace App.Modules.Withdrawals.API.V1;

// GET api/v1/admin/withdrawals/list. Same filters as GET Withdrawal (id, userId, completerId, min, max, status, before,
// after, limit <= 100, skip), plus: inProgress (Pending + Processing + RequireManualIntervention, instead of status) and
// q (free text: id, PayNow number, payout confirmation, amount, or the customer's username).
public record AdminWithdrawalListQuery(
  Guid? Id,
  string? UserId,
  string? CompleterId,
  decimal? Min,
  decimal? Max,
  string? Status,
  bool? InProgress,
  string? Before,
  string? After,
  string? Q,
  int? Limit,
  int? Skip
);

// who asked: the id and the username only (no email)
public record AdminListUserRes(string Id, string Username);

// An old-style back-to-card withdrawal that is still Pending: a card payment its refund would go to. Estimated from the
// database alone (captured, inside the refund window, card payments only, minus the refunds zinc planned); the exact plan
// needs the gateway and stays on GET admin/withdrawals/{id}/card-refund-preview.
public record AdminListPlannedCardRes(
  Guid PaymentId,
  string PaymentRef,
  DateTime TopUpAt,
  decimal Amount,
  PieceCardRes? Card,
  string? Via,
  string Source
);

// The card window of this withdrawal's Pending card parts. At = when it closes; DaysLeft is rounded up; Urgent = closed or
// under 7 days left. Basis: "pieces" (oldest top-up + 177 days) or "legacy" (oldest card payment + 180 days).
public record AdminListDeadlineRes(DateTime At, int DaysLeft, bool Urgent, bool Closed, int WindowDays, string Basis);

public record AdminWithdrawalListRowRes(
  // the same shape as GET Withdrawal per row (status, record, payout, payee, flow ...) EXCEPT the images: the list does not run the image enricher, so complete.receipt is the raw storage key and payoutReceipt.url is null
  WithdrawalPrincipalRes Principal,
  AdminListUserRes User,
  Guid WalletId,
  decimal Amount,
  // null while not known: an old-style payout's fee is set at approval
  decimal? Fee,
  decimal? Net,
  // new style: every leg, the same shape as GET Withdrawal/{id}
  IReadOnlyList<WithdrawalLegRes> Legs,
  // old style: the card refunds already made
  IReadOnlyList<WithdrawalRefundRes> Refunds,
  IReadOnlyList<AdminListPlannedCardRes> PlannedCards,
  AdminListDeadlineRes? Deadline,
  // card_window_urgent | card_window_closed
  IReadOnlyList<string> Flags
);

public record AdminWithdrawalListRes(int Total, int Limit, int Skip, IReadOnlyList<AdminWithdrawalListRowRes> Rows);

public static class AdminWithdrawalListMapper
{
  public static AdminListDeadlineRes ToRes(this CardDeadline d) =>
    new(WithdrawalPiecesMapper.Utc(d.At), d.DaysLeft, d.Urgent, d.Closed, d.WindowDays, d.Basis);

  public static AdminWithdrawalListRowRes ToRes(this AdminListRow row, int railWindowDays, int refundWindowDays, DateTime now)
  {
    var w = row.Withdrawal;
    var p = w.Principal;
    var full = w.ToRes(true);
    var isPieces = p.Flow == WithdrawalFlow.Pieces;
    decimal? fee = null;
    decimal? net = null;
    if (isPieces && p.Legs.Count > 0)
    {
      fee = WithdrawalPiecesMapper.Money(p.Legs.Sum(l => l.Fee));
      net = WithdrawalPiecesMapper.Money(p.Legs.Sum(l => l.Net));
    }
    else if (p.Payout?.Fee is { } f)
    {
      fee = WithdrawalPiecesMapper.Money(f);
      net = WithdrawalPiecesMapper.Money(p.Record.Amount - f);
    }
    var pending = p.Status.Status == WithdrawStatus.Pending;
    var deadline = isPieces
      ? AdminListDeadline.ForPieces(p, railWindowDays, now)
      : pending && p.Record.Method == WithdrawalMethod.CardRefund
        ? AdminListDeadline.ForLegacyCard(row.Planned.Select(c => c.TopUpAt), refundWindowDays, now)
        : null;
    var flags = new List<string>();
    if (deadline is { Closed: true })
      flags.Add("card_window_closed");
    else if (deadline is { Urgent: true })
      flags.Add("card_window_urgent");
    return new AdminWithdrawalListRowRes(
      full.Principal,
      new AdminListUserRes(w.User.Id, w.User.Record.Username),
      w.Wallet.Id,
      WithdrawalPiecesMapper.Money(p.Record.Amount),
      fee,
      net,
      full.Legs,
      full.Refunds.ToArray(),
      row.Planned.Select(c => new AdminListPlannedCardRes(
        c.PaymentId,
        WithdrawalPiecesMapper.PaymentRef(c.PaymentId)!,
        WithdrawalPiecesMapper.Utc(c.TopUpAt),
        WithdrawalPiecesMapper.Money(c.Amount),
        c.CardBrand == null && c.CardLast4 == null ? null : new PieceCardRes(c.CardBrand, c.CardLast4),
        WithdrawalSources.MethodVia(c.Method),
        WithdrawalSources.PaymentSourceOf(c.Method)
      )).ToArray(),
      deadline?.ToRes(),
      flags
    );
  }
}

[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/admin/withdrawals")]
public class AdminWithdrawalListController(
  IAdminWithdrawalListReader reader,
  SearchWithdrawalQueryValidator validator,
  IOptionsSnapshot<WithdrawalOption> withdrawalOptions,
  IWithdrawalPiecesConfig piecesConfig,
  IAuthHelper h
) : AtomiControllerBase(h)
{
  private static readonly WithdrawStatus[] Open = [WithdrawStatus.Pending, WithdrawStatus.Processing, WithdrawStatus.RequireManualIntervention];

  // The admin list in ONE call: the withdrawals of a page with the customer, the money, every leg / refund and the card
  // deadline, read in a fixed number of queries. Never calls the gateway. The classic PayNow-card warning needs the
  // gateway's refund list, so it is NOT here: GET Withdrawal/refundable/{userId} on the detail page / row expansion.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), EnableRateLimiting(RateLimitPolicies.Read), HttpGet("list")]
  public async Task<ActionResult<AdminWithdrawalListRes>> List([FromQuery] AdminWithdrawalListQuery query)
  {
    var x = await validator
      .ValidateAsyncResult(
        new SearchWithdrawalQuery(query.Id, query.UserId, query.CompleterId, query.Min, query.Max,
          query.InProgress == true ? null : query.Status, query.Before, query.After, query.Limit, query.Skip),
        "Invalid AdminWithdrawalListQuery")
      .ThenAwait(async Task<Result<AdminWithdrawalListRes>> (q) =>
      {
        var search = q.ToDomain() with { Statuses = query.InProgress == true ? Open : null };
        var days = withdrawalOptions.Value.RefundWindowDays;
        var rail = piecesConfig.CardRefundMaxAgeDays - piecesConfig.CardRefundSafetyDays;
        var page = await reader.List(search, query.Q, days, this.HttpContext.RequestAborted);
        var now = DateTime.UtcNow;
        return new AdminWithdrawalListRes(
          page.Total, search.Limit, search.Skip, page.Rows.Select(r => r.ToRes(rail, days, now)).ToArray());
      });
    return this.ReturnResult(x);
  }
}
