using System.Text.Json;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using Domain.Withdrawal;
using Domain.Wallet.Lots;
using Domain.Withdrawal.Pieces;

namespace App.Modules.Withdrawals.Data;

public static class WithdrawalMapper
{
  // Data -> Domain
  public static WithdrawalRecord ToRecord(this WithdrawalData data) =>
    new()
    {
      Amount = data.Amount,
      PayeeName = data.PayeeName,
      Method = (WithdrawalMethod)data.Method,
      // card refunds carry no PayNow id; the column stores empty string
      PayNowNumber = string.IsNullOrEmpty(data.PayNowNumber) ? null : data.PayNowNumber,
    };

  public static WithdrawalStatus ToStatus(this WithdrawalData data) =>
    new() { Status = (WithdrawStatus)data.Status };

  public static WithdrawalComplete? ToComplete(this WithdrawalData data)
  {
    if (data.CompletedAt == null)
      return null;
    return new WithdrawalComplete
    {
      CompletedAt = data.CompletedAt.Value,
      CompleterId = data.CompleterId,
      Note = data.Note ?? "",
      Receipt = data.Receipt,
    };
  }

  public static WithdrawalPayout? ToPayout(this WithdrawalData data)
  {
    if (data.Fee == null)
      return null;
    return new WithdrawalPayout
    {
      ConfirmationNumber = data.ConfirmationNumber,
      Fee = data.Fee.Value,
      Attempt = data.PayoutAttempt,
      PostSettlementFailure = data.PostSettlementFailure,
      ReconcileAttempts = data.ReconcileAttempts,
      GatewayStatus = data.GatewayStatus,
      GatewayCheckedAt = data.GatewayCheckedAt,
      LastError = data.PayoutLastError,
      Reference = data.PayoutReference,
      Remarks = data.PayoutRemarks,
      RequestedAt = data.PayoutRequestedAt,
      ProvenAttempt = data.PayoutProvenAttempt,
    };
  }

  public static WithdrawalPrincipal ToPrincipal(this WithdrawalData data) =>
    new()
    {
      Id = data.Id,
      Flow = (WithdrawalFlow)data.Flow,
      Source = data.SourceKey == null || data.SourceKind is not byte kind ? null
        : new WithdrawalSource(data.SourceKey, (WithdrawalSourceKind)kind,
          (WithdrawalSourceKind)kind == WithdrawalSourceKind.Card ? new PieceCard(data.SourceCardBrand, data.SourceCardLast4) : null),
      ClientRequestId = data.ClientRequestId,
      ClientRequestHash = data.ClientRequestHash,
      QuoteHash = data.QuoteHash,
      SyncedAt = data.SyncedAt,
      Verified = data.Verified,
      SyncDiff = JsonSerializer.Deserialize<WithdrawalSyncDiff[]>(data.SyncDiff) ?? [],
      ManualReason = data.ManualReason,
      ReserveCollectedAt = data.ReserveCollectedAt,
      FeeSpec = data.FeePercentage is decimal pct && data.FeeFlat is decimal flat
        ? new Domain.FeeSpec { Percentage = pct, FlatAmount = flat, Cap = data.FeeCap } : null,
      FinalFee = data.FinalFee,
      Legs = data.Legs.OrderBy(x => x.LegNo).Select(x => x.ToDomain()).ToArray(),
      PayoutReceipt = data.Flow == (byte)WithdrawalFlow.Pieces ? null : data.PayoutReceipt,
      PayoutEmailClaimedAt = data.PayoutEmailClaimedAt,
      CardRefundEmailDueAt = data.CardRefundEmailDueAt,
      Record = data.ToRecord(),
      Complete = data.ToComplete(),
      Status = data.ToStatus(),
      Payout = data.ToPayout(),
      CreatedAt = data.CreatedAt,
    };

  public static Withdrawal ToDomain(this WithdrawalData data) =>
    new()
    {
      Principal = data.ToPrincipal(),
      Wallet = data.Wallet.ToPrincipal(),
      User = data.Wallet.User.ToPrincipal(),
      Completer = data.Completer?.ToPrincipal(),
      Refunds = data
        .Refunds.OrderBy(x => x.RequestId, StringComparer.Ordinal)
        .Select(x => x.ToDomain())
        .ToList(),
    };

