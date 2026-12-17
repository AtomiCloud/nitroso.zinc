using CSharp_Result;

namespace Domain.Transaction;

public interface ITransactionRepository
{
  Task<Result<IEnumerable<TransactionPrincipal>>> Search(TransactionSearch search);

  Task<Result<Transaction?>> Get(Guid id, string? userId);

  Task<Result<TransactionPrincipal>> Create(
    Guid walletId,
    TransactionRecord record,
    Guid? paymentId = null
  );

  // Null means the legacy charge cannot be identified without guessing.
  Task<Result<Guid?>> ResolvePriorityFeeCharge(Guid walletId, Guid bookingId, decimal amount) =>
    Task.FromResult((Result<Guid?>)(Guid?)null);

  Task<Result<Unit?>> Delete(Guid id);
}
