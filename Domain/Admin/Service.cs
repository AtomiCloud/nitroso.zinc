using CSharp_Result;
using Domain.Audit;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;

namespace Domain.Admin;

public class AdminService(
  IWalletRepository walletRepo,
  ITransactionRepository transactionRepo,
  ITransactionGenerator transactionGenerator,
  ITransactionManager transaction,
  IAdminAuditLog? audit = null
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
          .ThenAwait(w => Booked(w, ledger, AdminAuditTypes.WalletAdminInflow, AdminAuditDirections.Credit, amount, desc))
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
          .ThenAwait(w => Booked(w, ledger, AdminAuditTypes.WalletAdminOutflow, AdminAuditDirections.Debit, amount, desc))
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
          .ThenAwait(w => Booked(w, ledger, AdminAuditTypes.WalletPromo, AdminAuditDirections.Credit, amount, desc))
    );
  }

  // the ledger row, then its audit row, both inside the caller's transaction
  private Task<Result<WalletPrincipal>> Booked(WalletPrincipal w, TransactionRecord ledger, string type,
    string direction, decimal amount, string desc) =>
    transactionRepo.Create(w.Id, ledger)
      .ThenAwait(async t => (await audit.RecordOrSkip(new AdminAuditEntry
      {
        Type = type, WalletId = w.Id, UserId = w.UserId, LedgerTransactionId = t.Id,
        Amount = amount, Direction = direction, Reason = desc,
      })).Then(_ => w, Errors.MapNone));
}