  // Domain -> Data
  public static WithdrawalData Update(this WithdrawalData data, WithdrawalPrincipal principal)
  {
    data.Update(principal.Record).Update(principal.Status);
    data.CreatedAt = principal.CreatedAt;
    data.Flow = (byte)principal.Flow;
    data.SourceKey = principal.Source?.Key;
    data.SourceKind = principal.Source is { } source ? (byte)source.Kind : null;
    data.SourceCardBrand = principal.Source?.Card?.Brand;
    data.SourceCardLast4 = principal.Source?.Card?.Last4;
    data.ClientRequestId = principal.ClientRequestId;
    data.ClientRequestHash = principal.ClientRequestHash;
    data.QuoteHash = principal.QuoteHash;
    data.SyncedAt = principal.SyncedAt;
    data.Verified = principal.Verified;
    data.SyncDiff = JsonSerializer.Serialize(principal.SyncDiff);
    data.ManualReason = principal.ManualReason;
    data.ReserveCollectedAt = principal.ReserveCollectedAt;
    data.FeePercentage = principal.FeeSpec?.Percentage;
    data.FeeFlat = principal.FeeSpec?.FlatAmount;
    data.FeeCap = principal.FeeSpec?.Cap;
    data.FinalFee = principal.FinalFee;
    data.PayoutReceipt = principal.Flow == WithdrawalFlow.Pieces ? null : principal.PayoutReceipt;
    data.PayoutEmailClaimedAt = principal.PayoutEmailClaimedAt;
    data.CardRefundEmailDueAt = principal.CardRefundEmailDueAt;
    data.CompletedAt = principal.Complete?.CompletedAt;
    data.CompleterId = principal.Complete?.CompleterId;
    data.Note = principal.Complete?.Note;
    data.Receipt = principal.Complete?.Receipt;
    data.ConfirmationNumber = principal.Payout?.ConfirmationNumber;
    data.Fee = principal.Payout?.Fee;
    data.PayoutAttempt = principal.Payout?.Attempt ?? 0;
    data.PostSettlementFailure = principal.Payout?.PostSettlementFailure ?? false;
    data.ReconcileAttempts = principal.Payout?.ReconcileAttempts ?? 0;
    data.GatewayStatus = principal.Payout?.GatewayStatus;
    data.GatewayCheckedAt = principal.Payout?.GatewayCheckedAt;
    data.PayoutLastError = principal.Payout?.LastError;
    data.PayoutReference = principal.Payout?.Reference;
    data.PayoutRemarks = principal.Payout?.Remarks;
    data.PayoutRequestedAt = principal.Payout?.RequestedAt;
    data.PayoutProvenAttempt = principal.Payout?.ProvenAttempt;
    return data;
  }

  public static WithdrawalLeg ToDomain(this WithdrawalLegData data) => new()
  {
    Id = data.Id, WithdrawalId = data.WithdrawalId, LegNo = data.LegNo,
    Rail = (WithdrawalLegRail)data.Rail, RailChanged = data.RailChanged,
    RailChangedReason = data.RailChangedReason, Gross = data.Gross, Fee = data.Fee, Net = data.Net,
    AbsorbedByFee = data.AbsorbedByFee, Verified = data.Verified,
    Status = (WithdrawalLegStatus)data.Status, Attempt = data.Attempt,
    Card = data.HasCard ? new PieceCard(data.CardBrand, data.CardLast4) : null, CardVia = data.CardVia,
    RefundFragmentId = data.RefundFragmentId, Refund = data.Refund?.ToDomain(),
    Payout = data.PayoutFee is not decimal fee ? null : new WithdrawalPayout
    {
      ConfirmationNumber = data.ConfirmationNumber, Fee = fee, Attempt = data.PayoutAttempt,
      ReconcileAttempts = data.ReconcileAttempts, PostSettlementFailure = data.PayoutPostSettlementFailure,
      GatewayStatus = data.GatewayStatus, GatewayCheckedAt = data.GatewayCheckedAt,
      LastError = data.PayoutLastError, Reference = data.PayoutReference, Remarks = data.PayoutRemarks,
      RequestedAt = data.PayoutRequestedAt,
    },
    CompletedAt = data.CompletedAt, CompleterId = data.CompleterId, Receipt = data.Receipt, HandPaidVia = data.HandPaidVia, HandHoldBy = data.HandHoldBy, HandHoldAt = data.HandHoldAt, HandHoldCardMoney = data.HandHoldCardMoney, HandHoldPaidVia = data.HandHoldPaidVia, PayoutReceipt = data.PayoutReceipt, PayNowFullName = data.PayNowFullName,
    PayNowPhone = data.PayNowPhone, PostSettlementFailure = data.PostSettlementFailure, CreateRefused = data.CreateRefused, DispatchStartedAt = data.DispatchStartedAt,
    ReturnedAt = data.ReturnedAt, FeeRetained = data.FeeRetained,
    ManualClaimedBy = data.ManualClaimedBy, ManualClaimedAt = data.ManualClaimedAt, ManualClaimNote = data.ManualClaimNote,
    LateSettledAt = data.LateSettledAt, LateResolvedAt = data.LateResolvedAt, LateResolvedBy = data.LateResolvedBy,
    LateResolutionNote = data.LateResolutionNote,
    Slices = data.Slices.OrderBy(x => x.PieceCreatedAt).ThenBy(x => x.LotId).Select(x => x.ToDomain()).ToArray(),
  };

