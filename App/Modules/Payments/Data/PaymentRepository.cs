using App.Error.V1;
using App.StartUp.Database;
using App.Utility;
using CSharp_Result;
using Domain;
using Domain.Payment;
using EntityFramework.Exceptions.Common;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Payments.Data;

public class PaymentRepository(MainDbContext db, ILogger<PaymentRepository> logger,
  global::Domain.Audit.IAdminAuditLog? audit = null)
  : IPaymentRepository,
    IPaymentSyncRepository,
    IPaymentMethodBackfillRepository
{
  public async Task<Result<IEnumerable<PaymentPrincipal>>> Search(PaymentSearch search)
  {
    try
    {
      logger.LogInformation("Searching for Payments with '{@Search}'", search.ToJson());

      var query = db.Payments.AsQueryable();
      if (!string.IsNullOrWhiteSpace(search.Reference))
        query = query.Where(x => EF.Functions.ILike(x.ExternalReference, $"%{search.Reference}%"));
      if (search.Id is not null)
        query = query.Where(x => search.Id == x.Id);
      if (search.WalletId is not null)
        query = query.Where(x => x.WalletId == search.WalletId);
      if (search.TransactionId is not null)
        query = query
          .Include(x => x.Transaction)
          .Where(x => x.Transaction != null && x.Transaction.Id == search.TransactionId);

      if (search.Gateway is not null)
        query = query.Where(x => x.Gateway == search.Gateway);

      if (search.MaxAmount is not null)
        query = query.Where(x => x.Amount <= search.MaxAmount);

      if (search.MinAmount is not null)
        query = query.Where(x => x.Amount >= search.MinAmount);

      if (search.CreatedBefore is not null)
        query = query.Where(x => x.CreatedAt <= search.CreatedBefore);

      if (search.CreatedAfter is not null)
        query = query.Where(x => x.CreatedAt >= search.CreatedAfter);

      if (search.LastUpdatedBefore is not null)
        query = query.Where(x => x.LastUpdated <= search.LastUpdatedBefore);

      if (search.LastUpdatedAfter is not null)
        query = query.Where(x => x.LastUpdated >= search.LastUpdatedAfter);

      if (search.Status is not null)
        query = query.Where(x => x.Status == search.Status);

      var result = await query
        .OrderByDescending(x => x.LastUpdated)
        .Skip(search.Skip)
        .Take(search.Limit)
        .ToArrayAsync();

      return result.Select(x => x.ToPrincipal()).ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed search for Payments with '{@Search}'", search.ToJson());
      throw;
    }
  }

  // intents that captured money in the range (inclusive SGT dates), newest
  // first — evidence rows for the analysis page's deposit figures
  public async Task<Result<IEnumerable<CapturedPayment>>> ListCaptured(
    CapturedPaymentsQuery query
  )
  {
    try
    {
      logger.LogInformation("Listing captured Payments with '{@Query}'", query.ToJson());
      var sgt = TimeZoneInfo.FindSystemTimeZoneById("Asia/Singapore");
      var q = db.Payments.Where(x => x.CapturedAmount > 0);
      if (query.After != null)
      {
        var a = query.After.Value.ToZonedDateTime(TimeOnly.MinValue, sgt);
        q = q.Where(x => x.CreatedAt >= a);
      }

      if (query.Before != null)
      {
        // inclusive date -> exclusive next-midnight instant
        var b = query.Before.Value.AddDays(1).ToZonedDateTime(TimeOnly.MinValue, sgt);
        q = q.Where(x => x.CreatedAt < b);
      }

      var result = await q
        .OrderByDescending(x => x.CreatedAt)
        .ThenBy(x => x.Id)
        .Take(query.Limit)
        .Select(x => new CapturedPayment
        {
          PaymentIntentId = x.ExternalReference,
          CapturedAmount = x.CapturedAmount,
          Currency = x.Currency,
          CreatedAt = x.CreatedAt,
          Status = x.Status,
        })
        .ToArrayAsync();
      return result.AsEnumerable().ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing captured Payments with '{@Query}'", query.ToJson());
      return e;
    }
  }

  // Every payment of one wallet with the Amount of its Deposit ledger row
  // (Transactions.PaymentId links it): the input of the payment sync.
  // UNTRACKED, so the plan is a snapshot no earlier tracked state can colour;
  // only a TransactionType.Deposit link counts as "the wallet was credited".
  public async Task<Result<IEnumerable<SyncPaymentRow>>> ListForSync(
    Guid walletId,
    CancellationToken ct = default
  )
  {
    try
    {
      var deposit = (short)global::Domain.Transaction.TransactionType.Deposit;
      var rows = await db
        .Payments.AsNoTracking()
        .Where(x => x.WalletId == walletId)
        .OrderBy(x => x.CreatedAt)
        .ThenBy(x => x.Id)
        .Select(x => new
        {
          Data = x,
          DepositAmount = x.Transaction != null && x.Transaction.TransactionType == deposit
            ? (decimal?)x.Transaction.Amount
            : null,
        })
        .ToArrayAsync(ct);
      return rows
        .Select(x => new SyncPaymentRow
        {
          Payment = x.Data.ToPrincipal(),
          DepositAmount = x.DepositAmount,
        })
        .ToArray()
        .AsEnumerable()
        .ToResult();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed listing Payments of wallet '{WalletId}' for sync", walletId);
      return e;
    }
  }

  public async Task<Result<IReadOnlyList<Guid>>> WalletIdsWithPayments(
    Guid? after,
    int take,
    CancellationToken ct = default
  )
  {
    try
    {
      // raw SQL: uuid ordering must be Postgres's own, for the cursor to be a
      // stable "strictly after" (a client-side Guid comparison orders differently)
      var ids = after is null
        ? await db
          .Database.SqlQuery<Guid>(
            $"SELECT DISTINCT \"WalletId\" AS \"Value\" FROM \"Payments\" ORDER BY 1 LIMIT {take}"
          )
          .ToArrayAsync(ct)
        : await db
          .Database.SqlQuery<Guid>(
            $"SELECT DISTINCT \"WalletId\" AS \"Value\" FROM \"Payments\" WHERE \"WalletId\" > {after.Value} ORDER BY 1 LIMIT {take}"
          )
          .ToArrayAsync(ct);
      return ((IReadOnlyList<Guid>)ids).ToResult();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed listing wallets with Payments");
      return e;
    }
  }

  // "credited" resync candidates: not SUCCEEDED (case-insensitive, as the
  // plan compares) AND a linked TransactionType.Deposit ledger row. Raw SQL
  // for the page of ids, so the uuid order and the "strictly after" cursor
  // are Postgres's own (as in WalletIdsWithPayments); the rows are then read
  // untracked with the same projection as ListForSync. The page keeps every
  // selected id (so paging stays exact); a row that turned SUCCEEDED between
  // the two reads is filtered out by the plan's own not-SUCCEEDED rule, and
  // any write still re-checks everything under the row lock.
  public async Task<Result<CreditedCandidatePage>> CreditedCandidates(
    Guid? after,
    int take,
    CancellationToken ct = default
  )
  {
    try
    {
      var deposit = (short)global::Domain.Transaction.TransactionType.Deposit;
      var ids = after is null
        ? await db
          .Database.SqlQuery<Guid>(
            $"""
            SELECT p."Id" AS "Value" FROM "Payments" p
            WHERE upper(p."Status") <> 'SUCCEEDED'
              AND EXISTS (SELECT 1 FROM "Transactions" t WHERE t."PaymentId" = p."Id" AND t."TransactionType" = {deposit})
            ORDER BY 1 LIMIT {take}
            """
          )
          .ToArrayAsync(ct)
        : await db
          .Database.SqlQuery<Guid>(
            $"""
            SELECT p."Id" AS "Value" FROM "Payments" p
            WHERE upper(p."Status") <> 'SUCCEEDED'
              AND EXISTS (SELECT 1 FROM "Transactions" t WHERE t."PaymentId" = p."Id" AND t."TransactionType" = {deposit})
              AND p."Id" > {after.Value}
            ORDER BY 1 LIMIT {take}
            """
          )
          .ToArrayAsync(ct);
      if (ids.Length == 0)
        return new CreditedCandidatePage { Ids = [], Rows = [] }.ToResult();

      var rows = await db
        .Payments.AsNoTracking()
        .Where(x => ids.Contains(x.Id))
        .Select(x => new
        {
          Data = x,
          DepositAmount = x.Transaction != null && x.Transaction.TransactionType == deposit
            ? (decimal?)x.Transaction.Amount
            : null,
        })
        .ToArrayAsync(ct);
      var byId = rows.ToDictionary(x => x.Data.Id);
      var page = ids.Where(byId.ContainsKey)
        .Select(id => byId[id])
        .Select(x => new CreditedPaymentRow
        {
          WalletId = x.Data.WalletId,
          Row = new SyncPaymentRow { Payment = x.Data.ToPrincipal(), DepositAmount = x.DepositAmount },
        })
        .ToArray();
      return new CreditedCandidatePage { Ids = ids, Rows = page }.ToResult();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed listing credited resync candidates");
      return e;
    }
  }

  public async Task<Result<int>> CountCreditedCandidates(CancellationToken ct = default)
  {
    try
    {
      var deposit = (short)global::Domain.Transaction.TransactionType.Deposit;
      var count = await db
        .Database.SqlQuery<int>(
          $"""
          SELECT COUNT(*)::int AS "Value" FROM "Payments" p
          WHERE upper(p."Status") <> 'SUCCEEDED'
            AND EXISTS (SELECT 1 FROM "Transactions" t WHERE t."PaymentId" = p."Id" AND t."TransactionType" = {deposit})
          """
        )
        .SingleAsync(ct);
      return count;
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed counting credited resync candidates");
      return e;
    }
  }

  // The sync's only write. Its own RepeatableRead transaction (RequiresNew: an
  // ambient caller transaction is never joined, so a skip can never doom it):
  // lock the payment row AND its Deposit ledger row, read both UNTRACKED after
  // the locks, and write only when
  //   - the planned row is a regressed REQUIRES_* row with captured 0 (the
  //     incident shape; nothing else is ever repaired), and it still is, and
  //   - the wallet really was credited at newCaptured (a linked
  //     TransactionType.Deposit ledger row with that Amount).
  // A concurrent writer or ledger delete either committed before our snapshot
  // (the checks see its result) or makes this transaction fail with a
  // serialization error, which is reported as "changed since plan".
  // Any entity this context already tracks is dropped first, so a stale copy
  // (scalars or the JSON status history) can never be written back.
  public async Task<Result<PaymentRestoreResult>> RestoreSucceeded(
    Guid paymentId,
    string expectedStatus,
    decimal expectedCaptured,
    decimal newCaptured,
    CancellationToken ct = default
  )
  {
    try
    {
      if (!PaymentSync.IsRegressed(expectedStatus, expectedCaptured) || newCaptured <= 0m)
        return PaymentRestoreResult.Skip("not a regressed REQUIRES_* row");

      // the write owns its transaction: an ambient one (possibly enlisting this
      // context's connection already) is refused rather than joined or nested
      if (global::System.Transactions.Transaction.Current is not null)
        return new InvalidOperationException(
          "RestoreSucceeded must not run inside an ambient transaction"
        );

      using var scope = new global::System.Transactions.TransactionScope(
        global::System.Transactions.TransactionScopeOption.RequiresNew,
        new global::System.Transactions.TransactionOptions
        {
          IsolationLevel = global::System.Transactions.IsolationLevel.RepeatableRead,
        },
        global::System.Transactions.TransactionScopeAsyncFlowOption.Enabled
      );

      await db.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT 1 FROM \"Payments\" WHERE \"Id\" = {paymentId} FOR UPDATE",
        ct
      );
      // the ledger row too: a concurrent delete of it must not slip past the
      // snapshot (it blocks here, then fails serialization or is seen as gone)
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT 1 FROM \"Transactions\" WHERE \"PaymentId\" = {paymentId} FOR UPDATE",
        ct
      );

      var current = await db
        .Payments.AsNoTracking()
        .Where(x => x.Id == paymentId)
        .FirstOrDefaultAsync(ct);
      var deposit = await db
        .Transactions.AsNoTracking()
        .Where(x => x.PaymentId == paymentId)
        .Select(x => new { x.TransactionType, x.Amount })
        .FirstOrDefaultAsync(ct);
      if (
        current is null
        || !string.Equals(current.Status, expectedStatus, StringComparison.Ordinal)
        || current.CapturedAmount != expectedCaptured
        || !PaymentStatusGuard.ShouldApply(
          current.Status,
          current.CapturedAmount,
          PaymentStatusGuard.Succeeded,
          newCaptured
        )
        || deposit is null
        || deposit.TransactionType != (short)global::Domain.Transaction.TransactionType.Deposit
        || deposit.Amount != newCaptured
      )
      {
        logger.LogInformation(
          "Resync skipped Payment '{Id}': row or Deposit ledger changed since plan",
          paymentId
        );
        scope.Complete(); // nothing was written
        return PaymentRestoreResult.Skip();
      }

      // drop whatever this context tracks for the payment (stale scalars or
      // JSON history), then write onto the row just read under the lock
      db.ChangeTracker.Clear();
      var row = await db.Payments.Where(x => x.Id == paymentId).FirstAsync(ct);
      var now = DateTime.UtcNow;
      row.Status = PaymentStatusGuard.Succeeded;
      row.CapturedAmount = newCaptured;
      row.LastUpdated = now;
      row.Statuses.Statuses.Add(
        new PaymentStatusEntryData { Status = $"{PaymentStatusGuard.Succeeded} (resync)", Updated = now }
      );
      db.Payments.Update(row);
      await db.SaveChangesAsync(ct);
      // the admin repair (payments/resync apply) relabels the payment: audited in this transaction
      var recorded = await global::Domain.Audit.AdminAuditExtensions.RecordOrSkip(audit, new global::Domain.Audit.AdminAuditEntry
      {
        Type = global::Domain.Audit.AdminAuditTypes.PaymentResyncRestore, Outcome = "restored",
        SubjectId = paymentId, SubjectKind = "Payment", WalletId = row.WalletId, Amount = newCaptured,
        Details = new Dictionary<string, string?>
        {
          ["statusBefore"] = expectedStatus, ["capturedBefore"] = global::Domain.Audit.AdminAuditEntry.Money(expectedCaptured),
          ["statusAfter"] = PaymentStatusGuard.Succeeded,
        },
      });
      if (recorded.IsFailure())
        return recorded.FailureOrDefault()!;
      scope.Complete();
      return PaymentRestoreResult.Done();
    }
    catch (Exception e) when (IsSerializationFailure(e))
    {
      logger.LogInformation("Resync skipped Payment '{Id}': concurrent writer (serialization)", paymentId);
      return PaymentRestoreResult.Skip();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed to restore Payment '{Id}'", paymentId);
      return e;
    }
  }

  // Backfill candidates: Method null AND a linked Deposit ledger row. Raw SQL
  // so uuid ordering is Postgres's own and the cursor is a stable "after".
  public async Task<Result<IReadOnlyList<Guid>>> WalletIdsWithMethodCandidates(
    Guid? after,
    int take,
    CancellationToken ct = default
  )
  {
    try
    {
      var deposit = (short)global::Domain.Transaction.TransactionType.Deposit;
      var ids = after is null
        ? await db
          .Database.SqlQuery<Guid>(
            $"SELECT DISTINCT p.\"WalletId\" AS \"Value\" FROM \"Payments\" p JOIN \"Transactions\" t ON t.\"PaymentId\" = p.\"Id\" WHERE p.\"Method\" IS NULL AND t.\"TransactionType\" = {deposit} ORDER BY 1 LIMIT {take}"
          )
          .ToArrayAsync(ct)
        : await db
          .Database.SqlQuery<Guid>(
            $"SELECT DISTINCT p.\"WalletId\" AS \"Value\" FROM \"Payments\" p JOIN \"Transactions\" t ON t.\"PaymentId\" = p.\"Id\" WHERE p.\"Method\" IS NULL AND t.\"TransactionType\" = {deposit} AND p.\"WalletId\" > {after.Value} ORDER BY 1 LIMIT {take}"
          )
          .ToArrayAsync(ct);
      return ((IReadOnlyList<Guid>)ids).ToResult();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed listing wallets with payment-method backfill candidates");
      return e;
    }
  }

  public async Task<Result<IReadOnlyList<MethodBackfillRow>>> ListMethodCandidates(
    Guid walletId,
    CancellationToken ct = default
  )
  {
    try
    {
      var deposit = (short)global::Domain.Transaction.TransactionType.Deposit;
      var rows = await db
        .Payments.AsNoTracking()
        .Where(x =>
          x.WalletId == walletId
          && x.Method == null
          && x.Transaction != null
          && x.Transaction.TransactionType == deposit
        )
        .OrderBy(x => x.CreatedAt)
        .ThenBy(x => x.Id)
        .Select(x => new MethodBackfillRow
        {
          PaymentId = x.Id,
          IntentId = x.ExternalReference,
          HasStrayCardValues =
            x.CardBrand != null || x.CardLast4 != null || x.CardFingerprint != null,
        })
        .ToArrayAsync(ct);
      return ((IReadOnlyList<MethodBackfillRow>)rows).ToResult();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed listing payment-method candidates of wallet '{WalletId}'", walletId);
      return e;
    }
  }

  // One atomic conditional UPDATE: Postgres re-evaluates the WHERE against the
  // committed row after waiting for a concurrent writer, so a webhook that
  // filled Method first makes this a no-op. The row must still be exactly what
  // the plan saw: no method AND no card values (a row with stray card values is
  // skipped, never half-merged), for the planned intent, and its Deposit ledger
  // row is locked (FOR SHARE, in a CTE Postgres never inlines) so a concurrent
  // delete of it cannot slip past. Status, amounts, LastUpdated, wallets and
  // the ledger are never touched.
  public async Task<Result<MethodBackfillWriteResult>> WriteMethodIfNull(
    Guid paymentId,
    string intentId,
    CapturedMethod method,
    CancellationToken ct = default
  )
  {
    try
    {
      if (global::System.Transactions.Transaction.Current is not null)
        return new InvalidOperationException(
          "WriteMethodIfNull must not run inside an ambient transaction"
        );

      var deposit = (short)global::Domain.Transaction.TransactionType.Deposit;
      // its own transaction, locking in the SAME order as RestoreSucceeded and
      // the webhook (payment row, then its ledger row) so overlapping writers
      // queue instead of deadlocking
      // (NO KEY UPDATE: still exclusive against the credit's FOR UPDATE, but it does not block the
      // FOR KEY SHARE a withdrawal claim takes on this payment while it holds the wallet lock, so the
      // wallet lock taken below cannot close a deadlock cycle with it)
      using var scope = new global::System.Transactions.TransactionScope(
        global::System.Transactions.TransactionScopeOption.RequiresNew,
        new global::System.Transactions.TransactionOptions
        {
          IsolationLevel = global::System.Transactions.IsolationLevel.ReadCommitted,
        },
        global::System.Transactions.TransactionScopeAsyncFlowOption.Enabled
      );
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT 1 FROM \"Payments\" WHERE \"Id\" = {paymentId} FOR NO KEY UPDATE",
        ct
      );
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT 1 FROM \"Transactions\" WHERE \"PaymentId\" = {paymentId} AND \"TransactionType\" = {deposit} FOR SHARE",
        ct
      );
      // both rows are locked: re-check every planned predicate and write
      var changed = await db.Database.ExecuteSqlInterpolatedAsync(
        $@"UPDATE ""Payments"" p SET
             ""Method"" = {method.Method},
             ""CardBrand"" = {method.CardBrand},
             ""CardLast4"" = {method.CardLast4},
             ""CardFingerprint"" = {method.CardFingerprint}
           WHERE p.""Id"" = {paymentId}
             AND p.""ExternalReference"" = {intentId}
             AND p.""Method"" IS NULL
             AND p.""CardBrand"" IS NULL
             AND p.""CardLast4"" IS NULL
             AND p.""CardFingerprint"" IS NULL
             AND EXISTS (SELECT 1 FROM ""Transactions"" t WHERE t.""PaymentId"" = p.""Id"" AND t.""TransactionType"" = {deposit})",
        ct
      );
      if (changed == 1)
      {
        // Review #6: the deposit's piece was classified from the method that was missing at credit time
        // (Unknown, not withdrawable). Reclassify it in the SAME transaction, under the wallet row lock taken
        // in the same order as the credit (payment, ledger, then wallet). The no-op UPDATE also moves the
        // wallet tuple, so a money path holding an older RepeatableRead snapshot fails with 40001 and
        // retries instead of acting on the stale class. Active (PiecesVersion >= 1) wallets included.
        var source = (short)global::Domain.Wallet.Lots.PaymentSource.FromMethod(method.Method).Source;
        var unknown = (short)global::Domain.Wallet.Lots.LotSource.Unknown;
        await db.Database.ExecuteSqlInterpolatedAsync(
          $@"UPDATE ""Wallets"" SET ""PiecesVersion"" = ""PiecesVersion""
             WHERE ""Id"" = (SELECT ""WalletId"" FROM ""Payments"" WHERE ""Id"" = {paymentId})",
          ct
        );
        // An Unknown lot past the card window may already sit in a withdrawal (its slices record Source
        // Unknown and must keep matching the stored lot, or every later save of that withdrawal is refused).
        // Such a lot keeps its stored class: every read follows the payment's method anyway
        // (WithdrawalPiecesRepository.EffectiveSource), so the leg is still judged by the new method.
        var relabelled = source == unknown ? 0
          : await db.Database.ExecuteSqlInterpolatedAsync(
            $@"UPDATE ""WalletLots"" l SET ""Source"" = {source}
               WHERE l.""PaymentId"" = {paymentId} AND l.""Source"" = {unknown}
                 AND NOT EXISTS (SELECT 1 FROM ""WithdrawalLegSlices"" s WHERE s.""LotId"" = l.""Id"")",
            ct
          );
        // the admin repair (payments/methods/backfill apply) relabels the deposit's money: audited here
        var walletId = await db.Payments.AsNoTracking().Where(x => x.Id == paymentId).Select(x => x.WalletId).FirstAsync(ct);
        var recorded = await global::Domain.Audit.AdminAuditExtensions.RecordOrSkip(audit, new global::Domain.Audit.AdminAuditEntry
        {
          Type = global::Domain.Audit.AdminAuditTypes.PaymentMethodBackfill, Outcome = "written",
          SubjectId = paymentId, SubjectKind = "Payment", WalletId = walletId,
          Details = new Dictionary<string, string?>
          {
            ["method"] = method.Method, ["lotSource"] = ((global::Domain.Wallet.Lots.LotSource)source).ToString(),
            ["lotsRelabelled"] = relabelled.ToString(),
          },
        });
        if (recorded.IsFailure())
          return recorded.FailureOrDefault()!;
      }
      scope.Complete();
      return changed == 1
        ? MethodBackfillWriteResult.Done()
        : MethodBackfillWriteResult.Skip();
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
      logger.LogError(e, "Failed to backfill the payment method of Payment '{Id}'", paymentId);
      return e;
    }
  }

  private static bool IsSerializationFailure(Exception? e)
  {
    for (; e is not null; e = e.InnerException)
      if (e is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.SerializationFailure })
        return true;
    return false;
  }

  public async Task<Result<Payment?>> GetById(Guid id)
  {
    try
    {
      logger.LogInformation("Retrieving Payment '{Id}'", id);
      var payment = await db
        .Payments.Include(x => x.Wallet)
        .Include(x => x.Transaction)
        .Where(x => x.Id == id)
        .FirstOrDefaultAsync();
      return payment?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed retrieving Payment '{Id}'", id);
      throw;
    }
  }

  public async Task<Result<Payment?>> GetByRef(string id)
  {
    try
    {
      logger.LogInformation("Retrieving Payment via '{Reference}'", id);
      var payment = await db
        .Payments.Include(x => x.Wallet)
        .Include(x => x.Transaction)
        .Where(x => x.ExternalReference == id)
        .FirstOrDefaultAsync();
      return payment?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed retrieving Payment via '{Reference}'", id);
      throw;
    }
  }

  // unpaid intents of a wallet created at or after `since`: any status but the terminal
  // SUCCEEDED / CANCELLED (the same two PaymentStatusGuard treats as final)
  public async Task<Result<int>> CountOutstanding(Guid walletId, DateTime since)
  {
    try
    {
      return await db
        .Payments.AsNoTracking()
        .CountAsync(x =>
          x.WalletId == walletId
          && x.CreatedAt >= since
          && x.Status.ToUpper() != "SUCCEEDED"
          && x.Status.ToUpper() != "CANCELLED"
        );
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed counting outstanding Payments of wallet '{WalletId}'", walletId);
      throw;
    }
  }

  public async Task<Result<PaymentPrincipal>> Create(
    Guid walletId,
    PaymentReference reference,
    PaymentRecord record
  )
  {
    try
    {
      logger.LogInformation(
        "Creating Payment: {@Reference} with record '{@Record}' in Wallet '{WalletId}",
        reference.ToJson(),
        record.ForLog(),
        walletId
      );

      var now = DateTime.UtcNow;
      var data = reference.ToData();
      data.WalletId = walletId;
      data = data.UpdateData(record);
      data.CreatedAt = now;

      var kvp = new PaymentStatusEntryData { Status = "created", Updated = now };

      data.Statuses = new PaymentStatusData { Statuses = [kvp] };

      var r = db.Payments.Add(data);
      await db.SaveChangesAsync();

      return r.Entity.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed creating payment under wallet '{WalletId}' with ref '{@Reference}' and record {@Record} ",
        walletId,
        reference.ToJson(),
        record.ForLog()
      );
      throw;
    }
  }

  public async Task<Result<Payment?>> UpdateById(Guid id, PaymentRecord v2)
  {
    try
    {
      logger.LogInformation("Updating Payment '{Id} (ID)' with: {@Record}", id, v2.ForLog());

      // Lock the row before the guard reads it. Callers run this inside the
      // RepeatableRead transaction manager, so a concurrent writer either
      // finished before our snapshot (the guard sees its result) or makes
      // this transaction fail with a serialization error (the webhook is
      // retried and the guard then sees the committed state). A stale event
      // can never write over a SUCCEEDED committed meanwhile.
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT 1 FROM \"Payments\" WHERE \"Id\" = {id} FOR UPDATE"
      );

      var v1 = await db
        .Payments.Where(x => x.Id == id)
        .Include(x => x.Transaction)
        .Include(x => x.Wallet)
        .FirstOrDefaultAsync();

      if (v1 == null)
        return (Payment?)null;

      // out-of-order / duplicate gateway events must never regress a
      // terminal payment (see PaymentStatusGuard): acknowledge and ignore
      // Decide on the row as committed, read untracked AFTER the lock: an
      // instance already tracked by this DbContext (e.g. loaded earlier in the
      // same scope) would hand back its stale snapshot instead.
      var fresh = await db
        .Payments.AsNoTracking()
        .Where(x => x.Id == id)
        .Select(x => new { x.Status, x.CapturedAmount, x.Method, x.CardBrand, x.CardLast4, x.CardFingerprint })
        .FirstAsync();
      // the method columns count too: the payment-method backfill writes them
      // without moving status or captured, and a stale tracked copy would be
      // written back over it
      if (
        fresh.Status != v1.Status
        || fresh.CapturedAmount != v1.CapturedAmount
        || fresh.Method != v1.Method
        || fresh.CardBrand != v1.CardBrand
        || fresh.CardLast4 != v1.CardLast4
        || fresh.CardFingerprint != v1.CardFingerprint
      )
      {
        // stale tracked instance: refresh it (and its Deposit ledger link,
        // which CompleteById's exactly-once credit check relies on)
        await db.Entry(v1).ReloadAsync();
        await db.Entry(v1).Reference(x => x.Transaction).LoadAsync();
      }
      if (!PaymentStatusGuard.ShouldApply(fresh.Status, fresh.CapturedAmount, v2.Status, v2.CapturedAmount))
      {
        if (PaymentStatusGuard.IsCapturedRestatement(fresh.Status, fresh.CapturedAmount, v2.Status, v2.CapturedAmount))
          logger.LogWarning(
            "Payment '{Id}' was credited at captured {Captured} but the gateway now reports {IncomingCaptured}; ignored, needs manual review",
            v1.Id,
            fresh.CapturedAmount,
            v2.CapturedAmount
          );
        logger.LogInformation(
          "Ignoring stale event for Payment '{Id}': stored {Status} (captured {Captured}), incoming {Incoming} (captured {IncomingCaptured})",
          v1.Id,
          fresh.Status,
          fresh.CapturedAmount,
          v2.Status,
          v2.CapturedAmount
        );
        return v1.ToDomain();
      }

      if (PaymentMapper.MethodConflicts(v1, v2))
        logger.LogWarning(
          "Payment '{Id}' already has method '{Method}'; the incoming '{IncomingMethod}' is ignored (the lot source must not change)",
          v1.Id,
          v1.Method,
          v2.Method
        );
      v1 = v1.UpdateData(v2);
      v1.Statuses.Statuses.Add(
        new PaymentStatusEntryData { Status = v2.Status, Updated = v2.LastUpdated }
      );

      var updated = db.Payments.Update(v1);
      await db.SaveChangesAsync();
      return updated.Entity.ToDomain();
    }
    catch (UniqueConstraintException e)
    {
      logger.LogError(
        e,
        "Failed to update Payment '{Id} (ID)' with: {@Record} due to conflict with existing record",
        id,
        v2.ForLog()
      );
      return new EntityConflict(
        $"Failed to update Payment '{id} (ID)' due to conflicting with existing record",
        typeof(Payment)
      ).ToException();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed to update Payment '{Id} (ID)' under with: '{@Record}'",
        id,
        v2.ForLog()
      );
      throw;
    }
  }

  public async Task<Result<Payment?>> UpdateByRef(string reference, PaymentRecord v2)
  {
    try
    {
      logger.LogInformation(
        "Updating Payment '{Reference} (Reference)' with: {@Record}",
        reference,
        v2.ForLog()
      );

      await db.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT 1 FROM \"Payments\" WHERE \"ExternalReference\" = {reference} FOR UPDATE"
      );

      var v1 = await db
        .Payments.Where(x => x.ExternalReference == reference)
        .Include(x => x.Transaction)
        .Include(x => x.Wallet)
        .FirstOrDefaultAsync();

      if (v1 == null)
        return (Payment?)null;

      // out-of-order / duplicate gateway events must never regress a
      // terminal payment (see PaymentStatusGuard): acknowledge and ignore
      // Decide on the row as committed, read untracked AFTER the lock: an
      // instance already tracked by this DbContext (e.g. loaded earlier in the
      // same scope) would hand back its stale snapshot instead.
      var fresh = await db
        .Payments.AsNoTracking()
        .Where(x => x.ExternalReference == reference)
        .Select(x => new { x.Status, x.CapturedAmount, x.Method, x.CardBrand, x.CardLast4, x.CardFingerprint })
        .FirstAsync();
      // the method columns count too: the payment-method backfill writes them
      // without moving status or captured, and a stale tracked copy would be
      // written back over it
      if (
        fresh.Status != v1.Status
        || fresh.CapturedAmount != v1.CapturedAmount
        || fresh.Method != v1.Method
        || fresh.CardBrand != v1.CardBrand
        || fresh.CardLast4 != v1.CardLast4
        || fresh.CardFingerprint != v1.CardFingerprint
      )
      {
        // stale tracked instance: refresh it (and its Deposit ledger link,
        // which CompleteById's exactly-once credit check relies on)
        await db.Entry(v1).ReloadAsync();
        await db.Entry(v1).Reference(x => x.Transaction).LoadAsync();
      }
      if (!PaymentStatusGuard.ShouldApply(fresh.Status, fresh.CapturedAmount, v2.Status, v2.CapturedAmount))
      {
        if (PaymentStatusGuard.IsCapturedRestatement(fresh.Status, fresh.CapturedAmount, v2.Status, v2.CapturedAmount))
          logger.LogWarning(
            "Payment '{Id}' was credited at captured {Captured} but the gateway now reports {IncomingCaptured}; ignored, needs manual review",
            v1.Id,
            fresh.CapturedAmount,
            v2.CapturedAmount
          );
        logger.LogInformation(
          "Ignoring stale event for Payment '{Id}': stored {Status} (captured {Captured}), incoming {Incoming} (captured {IncomingCaptured})",
          v1.Id,
          fresh.Status,
          fresh.CapturedAmount,
          v2.Status,
          v2.CapturedAmount
        );
        return v1.ToDomain();
      }

      if (PaymentMapper.MethodConflicts(v1, v2))
        logger.LogWarning(
          "Payment '{Id}' already has method '{Method}'; the incoming '{IncomingMethod}' is ignored (the lot source must not change)",
          v1.Id,
          v1.Method,
          v2.Method
        );
      v1 = v1.UpdateData(v2);
      v1.Statuses.Statuses.Add(
        new PaymentStatusEntryData { Status = v2.Status, Updated = v2.LastUpdated }
      );

      var updated = db.Payments.Update(v1);
      await db.SaveChangesAsync();
      return updated.Entity.ToDomain();
    }
    catch (UniqueConstraintException e)
    {
      logger.LogError(
        e,
        "Failed to update Payment '{Reference} (Reference)' with: {@Record} due to conflict with existing record",
        reference,
        v2.ForLog()
      );
      return new EntityConflict(
        $"Failed to update Payment '{reference} (Reference)' due to conflicting with existing record",
        typeof(Payment)
      ).ToException();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed to update Payment '{Reference} (Reference)' under with: '{@Record}'",
        reference,
        v2.ForLog()
      );
      throw;
    }
  }

  // INSERT .. ON CONFLICT DO NOTHING: the claim is atomic and the marker is
  // never updated or deleted. Joins the caller's (RepeatableRead) transaction,
  // so the marker and the deposit commit or roll back together.
  public async Task<Result<bool>> TryMarkCredited(Guid paymentId, Guid walletId, decimal amount)
  {
    try
    {
      var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
        $"INSERT INTO \"PaymentCredits\" (\"PaymentId\", \"WalletId\", \"Amount\", \"CreatedAt\") VALUES ({paymentId}, {walletId}, {amount}, {DateTime.UtcNow}) ON CONFLICT (\"PaymentId\") DO NOTHING"
      );
      return inserted == 1;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to claim the credit marker of Payment '{Id}'", paymentId);
      throw;
    }
  }

  public Task<Result<Unit?>> DeleteById(Guid id)
  {
    logger.LogInformation("Deleting Payment '{Id} (ID)'", id);
    return DeleteWithoutMoney(x => x.Id == id, id.ToString());
  }

  public Task<Result<Unit?>> DeleteByRef(string reference)
  {
    logger.LogInformation("Deleting Payment '{Reference} (Reference)'", reference);
    return DeleteWithoutMoney(x => x.ExternalReference == reference, reference);
  }

  // One atomic DELETE whose WHERE carries every money-evidence guard, so a
  // credit that commits between a check and the delete can never be erased:
  // the row's own status / captured amount are re-evaluated by Postgres after
  // any row-lock wait. Nothing that ever held money is deletable.
  private async Task<Result<Unit?>> DeleteWithoutMoney(
    global::System.Linq.Expressions.Expression<Func<PaymentData, bool>> match,
    string what
  )
  {
    try
    {
      var deleted = await db
        .Payments.Where(match)
        .Where(x =>
          x.Status != PaymentStatusGuard.Succeeded
          && x.CapturedAmount == 0
          && !db.Transactions.Any(t => t.PaymentId == x.Id)
          && !db.PaymentCredits.Any(c => c.PaymentId == x.Id)
          && !db.WalletLots.Any(l => l.PaymentId == x.Id)
          && !db.WithdrawalRefunds.Any(f => f.PaymentId == x.Id)
        )
        .ExecuteDeleteAsync();
      if (deleted > 0)
        return new Unit();
      if (!await db.Payments.AnyAsync(match))
        return (Unit?)null;
      return new Domain.Exceptions.FinancialEvidenceProtectedException(
        "Payment",
        "This payment holds (or may hold) money evidence — it is captured, credited, or referenced by the ledger, lots or card refunds — and cannot be deleted."
      );
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to delete Payment '{What}'", what);
      throw;
    }
  }
}
