namespace App.Modules.Admin.API.V1;

public record TransferReq(decimal Amount, string Desc);

// body of POST api/v1/admin/payments/resync
public record ResyncPaymentsReq
{
  // "all" or a user id
  public string Scope { get; init; } = string.Empty;

  // report only (default); false applies, and needs Confirm
  public bool DryRun { get; init; } = true;

  // the confirmToken of a dry run of the same scope
  public string? Confirm { get; init; }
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
  bool Verified
);

public record ResyncPaymentsRes(
  string Scope,
  bool DryRun,
  DateTime SyncedAt,
  bool Verified,
  int WalletsScanned,
  int Applied,
  string ConfirmToken,
  IReadOnlyList<ResyncRepairRes> Repairs
);
