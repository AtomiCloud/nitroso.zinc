using CSharp_Result;

namespace Domain.Payment;

public interface IPaymentRepository
{
  Task<Result<IEnumerable<PaymentPrincipal>>> Search(PaymentSearch search);

  // intents that captured money in the range, newest first — evidence rows
  // for the analysis page's deposit figures
  Task<Result<IEnumerable<CapturedPayment>>> ListCaptured(CapturedPaymentsQuery query);

  Task<Result<Payment?>> GetById(Guid id);

  Task<Result<Payment?>> GetByRef(string id);

  Task<Result<PaymentPrincipal>> Create(Guid walletId, PaymentReference r, PaymentRecord record);

  // unpaid (not SUCCEEDED / CANCELLED) payment intents of the wallet created at or after `since`
  Task<Result<int>> CountOutstanding(Guid walletId, DateTime since);

  Task<Result<Payment?>> UpdateById(Guid id, PaymentRecord record);

  Task<Result<Payment?>> UpdateByRef(string reference, PaymentRecord record);

  // Atomically claims the immutable credit marker of a payment: true = this
  // call created it (the payment was NOT credited before), false = a marker
  // already existed (the payment was credited; never credit it again). The
  // marker is never deleted. Runs in the caller's transaction.
  Task<Result<bool>> TryMarkCredited(Guid paymentId, Guid walletId, decimal amount);

  // Deletes ONLY a payment that holds no money evidence: not SUCCEEDED, nothing
  // captured, no ledger transaction, credit marker, lot or refund fragment.
  // Anything else fails with FinancialEvidenceProtectedException; null = no
  // such payment.
  Task<Result<Unit?>> DeleteById(Guid id);

  Task<Result<Unit?>> DeleteByRef(string reference);
}