  public static WithdrawalLegSlice ToDomain(this WithdrawalLegSliceData data) => new(
    data.LotId, data.Amount, data.Fee, (LotSource)data.Source, data.PieceCreatedAt, data.PaymentId, data.PaymentIntentId,
    // the lot is only loaded by the single-withdrawal read
    data is { PaymentId: not null, Lot: { } lot } ? lot.Original : null);

  public static WithdrawalLegData Update(this WithdrawalLegData data, WithdrawalLeg leg)
  {
    data.WithdrawalId = leg.WithdrawalId;
    data.LegNo = leg.LegNo;
    data.Rail = (byte)leg.Rail;
    data.RailChanged = leg.RailChanged;
    data.RailChangedReason = leg.RailChangedReason;
    data.Gross = leg.Gross; data.Fee = leg.Fee; data.Net = leg.Net;
    data.AbsorbedByFee = leg.AbsorbedByFee; data.Verified = leg.Verified;
    data.Status = (byte)leg.Status; data.Attempt = leg.Attempt;
    data.HasCard = leg.Card != null; data.CardBrand = leg.Card?.Brand; data.CardLast4 = leg.Card?.Last4; data.CardVia = leg.CardVia;
    data.RefundFragmentId = leg.RefundFragmentId;
    data.ConfirmationNumber = leg.Payout?.ConfirmationNumber;
    data.PayoutFee = leg.Payout?.Fee; data.PayoutAttempt = leg.Payout?.Attempt ?? 0;
    data.ReconcileAttempts = leg.Payout?.ReconcileAttempts ?? 0;
    data.PayoutPostSettlementFailure = leg.Payout?.PostSettlementFailure ?? false;
    data.GatewayStatus = leg.Payout?.GatewayStatus; data.GatewayCheckedAt = leg.Payout?.GatewayCheckedAt;
    data.PayoutLastError = leg.Payout?.LastError; data.PayoutReference = leg.Payout?.Reference;
    data.PayoutRemarks = leg.Payout?.Remarks; data.PayoutRequestedAt = leg.Payout?.RequestedAt;
    data.CompletedAt = leg.CompletedAt; data.Receipt = leg.Receipt;
    data.HandPaidVia = leg.HandPaidVia;
    data.HandHoldBy = leg.HandHoldBy; data.HandHoldAt = leg.HandHoldAt; data.HandHoldCardMoney = leg.HandHoldCardMoney; data.HandHoldPaidVia = leg.HandHoldPaidVia;
    data.CompleterId = leg.CompleterId;
    data.PayoutReceipt = leg.PayoutReceipt;
    data.PayNowFullName = leg.PayNowFullName; data.PayNowPhone = leg.PayNowPhone;
    data.PostSettlementFailure = leg.PostSettlementFailure;
    data.CreateRefused = leg.CreateRefused;
    data.DispatchStartedAt = leg.DispatchStartedAt;
    data.ReturnedAt = leg.ReturnedAt;
    data.FeeRetained = leg.FeeRetained;
    data.ManualClaimedBy = leg.ManualClaimedBy; data.ManualClaimedAt = leg.ManualClaimedAt; data.ManualClaimNote = leg.ManualClaimNote;
    data.LateSettledAt = leg.LateSettledAt; data.LateResolvedAt = leg.LateResolvedAt;
    data.LateResolvedBy = leg.LateResolvedBy; data.LateResolutionNote = leg.LateResolutionNote;
    return data;
  }

