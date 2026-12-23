using Domain.User;
using Domain.Wallet;

namespace Domain.Withdrawal;

public record WithdrawalSearch
{
  public Guid? Id { get; init; }

  public string? UserId { get; init; }

  public string? CompleterId { get; init; }

  public decimal? Min { get; init; }
  public decimal? Max { get; init; }

  public WithdrawStatus? Status { get; init; }

  // any of these statuses, matched in the SAME query (one statement reads one
  // database snapshot); combined with Status when both are set
  public IReadOnlyCollection<WithdrawStatus>? Statuses { get; init; }

  public DateOnly? Before { get; init; }

  public DateOnly? After { get; init; }

  public int Limit { get; init; } = 20;

  public int Skip { get; init; }
}

public enum WithdrawStatus
{
  Pending = 0,
  Completed = 1,
  Rejected = 2,
  Cancel = 3,

  // payout initiated at the gateway, awaiting settlement confirmation via
  // webhook (appended to preserve stored byte values)
  Processing = 4,

  // parking state: the payout sat in Processing through the maximum number
  // of reconciliation attempts without the gateway ever confirming or
  // denying it — a human must check the Airwallex dashboard and resolve via
  // force-complete (money left), reject (refund) or requeue (retry)
  RequireManualIntervention = 5,
}

// How the money leaves BunnyBooker: a PayNow transfer to the user's mobile
// number, or refunds against the card payments that funded the wallet
public enum WithdrawalMethod
{
  PayNow = 0,
  CardRefund = 1,
  Pieces = 2,
}

public record Withdrawal
{
  public required WithdrawalPrincipal Principal { get; init; }
  public required WalletPrincipal Wallet { get; init; }
  public required UserPrincipal User { get; init; }
  public required UserPrincipal? Completer { get; init; }

  // Card-refund evidence: one fragment per refund created at the gateway.
  // Empty for PayNow withdrawals (defaulted so pre-card-refund call sites and
  // fakes need no change)
  public IReadOnlyList<WithdrawalRefundFragment> Refunds { get; init; } = [];
}

public record WithdrawalPrincipal
{
  public WithdrawalFlow Flow { get; init; } = WithdrawalFlow.Legacy;
  // Single-source withdrawal (contract v2.0): the one card or PayNow the money
  // goes to. Null for legacy and v1 (picks) withdrawals.
  public WithdrawalSource? Source { get; init; }
  // Immutable create-request identity, scoped to the owning wallet.
  public Guid? ClientRequestId { get; init; }
  public string? ClientRequestHash { get; init; }
  public string? QuoteHash { get; init; }
  public DateTime? SyncedAt { get; init; }
  public bool Verified { get; init; }
  public IReadOnlyList<WithdrawalSyncDiff> SyncDiff { get; init; } = [];
  public string? ManualReason { get; init; }
  // Durable accounting fence: a later gateway failure must never collect or
  // release the already-accounted reserve for a second time.
  public DateTime? ReserveCollectedAt { get; init; }
  public IReadOnlyList<WithdrawalLeg> Legs { get; init; } = [];
  // The fee rate this withdrawal was quoted with, persisted at create (pieces flow). Rows created
  // before the fair-share fee have none: the fair-share recompute is skipped for them and they keep
  // the legacy behaviour (the quoted per-leg fees, collected as they are).
  public FeeSpec? FeeSpec { get; init; }
  // The fee actually collected when the pieces reserve was settled (fair share of what was paid
  // out); null until then and on rows settled before the fair-share fee.
  public decimal? FinalFee { get; init; }
  public string? PayoutReceipt { get; init; }
  public DateTime? PayoutEmailClaimedAt { get; init; }
  // Legacy card refund: stamped in the SAME transaction that completes the withdrawal (never on rows
  // completed before this existed), it is what makes the completion email deliverable at all. A null
  // value on a Completed card row means "completed before the email existed": no path ever sends it.
  public DateTime? CardRefundEmailDueAt { get; init; }
  public required Guid Id { get; init; }

