using App.StartUp.Database;
using CSharp_Result;
using Domain.Transaction;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

public class CardRefundRefusalRepository(MainDbContext db, ILogger<CardRefundRefusalRepository> logger)
  : ICardRefundRefusalRepository
{
  public async Task<Result<List<CardRefundRefusal>>> ListByWallet(Guid walletId)
  {
    try
    {
      var rows = await db.CardRefundRefusals.AsNoTracking()
        .Where(x => x.WalletId == walletId)
        .OrderBy(x => x.ProvenAt).ThenBy(x => x.Id)
        .ToArrayAsync();
      return rows.Select(x => x.ToDomain()).ToList();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing card refund refusals of Wallet '{WalletId}'", walletId);
      return e;
    }
  }

  public async Task<Result<List<CardRefundRefusal>>> ListByWithdrawal(Guid withdrawalId)
  {
    try
    {
      var rows = await db.CardRefundRefusals.AsNoTracking()
        .Where(x => x.WithdrawalId == withdrawalId)
        .OrderBy(x => x.ProvenAt).ThenBy(x => x.Id)
        .ToArrayAsync();
      return rows.Select(x => x.ToDomain()).ToList();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing card refund refusals of Withdrawal '{WithdrawalId}'", withdrawalId);
      return e;
    }
  }

  // INSERT ... ON CONFLICT DO NOTHING on the (intent, refund id) key: a
  // concurrent or repeated proof never fails and never writes a second row.
  public async Task<Result<List<CardRefundRefusal>>> Record(IReadOnlyCollection<CardRefundRefusal> refusals)
  {
    try
    {
      var inserted = new List<CardRefundRefusal>();
      foreach (var r in refusals)
      {
        var n = await db.Database.ExecuteSqlInterpolatedAsync($@"
INSERT INTO ""CardRefundRefusals""
  (""Id"", ""PaymentIntentId"", ""PaymentId"", ""WalletId"", ""WithdrawalId"", ""FragmentId"", ""Amount"", ""ReturnedAmount"", ""GatewayRefundId"", ""ProvenAt"", ""Source"")
VALUES ({r.Id}, {r.PaymentIntentId}, {r.PaymentId}, {r.WalletId}, {r.WithdrawalId}, {r.FragmentId}, {r.Amount}, {r.ReturnedAmount}, {r.GatewayRefundId}, {r.ProvenAt}, {r.Source})
ON CONFLICT (""PaymentIntentId"", ""GatewayRefundId"") DO NOTHING");
        if (n == 1)
          inserted.Add(r);
      }
      return inserted;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed recording card refund refusals");
      return e;
    }
  }

  public async Task<Result<Dictionary<Guid, decimal>>> AllowanceShares(Guid walletId)
  {
    try
    {
      return await db.Withdrawals.AsNoTracking()
        .Where(x => x.WalletId == walletId && x.CardRefusalAllowance > 0)
        .ToDictionaryAsync(x => x.Id, x => x.CardRefusalAllowance);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing the card refusal allowance shares of Wallet '{WalletId}'", walletId);
      return e;
    }
  }

  public async Task<Result<List<UsableMove>>> ListUsableMoves(Guid walletId, DateTime since)
  {
    try
    {
      var usable = Accounts.Usable.DisplayName;
      var rows = await db.Transactions.AsNoTracking()
        .Where(t => t.WalletId == walletId && t.CreatedAt >= since && (t.From == usable || t.To == usable) && t.From != t.To)
        .OrderBy(t => t.CreatedAt).ThenBy(t => t.Id)
        .Select(t => new { t.CreatedAt, t.Amount, t.From, t.WithdrawalId, t.TransactionType })
        .ToArrayAsync();
      return rows
        .Select(t => new UsableMove(t.CreatedAt, t.From == usable ? -t.Amount : t.Amount, t.WithdrawalId, (TransactionType)t.TransactionType))
        .ToList();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing the Usable moves of Wallet '{WalletId}'", walletId);
      return e;
    }
  }

  public async Task<Result<int>> MarkParkedByRefusal(Guid withdrawalId, int attempt)
  {
    try
    {
      var n = await db.Withdrawals.Where(x => x.Id == withdrawalId)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.CardRefusalParkedAttempt, attempt));
      await this.Resync(withdrawalId);
      return n;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed marking Withdrawal '{WithdrawalId}' as parked by a refund failure", withdrawalId);
      return e;
    }
  }

  public async Task<Result<int?>> ParkedByRefusalAttempt(Guid withdrawalId)
  {
    try
    {
      return await db.Withdrawals.AsNoTracking().Where(x => x.Id == withdrawalId)
        .Select(x => x.CardRefusalParkedAttempt).FirstOrDefaultAsync();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed reading the refusal park of Withdrawal '{WithdrawalId}'", withdrawalId);
      return e;
    }
  }

  // A column written by ExecuteUpdate bypasses the change tracker: a tracked
  // copy of the row would otherwise write its stale value back on the next
  // whole-row save of this scope (the legacy repository saves whole rows).
  // ReloadAsync discards unsaved edits on that row: never call this in the
  // middle of an edit of the same withdrawal (both callers run right after a save).
  private async Task Resync(Guid withdrawalId)
  {
    var tracked = db.ChangeTracker.Entries<WithdrawalData>().FirstOrDefault(x => x.Entity.Id == withdrawalId);
    if (tracked != null) await tracked.ReloadAsync();
  }

  public async Task<Result<int>> ConsumeAllowance(Guid withdrawalId, decimal amount)
  {
    try
    {
      var n = await db.Withdrawals.Where(x => x.Id == withdrawalId)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.CardRefusalAllowance, amount));
      await this.Resync(withdrawalId);
      return n == 1 ? n : new InvalidOperationException($"Withdrawal '{withdrawalId}' was not found to stamp its card refusal allowance");
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed stamping the card refusal allowance of Withdrawal '{WithdrawalId}'", withdrawalId);
      return e;
    }
  }
}
