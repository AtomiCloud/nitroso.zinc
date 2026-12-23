using App.StartUp.Database;
using CSharp_Result;
using Domain.Payment;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Payments.Data;

public class FundingLossRepository(MainDbContext db, ILogger<FundingLossRepository> logger,
  Domain.Audit.IAdminAuditLog? audit = null) : IFundingLossRepository
{
  private const string Gateway = "Airwallex";

  public async Task<Result<bool>> KnowsIntent(string paymentIntentId, CancellationToken ct = default)
  {
    try
    {
      // a Payment on it, or anything of ours that ever named it (a refund fragment / leg slice, an earlier loss): a
      // deleted Payment row never turns our own intent into "not ours"
      return await db.Payments.AsNoTracking().AnyAsync(p => p.ExternalReference == paymentIntentId && p.Gateway == Gateway, ct)
        || await db.WithdrawalRefunds.AsNoTracking().AnyAsync(r => r.PaymentIntentId == paymentIntentId, ct)
        || await db.WithdrawalLegSlices.AsNoTracking().AnyAsync(l => l.PaymentIntentId == paymentIntentId, ct)
        || await db.FundingLosses.AsNoTracking().AnyAsync(f => f.PaymentIntentId == paymentIntentId, ct);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      return e;
    }
  }

  public async Task<Result<FundingLoss>> Record(FundingLossObservation o, CancellationToken ct = default)
  {
    try
    {
      var ambient = db.Database.CurrentTransaction != null || global::System.Transactions.Transaction.Current != null;
      await using var tx = ambient ? null : await db.Database.BeginTransactionAsync(global::System.Data.IsolationLevel.ReadCommitted, ct);

      // the deposit payment behind the intent (oldest row; a duplicate row on the same intent is the same wallet)
      var owner = await db.Payments.AsNoTracking()
        .Where(p => p.ExternalReference == o.PaymentIntentId && p.Gateway == Gateway)
        .OrderBy(p => p.CreatedAt).ThenBy(p => p.Id)
        .Select(p => new { p.Id, p.WalletId })
        .FirstOrDefaultAsync(ct);
      var kind = (short)o.Kind;
      var status = FundingLossRules.Normalise(o.Status);
      var freezes = FundingLossRules.Freezes(o.Kind, status);
      Guid? paymentId = owner?.Id;
      Guid? walletId = owner?.WalletId;
      // one row per gateway object, whatever the redelivery order: insert-or-nothing, then lock and merge
      await db.Database.ExecuteSqlInterpolatedAsync(
        $@"INSERT INTO ""FundingLosses"" (""Id"", ""Kind"", ""GatewayObjectId"", ""PaymentIntentId"", ""PaymentId"", ""WalletId"",
             ""Amount"", ""Currency"", ""Status"", ""LastEventName"", ""LastEventId"", ""FirstSeenAt"", ""LastSeenAt"", ""Freezes"")
           VALUES ({Guid.NewGuid()}, {kind}, {o.GatewayObjectId}, {o.PaymentIntentId}, {paymentId}, {walletId},
             {o.Amount}, {o.Currency}, {status}, {o.EventName}, {o.EventId}, {o.ObservedAt}, {o.ObservedAt}, {freezes})
           ON CONFLICT (""Kind"", ""GatewayObjectId"") DO NOTHING",
        ct
      );
      var row = await db.FundingLosses
        .FromSqlInterpolated($@"SELECT * FROM ""FundingLosses"" WHERE ""Kind"" = {kind} AND ""GatewayObjectId"" = {o.GatewayObjectId} FOR UPDATE")
        .SingleAsync(ct);
      var merged = FundingLossRules.Apply(row.ToDomain(), o);
      row.Update(merged);
      // a payment row that appeared after the first event binds the loss to its wallet
      row.PaymentId ??= paymentId;
      row.WalletId ??= walletId;
      await db.SaveChangesAsync(ct);
      if (tx != null)
        await tx.CommitAsync(ct);
      return row.ToDomain();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed recording funding loss {Kind} '{ObjectId}'", o.Kind, o.GatewayObjectId);
      return e;
    }
  }

  public async Task<Result<FundingLoss?>> Find(FundingLossKind kind, string gatewayObjectId, CancellationToken ct = default)
  {
    try
    {
      var k = (short)kind;
      var row = await db.FundingLosses.AsNoTracking().SingleOrDefaultAsync(x => x.Kind == k && x.GatewayObjectId == gatewayObjectId, ct);
      return row?.ToDomain();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed reading funding loss {Kind} '{ObjectId}'", kind, gatewayObjectId);
      return e;
    }
  }

  public async Task<Result<bool>> IsWalletFrozen(Guid walletId, CancellationToken ct = default)
  {
    try
    {
      var refund = (short)FundingLossKind.Refund;
      var failed = (byte)global::Domain.Withdrawal.RefundFragmentStatus.Failed;
      return await db.FundingLosses.AsNoTracking().AnyAsync(x => x.Freezes && x.ResolvedAt == null
        // bound to this wallet, or not bound yet (the payment row appeared after the event) but on one of its intents
        && (x.WalletId == walletId
          || (x.WalletId == null && db.Payments.Any(p => p.WalletId == walletId && p.Gateway == Gateway && p.ExternalReference == x.PaymentIntentId)))
        // a hand-made refund reconciled to a withdrawal is not a loss, but only on CONSISTENT evidence: a
        // fragment that is not Failed, carries this refund id, on the same intent, for the same amount
        && !(x.Kind == refund && db.WithdrawalRefunds.Any(r => r.AirwallexRefundId == x.GatewayObjectId
          && r.PaymentIntentId == x.PaymentIntentId && r.Amount == x.Amount && r.Status != failed)), ct);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed reading funding losses of wallet {WalletId}", walletId);
      return e;
    }
  }

  public async Task<Result<IReadOnlyList<FundingLoss>>> List(bool unresolvedOnly, int limit, CancellationToken ct = default)
  {
    try
    {
      var q = db.FundingLosses.AsNoTracking();
      if (unresolvedOnly)
        q = q.Where(x => x.ResolvedAt == null);
      var rows = await q.OrderByDescending(x => x.LastSeenAt).ThenBy(x => x.Id).Take(Math.Clamp(limit, 1, 500)).ToArrayAsync(ct);
      return rows.Select(r => r.ToDomain()).ToArray();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed listing funding losses");
      return e;
    }
  }

  public async Task<Result<FundingLoss?>> Resolve(Guid id, string resolverId, string note, CancellationToken ct = default)
  {
    try
    {
      // under the row lock: a concurrent redelivery that reopens the row (e.g. a dispute lost) is either
      // applied before (and then resolved knowingly) or after (and reopens it again), never overwritten
      var ambient = db.Database.CurrentTransaction != null || global::System.Transactions.Transaction.Current != null;
      await using var tx = ambient ? null : await db.Database.BeginTransactionAsync(global::System.Data.IsolationLevel.ReadCommitted, ct);
      var row = await db.FundingLosses.FromSqlInterpolated($@"SELECT * FROM ""FundingLosses"" WHERE ""Id"" = {id} FOR UPDATE")
        .SingleOrDefaultAsync(ct);
      if (row == null)
        return (FundingLoss?)null;
      row.ResolvedAt = DateTime.UtcNow;
      row.ResolvedBy = resolverId;
      row.ResolutionNote = note;
      await db.SaveChangesAsync(ct);
      // the admin's resolution unfreezes the wallet's withdrawals: audited in the same transaction
      var recorded = await Domain.Audit.AdminAuditExtensions.RecordOrSkip(audit, new Domain.Audit.AdminAuditEntry
      {
        Type = Domain.Audit.AdminAuditTypes.FundingLossResolve, Outcome = "resolved", SubjectId = row.Id, SubjectKind = "FundingLoss",
        WalletId = row.WalletId, Amount = row.Amount, Reason = note,
        Details = new Dictionary<string, string?>
        {
          ["kind"] = ((Domain.Payment.FundingLossKind)row.Kind).ToString(), ["paymentId"] = row.PaymentId?.ToString(),
          ["currency"] = row.Currency, ["status"] = row.Status,
        },
      });
      if (recorded.IsFailure())
        return recorded.FailureOrDefault()!;
      if (tx != null)
        await tx.CommitAsync(ct);
      return row.ToDomain();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed resolving funding loss {Id}", id);
      return e;
    }
  }
}
