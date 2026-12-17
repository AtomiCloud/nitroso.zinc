namespace Domain.Withdrawal;
// Implementations log and contain failures: the financial transaction has committed.
public interface IWithdrawalSettlementEffects
{
  Task TryDeliver(Guid withdrawalId);
}