  public required DateTime CreatedAt { get; init; }

  public required WithdrawalStatus Status { get; init; }

  public required WithdrawalRecord Record { get; init; }

  public required WithdrawalComplete? Complete { get; init; }

  public required WithdrawalPayout? Payout { get; init; }
}

public record WithdrawalStatus
{
  public required WithdrawStatus Status { get; init; }
}

public record WithdrawalComplete
{
  public required DateTime CompletedAt { get; init; }

  // null when the withdrawal was completed by the automated payout flow
  // (no human completer exists)
  public required string? CompleterId { get; init; }

  public required string Note { get; init; }

  public required string? Receipt { get; init; }
}

// Automated-payout bookkeeping, written when an approve attempt fires.
// ConfirmationNumber is the gateway transfer id proving the payout exists.
public record WithdrawalPayout
{
  public bool PostSettlementFailure { get; init; }
  public string? GatewayStatus { get; init; }
  public DateTime? GatewayCheckedAt { get; init; }
  public string? LastError { get; init; }
  public string? Reference { get; init; }
  public string? Remarks { get; init; }
  public DateTime? RequestedAt { get; init; }
  // Legacy stuck-Pending: the Attempt at which the GET-only proof covered every
  // request id this withdrawal could have used (LegacyPayoutProof). A terminal
  // GatewayStatus only speaks for the LATEST attempt; with more than one attempt
  // the payout is retired only when this equals Attempt. Null = never proven.
  public int? ProvenAttempt { get; init; }
  public required string? ConfirmationNumber { get; init; }

  // Fee snapshotted at approval so the ledger always matches the transfer
  // actually created, even if the configured rate changes mid-flight
  public required decimal Fee { get; init; }

  // Number of approve attempts; makes each gateway request id unique so a
  // genuinely failed payout can be retried without colliding with the
  // gateway's idempotency window
  public required int Attempt { get; init; }

  // Number of inconclusive reconciliation sweeps while stuck in Processing;
  // at MaxReconcileAttempts the withdrawal is parked for a human
  public int ReconcileAttempts { get; init; }
}

public record WithdrawalRecord
{
  public string? PayeeName { get; init; }
  public required decimal Amount { get; init; }

  public required WithdrawalMethod Method { get; init; }

  // required for PayNow (validated at the API); null for CardRefund — the
  // money returns to the cards that funded the wallet, no PayNow id exists
  public required string? PayNowNumber { get; init; }
}

// Lifecycle of a single refund fragment at the gateway
public enum RefundFragmentStatus
{
  // created at the gateway (or planned), awaiting settlement
  Created = 0,
  Settled = 1,
  Failed = 2,
}

// One card refund created (or planned) against a specific funding payment.
// A card withdrawal's net amount is covered by one or more fragments, walked
// oldest-payment-first; the rows double as the user-visible EVIDENCE of where
// the money went and as the per-intent refunded-total ledger.
public record WithdrawalRefundFragment
{
  public required Guid Id { get; init; }

  public required Guid WithdrawalId { get; init; }

  // the PaymentData row that funded this fragment
  public required Guid PaymentId { get; init; }

  // denormalized Airwallex payment intent id (PaymentData.ExternalReference)
  public required string PaymentIntentId { get; init; }

  // gateway refund id, once the create call returned
  public required string? AirwallexRefundId { get; init; }

  // Acquirer Reference Number: the card network's handle on the refund, and
  // what a tax auditor or the user's issuing bank traces the money by. The
  // gateway publishes it only after the refund SETTLES, so null means "not
  // captured yet" — never "this refund has none". Defaulted so pre-ARN call
  // sites and fakes need no change.
  public string? AcquirerReferenceNumber { get; init; }

  // deterministic gateway idempotency key: "{withdrawalId}-{attempt}-{index}"
  public required string RequestId { get; init; }

  public required decimal Amount { get; init; }

  public required RefundFragmentStatus Status { get; init; }

  public required DateTime CreatedAt { get; init; }