  public static WithdrawalLegSliceData Update(this WithdrawalLegSliceData data, WithdrawalLegSlice slice)
  {
    data.Amount = slice.Amount; data.Fee = slice.Fee; data.Source = (short)slice.Source;
    data.PieceCreatedAt = slice.PieceCreatedAt; data.PaymentId = slice.PaymentId;
    data.PaymentIntentId = slice.PaymentIntentId;
    return data;
  }

  public static WithdrawalData Update(this WithdrawalData data, WithdrawalRecord record)
  {
    data.Amount = record.Amount;
    data.PayeeName = record.PayeeName;
    data.Method = (byte)record.Method;
    data.PayNowNumber = record.PayNowNumber ?? string.Empty;
    return data;
  }

  // Refund fragments (evidence rows)
  public static WithdrawalRefundFragment ToDomain(this WithdrawalRefundData data) =>
    new()
    {
      Id = data.Id,
      WithdrawalId = data.WithdrawalId,
      PaymentId = data.PaymentId,
      PaymentIntentId = data.PaymentIntentId,
      AirwallexRefundId = data.AirwallexRefundId,
      AcquirerReferenceNumber = data.AcquirerReferenceNumber,
      RequestId = data.RequestId,
      Amount = data.Amount,
      Status = (RefundFragmentStatus)data.Status,
      CreatedAt = data.CreatedAt,
      SettledAt = data.SettledAt,
      LateWatchCheckedAt = data.LateWatchCheckedAt,
      LastError = data.LastError,
      GatewayStatus = data.GatewayStatus,
      GatewayCheckedAt = data.GatewayCheckedAt,
    };

  public static WithdrawalRefundData ToData(this WithdrawalRefundFragment fragment) =>
    new()
    {
      Id = fragment.Id,
      WithdrawalId = fragment.WithdrawalId,
      PaymentId = fragment.PaymentId,
      PaymentIntentId = fragment.PaymentIntentId,
      AirwallexRefundId = fragment.AirwallexRefundId,
      AcquirerReferenceNumber = fragment.AcquirerReferenceNumber,
      RequestId = fragment.RequestId,
      Amount = fragment.Amount,
      Status = (byte)fragment.Status,
      CreatedAt = fragment.CreatedAt,
      SettledAt = fragment.SettledAt,
      LastError = fragment.LastError,
      GatewayStatus = fragment.GatewayStatus,
      GatewayCheckedAt = fragment.GatewayCheckedAt,
    };

  public static WithdrawalData Update(this WithdrawalData data, WithdrawalStatus record)
  {
    data.Status = (byte)record.Status;
    return data;
  }

  public static WithdrawalData Update(this WithdrawalData data, WithdrawalComplete record)
  {
    data.CompletedAt = record.CompletedAt;
    data.CompleterId = record.CompleterId;
    data.Note = record.Note;
    data.Receipt = record.Receipt;
    return data;
  }

  public static WithdrawalData Update(this WithdrawalData data, WithdrawalPayout record)
  {
    data.ConfirmationNumber = record.ConfirmationNumber;
    data.Fee = record.Fee;
    data.PayoutAttempt = record.Attempt;
    data.PostSettlementFailure = record.PostSettlementFailure;
    data.ReconcileAttempts = record.ReconcileAttempts;
    data.GatewayStatus = record.GatewayStatus;
    data.GatewayCheckedAt = record.GatewayCheckedAt;
    data.PayoutLastError = record.LastError;
    data.PayoutReference = record.Reference;
    data.PayoutRemarks = record.Remarks;
    data.PayoutRequestedAt = record.RequestedAt;
    data.PayoutProvenAttempt = record.ProvenAttempt;
    return data;
  }
}
