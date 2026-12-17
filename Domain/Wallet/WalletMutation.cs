using Domain.Transaction;
using Domain.Wallet.Lots;

namespace Domain.Wallet;

// The caller allocates one ledger record and passes it to both repositories.
public record WalletMutation(TransactionRecord Ledger, LotSource Source = LotSource.Unknown, Guid? PaymentId = null);
