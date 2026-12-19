namespace App.Modules.Admin.API.V1;

public record TransferReq(decimal Amount, string Desc);

// body of POST api/v1/admin/payments/resync
public record ResyncPaymentsReq
{
  // "all", "credited" (payments not SUCCEEDED that have a Deposit ledger
  // row, paged by payment id) or a user id
  public string Scope { get; init; } = string.Empty;

  // report only (default); false applies, and needs Confirm
  public bool DryRun { get; init; } = true;

  // the confirmToken of a dry run of the same scope, cursor and pageSize
  // (at most 30 minutes old)
  public string? Confirm { get; init; }

  // scope "all" / "credited" only: the nextCursor of the previous page (omit
  // for the first)
  public string? Cursor { get; init; }

  // scope "all": wallets per page; scope "credited": payments per page; 1..200
  public int PageSize { get; init; } = 100;
}

public record ResyncRepairRes(
  string Kind,
  Guid PaymentId,
  string IntentId,
  string OldStatus,
  decimal OldCaptured,
  string NewStatus,
  decimal NewCaptured,
  string Evidence,
  bool Verified,
  // planned | applied | skipped: <reason> | report-only
  string Disposition,
  // scope "credited" only: true = report-only, a person should look at it
  // (never written); false for every row of the other scopes
  bool NeedsHumanLook = false,
  // gateway_not_found | amount_mismatch | unverified | unexpected_state |
  // gateway_not_paid | missed_credit; null when NeedsHumanLook is false
  string? NeedsHumanLookReason = null
);

public record ResyncSkippedRes(Guid PaymentId, string IntentId, string Reason);

public record ResyncPaymentsRes(
  string Scope,
  bool DryRun,
  DateTime SyncedAt,
  bool Verified,
  int WalletsScanned,
  int Applied,
  string ConfirmToken,
  string? NextCursor,
  int PageSize,
  IReadOnlyList<ResyncRepairRes> Repairs,
  IReadOnlyList<ResyncSkippedRes> Skipped
);

// body of POST api/v1/admin/payments/methods/backfill (same shape and rules as
// ResyncPaymentsReq)
public record BackfillPaymentMethodsReq
{
  // "all" or a user id
  public string Scope { get; init; } = string.Empty;

  // report only (default); false applies, and needs Confirm
  public bool DryRun { get; init; } = true;

  // the confirmToken of a dry run of the same scope, cursor and pageSize
  // (at most 30 minutes old)
  public string? Confirm { get; init; }

  // scope "all" only: the nextCursor of the previous page (omit for the first)
  public string? Cursor { get; init; }

  // scope "all" only: wallets per page, 1..200
  public int PageSize { get; init; } = 100;
}

public record BackfillMethodItemRes(
  string Kind,
  Guid PaymentId,
  string IntentId,
  string? Method,
  string? CardBrand,
  string? CardLast4,
  string? CardFingerprint,
  string Evidence,
  // planned | applied | skipped: <reason> | report-only
  string Disposition
);

public record BackfillMethodSkippedRes(Guid PaymentId, string IntentId, string Reason);

public record BackfillPaymentMethodsRes(
  string Scope,
  bool DryRun,
  DateTime SyncedAt,
  bool Verified,
  int WalletsScanned,
  int Applied,
  string ConfirmToken,
  string? NextCursor,
  int PageSize,
  IReadOnlyList<BackfillMethodItemRes> Items,
  IReadOnlyList<BackfillMethodSkippedRes> Skipped
);

// GET api/v1/admin/payments/resync/credited/count
public record ResyncCreditedCountRes(int Count);

// POST api/v1/admin/card-refund-refusals (owner only). NotifyCustomer: also
// send the customer the "your card refund could not be completed; the money is
// back; withdraw it by PayNow" email (once per withdrawal; opt-out respected).
public record RecordCardRefundRefusalsReq(Guid WithdrawalId, bool NotifyCustomer = false);

public record CardRefundRefusalRes(
  Guid Id,
  Guid WithdrawalId,
  Guid FragmentId,
  string PaymentIntentId,
  decimal Amount,
  decimal ReturnedAmount,
  string GatewayRefundId,
  DateTime ProvenAt,
  string Source
);

public record RecordCardRefundRefusalsRes(
  Guid WithdrawalId,
  string Status,
  int Recorded,
  bool NotificationRequested,
  IReadOnlyList<CardRefundRefusalRes> Refusals
);
