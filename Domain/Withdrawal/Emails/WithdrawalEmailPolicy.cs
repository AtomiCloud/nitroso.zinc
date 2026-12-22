using Domain.User;

namespace Domain.Withdrawal;

public enum WithdrawalEmailKind
{
  Completed,
  PayNowDetailsRequired,
  CancelledUpgrade,

  // single-source (contract v2.0): a card leg's refund failed and its money went
  // back to the wallet; claimed once per LEG. Follows the customer's email opt-out.
  CardRefundReturned,

  // legacy flow: the card refused every refund of a card withdrawal and zinc
  // returned the money to the wallet (or an owner recorded the refusal of one
  // already rejected by hand); claimed once per withdrawal. Follows the
  // customer's email opt-out.
  CardRefundRejected,

  // an admin re-made a legacy Pending withdrawal as a new-style one (WithdrawalRemakeService); claimed
  // once per ORIGINAL withdrawal. Always sent: it is about their money.
  Remade,
}

public static class WithdrawalEmailPolicy
{
  // Only two notices ignore the user's email opt-out, both one-off notices about a decision an admin made on their
  // money: the cut-over cancellation (CancelledUpgrade) and the re-made notice (Remade).
  // Everything else follows the opt-out, on owner rulings: the Completed email (like the PayNow payout email #87 and
  // the booking confirmation), the "add your PayNow details" notice, and (!A340, 2026-12-22) the card-refund
  // notices: the single-source "your card refund could not go through, the money is back in your wallet" (per leg) and
  // the legacy "your card refund could not be completed" (CardRefundRejected). An opted-out customer still sees
  // the return in the app (the withdrawal status and the wallet balance); only the email is skipped, and its
  // claim is never set.
  public static bool AlwaysSent(WithdrawalEmailKind kind) =>
    kind is WithdrawalEmailKind.CancelledUpgrade or WithdrawalEmailKind.Remade;

  public static bool HasAddress(UserRecord user) => !string.IsNullOrWhiteSpace(user.Email);

  public static bool ShouldSend(UserRecord user, WithdrawalEmailKind kind) =>
    HasAddress(user) && (user.EmailNotifications || AlwaysSent(kind));
}
