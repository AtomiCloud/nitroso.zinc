using App.Modules.Users.API.V1;
using App.Modules.Wallets.API.V1;
using App.Utility;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;

namespace App.Modules.Withdrawals.API.V1;

public static class WithdrawalMapper
{
  // Payout diagnostics are hidden by default. Only callers that explicitly
  // establish admin/owner visibility may include provider rejection details.
  // Domain -> RES
  public static string ToRes(this WithdrawStatus status) =>
    status switch
    {
      WithdrawStatus.Pending => "Pending",
      WithdrawStatus.Completed => "Completed",
      WithdrawStatus.Rejected => "Rejected",
      WithdrawStatus.Cancel => "Cancel",
      WithdrawStatus.Processing => "Processing",
      WithdrawStatus.RequireManualIntervention => "RequireManualIntervention",
      _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

  public static WithdrawalStatusRes ToRes(this WithdrawalStatus status) =>
    new(status.Status.ToRes());

  public static WithdrawalCompleteRes ToRes(this WithdrawalComplete complete) =>
    new(complete.CompletedAt, complete.Note, complete.Receipt);

  public static string ToRes(this WithdrawalMethod method) =>
    method switch
    {
      WithdrawalMethod.PayNow => "PayNow",
      WithdrawalMethod.CardRefund => "CardRefund",
      WithdrawalMethod.Pieces => "Pieces",
      _ => throw new ArgumentOutOfRangeException(nameof(method), method, null),
    };

  public static string ToRes(this RefundFragmentStatus status) =>
    status switch
    {
      RefundFragmentStatus.Created => "Created",
      RefundFragmentStatus.Settled => "Settled",
      RefundFragmentStatus.Failed => "Failed",
      _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

  public static WithdrawalRecordRes ToRes(this WithdrawalRecord record) =>
    new(record.Amount, record.PayNowNumber, record.Method.ToRes());

  public static WithdrawalRefundRes ToRes(this WithdrawalRefundFragment fragment, bool includePayoutDiagnostics = false) =>
    new(
      fragment.PaymentIntentId,
      fragment.AirwallexRefundId,
      fragment.Amount,
      fragment.Status.ToRes(),
      fragment.CreatedAt,
      fragment.SettledAt,
      fragment.AcquirerReferenceNumber,
      includePayoutDiagnostics ? fragment.LastError : null,
      fragment.GatewayStatus,
      fragment.GatewayCheckedAt
    );

  public static WithdrawalPayoutRes ToRes(this WithdrawalPayout payout, bool includePayoutDiagnostics = false) =>
    new(payout.ConfirmationNumber, payout.Fee, payout.ReconcileAttempts,
      payout.Attempt, payout.ConfirmationNumber, payout.GatewayStatus,
      payout.GatewayCheckedAt, includePayoutDiagnostics ? payout.LastError : null, payout.Reference, payout.Remarks, payout.PostSettlementFailure,
      !payout.PostSettlementFailure && (payout.GatewayStatus?.ToUpperInvariant() is "FAILED" or "CANCELLED" or "REJECTED" or "RETURNED"));

  public static WithdrawalPrincipalRes ToRes(this WithdrawalPrincipal w, bool includePayoutDiagnostics = false) =>
    new(
      w.Id,
      w.CreatedAt,
      w.Status.ToRes(),
      w.Record.ToRes(),
      w.Complete?.ToRes(),
      // a stuck-Pending legacy row is definitively failed only once retired for EVERY attempt
      w.Payout is { } payout ? payout.ToRes(includePayoutDiagnostics) with { DefinitivelyFailed = LegacyPayoutProof.DefinitivelyFailed(w, payout) } : null,
      w.Record.PayeeName,
      w.Flow == WithdrawalFlow.Pieces || w.PayoutReceipt == null || w.Payout?.PostSettlementFailure == true
        || w.Payout?.GatewayStatus is "FAILED" or "CANCELLED" or "REJECTED" or "RETURNED"
        ? null : new PayoutReceiptRes(w.PayoutReceipt, null),
      w.Flow.ToString(), w.QuoteHash, w.SyncedAt, w.Verified,
      includePayoutDiagnostics ? w.SyncDiff.Select(d => new WithdrawalSyncDiffRes(d.LotId, d.Field, d.Before, d.After)).ToArray() : null,
      w.Record.PayeeName, w.Record.PayNowNumber, w.ManualReason, w.ClientRequestId,
      w.Source.ToRes(),
      w.FinalFee is { } finalFee ? WithdrawalPiecesMapper.Money(finalFee) : null
    );

  public static WithdrawalRes ToRes(this Withdrawal w, bool includePayoutDiagnostics = false) =>
    new(
      w.Principal.ToRes(includePayoutDiagnostics),
      w.User.ToRes(),
      w.Completer?.ToRes(),
      w.Wallet.ToRes(),
      w.Refunds.Select(x => x.ToRes(includePayoutDiagnostics))
    ) { Legs = w.Principal.Flow == WithdrawalFlow.Legacy ? [] : w.Principal.Legs.Select(l => l.ToRes(includePayoutDiagnostics, w.Principal.Record, w.Principal.Source)).ToArray() };

  public static WithdrawalLegRes ToRes(this WithdrawalLeg leg, bool includePayoutDiagnostics = false, WithdrawalRecord? record = null,
    WithdrawalSource? source = null)
  {
    var via = leg.ViaFor(source);
    var cardSlice = leg.Rail == WithdrawalLegRail.Card ? leg.Slices.FirstOrDefault() : null;
    return new(leg.Id, leg.Rail.ToString(), leg.Status.ToString(), leg.AbsorbedByFee,
      WithdrawalPiecesMapper.Money(leg.Gross), WithdrawalPiecesMapper.Money(leg.Fee), WithdrawalPiecesMapper.Money(leg.Net),
      leg.Verified, leg.Rail != WithdrawalLegRail.Card || leg.Card == null ? null
        : new PieceCardRes(leg.Card.Brand, via != null && !includePayoutDiagnostics ? null : leg.Card.Last4),
      leg.Slices.Select(s => new WithdrawalLegSliceRes(s.LotId, WithdrawalPiecesMapper.Money(s.Amount), s.Source.ToString(), s.PieceCreatedAt,
        s.TopUpAmount is { } topUp ? WithdrawalPiecesMapper.Money(topUp) : null)).ToArray(),
      leg.Rail == WithdrawalLegRail.Card ? leg.Refund?.ToRes(includePayoutDiagnostics) : null,
      leg.Rail == WithdrawalLegRail.PayNow && leg.Payout is { } payout
        ? payout.ToRes(includePayoutDiagnostics) with { DefinitivelyFailed = leg.DefinitivelyFailed } : null,
      leg.DefinitivelyFailed, leg.CompletedAt, LegReceipt(leg),
      leg.RailChanged, leg.RailChangedReason, leg.IsExecutable(DateTime.UtcNow), leg.RedrivableUntil(),
      leg.PostSettlementFailure || leg.Payout?.PostSettlementFailure == true,
      leg.Rail == WithdrawalLegRail.PayNow ? new PayNowBeneficiaryRes(leg.PayNowFullName ?? record?.PayeeName, leg.PayNowPhone ?? record?.PayNowNumber) : null,
      WithdrawalPiecesMapper.Money(leg.FeeRetained),
      leg.ManualClaimed, includePayoutDiagnostics ? leg.ManualClaimedBy : null, leg.ManualClaimedAt, includePayoutDiagnostics ? leg.ManualClaimNote : null,
      leg.LateSettledAt, leg.LateSettlementOpen, leg.LateResolvedAt, includePayoutDiagnostics ? leg.LateResolutionNote : null,
      via, cardSlice?.PieceCreatedAt, WithdrawalPiecesMapper.PaymentRef(cardSlice?.PaymentId), leg.HandPaidVia,
      includePayoutDiagnostics && leg.HandPaid ? leg.CompleterId : null,
      leg.HandHeld, includePayoutDiagnostics ? leg.HandHoldBy : null, leg.HandHoldAt, leg.HandPayableFrom(), leg.UnknownRefundRequestKey,
      includePayoutDiagnostics && leg.HandHeld ? leg.HandHoldPaidVia : null,
      includePayoutDiagnostics && leg.HandHeld ? leg.HandHoldCardMoney : null);
  }

  private static PayoutReceiptRes? LegReceipt(WithdrawalLeg leg)
  {
    if (leg.Receipt is { } manual) return new PayoutReceiptRes(manual, null);
    if (leg.PostSettlementFailure || leg.Payout?.PostSettlementFailure == true
      || leg.Payout?.GatewayStatus?.ToUpperInvariant() is "FAILED" or "CANCELLED" or "REJECTED" or "RETURNED") return null;
    return leg.PayoutReceipt is { } pdf ? new PayoutReceiptRes(pdf, null) : null;
  }

  public static string ToRes(this RefundMatchVerdict verdict) =>
    verdict switch
    {
      RefundMatchVerdict.Matched => "Matched",
      RefundMatchVerdict.AlreadyAttached => "AlreadyAttached",
      RefundMatchVerdict.NoPaymentIntent => "NoPaymentIntent",
      RefundMatchVerdict.NoCandidateWithdrawal => "NoCandidateWithdrawal",
      RefundMatchVerdict.Ambiguous => "Ambiguous",
      _ => throw new ArgumentOutOfRangeException(nameof(verdict), verdict, null),
    };

  public static string ToRes(this PayoutOutcome outcome) =>
    outcome switch
    {
      PayoutOutcome.Settled => "Settled",
      PayoutOutcome.Failed => "Failed",
      PayoutOutcome.InFlight => "InFlight",
      PayoutOutcome.NotFound => "NotFound",
      _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null),
    };

  public static RefundCandidateRes ToRes(this RefundCandidateScore score) =>
    new(
      score.WithdrawalId,
      score.Amount,
      score.Method.ToRes(),
      score.Status.ToRes(),
      score.CreatedAt,
      score.CompletedAt,
      score.AmountGap,
      score.HoursApart
    );

  public static RefundMatchRes ToRes(this RefundMatch match) =>
    new(
      match.Refund.Id,
      match.Refund.PaymentIntentId,
      match.Refund.Amount,
      match.Refund.Outcome.ToRes(),
      match.Refund.CreatedAt,
      match.Refund.AcquirerReferenceNumber,
      match.Verdict.ToRes(),
      match.WithdrawalId,
      match.UserId,
      match.Reason,
      match.Candidates.Select(c => c.ToRes())
    );

  public static RefundReconciliationRes ToRes(this RefundReconciliationReport report) =>
    new(
      report.FromUtc,
      report.ToUtc,
      report.Scanned,
      report.Matched.Select(m => m.ToRes()),
      report.Ambiguous.Select(m => m.ToRes()),
      report.Unowned.Select(m => m.ToRes()),
      report.AlreadyAttached.Select(m => m.ToRes())
    );

  public static RefundAttachmentRes ToRes(this RefundAttachment attachment) =>
    new(
      attachment.FragmentId,
      attachment.WithdrawalId,
      attachment.AirwallexRefundId,
      attachment.PaymentIntentId,
      attachment.Amount,
      attachment.AcquirerReferenceNumber
    );

  public static RefundReconciliationApplyRes ToRes(
    this RefundReconciliationApplyReport report
  ) =>
    new(
      report.FromUtc,
      report.ToUtc,
      report.Eligible,
      report.Attached,
      report.AlreadyAttached,
      report.Attachments.Select(a => a.ToRes())
    );

  public static string ToRes(this PayNowMode mode) =>
    mode switch
    {
      PayNowMode.Enabled => "Enabled",
      PayNowMode.Disabled => "Disabled",
      PayNowMode.FallbackOnly => "FallbackOnly",
      _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

  public static WithdrawalSettingsRes ToRes(this WithdrawalSettingsRecord record) =>
    new(record.CardRefundEnabled, record.PayNowMode.ToRes(), record.SweepEnabled);

  // REQ -> Domain
  public static PayNowMode ToPayNowMode(this string mode) =>
    mode switch
    {
      "Enabled" => PayNowMode.Enabled,
      "Disabled" => PayNowMode.Disabled,
      "FallbackOnly" => PayNowMode.FallbackOnly,
      _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

  public static WithdrawalSettingsRecord ToDomain(this SetWithdrawalSettingsReq req) =>
    new()
    {
      CardRefundEnabled = req.CardRefundEnabled,
      PayNowMode = req.PayNowMode.ToPayNowMode(),
      SweepEnabled = req.SweepEnabled,
    };

  public static WithdrawalMethod ToWithdrawalMethod(this string? method) =>
    method switch
    {
      // absent = PayNow: already-deployed frontends predate the method field
      null or "" or "PayNow" => WithdrawalMethod.PayNow,
      "CardRefund" => WithdrawalMethod.CardRefund,
      _ => throw new ArgumentOutOfRangeException(nameof(method), method, null),
    };
  public static WithdrawStatus ToWithdrawStatus(this string status) =>
    status switch
    {
      "Pending" => WithdrawStatus.Pending,
      "Completed" => WithdrawStatus.Completed,
      "Rejected" => WithdrawStatus.Rejected,
      "Cancel" => WithdrawStatus.Cancel,
      "Processing" => WithdrawStatus.Processing,
      "RequireManualIntervention" => WithdrawStatus.RequireManualIntervention,
      _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

  public static WithdrawalRecord ToDomain(this CreateWithdrawalReq record)
  {
    var method = record.Method.ToWithdrawalMethod();
    return new WithdrawalRecord
    {
      Amount = record.Amount,
      Method = method,
      // card refunds carry no PayNow id even if one slipped into the request
      PayNowNumber = method == WithdrawalMethod.CardRefund ? null : record.PayNowNumber,
      // card refunds pay the funding cards, not a named account holder
      PayeeName = method == WithdrawalMethod.CardRefund ? null : record.PayeeName,
    };
  }

  public static WithdrawalSearch ToDomain(this SearchWithdrawalQuery query) =>
    new()
    {
      Id = query.Id,
      UserId = query.UserId,
      CompleterId = query.CompleterId,
      Min = query.Min,
      Max = query.Max,
      Status = query.Status?.ToWithdrawStatus(),
      Before = query.Before?.ToDate(),
      After = query.After?.ToDate(),
      Limit = query.Limit ?? 20,
      Skip = query.Skip ?? 0,
    };

  public static WithdrawalSearch ToDomain(this ExportWithdrawalQuery query) =>
    new()
    {
      Id = query.Id,
      UserId = query.UserId,
      CompleterId = query.CompleterId,
      Min = query.Min,
      Max = query.Max,
      Status = query.Status?.ToWithdrawStatus(),
      Before = query.Before?.ToDate(),
      After = query.After?.ToDate(),
      // Export paging uses a separate explicit limit and cursor, so the
      // normal-search pagination defaults are ignored.
    };
}
