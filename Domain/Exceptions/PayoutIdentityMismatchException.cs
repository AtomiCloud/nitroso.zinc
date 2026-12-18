namespace Domain.Exceptions;

// The gateway returned a transfer that does not match the payout attempt we
// asked about. Permanent: every retry of the same lookup returns the same
// mismatch, so it is neither redelivered nor counted as a transient failure.
public class PayoutIdentityMismatchException(string message) : InvalidOperationException(message);
