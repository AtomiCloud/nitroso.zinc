using App.StartUp.Database;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

public class WithdrawalRefundRepository(
  MainDbContext db,
  ILogger<WithdrawalRefundRepository> logger
) : IWithdrawalRefundRepository
{
  private const string Gateway = "Airwallex";

  // a captured Airwallex payment intent: the only status under which money
  // actually arrived and may be refunded
  private const string CapturedStatus = "SUCCEEDED";

  public async Task<Result<Unit>> MarkWatchChecked(IReadOnlyCollection<Guid> ids, DateTime at)
  {
    try
    {
      if (ids.Count == 0) return new Unit();
      await db.WithdrawalRefunds.Where(r => ids.Contains(r.Id)).ExecuteUpdateAsync(u => u.SetProperty(r => r.LateWatchCheckedAt, at));
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed stamping watch time on {Count} refund fragment(s)", ids.Count);
      return e;
    }
  }

  public async Task<Result<List<FundingPayment>>> ListFundingPayments(
    Guid walletId,
    DateTime since
  )
  {
    try
    {
      logger.LogInformation(
        "Listing funding payments for Wallet '{WalletId}' since {Since}",
        walletId,
        since
      );
      var payments = await db
        .Payments.Where(x =>
          x.WalletId == walletId
          && x.Gateway == Gateway
          && x.Status == CapturedStatus
          && x.CreatedAt >= since
          && x.CapturedAmount > 0
        )
        .OrderBy(x => x.CreatedAt)
        .Select(x => new
        {
          x.Id,
          x.ExternalReference,
          x.CreatedAt,
          x.CapturedAmount,
          x.Method,
          x.CardBrand,
          x.CardLast4,
        })
        .ToArrayAsync();
      return payments
        .Select(x => new FundingPayment
        {
          PaymentId = x.Id,
          PaymentIntentId = x.ExternalReference,
          CreatedAt = x.CreatedAt,
          CapturedAmount = x.CapturedAmount,
          Method = x.Method,
          CardBrand = x.CardBrand,
          CardLast4 = x.CardLast4,
        })
        .ToList();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing funding payments for Wallet '{WalletId}'", walletId);
      throw;
    }
  }

  public async Task<Result<List<WithdrawalRefundFragment>>> ListActiveRefundsByPayment(
    IEnumerable<Guid> paymentIds
  )
  {
    try
    {
      var ids = paymentIds.ToArray();
      var rows = await db
        .WithdrawalRefunds.Where(x =>
          ids.Contains(x.PaymentId) && x.Status != (byte)RefundFragmentStatus.Failed
        )
        .ToArrayAsync();
      return rows.Select(x => x.ToDomain()).ToList();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing active refunds by payment");
      throw;
    }
  }

  public async Task<Result<List<WithdrawalRefundFragment>>> ListByWithdrawal(Guid withdrawalId)
  {
    try
    {
      var rows = await db
        .WithdrawalRefunds.Where(x => x.WithdrawalId == withdrawalId)
        .AsNoTracking()   // a fresh read every time: the locked re-check must see what another connection changed since the first read
        .OrderBy(x => x.RequestId)
        .ToArrayAsync();
      return rows.Select(x => x.ToDomain()).ToList();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing refund fragments for Withdrawal '{Id}'", withdrawalId);
      throw;
    }
  }

  public async Task<Result<WithdrawalRefundFragment?>> GetByRequestId(string requestId)
  {
    try
    {
      // no-tracking: a callback commits through other contexts, and a tracked copy would hand back stale state
      var row = await db
        .WithdrawalRefunds.AsNoTracking()
        .Where(x => x.RequestId == requestId)
        .FirstOrDefaultAsync();
      return row?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed getting refund fragment by request id '{RequestId}'", requestId);
      throw;
    }
  }

  public async Task<Result<List<WithdrawalRefundFragment>>> CreateMany(
    IEnumerable<WithdrawalRefundFragment> fragments
  )
  {
    try
    {
      var rows = fragments.Select(x => x.ToData()).ToList();
      logger.LogInformation(
        "Creating {Count} refund fragments for Withdrawal '{WithdrawalId}'",
        rows.Count,
        rows.FirstOrDefault()?.WithdrawalId
      );
      db.WithdrawalRefunds.AddRange(rows);
      await db.SaveChangesAsync();
      return rows.Select(x => x.ToDomain()).ToList();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed creating refund fragments");
      return e;
    }
  }

  public async Task<Result<List<WithdrawalRefundFragment>>> ListByAirwallexRefundIds(
    IEnumerable<string> refundIds
  )
  {
    try
    {
      var ids = refundIds.Distinct(StringComparer.Ordinal).ToArray();
      if (ids.Length == 0)
        return new List<WithdrawalRefundFragment>();
      var rows = await db
        .WithdrawalRefunds.Where(x =>
          x.AirwallexRefundId != null && ids.Contains(x.AirwallexRefundId)
        )
        .ToArrayAsync();
      return rows.Select(x => x.ToDomain()).ToList();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing refund fragments by gateway refund id");
      return e;
    }
  }

  public async Task<Result<List<PaymentIntentOwner>>> ListPaymentIntentOwners(
    IEnumerable<string> paymentIntentIds
  )
  {
    try
    {
      var ids = paymentIntentIds.Distinct(StringComparer.Ordinal).ToArray();
      if (ids.Length == 0)
        return new List<PaymentIntentOwner>();
      var rows = await db
        .Payments.Where(x => x.Gateway == Gateway && ids.Contains(x.ExternalReference))
        .Select(x => new
        {
          x.Id,
          x.ExternalReference,
          x.WalletId,
          x.Wallet.UserId,
        })
        .ToArrayAsync();
      return rows
        .Select(x => new PaymentIntentOwner
        {
          PaymentId = x.Id,
          PaymentIntentId = x.ExternalReference,
          WalletId = x.WalletId,
          UserId = x.UserId,
        })
        .ToList();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed resolving payment intent owners");
      return e;
    }
  }

  public async Task<Result<List<WithdrawalCandidate>>> ListCandidatesByWallets(
    IEnumerable<Guid> walletIds
  )
  {
    try
    {
      var ids = walletIds.Distinct().ToArray();
      if (ids.Length == 0)
        return new List<WithdrawalCandidate>();
      var rows = await db
        .Withdrawals.Where(x => ids.Contains(x.WalletId))
        .Select(x => new
        {
          x.Id,
          x.WalletId,
          x.Wallet.UserId,
          x.Method,
          x.Status,
          x.Amount,
          x.Fee,
          x.CreatedAt,
          x.CompletedAt,
          // non-Failed only, matching ListActiveRefundsByPayment: a failed
          // fragment released its claim, so it explains none of the amount
          Attached = x
            .Refunds.Where(r => r.Status != (byte)RefundFragmentStatus.Failed)
            .Sum(r => (decimal?)r.Amount),
          Fragments = x
            .Refunds.Where(r => r.Status != (byte)RefundFragmentStatus.Failed)
            .Select(r => new { r.PaymentId, r.Amount })
            .ToList(),
        })
        .ToArrayAsync();
      return rows
        .Select(x => new WithdrawalCandidate
        {
          Id = x.Id,
          WalletId = x.WalletId,
          UserId = x.UserId,
          Method = (WithdrawalMethod)x.Method,
          Status = (WithdrawStatus)x.Status,
          Amount = x.Amount,
          Fee = x.Fee,
          CreatedAt = x.CreatedAt,
          CompletedAt = x.CompletedAt,
          AttachedRefundTotal = x.Attached ?? 0m,
          FragmentsByPayment = x.Fragments.Select(f => (f.PaymentId, f.Amount)).ToList(),
        })
        .ToList();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing withdrawal candidates by wallet");
      return e;
    }
  }

  public async Task<Result<List<WithdrawalRefundFragment>>> ListSettledMissingArn(
    DateTime createdOnOrAfter,
    IEnumerable<Guid> excludeIds,
    int max
  )
  {
    try
    {
      var excluded = excludeIds.ToArray();
      var settled = (byte)RefundFragmentStatus.Settled;
      var rows = await db
        .WithdrawalRefunds.Where(x =>
          x.Status == settled
          && x.AirwallexRefundId != null
          && x.AcquirerReferenceNumber == null
          && x.CreatedAt >= createdOnOrAfter
          && !excluded.Contains(x.Id)
        )
        // oldest first: those are closest to ageing out of the gateway's
        // retention window, so they are the ones worth spending calls on
        .OrderBy(x => x.CreatedAt)
        .Take(max)
        .ToArrayAsync();
      return rows.Select(x => x.ToDomain()).ToList();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing settled refund fragments missing an ARN");
      return e;
    }
  }

  public async Task<Result<int>> CountUnbackfillableArn(DateTime createdBefore)
  {
    try
    {
      var settled = (byte)RefundFragmentStatus.Settled;
      return await db.WithdrawalRefunds.CountAsync(x =>
        x.Status == settled
        && x.AirwallexRefundId != null
        && x.AcquirerReferenceNumber == null
        && x.CreatedAt < createdBefore
      );
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed counting unbackfillable refund fragments");
      return e;
    }
  }

  public async Task<Result<WithdrawalRefundFragment?>> Update(
    Guid id,
    RefundFragmentStatus? status,
    string? airwallexRefundId,
    DateTime? settledAt,
    string? acquirerReferenceNumber
  )
  {
    try
    {
      logger.LogInformation(
        "Updating refund fragment '{Id}' with status {Status}, refund id '{RefundId}'",
        id,
        status,
        airwallexRefundId
      );
      var row = await db.WithdrawalRefunds.Where(x => x.Id == id).FirstOrDefaultAsync();
      if (row == null)
        return (WithdrawalRefundFragment?)null;
      // The query hands back an already-tracked instance unrefreshed, and the
      // save below writes every column: reload first so values committed
      // since it was tracked (e.g. an ARN / gateway status a webhook recorded
      // mid-reconcile) are carried forward rather than written back as stale.
      await db.Entry(row).ReloadAsync();

      if (status != null)
        row.Status = (byte)status;
      if (airwallexRefundId != null)
      {
        row.AirwallexRefundId = airwallexRefundId;
        row.LastError = null;
      }
      if (settledAt != null)
        row.SettledAt = settledAt;
      if (acquirerReferenceNumber != null)
        row.AcquirerReferenceNumber = acquirerReferenceNumber;

      var updated = db.WithdrawalRefunds.Update(row);
      await db.SaveChangesAsync();
      return updated.Entity.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed updating refund fragment '{Id}'", id);
      return e;
    }
  }

  // the column's MaxLength; a gateway body can be far longer
  private const int MaxErrorLength = 1024;

  public async Task<Result<WithdrawalRefundFragment?>> RecordGatewayProgress(
    Guid id,
    string gatewayStatus,
    DateTime checkedAt,
    string? acquirerReferenceNumber
  )
  {
    try
    {
      var status = gatewayStatus.Length > 32 ? gatewayStatus[..32] : gatewayStatus;
      var arn = string.IsNullOrWhiteSpace(acquirerReferenceNumber) ? null : acquirerReferenceNumber;
      var created = (byte)RefundFragmentStatus.Created;
      // One conditional, column-only UPDATE: a whole-row save from a tracked
      // (possibly stale) entity could write Created/null SettledAt back over a
      // settlement or failure committed concurrently by a webhook. Guarding on
      // Status = Created makes a late in-flight answer a no-op once decided.
      await db
        .WithdrawalRefunds.Where(x => x.Id == id && x.Status == created)
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.GatewayStatus, status)
            .SetProperty(x => x.GatewayCheckedAt, checkedAt)
            .SetProperty(x => x.AcquirerReferenceNumber, x => arn ?? x.AcquirerReferenceNumber)
        );
      // ExecuteUpdate bypasses the change tracker: refresh any tracked copy so
      // a later whole-row save in this request cannot write stale values back
      var tracked = db
        .ChangeTracker.Entries<WithdrawalRefundData>()
        .FirstOrDefault(e => e.Entity.Id == id);
      if (tracked != null)
        await tracked.ReloadAsync();
      var row = await db.WithdrawalRefunds.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
      return row?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed recording gateway progress on refund fragment '{Id}'", id);
      return e;
    }
  }

  public async Task<Result<WithdrawalRefundFragment?>> RecordCreateError(Guid id, string error)
  {
    try
    {
      var message = error.Length > MaxErrorLength ? error[..MaxErrorLength] : error;
      var created = (byte)RefundFragmentStatus.Created;
      // One conditional, column-only UPDATE: only a fragment that is still Created and holds no gateway
      // refund id may take a create diagnostic. A callback that already bound an id or decided the refund
      // keeps its id, status, ARN and timestamps; a whole-row save from a stale tracked entity could not.
      await db
        .WithdrawalRefunds.Where(x => x.Id == id && x.Status == created && x.AirwallexRefundId == null)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastError, message));
      var tracked = db.ChangeTracker.Entries<WithdrawalRefundData>().FirstOrDefault(e => e.Entity.Id == id);
      if (tracked != null)
        await tracked.ReloadAsync();
      var row = await db.WithdrawalRefunds.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
      return row?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed recording create error on refund fragment '{Id}'", id);
      return e;
    }
  }
}
