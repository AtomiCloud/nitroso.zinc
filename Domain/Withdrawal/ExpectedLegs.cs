namespace Domain.Withdrawal;

public record ExpectedWithdrawalLeg(Guid LegId, WithdrawalLegStatus Status, decimal Gross, decimal Net);

// The PayNow beneficiary the approver reviewed (legal name and mobile number, any accepted format).
public record ExpectedPayNow(string FullName, string Phone);
