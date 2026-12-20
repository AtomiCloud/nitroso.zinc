using System.Security.Cryptography;
using System.Text;
using App.Modules.Payments.API.V1;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace App.Modules.Payments;

public interface IDepositFailureDiagnosis
{
  Task<PaymentFailureRes> Read(Guid paymentId, string intentId, string callerId, CancellationToken ct = default);
}

public interface IPaymentCreditEvidence
{
  Task<bool> HasCredit(Guid paymentId, CancellationToken ct = default);
}

public class PaymentCreditEvidence(MainDbContext db) : IPaymentCreditEvidence
{
  // The immutable marker survives removal of a deposit ledger row. Both count as credit evidence.
  public async Task<bool> HasCredit(Guid paymentId, CancellationToken ct = default) =>
    await db.PaymentCredits.AnyAsync(c => c.PaymentId == paymentId, ct)
    || await db.Transactions.AnyAsync(t => t.PaymentId == paymentId, ct);
}

public interface IDepositDiagnosisBudget : IGatewayCallBudget
{
  IGatewayCallBudget ForUser(string callerId);
}

// Same atomic Postgres token bucket implementation, separate row and pause state across ALL pods.
// Spending/pausing diagnosis cannot consume or pause the reconcile/payout budget.
public class PostgresDepositDiagnosisBudget(MainDbContext db)
  : PostgresGatewayCallBudget(db, BudgetKey), IDepositDiagnosisBudget
{
  public const string BudgetKey = "airwallex:deposit-diagnosis";

  public static string UserKey(string callerId) =>
    "diag-u:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(callerId)))[..20];

  public IGatewayCallBudget ForUser(string callerId) =>
    new DepositDiagnosisCallBudget(this, new PostgresGatewayCallBudget(db, UserKey(callerId)));
}

// Two actual provider calls/user/minute across ALL pods, and five globally. Authentication and every
// pagination request count too. A long history that exceeds either allowance is unverified, never "no charge".
public sealed class DepositDiagnosisCallBudget(IGatewayCallBudget global, IGatewayCallBudget user) : IGatewayCallBudget
{
  public async Task<bool> TryTake(int perMinute, CancellationToken ct = default) =>
    await user.TryTake(2, ct) && await global.TryTake(5, ct);

  public async Task Pause(TimeSpan duration, CancellationToken ct = default)
  {
    await global.Pause(duration, ct);
    await user.Pause(duration, ct);
  }

  public Task<DateTime?> PausedUntil(CancellationToken ct = default) => global.PausedUntil(ct);
}

// Server-side per-payment cache with one in-flight lookup per pod. Ownership and immutable wallet
// credit evidence are checked on EVERY request before this cache is consulted.
public sealed class DepositFailureCache(IMemoryCache cache, TimeProvider? clock = null)
{
  private readonly object gate = new();
  private readonly TimeProvider time = clock ?? TimeProvider.System;
  private sealed record Entry(Lazy<Task<PaymentFailureRes>> Value, DateTimeOffset Until);
  public static readonly PaymentFailureRes Unknown = new("Unknown", false);

  public async Task<PaymentFailureRes> Get(Guid id, Func<Task<PaymentFailureRes>> load, CancellationToken ct)
  {
    var key = $"deposit-diagnosis:{id}";
    Entry entry;
    lock (this.gate)
    {
      if (!cache.TryGetValue(key, out Entry? current) || current!.Until <= this.time.GetUtcNow())
      {
        Entry created = null!;
        created = new(new Lazy<Task<PaymentFailureRes>>(() => this.LoadAndStore(key, created, load)),
          this.time.GetUtcNow().AddMinutes(10));
        current = created;
        cache.Set(key, current, TimeSpan.FromMinutes(10));
      }
      entry = current;
    }
    return await entry.Value.Value.WaitAsync(ct);
  }

  private async Task<PaymentFailureRes> LoadAndStore(string key, Entry entry, Func<Task<PaymentFailureRes>> load)
  {
    var result = await load();
    var terminal = result is { Reason: "Cancelled", NothingCharged: true };
    var duration = terminal ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(10);
    // A retryable intent could have been paid since our read. Cached category evidence is useful,
    // but only the fresh read can make the no-charge claim; Argon treats cache hits as unconfirmed.
    var cached = terminal ? result : result with { NothingCharged = false };
    lock (this.gate)
    {
      if (cache.TryGetValue(key, out Entry? current) && ReferenceEquals(current, entry))
        cache.Set(key, new Entry(new Lazy<Task<PaymentFailureRes>>(() => Task.FromResult(cached)),
          this.time.GetUtcNow().Add(duration)), duration);
    }
    return result;
  }
}
