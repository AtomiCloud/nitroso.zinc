using System.ComponentModel.DataAnnotations;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

public class WithdrawalData
{
  public byte Flow { get; set; }
  // single-source withdrawals (contract v2.0); null for legacy and v1 picks
  [MaxLength(300)] public string? SourceKey { get; set; }
  public byte? SourceKind { get; set; }
  [MaxLength(64)] public string? SourceCardBrand { get; set; }
  [MaxLength(4)] public string? SourceCardLast4 { get; set; }
  public Guid? ClientRequestId { get; set; }
  [MaxLength(256)] public string? ClientRequestHash { get; set; }
  [MaxLength(256)] public string? QuoteHash { get; set; }
  public DateTime? SyncedAt { get; set; }
  public bool Verified { get; set; }
  public string SyncDiff { get; set; } = "[]";
  [MaxLength(4096)] public string? ManualReason { get; set; }
  public DateTime? ReserveCollectedAt { get; set; }
  // round 3 (D): when the late-settlement watch last looked at this withdrawal; the watch takes the least recently looked-at first (NULL = never)
  public DateTime? LateWatchCheckedAt { get; set; }
  // the fee rate the pieces withdrawal was quoted with (null on rows from before the fair-share fee)
  [Precision(16, 8)] public decimal? FeePercentage { get; set; }
  [Precision(16, 8)] public decimal? FeeFlat { get; set; }
  [Precision(16, 8)] public decimal? FeeCap { get; set; }
  // the fee collected when the pieces reserve was settled
  [Precision(16, 8)] public decimal? FinalFee { get; set; }
  public List<WithdrawalLegData> Legs { get; set; } = [];

  public Guid Id { get; set; }

  public DateTime CreatedAt { get; set; }

  // Status
  public byte Status { get; set; }

  // Record
  [Precision(16, 8)]
  public decimal Amount { get; set; }

  // 0 = PayNow (transfer to the user's mobile), 1 = CardRefund (refunds
  // against the card payments that funded the wallet)
  public byte Method { get; set; }

  // empty for CardRefund withdrawals — no PayNow id is involved (kept
  // non-null to match the pre-method column shape)
  [MaxLength(64)]
  public string PayNowNumber { get; set; } = string.Empty;

  [MaxLength(140)]
  public string? PayeeName { get; set; }
  [MaxLength(256)]
  public string? PayoutReceipt { get; set; }
  public DateTime? PayoutEmailClaimedAt { get; set; }
  // see WithdrawalPrincipal.CardRefundEmailDueAt
  public DateTime? CardRefundEmailDueAt { get; set; }
  // at-most-once claims for the pieces-flow notices (see WithdrawalEmailClaimRepository)
  public DateTime? PayNowDetailsEmailClaimedAt { get; set; }
  public DateTime? UpgradeCancelEmailClaimedAt { get; set; }
  // the once-only claim of the "your withdrawal was upgraded" notice (WithdrawalRemakeService), on the CANCELLED original
  public DateTime? RemadeEmailClaimedAt { get; set; }
  // legacy card withdrawal whose refund the card refused: the once-only claim
  // of the "money is back, withdraw it by PayNow" email
  public DateTime? CardRefusalEmailClaimedAt { get; set; }
  // legacy PayNow withdrawal: how much of it the card-refusal allowance
  // carries (refused card money made PayNow-able; 0 = none). Counted as used
  // while the withdrawal is not Cancelled / Rejected.
  [Precision(16, 8)] public decimal CardRefusalAllowance { get; set; }
  // legacy card withdrawal parked by a refund failure: the payout attempt it
  // was parked in (only such a row is auto-returned when the card refused)
  public int? CardRefusalParkedAttempt { get; set; }
  [MaxLength(64)]
  public string? GatewayStatus { get; set; }
  public DateTime? GatewayCheckedAt { get; set; }
  [MaxLength(4096)]
  public string? PayoutLastError { get; set; }
  [MaxLength(140)]
  public string? PayoutReference { get; set; }
  [MaxLength(1000)]
  public string? PayoutRemarks { get; set; }
  public DateTime? PayoutRequestedAt { get; set; }
  // legacy stuck-Pending: the attempt counter at which the GET-only proof covered EVERY
  // request id this withdrawal could have used (see LegacyPayoutProof); null = never proven
  public int? PayoutProvenAttempt { get; set; }

  // Complete
  public DateTime? CompletedAt { get; set; }

  [MaxLength(4096)]
  public string? Note { get; set; }

  [MaxLength(64)]
  public string? Receipt { get; set; }

  // Payout (automated withdrawal bookkeeping; null Fee = never approved)
  [MaxLength(64)]
  public string? ConfirmationNumber { get; set; }

  [Precision(16, 8)]
  public decimal? Fee { get; set; }

  public bool PostSettlementFailure { get; set; }

  public int PayoutAttempt { get; set; }

  public int ReconcileAttempts { get; set; }

  // References
  public string? CompleterId { get; set; }
  public UserData? Completer { get; set; }

  public Guid WalletId { get; set; }
  public WalletData Wallet { get; set; } = null!;

  // card-refund evidence rows; empty for PayNow withdrawals
  public List<WithdrawalRefundData> Refunds { get; set; } = [];
}
