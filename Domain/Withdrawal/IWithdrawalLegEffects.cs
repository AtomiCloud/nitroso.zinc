namespace Domain.Withdrawal;

// Called after the money transaction commits. Implementations contain and
// log delivery errors; a failed PDF or email never reverses settlement.
public interface IWithdrawalLegEffects
{
  Task TryDeliver(Guid withdrawalId);
}

public interface IWithdrawalLegNotifications
{
  Task TryNotify(Withdrawal withdrawal, IReadOnlyDictionary<Guid, byte[]> receipts);
}
