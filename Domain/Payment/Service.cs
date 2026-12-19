using CSharp_Result;
using Domain.Exceptions;
using Microsoft.Extensions.Logging;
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
  IFeeCalculator feeCalculator,
  ILogger<PaymentService>? logger = null,
  IPaymentIntentLimits? limits = null
) : IPaymentService
{
  // The full captured amount is deposited first, then the deposit fee (if one
  // is configured — the default is zero) is collected out of Usable into the
  // fee account as its own ledger row. The fee is capped at the amount, so
  // the collect can never overdraw what was just deposited. The fee row is
  // dated NOW (when it really left Usable), never at a late deposit's paid
  // time: a time-ordered ledger replay (LedgerReplay, ListUsableMoves) must
  // always see the deposit before the fee collected out of it.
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

  // When a credit is dated: the gateway's paid time, clamped to
  // [the payment's CreatedAt, now]; unknown = now (a credit can never be dated
  // before the intent existed, nor in the future).
  public static DateTime CreditTime(DateTime? paidAt, DateTime paymentCreatedAt, DateTime now)
  {
    var utcNow = DateTime.SpecifyKind(now, DateTimeKind.Utc);
    if (paidAt is not DateTime paid)
      return utcNow;
    var floor = DateTime.SpecifyKind(paymentCreatedAt, DateTimeKind.Utc);
    var at = DateTime.SpecifyKind(paid.Kind == DateTimeKind.Local ? paid.ToUniversalTime() : paid, DateTimeKind.Utc);
    if (at > utcNow)
      at = utcNow;
    if (at < floor)
      at = floor > utcNow ? utcNow : floor;
    return at;
  }

  // Credits the wallet for a captured payment exactly once. Two independent
  // fences:
  //   1. the Deposit ledger row is linked to the payment (Transactions.PaymentId
  //      is UNIQUE): a payment that already carries one was credited before;
  //   2. an immutable credit marker (PaymentCredits, one row per payment, never
  //      deleted), claimed in the SAME transaction as the deposit. It outlives
  //      the ledger row: if the linked transaction is ever deleted or missing,
  //      a redelivered success event still finds the marker and is acknowledged
  //      WITHOUT touching the wallet (never a second deposit). A marker with no
  //      ledger row is logged loudly for finance to reconcile by hand.
  // Either way a re-delivered or out-of-order SUCCEEDED event is acknowledged,
  // instead of failing and making the gateway retry the webhook forever.
  private async Task<Result<Payment>> CreditOnce(Payment x, DateTime? paidAt)
  {
    var paymentId = x.Principal.Reference.Id;
    var claim = await repo.TryMarkCredited(paymentId, x.Wallet.Id, x.Principal.Record.CapturedAmount);
    if (claim.IsFailure())
      return claim.FailureOrDefault();
    if (x.Transaction != null)
      return x;
    if (!claim.Get())
    {
      logger?.LogError(
        "Payment '{PaymentId}' already carries a credit marker but has no linked Deposit ledger row: refusing to credit wallet '{WalletId}' a second time; finance must reconcile the missing ledger row",
        paymentId,
        x.Wallet.Id
      );
      return x;
    }
    // the lot AND the Deposit ledger row carry the paid time, so a credit that
    // lands hours or days late is still dated when the money arrived (the
    // pieces card-refund window keys on the lot's CreatedAt). The credit
    // marker keeps the real credit time (when the money became usable).
    var at = CreditTime(paidAt, x.Principal.CreatedAt, DateTime.UtcNow);
    var ledger = generator.Deposit(x.Principal) with { OccurredAt = at };
    var source = PaymentSource.FromMethod(x.Principal.Record.Method).Source;
    return await walletRepo
      .Deposit(
        x.Wallet.Id,
        x.Principal.Record.CapturedAmount,
        new WalletMutation(ledger, source, paymentId)
      )
      .NullToError(x.Wallet.Id.ToString())
      .ThenAwait(_ => transactionRepo.Create(x.Wallet.Id, ledger, paymentId))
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

  public async Task<Result<(PaymentPrincipal, PaymentSecret)>> Create(
    Guid walletId,
    decimal amount,
    string currency,
    Guid id
  )
  {
    // Cap the wallet's UNPAID intents BEFORE the gateway is called, so an abusive caller
    // cannot pile up gateway intents. A soft cap: concurrent creates can overshoot it, bounded
    // by the per-user create rate limit (CreateRequestsPerMinute per pod).
    if (limits != null)
    {
      var outstanding = await repo.CountOutstanding(walletId, DateTime.UtcNow - limits.Window);
      if (outstanding.IsFailure())
        return outstanding.FailureOrDefault()!;
      if (outstanding.Get() >= limits.MaxOutstanding)
        return new TooManyOutstandingPaymentsException(
          $"This wallet already has {outstanding.Get()} unpaid payment intents (the limit is {limits.MaxOutstanding} within {limits.Window.TotalHours:0.#} hours). Finish one of them, or try again later.",
          limits.MaxOutstanding,
          outstanding.Get()
        );
    }
    return await gateway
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
          .ThenAwait(x => this.CreditOnce(x, record.PaidAt))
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
          .ThenAwait(x => this.CreditOnce(x, record.PaidAt))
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
