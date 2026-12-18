namespace Domain.Withdrawal;
// Serializes failure recording with receipt delivery, across application replicas.
public interface IWithdrawalPayoutLock
{
  Task<IAsyncDisposable> Lock(Guid id);

  // Non-blocking variant: null when another holder has the lock right now.
  // For callers that must never wait on an in-flight send (webhook pokes).
  async Task<IAsyncDisposable?> TryLock(Guid id) => await Lock(id);
}
