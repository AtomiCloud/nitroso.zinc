using Microsoft.EntityFrameworkCore;

namespace App.Modules.Payments.Data;

// The immutable "this payment was credited to the wallet" marker. One row per
// payment, inserted in the SAME transaction as the Deposit ledger row and
// NEVER deleted — deliberately not a foreign key, so deleting or
// reconciling a payment, its Deposit transaction or its lot movements can never
// remove it. PaymentService.CreditOnce refuses to credit a payment that has a
// marker, whatever the ledger currently shows.
public class PaymentCreditData
{
  // the payment (gateway intent) that was credited: unique, primary key
  public Guid PaymentId { get; set; }

  public Guid WalletId { get; set; }

  [Precision(16, 8)]
  public decimal Amount { get; set; }

  public DateTime CreatedAt { get; set; }
}
