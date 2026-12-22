using Domain.User;

namespace Domain.Withdrawal;

public enum WithdrawalEmailKind
{
  Completed,
  PayNowDetailsRequired,
  CancelledUpgrade,

  // single-source (contract v2.0): a card leg's refund failed and its money went
  // back to the wallet; claimed once per LEG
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
  // The completed email follows the user's opt-out exactly like the existing
  // PayNow payout email (#87). The one-off cut-over notice is transactional:
  // it tells the user their money request was cancelled, so it is sent even
  // when they opted out of notifications (like the booking Completed email).
  // The single-source "card refund failed, the money is back in your wallet,
  // withdraw it by PayNow" notice is the same kind of money notice: always sent,
  // and so is the legacy "your card refund could not be completed" notice
  // (CardRefundRejected): the money never reached the card (ruling 2026-12-19).
  public static bool AlwaysSent(WithdrawalEmailKind kind) =>
    kind is WithdrawalEmailKind.CancelledUpgrade or WithdrawalEmailKind.CardRefundReturned
      or WithdrawalEmailKind.CardRefundRejected or WithdrawalEmailKind.Remade;

  public static bool HasAddress(UserRecord user) => !string.IsNullOrWhiteSpace(user.Email);

  public static bool ShouldSend(UserRecord user, WithdrawalEmailKind kind) =>
    HasAddress(user) && (user.EmailNotifications || AlwaysSent(kind));
}
