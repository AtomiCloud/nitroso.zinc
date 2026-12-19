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
      // This walk replays the Usable balance in the order money REALLY moved. A late-credited deposit's
      // ledger row is dated at the payment's paid time (PaymentService.CreditOnce), but the money only
      // became usable when it was credited: that moment is the immutable credit marker's CreatedAt
      // (PaymentCredits, never changed). A payment-linked row is placed at GREATEST(its date, the credit
      // time), so a backdated deposit never looks available before a spend it did not fund. (Its deposit
      // fee row is written at the credit time already.) Every credit since this rule is dated at its
      // capture, so even an on-time webhook's row sits a few seconds before its marker and is placed at
      // the marker (the moment it really became usable); rows written before it carry the marker's own
      // time (the PaymentCredits backfill copied it from the row), so nothing historical moves.
      var rows = await (
          from t in db.Transactions.AsNoTracking()
          where t.WalletId == walletId && (t.From == usable || t.To == usable) && t.From != t.To
            // a payment-linked row dated before `since` may still have been credited after it
            && (t.CreatedAt >= since || t.PaymentId != null)
          let credited = t.PaymentId == null ? null
            : db.PaymentCredits.Where(c => c.PaymentId == t.PaymentId).Select(c => (DateTime?)c.CreatedAt).FirstOrDefault()
          let at = credited != null && credited > t.CreatedAt ? credited.Value : t.CreatedAt
          where at >= since
          orderby at, t.Id
          select new { At = at, t.Amount, t.From, t.WithdrawalId, t.TransactionType }
        )
        .ToArrayAsync();
      return rows
        .Select(t => new UsableMove(t.At, t.From == usable ? -t.Amount : t.Amount, t.WithdrawalId, (TransactionType)t.TransactionType))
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
