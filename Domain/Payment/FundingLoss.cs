using CSharp_Result;

namespace Domain.Payment;

// A loss-of-funding event on a deposit's card payment that zinc did NOT make: a
// refund issued outside zinc (e.g. by hand on the Airwallex dashboard) or a
// dispute / chargeback. zinc's balance never moved for it, so until an admin
// resolves it the wallet behind the payment is FROZEN for withdrawals: none of
// its money may leave as PayNow cash or a card refund. Nothing is debited
// automatically (booking the loss as a debt is a separate, manual decision).
public enum FundingLossKind
{
  Refund = 0,
  Dispute = 1,
}

// One webhook observation of such an event, as the gateway stated it
public record FundingLossObservation
{
  public required FundingLossKind Kind { get; init; }

  // the gateway's refund id / dispute id: ONE row per object, however often it is redelivered
  public required string GatewayObjectId { get; init; }
  public required string PaymentIntentId { get; init; }
  public required decimal Amount { get; init; }
  public required string Currency { get; init; }
  public required string Status { get; init; }
  public required string EventName { get; init; }
  public string? EventId { get; init; }
  public required DateTime ObservedAt { get; init; }
}

public record FundingLoss
{
  public required Guid Id { get; init; }
  public required FundingLossKind Kind { get; init; }
  public required string GatewayObjectId { get; init; }
  public required string PaymentIntentId { get; init; }

  // the deposit payment / wallet on that intent (null: the intent is not one of ours)
  public Guid? PaymentId { get; init; }
  public Guid? WalletId { get; init; }
  public required decimal Amount { get; init; }
  public required string Currency { get; init; }
  public required string Status { get; init; }
  public required string LastEventName { get; init; }
  public string? LastEventId { get; init; }
  public required DateTime FirstSeenAt { get; init; }
  public required DateTime LastSeenAt { get; init; }

  // this object (in its current status) blocks the wallet's withdrawals
  public required bool Freezes { get; init; }
  public DateTime? ResolvedAt { get; init; }
  public string? ResolvedBy { get; init; }
  public string? ResolutionNote { get; init; }

  public bool Active => this.Freezes && this.ResolvedAt == null;
}

// The pure rules of the funding-loss ledger, so the webhook, the repository and
// the tests agree.
public static class FundingLossRules
{
  // Airwallex refund statuses: RECEIVED -> ACCEPTED -> SETTLED | FAILED. A FAILED
  // (or CANCELLED) refund moved no money; every other refund status did or may.
  private static readonly string[] FailedRefund = ["FAILED", "CANCELLED"];
  private static readonly string[] TerminalRefund = ["SETTLED", "SUCCEEDED", "FAILED", "CANCELLED"];

  public static string Normalise(string? status) => (status ?? string.Empty).Trim().ToUpperInvariant();

  // Disputes always freeze until an admin resolves them, whatever their stage
  // (even "won" can be reopened in pre-arbitration); a refund freezes unless it failed.
  public static bool Freezes(FundingLossKind kind, string status) =>
    kind == FundingLossKind.Dispute || !FailedRefund.Contains(Normalise(status));

  // Redeliveries and out-of-order events: a refund's terminal status is final (a
  // late RECEIVED never undoes SETTLED / FAILED); a dispute takes the latest stage.
  public static string MergeStatus(FundingLossKind kind, string current, string incoming)
  {
    var cur = Normalise(current);
    var next = Normalise(incoming);
    if (next.Length == 0)
      return cur;
    if (kind == FundingLossKind.Refund && TerminalRefund.Contains(cur))
      return cur;
    return next;
  }

  // An observation applied to the stored row. A change of status that freezes
  // reopens a row an admin resolved earlier (e.g. a dispute that was later lost).
  public static FundingLoss Apply(FundingLoss row, FundingLossObservation o)
  {
    var status = MergeStatus(row.Kind, row.Status, o.Status);
    var freezes = Freezes(row.Kind, status);
    var reopen = row.ResolvedAt != null && freezes && !string.Equals(status, row.Status, StringComparison.Ordinal);
    return row with
    {
      Status = status,
      Freezes = freezes,
      Amount = o.Amount > 0m ? o.Amount : row.Amount,
      Currency = string.IsNullOrWhiteSpace(o.Currency) ? row.Currency : o.Currency,
      LastEventName = o.EventName,
      LastEventId = o.EventId ?? row.LastEventId,
      LastSeenAt = o.ObservedAt > row.LastSeenAt ? o.ObservedAt : row.LastSeenAt,
      ResolvedAt = reopen ? null : row.ResolvedAt,
      ResolvedBy = reopen ? null : row.ResolvedBy,
      ResolutionNote = reopen ? null : row.ResolutionNote,
    };
  }
}

public interface IFundingLossRepository
{
  // Idempotent per (kind, gateway object id): inserts the first observation (bound
  // to the payment / wallet on its intent) or applies FundingLossRules.Apply to
  // the existing row under a row lock.
  Task<Result<FundingLoss>> Record(FundingLossObservation observation, CancellationToken ct = default);

  // some Payment of ours was made on this intent. Staging and production share ONE Airwallex account, so each
  // receives the other's refund / dispute events: an intent no Payment of ours names is the other side's.
  // (default: assume ours, the pre-shared-account behaviour)
  Task<Result<bool>> KnowsIntent(string paymentIntentId, CancellationToken ct = default) => Task.FromResult<Result<bool>>(true);

  // An unresolved, freezing loss exists on this wallet's funding
  Task<Result<bool>> IsWalletFrozen(Guid walletId, CancellationToken ct = default);

  Task<Result<IReadOnlyList<FundingLoss>>> List(bool unresolvedOnly, int limit, CancellationToken ct = default);

  // the row of one gateway object (a refund id), resolved or not; null when none was recorded. Default: none
  // (fakes without a loss table).
  Task<Result<FundingLoss?>> Find(FundingLossKind kind, string gatewayObjectId, CancellationToken ct = default) =>
    Task.FromResult<Result<FundingLoss?>>((FundingLoss?)null);

  // admin: the loss was handled (debited, recovered, or confirmed harmless)
  Task<Result<FundingLoss?>> Resolve(Guid id, string resolverId, string note, CancellationToken ct = default);
}
