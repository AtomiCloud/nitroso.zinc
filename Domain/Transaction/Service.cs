using CSharp_Result;
using Domain.Exceptions;

namespace Domain.Transaction;

public class TransactionService(ITransactionRepository repo) : ITransactionService
{
  public Task<Result<IEnumerable<TransactionPrincipal>>> Search(TransactionSearch search)
  {
    return repo.Search(search);
  }

  public Task<Result<Transaction?>> Get(Guid id, string? userId)
  {
    return repo.Get(id, userId);
  }

  public Task<Result<TransactionPrincipal>> Create(Guid walletId, TransactionRecord record)
  {
    return repo.Create(walletId, record);
  }

  // Ledger rows are append-only financial evidence: they are never deleted
  // through a generic API. Corrections are new compensating entries.
  public Task<Result<Unit?>> Delete(Guid id)
  {
    return Task.FromResult<Result<Unit?>>(
      new FinancialEvidenceProtectedException(
        "Transaction",
        "Ledger transactions are append-only financial evidence and cannot be deleted. Record a compensating entry instead."
      )
    );
  }
}
