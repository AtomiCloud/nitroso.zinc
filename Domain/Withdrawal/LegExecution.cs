using CSharp_Result;

namespace Domain.Withdrawal;

// Z6b exposes quote-backed creation and exact cancellation. Execution remains
// closed until the separately reviewed Z6c rails and callbacks replace this
// file. WalletPiecesEnabled remains off in production throughout the stack.
public partial class WithdrawalLegService
{
  private static Task<Result<WithdrawalPrincipal>> ExecutionUnavailable() =>
    Task.FromResult<Result<WithdrawalPrincipal>>(Problem("pieces_not_enabled", 400,
      "Mixed withdrawal execution is not enabled yet."));

  public Task<Result<WithdrawalPrincipal>> Approve(Guid id, string? payeeName = null) => ExecutionUnavailable();
  public Task<Result<WithdrawalPrincipal>> Sync(Guid id) => ExecutionUnavailable();
  public Task<Result<WithdrawalPrincipal>> Reconcile(Guid id) => ExecutionUnavailable();
  public Task<Result<WithdrawalPrincipal>> SwitchToPayNow(Guid id, Guid legId) => ExecutionUnavailable();
  public Task<Result<WithdrawalPrincipal>> MarkPaid(Guid id, Guid legId, string completerId, Stream receipt) => ExecutionUnavailable();
  public Task<Result<WithdrawalPrincipal>> ObserveRefund(Guid id, int legNo, int attempt, string refundId,
    PayoutOutcome outcome, string? status, string? arn = null) => ExecutionUnavailable();
  public Task<Result<WithdrawalPrincipal>> ObservePayout(Guid id, int legNo, int attempt, string transferId,
    PayoutOutcome outcome, string? status, string? reason = null) => ExecutionUnavailable();
}
