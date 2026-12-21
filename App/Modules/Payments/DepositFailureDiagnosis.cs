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

// Transport/budget uncertainty gets a short cache lifetime without exposing internal state on the wire.
public record DepositFailureLookup(PaymentFailureRes Response, bool Transient = false);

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
  public static readonly DepositFailureLookup Unverified = new(Unknown, Transient: true);

  public async Task<PaymentFailureRes> Get(Guid id, Func<Task<DepositFailureLookup>> load, CancellationToken ct)
  {
    var key = $"deposit-diagnosis:{id}";
    Entry entry;
    var cacheHit = false;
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
      else cacheHit = true;
      entry = current;
    }
    var result = await entry.Value.Value.WaitAsync(ct);
    // Joining an in-flight lookup is also a cache hit: only its initiating request gets fresh proof.
    return cacheHit ? result with { NothingCharged = false } : result;
  }

  private async Task<PaymentFailureRes> LoadAndStore(string key, Entry entry, Func<Task<DepositFailureLookup>> load)
  {
    var lookup = await load();
    var result = lookup.Response;
    var terminal = result is { Reason: "Cancelled", NothingCharged: true };
    var duration = lookup.Transient ? TimeSpan.FromSeconds(30)
      : terminal ? TimeSpan.FromHours(1) : TimeSpan.FromMinutes(10);
    // Category evidence can be retained, but EVERY cache hit is unverified, including cancellation.
    // Only a fresh complete-history read can make the no-charge claim.
    var cached = result with { NothingCharged = false };
    lock (this.gate)
    {
      if (cache.TryGetValue(key, out Entry? current) && ReferenceEquals(current, entry))
        cache.Set(key, new Entry(new Lazy<Task<PaymentFailureRes>>(() => Task.FromResult(cached)),
          this.time.GetUtcNow().Add(duration)), duration);
    }
    return result;
  }
}
