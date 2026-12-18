namespace Domain.Exceptions;

// Owner rule: only a human admin may approve (send or re-drive) a PayNow
// payout. Raised when the machine identity (tin's sweep) tries.
public class PayNowApprovalRequiresAdminException()
  : Exception("A PayNow withdrawal must be approved by a human admin.")
{
  public const string Code = "paynow_requires_admin";
}
