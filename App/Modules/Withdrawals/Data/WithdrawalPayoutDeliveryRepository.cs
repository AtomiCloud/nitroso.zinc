using App.StartUp.Database;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
namespace App.Modules.Withdrawals.Data;

public interface IWithdrawalPayoutDeliveryRepository
{
  Task<IAsyncDisposable> Lock(Guid id);
  Task<Withdrawal?> Get(Guid id);
  Task<bool> SaveReceipt(Guid id, string transferId, string key);
  // the claim value (the time), or null when somebody else holds the claim or the transfer is not the paid one
  Task<DateTime?> ClaimEmail(Guid id, string transferId);
  // The Settled refund fragments of a legacy card withdrawal's payout attempt, oldest request first,
  // each with the card (brand/last4) of the funding payment when zinc knows it.
  Task<IReadOnlyList<SettledCardRefund>> SettledCardRefunds(Guid id, int attempt);
}

public record SettledCardRefund(decimal Amount, string? Brand, string? Last4, string? Arn = null, DateTime? SettledAt = null);

public class WithdrawalPayoutDeliveryRepository(MainDbContext db) : IWithdrawalPayoutDeliveryRepository, IWithdrawalPayoutLock
{
  // Session-level advisory lock is held across the short, independent delivery
  // operations, never across the financial settlement transaction. All replicas
  // serialize on the withdrawal. It is released by Dispose even on SMTP failure.
  public async Task<IAsyncDisposable> Lock(Guid id)
  {
    await db.Database.OpenConnectionAsync();
    try
    {
      var lockKey = id.ToString(); // PostgreSQL hashtextextended takes text, not a UUID.
      await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_lock(hashtextextended({lockKey}, 0))");
      return new HeldLock(db, id);
    }
    catch { await db.Database.CloseConnectionAsync(); throw; }
  }
  public async Task<IAsyncDisposable?> TryLock(Guid id)
  {
    await db.Database.OpenConnectionAsync();
    try
    {
      var lockKey = id.ToString();
      var taken = await db.Database
        .SqlQuery<bool>($"SELECT pg_try_advisory_lock(hashtextextended({lockKey}, 0)) AS \"Value\"")
        .SingleAsync();
      if (taken) return new HeldLock(db, id);
      await db.Database.CloseConnectionAsync();
      return null;
    }
    catch { await db.Database.CloseConnectionAsync(); throw; }
  }
  private sealed class HeldLock(MainDbContext db, Guid id) : IAsyncDisposable
  {
    public async ValueTask DisposeAsync()
    {
      var lockKey = id.ToString();
      try { await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock(hashtextextended({lockKey}, 0))"); }
      finally { await db.Database.CloseConnectionAsync(); }
    }
  }
  public async Task<Withdrawal?> Get(Guid id) => (await db.Withdrawals.AsNoTracking()
    .Include(x => x.Wallet).ThenInclude(x => x.User).Include(x => x.Completer)
    .SingleOrDefaultAsync(x => x.Id == id))?.ToDomain();
  public async Task<bool> SaveReceipt(Guid id, string transferId, string key)
  {
    var changed = await db.Withdrawals.Where(x => x.Id == id && x.PayoutReceipt == null
        && x.ConfirmationNumber == transferId && x.Status == (byte)WithdrawStatus.Completed
        && !x.PostSettlementFailure && x.Receipt == null
        && (x.GatewayStatus == "PAID" || x.GatewayStatus == "SETTLED"))
      .ExecuteUpdateAsync(s => s.SetProperty(x => x.PayoutReceipt, key));
    var tracked = db.ChangeTracker.Entries<WithdrawalData>().FirstOrDefault(x => x.Entity.Id == id);
    if (tracked != null) await tracked.ReloadAsync();
    return changed == 1;
  }
  public async Task<IReadOnlyList<SettledCardRefund>> SettledCardRefunds(Guid id, int attempt)
  {
    var prefix = $"{id}-{attempt}-";
    var rows = await db.WithdrawalRefunds.AsNoTracking()
      .Where(x => x.WithdrawalId == id && x.Status == (byte)RefundFragmentStatus.Settled && x.RequestId.StartsWith(prefix))
      .Select(x => new { x.RequestId, x.Amount, x.Payment.CardBrand, x.Payment.CardLast4, x.AcquirerReferenceNumber, x.SettledAt })
      .ToListAsync();
    return rows.OrderBy(x => x.RequestId, StringComparer.Ordinal)
      .Select(x => new SettledCardRefund(x.Amount, x.CardBrand, x.CardLast4, x.AcquirerReferenceNumber, x.SettledAt)).ToArray();
  }
  // Commit the at-most-once SMTP claim BEFORE sending. SMTP has no idempotency
  // protocol: an uncertain delivery must never trigger an automatic duplicate. The claim and the delivery row
  // (Sending) commit together, so a send that dies half way leaves a trace the sweeper flags.
  public async Task<DateTime?> ClaimEmail(Guid id, string transferId) =>
    await new WithdrawalEmailClaimRepository(db).ClaimWith(new WithdrawalEmailKey(id, WithdrawalEmailKind.Completed), now => db.Withdrawals
      .Where(x => x.Id == id && x.PayoutEmailClaimedAt == null
        && x.ConfirmationNumber == transferId && x.Status == (byte)WithdrawStatus.Completed
        && !x.PostSettlementFailure && x.Receipt == null
        && (x.GatewayStatus == "PAID" || x.GatewayStatus == "SETTLED"))
      .ExecuteUpdateAsync(s => s.SetProperty(x => x.PayoutEmailClaimedAt, now)));
}
