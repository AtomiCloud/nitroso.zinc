using App.Modules.Users.API.V1;
using App.Modules.Wallets.API.V1;

namespace App.Modules.Withdrawals.API.V1;

public record SearchWithdrawalQuery(
  Guid? Id,
  string? UserId,
  string? CompleterId,
  decimal? Min,
  decimal? Max,
  string? Status,
  string? Before,
  string? After,
  int? Limit,
  int? Skip
);

// An export covers every matching withdrawal, so pagination is deliberately
// absent from the public contract. The exporter supplies its own page size.
public record ExportWithdrawalQuery(
  Guid? Id,
  string? UserId,
  string? CompleterId,
  decimal? Min,
  decimal? Max,
  string? Status,
  string? Before,
  string? After
);

// Method: "PayNow" (default when omitted, rollout compat) or "CardRefund".
// PayNowNumber is required for PayNow and must be null/absent for CardRefund.
// PayeeName (legacy flow): the PayNow account holder's full legal name. Required for PayNow
// (400 payee_name_required / payee_name_invalid); ignored for CardRefund.
// PayNowFullName/PayNowPhone: the pieces flow's PayNow details.
public record CreateWithdrawalReq(decimal Amount = 0, string? PayNowNumber = null, string? Method = null,
  IReadOnlyList<QuotePickReq>? Picks = null, string? QuoteHash = null,
  string? PayNowFullName = null, string? PayNowPhone = null, Guid? ClientRequestId = null,
  // contract v2.0: single-source create ({ source, amount, ... }); Picks are then refused
  string? Source = null,
  string? PayeeName = null);

public record ApproveWithdrawalReq(string? PayeeName, IReadOnlyList<ExpectedWithdrawalLegReq>? ExpectedLegs = null);
public record ExpectedWithdrawalLegReq(Guid LegId, string Status, decimal Gross, decimal Net, ExpectedPayNowReq? PayNow = null);
public record ExpectedPayNowReq(string FullName, string Phone);

public record CancelWithdrawalReq(string Note);

// Start of a pay-by-hand: PaidVia is required (paynow | bank | card_manual_refund); a cash-out of card money (owner only) also needs the ticked
// acknowledgement and a typed reason (10-500 characters, trimmed). Round 4 (8).
public record StartLegPayByHandReq(string? PaidVia = null, bool AcknowledgeCardCashOut = false, string? Note = null);

public record RejectWithdrawalReq(string Note);

// RESP
public record WithdrawalStatusRes(string Status);

public record WithdrawalCompleteRes(DateTime CompletedAt, string Note, string? Receipt);

public record WithdrawalRecordRes(decimal Amount, string? PayNowNumber, string Method);

public record WithdrawalPayoutRes(
  string? ConfirmationNumber, decimal Fee, int ReconcileAttempts,
  int Attempt = 0, string? TransferId = null, string? GatewayStatus = null,
  DateTime? GatewayCheckedAt = null, string? LastError = null,
  string? Reference = null, string? Remarks = null, bool PostSettlementFailure = false, bool DefinitivelyFailed = false);
public record PayoutReceiptRes(string Key, string? Url);

// Card-refund evidence: one row per refund created against a funding payment
// intent, so the user can see exactly where each slice of the money went
public record WithdrawalRefundRes(
  string PaymentIntentId,
  string? AirwallexRefundId,
  decimal Amount,
  string Status,
  DateTime CreatedAt,
  DateTime? SettledAt,
  // card-network reference, null until the refund settles and the capture or
  // backfill sweep has seen it
  string? AcquirerReferenceNumber,
  // why Airwallex last refused or failed to create this refund; null when no
  // create failure is recorded (or a later create succeeded)
  string? LastError,
  // the gateway's last-seen in-flight word for the refund (RECEIVED /
  // ACCEPTED) and when zinc saw it; null = never observed. Frozen once the
  // slice settles or fails — read Status for the outcome.
  string? GatewayStatus,
  DateTime? GatewayCheckedAt
);

public record WithdrawalPrincipalRes(
  Guid Id,
  DateTime CreateAt,
  WithdrawalStatusRes Status,
  WithdrawalRecordRes Record,
  WithdrawalCompleteRes? Complete,
  WithdrawalPayoutRes? Payout,
  string? PayeeName = null,
  PayoutReceiptRes? PayoutReceipt = null,
  string Flow = "Legacy", string? QuoteHash = null, DateTime? SyncedAt = null,
  bool Verified = false, IReadOnlyList<WithdrawalSyncDiffRes>? SyncDiff = null,
  string? PayNowFullName = null, string? PayNowPhone = null, string? ManualReason = null, Guid? ClientRequestId = null,
  WithdrawalSourceRes? Source = null,
  // the fee actually collected when a pieces withdrawal settled (the fair share of what was paid
  // out); null until then and on withdrawals settled before the fair-share fee
  decimal? FinalFee = null
);

