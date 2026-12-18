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
  Task<bool> ClaimEmail(Guid id, string transferId);
}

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
  // Commit the at-most-once SMTP claim BEFORE sending. SMTP has no idempotency
  // protocol: an uncertain delivery must never trigger an automatic duplicate.
  public async Task<bool> ClaimEmail(Guid id, string transferId) => await db.Withdrawals.Where(x => x.Id == id && x.PayoutEmailClaimedAt == null
      && x.ConfirmationNumber == transferId && x.Status == (byte)WithdrawStatus.Completed
      && !x.PostSettlementFailure && x.Receipt == null
      && (x.GatewayStatus == "PAID" || x.GatewayStatus == "SETTLED"))
    .ExecuteUpdateAsync(s => s.SetProperty(x => x.PayoutEmailClaimedAt, DateTime.UtcNow)) == 1;
}
