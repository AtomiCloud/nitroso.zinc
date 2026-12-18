using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

public class WithdrawalOption
{
  // Existing invoice/email sender brand (InvoiceHtml and Email lib/footer).
  // Set this to the sender's registered legal name where required.
  [Required] public string SenderBusinessName { get; set; } = "BunnyBooker";

  public const string Key = "Withdrawal";

  // How far back (days) a captured card payment still counts toward the
  // refundable pool for card-refund withdrawals — mirrors the card networks'
  // refund window
  [Required, Range(1, 3650)]
  public int RefundWindowDays { get; set; } = 180;

  // Withdrawal by pieces (needs App:WalletPiecesEnabled): a Card piece is on the
  // card rail only while it is younger than MaxAge - Safety days; after that
  // its money goes by PayNow. MaxAge mirrors the card networks' refund window.
  // at most 700: Airwallex lists refunds for two years only, past that a refund
  // already made would be invisible and the room overstated
  [Range(1, 700)]
  public int CardRefundMaxAgeDays { get; set; } = 180;

  [Range(0, 3650)]
  public int CardRefundSafetyDays { get; set; } = 3;

  // The smallest withdrawal a customer can request, on every path (legacy PayNow / card
  // refund, single-source, picks), in SGD. Stops splitting a withdrawal into many tiny ones
  // (a percentage fee rounds to 0 per request) and the gateway / staff cost of dust payouts.
  [Range(0.01, 1000)]
  public decimal MinWithdrawalAmount { get; set; } = 1.00m;

  // overall budget of the per-user Airwallex sync behind the pieces / quote
  // endpoints; on timeout the last-known data is used and verified = false
  [Range(1, 60)]
  public int SyncTimeoutSeconds { get; set; } = 5;
}
