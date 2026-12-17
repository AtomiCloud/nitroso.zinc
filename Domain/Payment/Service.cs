using CSharp_Result;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;

namespace Domain.Payment;

public class PaymentService(
  IPaymentRepository repo,
  IPaymentGateway gateway,
  IWalletRepository walletRepo,
  ITransactionRepository transactionRepo,
  ITransactionGenerator generator,
  ITransactionManager transactionManager,
  IFeeCalculator feeCalculator
) : IPaymentService
{
  // The full captured amount is deposited first, then the deposit fee (if one
  // is configured — the default is zero) is collected out of Usable into the
  // fee account as its own ledger row. The fee is capped at the amount, so
  // the collect can never overdraw what was just deposited.
  private Task<Result<Payment>> ChargeDepositFee(Payment x)
  {
    return feeCalculator
      .Compute(FeeType.Deposit, x.Principal.Record.CapturedAmount)
      .ThenAwait(async fee =>
      {
        if (fee <= 0)
          return (Result<Payment>)x;
        var ledger = generator.DepositFeeCharge(x.Principal, fee);
        return await walletRepo
          .Collect(x.Wallet.Id, fee, new WalletMutation(ledger))
          .NullToError(x.Wallet.Id.ToString())
          // no paymentId here: Transactions.PaymentId is UNIQUE and the
          // Deposit ledger row already claims it — linking the fee row too
          // would violate the index and roll back every fee-charging deposit
          .ThenAwait(_ =>
            transactionRepo.Create(x.Wallet.Id, ledger)
          )
          .Then(_ => x, Errors.MapNone);
      });
  }

  // Credits the wallet for a captured payment exactly once. The Deposit
  // ledger row is linked to the payment (Transactions.PaymentId is UNIQUE),
  // so a payment that already carries one was credited before: a re-delivered
  // or out-of-order SUCCEEDED event is acknowledged without touching the
  // wallet, instead of failing on the unique index and making the gateway
  // retry the webhook forever.
  private Task<Result<Payment>> CreditOnce(Payment x)
  {
    if (x.Transaction != null)
      return Task.FromResult((Result<Payment>)x);
    var ledger = generator.Deposit(x.Principal);
    var source = PaymentSource.FromMethod(x.Principal.Record.Method).Source;
    return walletRepo
      .Deposit(
        x.Wallet.Id,
        x.Principal.Record.CapturedAmount,
        new WalletMutation(ledger, source, x.Principal.Reference.Id)
      )
      .NullToError(x.Wallet.Id.ToString())
      .ThenAwait(_ =>
        transactionRepo.Create(x.Wallet.Id, ledger, x.Principal.Reference.Id)
      )
      .ThenAwait(_ => this.ChargeDepositFee(x));
  }

  public Task<Result<IEnumerable<PaymentPrincipal>>> Search(PaymentSearch search)
  {
    return repo.Search(search);
  }

  public Task<Result<IEnumerable<CapturedPayment>>> ListCaptured(CapturedPaymentsQuery query)
  {
    return repo.ListCaptured(query);
  }

  public Task<Result<Payment?>> GetById(Guid id)
  {
    return repo.GetById(id);
  }

  public Task<Result<Payment?>> GetByRef(string id)
  {
    return repo.GetByRef(id);
  }

  public Task<Result<(PaymentPrincipal, PaymentSecret)>> Create(
    Guid walletId,
    decimal amount,
    string currency,
    Guid id
  )
  {
    return gateway
      .Create(id, amount, currency)
      .ThenAwait(x =>
        repo.Create(walletId, x.Item1, x.Item2).Then(p => (p, x.Item3), Errors.MapAll)
      );
  }

  // Status-only updates run in the RepeatableRead transaction too, so the
  // repository's row lock + PaymentStatusGuard decide atomically against
  // any concurrent completion of the same payment.
  public Task<Result<Payment?>> UpdateById(Guid id, PaymentRecord record)
  {
    return transactionManager.Start(() => repo.UpdateById(id, record));
  }

  public Task<Result<Payment?>> UpdateByRef(string reference, PaymentRecord record)
  {
    return transactionManager.Start(() => repo.UpdateByRef(reference, record));
  }

  public Task<Result<Payment>> CompleteById(Guid id, PaymentRecord record)
  {
    return transactionManager.Start(
      () =>
        repo
        // update payment
        .UpdateById(id, record)
          .NullToError(id.ToString())
          .ThenAwait(this.CreditOnce)
    );
  }

  public Task<Result<Payment>> CompleteByRef(string reference, PaymentRecord record)
  {
    return transactionManager.Start(
      () =>
        repo
        // update payment
        .UpdateByRef(reference, record)
          .NullToError(reference)
          .ThenAwait(this.CreditOnce)
    );
  }

  public Task<Result<Unit?>> DeleteById(Guid id)
  {
    return repo.DeleteById(id);
  }

  public Task<Result<Unit?>> DeleteByRef(string reference)
  {
    return repo.DeleteByRef(reference);
  }
}
