using CSharp_Result;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;

namespace Domain.Admin;

public class AdminService(
  IWalletRepository walletRepo,
  ITransactionRepository transactionRepo,
  ITransactionGenerator transactionGenerator,
  ITransactionManager transaction
) : IAdminService
{
  public Task<Result<WalletPrincipal>> TransferIn(string userId, decimal amount, string desc)
  {
    var ledger = transactionGenerator.AdminInflow(amount, desc);
    return transaction.Start(
      () =>
        walletRepo
          .GetByUserId(userId)
          .NullToError(userId)
          .ThenAwait(w => walletRepo.Deposit(w.Principal.Id, amount, new WalletMutation(ledger, LotSource.AdminCredit)))
          .NullToError(userId)
          .DoAwait(
            DoType.MapErrors,
            w => transactionRepo.Create(w.Id, ledger)
          )
    );
  }

  public Task<Result<WalletPrincipal>> TransferOut(string userId, decimal amount, string desc)
  {
    var ledger = transactionGenerator.AdminOutflow(amount, desc);
    return transaction.Start(
      () =>
        walletRepo
          .GetByUserId(userId)
          .NullToError(userId)
          .ThenAwait(w => walletRepo.Collect(w.Principal.Id, amount, new WalletMutation(ledger)))
          .NullToError(userId)
          .DoAwait(
            DoType.MapErrors,
            w => transactionRepo.Create(w.Id, ledger)
          )
    );
  }

  public Task<Result<WalletPrincipal>> Promo(string userId, decimal amount, string desc)
  {
    var ledger = transactionGenerator.Promotional(amount, desc);
    return transaction.Start(
      () =>
        walletRepo
          .GetByUserId(userId)
          .NullToError(userId)
          .ThenAwait(w => walletRepo.Deposit(w.Principal.Id, amount, new WalletMutation(ledger, LotSource.Promo)))
          .NullToError(userId)
          .DoAwait(
            DoType.MapErrors,
            w => transactionRepo.Create(w.Id, ledger)
          )
    );
  }
}
