using CSharp_Result;

namespace Domain.Withdrawal;

public record PayoutRequest
{
  public string PayeeName { get; init; } = "";
  public string Reference { get; init; } = "";
  public string Remarks { get; init; } = "";
  // Unique per attempt; the gateway deduplicates on this, so a retried attempt
  // can never create a second payout for the same request id
  public required string RequestId { get; init; }

  // Net amount actually paid out (gross minus withdrawal fee)
  public required decimal Amount { get; init; }

  public required string PayNowNumber { get; init; }
}

// Confirmation of a created payout; Id is the gateway's transfer identifier and
// doubles as the withdrawal's confirmation number
public record PayoutConfirmation
{
  public string? LastError { get; init; }
  public string? GatewayStatus { get; init; }
  public required string Id { get; init; }
}

public enum PayoutOutcome
{
  // the gateway has the transfer but it is neither settled nor dead yet
  InFlight = 0,
  Settled = 1,
  Failed = 2,

  // the gateway has no transfer for this request id: the create call never
  // landed (safe to retry via re-drive)
  NotFound = 3,
}

// Point-in-time gateway view of a payout, used by the reconciliation sweep
public record PayoutStatus
{
  public string? LastError { get; init; }
  public string? GatewayStatus { get; init; }
  public required PayoutOutcome Outcome { get; init; }

  // present whenever the gateway knows the transfer
  public required string? ConfirmationNumber { get; init; }
}

// One transfer exactly as the gateway holds it. Used by the legacy absence proof
// (LegacyPayoutProof), which must see the request id each transfer was created
// under, not just "a" status.
public record GatewayPayout
{
  public required string Id { get; init; }

  // the request id the gateway says this transfer was created with ("" when it
  // did not say: such a transfer can never be matched to one of ours)
  public required string RequestId { get; init; }
  public string? GatewayStatus { get; init; }
  public string? LastError { get; init; }
  public required PayoutOutcome Outcome { get; init; }
}

public interface IPayoutGateway
{
  Task<Result<PayoutConfirmation>> CreatePayout(PayoutRequest request);

  // Looks the payout up at the gateway — by transfer id when confirmed,
  // else by the deterministic request id
  Task<Result<PayoutStatus>> GetPayoutStatus(string requestId, string? confirmationNumber);

  // STRICT listing by request id over an explicit created-at window (from
  // createdFromUtc to now), for proving a transfer does NOT exist. Success only
  // for a definite answer: HTTP 200 whose body has an `items` array, no further
  // page, and every item carrying this request id or at least one starting with
  // ownerPrefix (this withdrawal's id; a prefix-matching filter). An empty list
  // is the gateway saying "no transfer was created with this request id". Anything else (non-200 including 404, timeout, unparseable or partial
  // body, more pages, an item under another request id) is a FAILURE — never
  // read as "absent". Default: not supported (fails), so a gateway that cannot
  // answer strictly can never authorize anything.
  Task<Result<IReadOnlyList<GatewayPayout>>> ListPayoutsByRequestId(string requestId, string ownerPrefix, DateTime createdFromUtc) =>
    Task.FromResult<Result<IReadOnlyList<GatewayPayout>>>(
      new NotSupportedException("This payout gateway cannot list transfers by request id."));

  // A transfer by its gateway id. null = the gateway answered 404. Default: not
  // supported (fails).
  Task<Result<GatewayPayout?>> GetPayoutByTransferId(string transferId) =>
    Task.FromResult<Result<GatewayPayout?>>(
      new NotSupportedException("This payout gateway cannot look transfers up by id."));
}
