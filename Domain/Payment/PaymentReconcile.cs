using System.Text.Json;
using CSharp_Result;
using Domain.Audit;

namespace Domain.Payment;

// Deposits whose payment_intent webhook never reached us (staging gets no Airwallex webhooks at all; prod
// can miss one): one GET of the intent, then EXACTLY the webhook's own path — PaymentService.CompleteById
// for a SUCCEEDED intent (the idempotent CreditOnce: one Deposit ledger row ever, guarded by the unique
// Transactions.PaymentId and the immutable PaymentCredits marker; same method / card capture, same lots),
// PaymentService.UpdateById for any other status (the webhook's non-success path; PaymentStatusGuard decides).

// what the gateway says about one payment intent right now (GET only)
public record GatewayIntentState
{
  public required string IntentId { get; init; }

  // canonical uppercase
  public required string Status { get; init; }

  public required decimal CapturedAmount { get; init; }

  public decimal? Amount { get; init; }

  public string? Currency { get; init; }

  // the method of the latest attempt (what the webhook records from the event that captured the money)
  public CapturedMethod? Method { get; init; }

  // when the gateway captured the money (SUCCEEDED only; null = unknown): dates a late credit
  public DateTime? PaidAt { get; init; }

  // Customer-safe diagnosis only; no raw gateway text or payment-method data.
  public DepositFailureReason FailureReason { get; init; } = DepositFailureReason.Unknown;

  public bool NothingCharged { get; init; }
}

public enum DepositFailureReason { Unknown, RiskBlocked, BankDeclined, AuthenticationFailed, Cancelled }

public interface IPaymentIntentReader
{
  // null = the gateway definitively has no such intent (HTTP 404); a failure = could not read it
  Task<Result<GatewayIntentState?>> Read(string intentId, CancellationToken ct = default);
}

public enum PaymentSyncOutcome
{
  // SUCCEEDED at the gateway and this sync credited the wallet
  Credited,

  // SUCCEEDED at the gateway, the wallet already held the credit (nothing moved)
  AlreadyCredited,

  // another status at the gateway, written through the webhook's status path
  Updated,

  // the gateway says exactly what we already hold
  Unchanged,

  // the gateway does not know the intent (nothing written)
  NotFoundAtGateway,
}

public record PaymentSyncResult(PaymentSyncOutcome Outcome, string? GatewayStatus, string StatusBefore, decimal? CreditedAmount = null);

public interface IPaymentReconcileService
{
  // One payment, now. audited = an admin asked (the admin trail records payment.sync with the actor, in the
  // same transaction as any write); the automatic worker passes false (like the webhook: not audited).
  Task<Result<PaymentSyncResult>> SyncOne(Guid paymentId, bool audited, CancellationToken ct = default);
}

public class PaymentReconcileService(
  IPaymentRepository repo,
  IPaymentService payments,
  IPaymentIntentReader reader,
  ITransactionManager transactionManager,
  IAdminAuditLog? audit = null
) : IPaymentReconcileService
{
  public async Task<Result<PaymentSyncResult>> SyncOne(Guid paymentId, bool audited, CancellationToken ct = default)
  {
    var read = await repo.GetById(paymentId).NullToError(paymentId.ToString());
    if (read.IsFailure()) return read.FailureOrDefault()!;
    var before = read.Get();
    var stored = before.Principal.Record;
    var wasCredited = before.Transaction != null;

    // the gateway first, outside any transaction; a failed read changes nothing
    var gateway = await reader.Read(before.Principal.Reference.ExternalReference, ct);
    if (gateway.IsFailure()) return gateway.FailureOrDefault()!;
    var fact = gateway.Get();

    if (fact == null)
      return await this.Finish(audited, before, new PaymentSyncResult(PaymentSyncOutcome.NotFoundAtGateway, null, stored.Status), null);

    var status = fact.Status.ToUpperInvariant();
    // the same record the payment_intent.* webhook builds from its event (AirwallexEventAdapter.ProcessEvent)
    var record = new PaymentRecord
    {
      Amount = fact.Amount ?? stored.Amount,
      CapturedAmount = fact.CapturedAmount,
      Currency = fact.Currency ?? stored.Currency,
      LastUpdated = DateTime.UtcNow,
      Status = status,
      AdditionalData = JsonDocument.Parse("{}"),
    };

    if (status == PaymentStatusGuard.Succeeded)
    {
      // the method only from the attempt that captured the money, as the webhook does
      if (fact.Method is not null) record = record.WithMethod(fact.Method);
      // a late credit is dated when the money was paid, not now (CreditOnce clamps it)
      record = record with { PaidAt = fact.PaidAt };
      return await this.Finish(audited, before, null, async () =>
      {
        var done = await payments.CompleteById(paymentId, record);
        if (done.IsFailure()) return done.FailureOrDefault()!;
        var after = await repo.GetById(paymentId);
        if (after.IsFailure()) return after.FailureOrDefault()!;
        var credited = !wasCredited && after.Get()?.Transaction != null;
        return credited
          ? new PaymentSyncResult(PaymentSyncOutcome.Credited, status, stored.Status, record.CapturedAmount)
          : new PaymentSyncResult(PaymentSyncOutcome.AlreadyCredited, status, stored.Status);
      });
    }

    if (string.Equals(stored.Status, status, StringComparison.OrdinalIgnoreCase) && stored.CapturedAmount == fact.CapturedAmount)
      return await this.Finish(audited, before, new PaymentSyncResult(PaymentSyncOutcome.Unchanged, status, stored.Status), null);

    return await this.Finish(audited, before, null, async () =>
    {
      var updated = await payments.UpdateById(paymentId, record);
      if (updated.IsFailure()) return updated.FailureOrDefault()!;
      return new PaymentSyncResult(PaymentSyncOutcome.Updated, status, stored.Status);
    });
  }

  // runs the write (if any) and, for an admin, records payment.sync in the SAME transaction (the credit's
  // own transaction joins this ambient one); a failed audit write rolls the credit back
  private async Task<Result<PaymentSyncResult>> Finish(bool audited, Payment before, PaymentSyncResult? fixedResult,
    Func<Task<Result<PaymentSyncResult>>>? write)
  {
    async Task<Result<PaymentSyncResult>> Run() => fixedResult ?? await write!();
    if (!audited || audit == null) return await Run();
    return await transactionManager.Start(async () =>
    {
      var r = await Run();
      if (r.IsFailure()) return r;
      var result = r.Get();
      return await audit.Pass(result, Entry(before, result));
    });
  }

  private static AdminAuditEntry Entry(Payment before, PaymentSyncResult result) => new()
  {
    Type = AdminAuditTypes.PaymentSync,
    Outcome = result.Outcome switch
    {
      PaymentSyncOutcome.Credited => "credited",
      PaymentSyncOutcome.AlreadyCredited => "already_credited",
      PaymentSyncOutcome.Updated => "updated",
      PaymentSyncOutcome.Unchanged => "unchanged",
      _ => "not_found_at_gateway",
    },
    WalletId = before.Wallet.Id,
    UserId = before.Wallet.UserId,
    SubjectId = before.Principal.Reference.Id,
    SubjectKind = "payment",
    Amount = result.CreditedAmount,
    Direction = result.Outcome == PaymentSyncOutcome.Credited ? AdminAuditDirections.Credit : AdminAuditDirections.None,
    Details = new Dictionary<string, string?>
    {
      ["intent"] = before.Principal.Reference.ExternalReference,
      ["status_before"] = result.StatusBefore,
      ["gateway_status"] = result.GatewayStatus,
    },
  };
}