// DEPRECATED: rollout-compat shape for GET Withdrawal/fee — use the Fee
// controller's FeeSpecRes instead, which also carries the flat component
public record FeeRes(decimal WithdrawFeeRate);

public record WithdrawalRes(
  WithdrawalPrincipalRes Principal,
  UserPrincipalRes User,
  UserPrincipalRes? Completer,
  WalletPrincipalRes Wallet,
  IEnumerable<WithdrawalRefundRes> Refunds
)
{
  public IReadOnlyList<WithdrawalLegRes> Legs { get; init; } = [];
}

public record WithdrawalSyncDiffRes(Guid LotId, string Field, decimal Before, decimal After);
// topUpAmount (additive): the whole top-up this slice was cut from; null when no payment is behind it
public record WithdrawalLegSliceRes(Guid LotId, decimal Amount, string Source, DateTime PieceCreatedAt, decimal? TopUpAmount = null);
public record WithdrawalLegRes(Guid Id, string Rail, string Status, bool AbsorbedByFee,
  decimal Gross, decimal Fee, decimal Net, bool Verified, PieceCardRes? Card,
  IReadOnlyList<WithdrawalLegSliceRes> Slices, WithdrawalRefundRes? Refund,
  WithdrawalPayoutRes? Payout, bool DefinitivelyFailed, DateTime? CompletedAt,
  PayoutReceiptRes? Receipt = null, bool RailChanged = false, string? RailChangedReason = null,
  bool Executable = false, DateTime? RedrivableUntil = null, bool PostSettlementFailure = false,
  PayNowBeneficiaryRes? PayNow = null,
  // money of a returned leg kept as fee because a fee-carrying leg failed (fair-share fee)
  decimal FeeRetained = 0m,
  // #13 an admin holds this failed card leg for manual resolution (the automatic return is suppressed)
  bool ManualClaimed = false, string? ManualClaimedBy = null, DateTime? ManualClaimedAt = null, string? ManualClaimNote = null,
  // #14 a refund settled after this leg's money went back to the wallet; open until an admin resolves it
  DateTime? LateSettledAt = null, bool LateSettlementOpen = false, DateTime? LateResolvedAt = null, string? LateResolutionNote = null,
  // card legs (additive, display only): the phone wallet the refunded payment was made with ("googlepay" /
  // "applepay"; card.last4 is then null for customers: it would be a device token's), when that payment
  // topped the wallet up, and a short reference of the payment this leg refunds (its own payment only)
  string? Via = null, DateTime? TopUpAt = null, string? PaymentRef = null,
  // additive: how an admin paid this leg by hand outside Airwallex ("paynow" / "bank" / "card_manual_refund"); null otherwise.
  // The receipt above is the admin's proof; the note and any card cash-out acknowledgement stay in the audit trail.
  string? HandPaidVia = null,
  // admin callers only: the id of the admin who paid it by hand (the leg's CompletedAt says when)
  string? HandPaidBy = null,
  // pay by hand step 1: an admin holds this leg (Approve skips it, a cancel / reject is refused); who (admin callers only) and since when
  bool HandHeld = false, string? HandHeldBy = null, DateTime? HandHeldAt = null,
  // a Processing leg may only be paid by hand from this time on (a day after it was sent) and only if Airwallex did not pay it
  DateTime? HandPayableFrom = null,
  // round 3: set while a retained live card refund's existence at Airwallex is UNKNOWN: the request key an owner types to resolve past it
  string? UnknownRefundRequestKey = null,
  // round 5 (4), admin callers only: the method declared when the hold was taken (paynow / bank / card_manual_refund); null = no hold, or a hold made before this existed
  string? HandHoldPaidVia = null,
  // follow-up 7 support, admin callers only: the card-money decision stored with the hold (true = a cash-out of card money, false = not), null = no hold or a hold made before it was stored
  bool? HandHoldCardMoney = null);
public record PayNowBeneficiaryRes(string? FullName, string? Phone);

public record PayNowDetailsReq(string? PayNowFullName, string? PayNowPhone);

// the reason an admin gives when claiming a failed card leg for manual resolution / resolving a late settlement
public record LegNoteReq(string? Note);

