using System.ComponentModel.DataAnnotations;
using App.Modules.Wallets.Data.Lots;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

public class WithdrawalLegData
{
  public Guid Id { get; set; }
  public Guid WithdrawalId { get; set; }
  public WithdrawalData Withdrawal { get; set; } = null!;
  public int LegNo { get; set; }
  public byte Rail { get; set; }
  public bool RailChanged { get; set; }
  [MaxLength(4096)] public string? RailChangedReason { get; set; }
  [Precision(16, 8)] public decimal Gross { get; set; }
  [Precision(16, 8)] public decimal Fee { get; set; }
  [Precision(16, 8)] public decimal Net { get; set; }
  public bool AbsorbedByFee { get; set; }
  public bool Verified { get; set; }
  public byte Status { get; set; }
  public int Attempt { get; set; }
  public bool HasCard { get; set; }
  [MaxLength(64)] public string? CardBrand { get; set; }
  [MaxLength(4)] public string? CardLast4 { get; set; }
  // the phone wallet the refunded payment was made with (googlepay / applepay); display only
  [MaxLength(16)] public string? CardVia { get; set; }
  public Guid? RefundFragmentId { get; set; }
  public WithdrawalRefundData? Refund { get; set; }
  [MaxLength(64)] public string? ConfirmationNumber { get; set; }
  [Precision(16, 8)] public decimal? PayoutFee { get; set; }
  public int PayoutAttempt { get; set; }
  public int ReconcileAttempts { get; set; }
  public bool PayoutPostSettlementFailure { get; set; }
  [MaxLength(64)] public string? GatewayStatus { get; set; }
  public DateTime? GatewayCheckedAt { get; set; }
  [MaxLength(4096)] public string? PayoutLastError { get; set; }
  [MaxLength(140)] public string? PayoutReference { get; set; }
  [MaxLength(1000)] public string? PayoutRemarks { get; set; }
  public DateTime? PayoutRequestedAt { get; set; }
  public DateTime? CompletedAt { get; set; }
  public string? CompleterId { get; set; }
  [MaxLength(256)] public string? Receipt { get; set; }
  // how an admin paid the leg by hand (paynow / bank / card_manual_refund); null otherwise
  [MaxLength(24)] public string? HandPaidVia { get; set; }
  // pay-by-hand step 1: the admin who holds this leg before paying it outside Airwallex, and since when
  [MaxLength(256)] public string? HandHoldBy { get; set; }
  public DateTime? HandHoldAt { get; set; }
  public bool? HandHoldCardMoney { get; set; }
  [MaxLength(24)] public string? HandHoldPaidVia { get; set; }
  [MaxLength(256)] public string? PayoutReceipt { get; set; }
  [MaxLength(140)] public string? PayNowFullName { get; set; }
  [MaxLength(64)] public string? PayNowPhone { get; set; }
  public bool PostSettlementFailure { get; set; }
  public bool CreateRefused { get; set; }
  public DateTime? DispatchStartedAt { get; set; }
  // single-source: when the gross went back to the wallet (status ReturnedToWallet)
  public DateTime? ReturnedAt { get; set; }
  // single-source: part of the returned gross kept in the reserve as fair-share fee
  [Precision(16, 8)] public decimal FeeRetained { get; set; }
  // #13 durable manual-resolution claim of a failed single-source card leg (suppresses the automatic return)
  [MaxLength(256)] public string? ManualClaimedBy { get; set; }
  public DateTime? ManualClaimedAt { get; set; }
  [MaxLength(512)] public string? ManualClaimNote { get; set; }
  // #14 a refund observed SETTLED after this leg's money went back to the wallet: finance incident until resolved
  public DateTime? LateSettledAt { get; set; }
  public DateTime? LateResolvedAt { get; set; }
  [MaxLength(256)] public string? LateResolvedBy { get; set; }
  [MaxLength(512)] public string? LateResolutionNote { get; set; }
  // at-most-once claim of the "card refund failed, withdraw by PayNow" email
  public DateTime? ReturnEmailClaimedAt { get; set; }
  public List<WithdrawalLegSliceData> Slices { get; set; } = [];
}

public class WithdrawalLegSliceData
{
  public Guid LegId { get; set; }
  public WithdrawalLegData Leg { get; set; } = null!;
  public Guid LotId { get; set; }
  public WalletLotData Lot { get; set; } = null!;
  [Precision(16, 8)] public decimal Amount { get; set; }
  [Precision(16, 8)] public decimal Fee { get; set; }
  public short Source { get; set; }
  public DateTime PieceCreatedAt { get; set; }
  public Guid? PaymentId { get; set; }
  [MaxLength(256)] public string? PaymentIntentId { get; set; }
}