  // Why the gateway last refused or failed to create this fragment's refund
  // (null = no create failure recorded, or a later create succeeded). This is
  // what the admin page shows for a card withdrawal stuck in Processing.
  // Defaulted so existing call sites and fakes need no change.
  public string? LastError { get; init; }
  public required DateTime? SettledAt { get; init; }

  // when the late-settlement watch last read this refund (null = never); the least recently read goes first
  public DateTime? LateWatchCheckedAt { get; init; }

  // The gateway's last-seen in-flight word for this refund (RECEIVED /
  // ACCEPTED) and when zinc saw it, from a reconcile lookup or a webhook.
  // Only written while the fragment is Created, so it freezes once the
  // fragment settles or fails — Status is the outcome. Display-only progress for the admin page: "ACCEPTED" is how an
  // admin tells a refund that is healthily waiting on the card network from
  // one that is stuck. Null = never observed. Defaulted so existing call
  // sites and fakes need no change.
  public string? GatewayStatus { get; init; }
  public DateTime? GatewayCheckedAt { get; init; }
}

// A captured card payment that funded the wallet — the raw input to the
// refundable-pool computation
public record FundingPayment
{
  public required Guid PaymentId { get; init; }

  public required string PaymentIntentId { get; init; }

  public required DateTime CreatedAt { get; init; }

  public required decimal CapturedAmount { get; init; }

  // how the payment was made. The pool keeps only card payments (WithdrawalSources.IsCardRefundable);
  // the card brand / last4 are display only (never used to plan)
  public string? Method { get; init; }
  public string? CardBrand { get; init; }
  public string? CardLast4 { get; init; }
}

// Who a gateway payment intent belongs to, resolved from the payment row the
// intent id denormalizes. The reconciliation's first narrowing step: a refund
// against this intent can only ever be owned by a withdrawal of THIS wallet.
public record PaymentIntentOwner
{
  public required Guid PaymentId { get; init; }

  public required string PaymentIntentId { get; init; }

  public required Guid WalletId { get; init; }

  public required string UserId { get; init; }
}

// A withdrawal considered as the possible owner of a historic gateway refund.
// Flattened on purpose: the matcher is a pure function over these, so it needs
// the wallet and the timestamps beside the record, not a full aggregate.
public record WithdrawalCandidate
{
  public required Guid Id { get; init; }

  public required Guid WalletId { get; init; }

  public required string UserId { get; init; }

  public required WithdrawalMethod Method { get; init; }

  public required WithdrawStatus Status { get; init; }

  public required decimal Amount { get; init; }

  // approval-time fee snapshot; the refunded net is Amount - Fee, so a
  // withdrawal whose payout row predates the fee feature (null) is scored on
  // its gross instead
  public required decimal? Fee { get; init; }

  public required DateTime CreatedAt { get; init; }

  public required DateTime? CompletedAt { get; init; }

  // fragments already attached, so an amount-coverage score never double-counts
  // evidence a previous reconciliation run wrote
  public required decimal AttachedRefundTotal { get; init; }

  // the non-failed fragments by payment: which payments the refund's money went back to (empty when none is attached)
  public IReadOnlyList<(Guid PaymentId, decimal Amount)> FragmentsByPayment { get; init; } = [];
}

// A funding payment still inside the refund window, and how much of its
// captured amount remains refundable (captured minus non-failed fragments)
public record RefundablePayment
{
  public required Guid PaymentId { get; init; }

  public required string PaymentIntentId { get; init; }

  public required DateTime CreatedAt { get; init; }

  public required decimal Refundable { get; init; }

  // display only (never used to plan): how the payment was made
  public string? Method { get; init; }
  public string? CardBrand { get; init; }
  public string? CardLast4 { get; init; }
}

// Read-only: the refunds approving this Pending legacy card withdrawal would
// create right now, oldest payment first (WithdrawalService.PlanCardRefund)
public record CardRefundPreview(
  Guid WithdrawalId,
  decimal Gross,
  decimal Fee,
  decimal Net,
  IReadOnlyList<(RefundablePayment Payment, decimal Amount)> Fragments
);
