using CSharp_Result;

namespace Domain.Withdrawal;

public interface IWithdrawalRepository
{
  Task<Result<IEnumerable<WithdrawalPrincipal>>> Search(WithdrawalSearch search);

  Task<Result<Withdrawal?>> Get(Guid id, string? userId);

  Task<Result<WithdrawalPrincipal>> Create(Guid walletId, WithdrawalRecord record, Guid? id = null);

  Task<Result<WithdrawalPrincipal?>> Update(
    string? userId,
    Guid id,
    WithdrawalRecord? record,
    WithdrawalStatus? status,
    WithdrawalComplete? complete,
    WithdrawalPayout? payout = null
  );

  // Webhook poke lookups: the withdrawal whose payout carries this gateway
  // transfer id (null = none), and the ids of open automated payouts, at most
  // `limit`: PayNow payouts (Processing with payout bookkeeping, pieces PayNow
  // legs included) least-recently-checked first, then legacy card-refund
  // withdrawals still Processing (at most half the limit, oldest first) so
  // their refunds are reconciled too.
  Task<Result<Guid?>> FindIdByTransferId(string transferId);

  Task<Result<IReadOnlyList<Guid>>> OpenPayoutIds(int limit);

  // The promotional exposure of a legacy withdrawal reserve (see
  // LegacyPromoRule), read inside the caller's money transaction.
  // `withdrawalId` null = no reserve yet (a create).
  Task<Result<LegacyFunding>> LegacyFunding(Guid walletId, Guid? withdrawalId);

  Task<Result<Unit?>> Delete(Guid id);

  // Legacy card refund completion email. Stamps `CardRefundEmailDueAt` with ONE conditional UPDATE,
  // only for a Completed, not-yet-emailed, not-yet-due legacy CardRefund row, and returns the rows
  // changed. Called inside the very transaction that completes the withdrawal, so "email due" and
  // "completed" commit together; nothing else ever sets it, so a row completed earlier never owes one.
  Task<Result<int>> MarkCardRefundEmailDue(Guid id);

  // Atomically clear the reconcile strike counter, only while the withdrawal
  // is still Processing on payout attempt `attempt` with strikes to clear.
  // One conditional UPDATE of that single column — never a whole-row write —
  // so it can never put a withdrawal a concurrent webhook just completed or
  // failed back into Processing. Returns the rows changed (0 = state moved on
  // or nothing to clear).
  Task<Result<int>> ClearReconcileAttempts(Guid id, int attempt);

  // One conditional single-column UPDATE: stamp when the payout was last
  // looked at, only while still Processing on attempt `attempt`. Never a
  // whole-row save, so it can never flush other tracked state.
  Task<Result<int>> TouchGatewayCheckedAt(Guid id, int attempt);
}
