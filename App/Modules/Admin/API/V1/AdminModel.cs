namespace App.Modules.Admin.API.V1;

public record TransferReq(decimal Amount, string Desc);

// body of POST api/v1/admin/payments/resync
public record ResyncPaymentsReq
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
  string Disposition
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
