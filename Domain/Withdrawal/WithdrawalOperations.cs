namespace Domain.Withdrawal;

public static class WithdrawalOperations
{
  public const string Create = "Create";

  public const string Cancel = "Cancel";

  public const string Reject = "Reject";

  public const string Complete = "Complete";

  public const string Approve = "Approve";

  public const string CompletePayout = "CompletePayout";

  public const string SettleRefund = "SettleRefund";

  public const string FailRefund = "FailRefund";

  public const string Reconcile = "Reconcile";

  public const string Requeue = "Requeue";

  public const string PreviewCardRefund = "PreviewCardRefund";
}
