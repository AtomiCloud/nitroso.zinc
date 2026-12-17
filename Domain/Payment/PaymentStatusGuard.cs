namespace Domain.Payment;

// Decides whether a gateway status event may be applied to a stored payment.
//
// Gateway webhooks are delivered at-least-once and out of order: a stale
// payment_intent.requires_payment_method (or requires_customer_action) can
// land AFTER payment_intent.succeeded. Applying it blindly overwrote a
// captured payment back to an earlier status with CapturedAmount 0 while the
// wallet kept the deposit — the payment then vanished from every
// "captured" query (refundable pool, analytics). Terminal states are sticky:
//
//   - SUCCEEDED never moves to another status, and its captured amount is
//     frozen: the wallet was credited at that amount, so a later SUCCEEDED
//     may only restate it exactly (a different amount is ignored and
//     surfaced for manual review, see IsCapturedRestatement).
//   - CANCELLED only yields to SUCCEEDED (money that arrived always wins).
//   - Any non-terminal status may move anywhere (3DS retries bounce between
//     REQUIRES_PAYMENT_METHOD and REQUIRES_CUSTOMER_ACTION legitimately).
public static class PaymentStatusGuard
{
  public const string Succeeded = "SUCCEEDED";
  public const string Cancelled = "CANCELLED";

  public static bool IsTerminal(string status) =>
    string.Equals(status, Succeeded, StringComparison.OrdinalIgnoreCase)
    || string.Equals(status, Cancelled, StringComparison.OrdinalIgnoreCase);

  public static bool ShouldApply(
    string currentStatus,
    decimal currentCaptured,
    string incomingStatus,
    decimal incomingCaptured
  )
  {
    var currentSucceeded = string.Equals(
      currentStatus,
      Succeeded,
      StringComparison.OrdinalIgnoreCase
    );
    var incomingSucceeded = string.Equals(
      incomingStatus,
      Succeeded,
      StringComparison.OrdinalIgnoreCase
    );

    if (currentSucceeded)
      return incomingSucceeded && incomingCaptured == currentCaptured;

    if (string.Equals(currentStatus, Cancelled, StringComparison.OrdinalIgnoreCase))
      return incomingSucceeded;

    return true;
  }

  // A SUCCEEDED event for an already-SUCCEEDED payment whose captured amount
  // differs: ignored by ShouldApply, but worth a warning — the wallet credit
  // and the gateway disagree.
  public static bool IsCapturedRestatement(
    string currentStatus,
    decimal currentCaptured,
    string incomingStatus,
    decimal incomingCaptured
  ) =>
    string.Equals(currentStatus, Succeeded, StringComparison.OrdinalIgnoreCase)
    && string.Equals(incomingStatus, Succeeded, StringComparison.OrdinalIgnoreCase)
    && incomingCaptured != currentCaptured;
}
