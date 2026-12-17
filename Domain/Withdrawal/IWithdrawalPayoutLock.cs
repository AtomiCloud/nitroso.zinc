namespace Domain.Withdrawal;
// Serializes failure recording with receipt delivery, across application replicas.
public interface IWithdrawalPayoutLock
{
  Task<IAsyncDisposable> Lock(Guid id);
}
