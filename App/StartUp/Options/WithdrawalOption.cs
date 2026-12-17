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
}
