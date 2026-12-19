using App.StartUp.Database;
using CSharp_Result;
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

  public async Task<Result<decimal>> AllowanceUsed(Guid walletId)
  {
    try
    {
      return await db.Withdrawals.AsNoTracking()
        .Where(x => x.WalletId == walletId && x.CardRefusalAllowance > 0
          && x.Status != (byte)WithdrawStatus.Cancel && x.Status != (byte)WithdrawStatus.Rejected)
        .SumAsync(x => x.CardRefusalAllowance);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed summing the card refusal allowance used by Wallet '{WalletId}'", walletId);
      return e;
    }
  }

  public async Task<Result<int>> ConsumeAllowance(Guid withdrawalId, decimal amount)
  {
    try
    {
      var n = await db.Withdrawals.Where(x => x.Id == withdrawalId)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.CardRefusalAllowance, amount));
      return n == 1 ? n : new InvalidOperationException($"Withdrawal '{withdrawalId}' was not found to stamp its card refusal allowance");
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed stamping the card refusal allowance of Withdrawal '{WithdrawalId}'", withdrawalId);
      return e;
    }
  }
}