// resolve-late-settlement: OverrideRequestKey is the OWNER-ONLY override of an unknown refund (the exact request key, typed)
public record ResolveLateReq(string? Note, string? OverrideRequestKey = null);

// GET Withdrawal/refundable/{userId}: how much the user could withdraw via
// card refunds right now, and the window that pool was computed over
// RefundRejectedByCard: money a card refused (legacy card withdrawals) that is
// back in the wallet and can be withdrawn by PayNow even when PayNow is only a
// fallback — capped at the wallet's usable balance, minus what PayNow
// withdrawals already carry. Not part of Pool (the card rail will not retry it).
// PayNowRoom: the exact room a classic PayNow request is checked against at create (0 when none): FallbackOnly = money the
// cards cannot take, Enabled = usable money that is not promotional credit, Disabled = 0. Money a card refused
// (RefundRejectedByCard) is PayNow-able on top in Enabled and FallbackOnly, so a form may allow max(PayNowRoom, RefundRejectedByCard);
// in Disabled, Create rejects every classic PayNow withdrawal, so a form must offer no PayNow amount.
public record RefundablePoolRes(decimal Pool, int WindowDays, decimal RefundRejectedByCard = 0m, decimal PayNowRoom = 0m);

// Historic-refund reconciliation window (owner-only). Dates are inclusive
// calendar days in the export's business timezone, like the export query.
// Bounded by the gateway's 2-year refund retention whatever is asked for.
public record ReconcileRefundsQuery(string? After, string? Before);

// One candidate withdrawal a historic refund might belong to, with the two
// signals that ranked it. AmountGap 0 means the withdrawal has exactly this
// refund's amount left to account for.
public record RefundCandidateRes(
  Guid WithdrawalId,
  decimal Amount,
  string Method,
  string Status,
  DateTime CreatedAt,
  DateTime? CompletedAt,
  decimal AmountGap,
  double? HoursApart
);

// One gateway refund and what the reconciliation concluded. Candidates is the
// shortlist to check by hand when Verdict is "Ambiguous".
public record RefundMatchRes(
  string AirwallexRefundId,
  string PaymentIntentId,
  decimal Amount,
  string RefundStatus,
  DateTime? RefundCreatedAt,
  string? AcquirerReferenceNumber,
  string Verdict,
  Guid? WithdrawalId,
  string? UserId,
  string Reason,
  IEnumerable<RefundCandidateRes> Candidates
);

// GET Withdrawal/reconcile-refunds: the read-only comb. Ambiguous is the
// "unsure" list a human must resolve by hand; nothing is ever written for it.
public record RefundReconciliationRes(
  DateTime FromUtc,
  DateTime ToUtc,
  int Scanned,
  IEnumerable<RefundMatchRes> Matched,
  IEnumerable<RefundMatchRes> Ambiguous,
  IEnumerable<RefundMatchRes> Unowned,
  IEnumerable<RefundMatchRes> AlreadyAttached
);

// One fragment an apply pass created.
public record RefundAttachmentRes(
  Guid FragmentId,
  Guid WithdrawalId,
  string AirwallexRefundId,
  string PaymentIntentId,
  decimal Amount,
  string? AcquirerReferenceNumber
);

// POST Withdrawal/reconcile-refunds: what the apply pass wrote. Only the
// confidently-matched bucket is ever attached.
public record RefundReconciliationApplyRes(
  DateTime FromUtc,
  DateTime ToUtc,
  int Eligible,
  int Attached,
  int AlreadyAttached,
  IEnumerable<RefundAttachmentRes> Attachments
);

// POST Withdrawal/settings: replace the withdrawal method policy and the tin
// sweep switch. PayNowMode: "Enabled" | "Disabled" | "FallbackOnly" (PayNow
// accepted only up to the money the card refunds cannot take: LegacyPayNowRoom).
public record SetWithdrawalSettingsReq(
  bool CardRefundEnabled,
  string PayNowMode,
  bool SweepEnabled
);

// GET Withdrawal/settings/current: the settings in effect right now
// (defaults when never configured). Any logged-in caller may read it — the
// create dialog needs the method availability, and tin polls SweepEnabled.
public record WithdrawalSettingsRes(
  bool CardRefundEnabled,
  string PayNowMode,
  bool SweepEnabled,
  // Withdrawal:MinWithdrawalAmount (SGD): the smallest withdrawal request the server accepts, so a client
  // need not hard-code it. Added after the first release: older clients ignore it.
  decimal? MinWithdrawalAmount = null,
  // App:PayByHand:Enabled (default false): whether an admin may pay a part of a new withdrawal by hand now
  bool? PayByHandEnabled = null
);
