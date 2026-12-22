using System.Net.Mime;
using App.Modules.Common;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services;
using App.StartUp.Services.Auth;
using Asp.Versioning;
using CSharp_Result;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace App.Modules.Withdrawals.API.V1;

// One refund Approve would create: amount goes back to the payment paymentRef (first 8 hex digits of paymentId)
// made at topUpAt. card is null when zinc has no card stored for the payment. via is "googlepay" / "applepay"
// for a phone wallet payment (card.last4 is then the device token's, shown to staff like on the legs).
// source is card (plain card, googlepay, applepay) / pay_now / unknown (no method stored). The legacy refund pool now holds
// card payments only (WithdrawalSources.IsCardRefundable), so a fresh plan always says "card"; the field stays for the wire
// shape and for a plan read by an older client.
public record CardRefundPreviewFragmentRes(
  Guid PaymentId,
  string PaymentRef,
  DateTime TopUpAt,
  decimal Amount,
  PieceCardRes? Card,
  string? Via,
  string Source
);

// GET api/v1/admin/withdrawals/{id}/card-refund-preview: gross - fee = net = the sum of the fragments
public record CardRefundPreviewRes(
  Guid WithdrawalId,
  decimal Gross,
  decimal Fee,
  decimal Net,
  IReadOnlyList<CardRefundPreviewFragmentRes> Fragments
);

public static class CardRefundPreviewMapper
{
  public static CardRefundPreviewRes ToRes(this CardRefundPreview p) =>
    new(
      p.WithdrawalId,
      WithdrawalPiecesMapper.Money(p.Gross),
      WithdrawalPiecesMapper.Money(p.Fee),
      WithdrawalPiecesMapper.Money(p.Net),
      p.Fragments.Select(f => new CardRefundPreviewFragmentRes(
        f.Payment.PaymentId,
        WithdrawalPiecesMapper.PaymentRef(f.Payment.PaymentId)!,
        WithdrawalPiecesMapper.Utc(f.Payment.CreatedAt),
        WithdrawalPiecesMapper.Money(f.Amount),
        f.Payment.CardBrand == null && f.Payment.CardLast4 == null ? null : new PieceCardRes(f.Payment.CardBrand, f.Payment.CardLast4),
        WithdrawalSources.MethodVia(f.Payment.Method),
        WithdrawalSources.PaymentSourceOf(f.Payment.Method)
      )).ToArray()
    );
}

[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/admin/withdrawals")]
public class WithdrawalPreviewController(
  IWithdrawalService service,
  IOptionsSnapshot<WithdrawalOption> withdrawalOptions,
  IAuthHelper h
) : AtomiControllerBase(h)
{
  // Before approving an old-style back-to-card withdrawal: which payments the refund would go to. The same plan
  // Approve uses, computed now and only shown: nothing is written, locked or sent.
  [Authorize(Policy = AuthPolicies.OnlyAdmin), EnableRateLimiting(RateLimitPolicies.Read), HttpGet("{id:guid}/card-refund-preview")]
  public async Task<ActionResult<CardRefundPreviewRes>> CardRefundPreview(Guid id)
  {
    var x = await service.PreviewCardRefund(id, withdrawalOptions.Value.RefundWindowDays, this.HttpContext.RequestAborted)
      .Then(p => p.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }
}
