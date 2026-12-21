namespace Domain.Payment;

public enum DepositFailureReason { Unknown, RiskBlocked, BankDeclined, AuthenticationFailed, Cancelled }
