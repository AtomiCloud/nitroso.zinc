using Domain.Transaction;
using Domain.Wallet.Lots;

namespace Domain.Wallet;

// The caller allocates one ledger record and passes it to both repositories.
// Picks (PrepareWithdraw) and Slices (Withdraw) request an exact piece operation:
// when supplied they replace FIFO, and a failure must abort the money transaction
// instead of disabling the wallet's pieces.
public record WalletMutation(TransactionRecord Ledger, LotSource Source = LotSource.Unknown, Guid? PaymentId = null)
{
  public IReadOnlyList<LotPick>? Picks { get; init; }
  public IReadOnlyList<LotSlice>? Slices { get; init; }
  // Strict: this operation must be applied to the pieces exactly or abort the money transaction
  // (never disables the pieces and continues). Implied by Picks / Slices.
  public bool Strict { get; init; }
}
