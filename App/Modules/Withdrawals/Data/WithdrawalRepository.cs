using App.Error.V1;
using App.StartUp.Database;
using App.Utility;
using CSharp_Result;
using Domain;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Withdrawal;
using EntityFramework.Exceptions.Common;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

public class WithdrawalRepository(MainDbContext db, ILogger<WithdrawalRepository> logger)
  : IWithdrawalRepository, IWithdrawalExportRepository
{
  public async Task<Result<IEnumerable<WithdrawalPrincipal>>> Search(WithdrawalSearch search)
  {
    try
    {
      logger.LogInformation("Searching for Withdrawal '{Id}', Status {Status}, Limit {Limit}, Skip {Skip}", search.Id, search.Status, search.Limit, search.Skip);
      var query = db.Withdrawals.AsNoTracking()
        .Include(x => x.Legs).ThenInclude(x => x.Slices)
        .Include(x => x.Legs).ThenInclude(x => x.Refund).AsQueryable();
      if (!string.IsNullOrWhiteSpace(search.UserId))
        query = query.Include(x => x.Wallet);
      query = Filter(query, search);

      var result = await query
        .OrderByDescending(x => x.CreatedAt)
        .Skip(search.Skip)
        .Take(search.Limit)
        .ToArrayAsync();

      return result.Select(x => x.ToPrincipal()).ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed search for Withdrawal '{Id}', Status {Status}, Limit {Limit}, Skip {Skip}", search.Id, search.Status, search.Limit, search.Skip);
      throw;
    }
  }

  public async Task<Result<IReadOnlyList<Withdrawal>>> SearchExport(
    WithdrawalSearch search,
    int limit,
    WithdrawalExportCursor? cursor = null,
    CancellationToken cancellationToken = default
  )
  {
    try
    {
      logger.LogInformation("Exporting Withdrawals '{Id}', Status {Status}, Limit {Limit}", search.Id, search.Status, limit);
      var query = Filter(db.Withdrawals.AsNoTracking(), search);
      if (cursor is not null)
        query = query.Where(x =>
          x.CreatedAt > cursor.CreatedAt
          || (x.CreatedAt == cursor.CreatedAt && x.Id.CompareTo(cursor.Id) > 0)
        );

      var result = await query
        .Include(x => x.Wallet)
        .ThenInclude(x => x.User)
        .Include(x => x.Completer)
        .Include(x => x.Refunds)
        .Include(x => x.Legs).ThenInclude(x => x.Slices)
        .Include(x => x.Legs).ThenInclude(x => x.Refund)
        // One statement keeps each page and its refund evidence on the same snapshot.
        .OrderBy(x => x.CreatedAt)
        .ThenBy(x => x.Id)
        .Take(limit)
        .ToArrayAsync(cancellationToken);

      return result.Select(x => x.ToDomain()).ToArray();
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed exporting Withdrawals '{Id}', Status {Status}, Limit {Limit}", search.Id, search.Status, limit);
      return e;
    }
  }

  internal static IQueryable<WithdrawalData> Filter(
    IQueryable<WithdrawalData> query,
    WithdrawalSearch search
  )
  {
    var tz = TimeZoneInfo.FindSystemTimeZoneById("Asia/Singapore");
    if (!string.IsNullOrWhiteSpace(search.UserId))
      query = query.Where(x => search.UserId == x.Wallet.UserId);
    if (search.CompleterId is not null)
      query = query.Where(x => x.CompleterId == search.CompleterId);
    if (search.Id is not null)
      query = query.Where(x => search.Id == x.Id);

    if (search.Min is not null)
      query = query.Where(x => x.Amount >= search.Min);
    if (search.Max is not null)
      query = query.Where(x => x.Amount <= search.Max);

    if (search.Status is not null)
      query = query.Where(x => x.Status == (byte)search.Status);

    if (search.Statuses is not null)
    {
      var codes = search.Statuses.Select(s => (int)s).Distinct().ToArray();
      query = query.Where(x => codes.Contains((int)x.Status));
    }

    if (search.Before != null)
    {
      var dt = search.Before?.ToZonedDateTime(TimeOnly.MaxValue, tz);
      query = query.Where(x => x.CreatedAt <= dt);
    }

    if (search.After != null)
    {
      var dt = search.After?.ToZonedDateTime(TimeOnly.MinValue, tz);
      query = query.Where(x => x.CreatedAt >= dt);
    }

    return query;
  }

  public async Task<Result<Withdrawal?>> Get(Guid id, string? userId)
  {
    try
    {
      logger.LogInformation("Get for withdrawal with {id} by optional user {userId}", id, userId);
      var wallet = await db
        .Withdrawals.AsNoTracking().Include(x => x.Wallet)
        .ThenInclude(x => x.User)
        .Include(x => x.Completer)
        .Include(x => x.Refunds)
        // the slice's lot (same statement, one join): the original top-up amount
        .Include(x => x.Legs).ThenInclude(x => x.Slices).ThenInclude(x => x.Lot)
        .Include(x => x.Legs).ThenInclude(x => x.Refund)
        .Where(x => x.Id == id && (userId == null || userId == x.Wallet.UserId))
        .FirstOrDefaultAsync();
      return wallet?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed Get for Withdrawal with {id} by optional user {userId}",
        id,
        userId
      );
      throw;
    }
  }

  public async Task<Result<WithdrawalPrincipal>> Create(Guid walletId, WithdrawalRecord record, Guid? id = null)
  {
    try
    {
      logger.LogInformation(
        "Creating Withdrawal '{Id}' ({Method}, {Amount}) from Wallet '{WalletId}'",
        id,
        record.Method,
        record.Amount,
        walletId
      );
      var data = new WithdrawalData
      {
        Id = id ?? Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,

        // record
        Status = (byte)WithdrawStatus.Pending,
        CompletedAt = null,
        Note = null,
        Receipt = null,
        WalletId = walletId,
      };

      data = data.Update(record);

      var r = db.Withdrawals.Add(data);
      await db.SaveChangesAsync();

      return r.Entity.ToPrincipal();
    }
    catch (UniqueConstraintException e)
    {
      logger.LogError(
        e,
        "Failed to create Withdrawal '{Id}' ({Method}, {Amount}) under Wallet '{WalletId}' due to conflict with existing record",
        id,
        record.Method,
        record.Amount,
        walletId
      );
      return new EntityConflict(
        $"Failed to create Withdrawal under Wallet '{walletId}' due to conflicting with existing record",
        typeof(WalletPrincipal)
      ).ToException();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed creating Withdrawal '{Id}' ({Method}, {Amount}) under Wallet '{WalletId}'",
        id,
        record.Method,
        record.Amount,
        walletId
      );
      throw;
    }
  }

  public async Task<Result<WithdrawalPrincipal?>> Update(
    string? userId,
    Guid id,
    WithdrawalRecord? record,
    WithdrawalStatus? status,
    WithdrawalComplete? complete,
    WithdrawalPayout? payout = null
  )
  {
    try
    {
      logger.LogInformation(
        "Updating Withdrawal '{Id}' under User '{UserId}' with Status {@Status} (record: {HasRecord}, completer: '{CompleterId}'), "
          + "payout {GatewayStatus} transfer '{ConfirmationNumber}', attempt {Attempt}, reconcile attempts {ReconcileAttempts}",
        id,
        userId ?? "null",
        status?.ToJson() ?? "null",
        record is not null,
        complete?.CompleterId,
        payout?.GatewayStatus,
        payout?.ConfirmationNumber,
        payout?.Attempt,
        payout?.ReconcileAttempts
      );
      var v1 = await db
        .Withdrawals.Include(x => x.Wallet)
        .Where(x => x.Id == id && (userId == null || x.Wallet.UserId == userId))
        .FirstOrDefaultAsync();

      if (v1 == null)
        return (WithdrawalPrincipal?)null;

      // Refresh tracked state across gateway I/O and transaction boundaries.
      await db.Entry(v1).ReloadAsync();
      if (record is not null)
        v1 = v1.Update(record);
      if (status is not null)
        v1 = v1.Update(status);
      if (complete is not null)
        v1 = v1.Update(complete);
      if (payout is not null)
        v1 = v1.Update(payout);

      var updated = db.Withdrawals.Update(v1);
      await db.SaveChangesAsync();
      return updated.Entity.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed updating Withdrawal '{Id}' from User '{UserId}' with Status {@Status}",
        id,
        userId,
        status?.ToJson() ?? "null"
      );
      return e;
    }
  }

  public async Task<Result<int>> MarkCardRefundEmailDue(Guid id)
  {
    try
    {
      var now = DateTime.UtcNow;
      var changed = await db
        .Withdrawals.Where(x =>
          x.Id == id
          && x.Status == (byte)WithdrawStatus.Completed
          && x.Method == (byte)WithdrawalMethod.CardRefund
          && x.Flow == (byte)WithdrawalFlow.Legacy
          && x.CardRefundEmailDueAt == null
          && x.PayoutEmailClaimedAt == null)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.CardRefundEmailDueAt, now));
      var tracked = db.ChangeTracker.Entries<WithdrawalData>().FirstOrDefault(e => e.Entity.Id == id);
      if (tracked != null)
        await tracked.ReloadAsync();
      return changed;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed marking the card refund completion email due for Withdrawal '{Id}'", id);
      return e;
    }
  }

  public async Task<Result<int>> TouchGatewayCheckedAt(Guid id, int attempt)
  {
    try
    {
      var processing = (byte)WithdrawStatus.Processing;
      var now = DateTime.UtcNow;
      var changed = await db
        .Withdrawals.Where(x => x.Id == id && x.Status == processing && x.PayoutAttempt == attempt)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.GatewayCheckedAt, now));
      var tracked = db.ChangeTracker.Entries<WithdrawalData>().FirstOrDefault(e => e.Entity.Id == id);
      if (tracked != null)
        await tracked.ReloadAsync();
      return changed;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed stamping the last gateway check of Withdrawal '{Id}'", id);
      return e;
    }
  }

  public async Task<Result<int>> ClearReconcileAttempts(Guid id, int attempt)
  {
    try
    {
      var processing = (byte)WithdrawStatus.Processing;
      var changed = await db
        .Withdrawals.Where(x =>
          x.Id == id
          && x.Status == processing
          && x.PayoutAttempt == attempt
          && x.ReconcileAttempts > 0
        )
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReconcileAttempts, 0));
      // ExecuteUpdate bypasses the change tracker: refresh any tracked copy so
      // a later whole-row save in this request cannot write stale values back
      var tracked = db.ChangeTracker.Entries<WithdrawalData>().FirstOrDefault(e => e.Entity.Id == id);
      if (tracked != null)
        await tracked.ReloadAsync();
      return changed;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed clearing reconcile attempts on Withdrawal '{Id}'", id);
      return e;
    }
  }

  // Withdrawal whose payout carries this gateway transfer id (null = none).
  // Webhook "poke" lookup only; the table is small so no index is needed.
  public async Task<Result<Guid?>> FindIdByTransferId(string transferId)
  {
    try
    {
      return await db
        .Withdrawals.AsNoTracking()
        .Where(x =>
          (x.ConfirmationNumber == transferId
          && x.Method == (byte)WithdrawalMethod.PayNow
          && x.Fee != null)
          || x.Flow == (byte)WithdrawalFlow.Pieces && x.Legs.Any(l => l.Rail == (byte)WithdrawalLegRail.PayNow && l.ConfirmationNumber == transferId)
        )
        .OrderBy(x => x.CreatedAt)
        .Select(x => (Guid?)x.Id)
        .FirstOrDefaultAsync();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed looking up Withdrawal by transfer id");
      return e;
    }
  }

  // Open automated payouts, capped at `limit`: PayNow payouts (Processing with
  // payout bookkeeping) and legacy card-refund withdrawals still Processing
  // with payout bookkeeping — their refunds were never swept, so ones whose
  // create response was lost sat unresolved. Each list is least-recently-
  // checked first (every card re-check stamps the withdrawal's
  // GatewayCheckedAt), oldest first within ties. Card refunds take at most
  // half of the cap and the two lists are interleaved, so neither rail can
  // starve the other in a capped, time-boxed sweep.
  public async Task<Result<IReadOnlyList<Guid>>> OpenPayoutIds(int limit)
  {
    try
    {
      var cards = await this.OpenLegacyCardRefundIds(limit / 2);
      var payNow = await this.OpenPayNowIds(limit - cards.Count);
      var merged = new List<Guid>(payNow.Count + cards.Count);
      for (var i = 0; i < Math.Max(payNow.Count, cards.Count); i++)
      {
        if (i < payNow.Count) merged.Add(payNow[i]);
        if (i < cards.Count) merged.Add(cards[i]);
      }
      return merged;
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed listing open payouts");
      return e;
    }
  }

  private async Task<List<Guid>> OpenLegacyCardRefundIds(int limit)
  {
    if (limit <= 0) return [];
    var processing = (byte)WithdrawStatus.Processing;
    var card = (byte)WithdrawalMethod.CardRefund;
    var legacy = (byte)WithdrawalFlow.Legacy;
    return await db
      .Withdrawals.AsNoTracking()
      .Where(x => x.Flow == legacy && x.Status == processing && x.Method == card && x.Fee != null)
      .OrderBy(x => x.GatewayCheckedAt != null)
      .ThenBy(x => x.GatewayCheckedAt)
      .ThenBy(x => x.CreatedAt)
      .ThenBy(x => x.Id)
      .Take(limit)
      .Select(x => x.Id)
      .ToListAsync();
  }

  private async Task<List<Guid>> OpenPayNowIds(int limit)
  {
    if (limit <= 0) return [];
    var processing = (byte)WithdrawStatus.Processing;
    var payNow = (byte)WithdrawalMethod.PayNow;
    var pieces = (byte)WithdrawalFlow.Pieces;
    var legProcessing = (byte)WithdrawalLegStatus.Processing;
    var payNowRail = (byte)WithdrawalLegRail.PayNow;
    var ids = await db
      .Withdrawals.AsNoTracking()
      .Where(x => x.Status == processing && x.Method == payNow && x.Fee != null
        || x.Flow == pieces && (x.Status == processing || x.Status == (byte)WithdrawStatus.RequireManualIntervention)
          && x.Legs.Any(l => l.Rail == payNowRail && l.Status == legProcessing && l.Attempt > 0))
      .Select(x => new { x.Id, x.CreatedAt, Checked = x.Flow == pieces
        ? x.Legs.Where(l => l.Rail == payNowRail && l.Status == legProcessing).Min(l => l.GatewayCheckedAt)
        : x.GatewayCheckedAt })
      // never-checked first, then least recently checked (each re-check
      // stamps GatewayCheckedAt), oldest first within ties: a few stuck
      // old payouts can never starve the rest of a capped, time-boxed sweep
      .OrderBy(x => x.Checked != null)
      .ThenBy(x => x.Checked)
      .ThenBy(x => x.CreatedAt)
      .ThenBy(x => x.Id)
      .Take(limit)
      .Select(x => x.Id)
      .ToListAsync();
    return ids;
  }

  public async Task<Result<LegacyFunding>> LegacyFunding(Guid walletId, Guid? withdrawalId)
  {
    var read = await this.LegacyFundingWithUnknown(walletId, withdrawalId, TimeSpan.Zero, DateTime.UtcNow);
    return read.IsFailure() ? read.FailureOrDefault() : read.SuccessOrDefault().Funding;
  }

  // The legacy funding plus, from the SAME ledger replay, the usable money still held in lots whose payment method is
  // unknown and that are younger than `cardRailWindow` (null when the replay cannot be trusted; always null for a zero window)
  public async Task<Result<(LegacyFunding Funding, decimal? YoungUnknownHeld)>> LegacyFundingWithUnknown(
    Guid walletId, Guid? withdrawalId, TimeSpan cardRailWindow, DateTime now)
  {
    try
    {
      var promotional = (short)TransactionType.Promotional;
      var wallet = await db.Wallets.AsNoTracking().Where(w => w.Id == walletId)
        .Select(w => new { w.Usable, w.BookingReserve, w.WithdrawReserve }).SingleOrDefaultAsync();
      if (wallet == null) return new EntityNotFound("Wallet not found", typeof(WalletPrincipal), walletId.ToString()).ToException();
      var promo = await db.Transactions.AsNoTracking()
        .Where(t => t.WalletId == walletId && t.TransactionType == promotional && t.To == Accounts.Usable.DisplayName)
        .SumAsync(t => (decimal?)t.Amount) ?? 0m;
      decimal? reservedFromPromo = null;
      if (withdrawalId is { } id)
      {
        // the lots this withdrawal's request moved into the withdrawal reserve
        var request = (short)TransactionType.WithdrawRequest;
        var reserve = (short)Domain.Wallet.Lots.LotContainer.WithdrawReserve;
        var slices = await db.LotMovements.AsNoTracking()
          .Where(m => m.Transaction.WithdrawalId == id && m.Transaction.TransactionType == request && m.ToContainer == reserve)
          .Select(m => new { m.Amount, m.Lot.Source }).ToListAsync();
        if (slices.Count > 0)
          reservedFromPromo = slices.Where(s => s.Source == (short)Domain.Wallet.Lots.LotSource.Promo).Sum(s => s.Amount);
      }
      // Promotional credit still counted against withdrawals. Persisted lots and
      // movements are never trusted for this (their history cannot prove its own
      // completeness); only a replay of the wallet's LEDGER — the source of
      // truth — with the same pure LedgerReplay the pieces cutover uses, and
      // only when it reports NO issue at all (no unmatched reversal, no
      // ambiguity, no metadata problem), holds no Unknown-origin piece (a
      // reversal whose promo lineage was lost) and equals the wallet's balances
      // exactly. Promo only stops counting when a booking, fee or outflow
      // consumed it: promo pieces still in any container count, AND promo the
      // replay shows leaving through a withdrawal (oldest-first attribution of
      // a historical payout) keeps counting, so it can never be withdrawn a
      // second time as the cash it displaced. Otherwise the lifetime total
      // above stands (the conservative fallback).
      var balance = new WalletRecord { Usable = wallet.Usable, BookingReserve = wallet.BookingReserve, WithdrawReserve = wallet.WithdrawReserve };
      var fromPieces = false;
      decimal? youngUnknownHeld = null;
      var loaded = await App.Modules.Wallets.Data.Lots.WalletPiecesReplay.Load(db, walletId);
      // D1's two informational reasons (a legacy close row linked by its booking's outcome, or matched
      // among interchangeable bookings holding the same kinds of pieces) do not weaken the lineage
      var trusted = loaded.Replay.Succeeded && loaded.MetadataIssues.Count == 0
          && loaded.Replay.Issues.All(i => i.Reason is Domain.Wallet.Lots.LedgerReplay.OutcomeReason or Domain.Wallet.Lots.LedgerReplay.InterchangeableReason)
          && Domain.Wallet.Lots.LotEngine.Matches(loaded.Replay.State, balance);
      // unknown-method money still held in usable and younger than the card rail (it may be card money)
      // Counted the way promo is counted below: pieces still in usable or in a reserve, PLUS what the replay shows
      // leaving them through a withdrawal (oldest-first attribution). A classic withdrawal takes the OLDEST pieces
      // first, so a PayNow payout of real PayNow money is booked against an older unknown piece; counting only the
      // usable part would let that piece look gone and open the room again, one split request at a time.
      if (trusted && cardRailWindow > TimeSpan.Zero)
      {
        var youngUnknown = loaded.Replay.State.Lots
          .Where(l => l.Source == Domain.Wallet.Lots.LotSource.Unknown && !Domain.Withdrawal.Pieces.WithdrawalQuoter.UnknownSourceIsPayNow(l.CreatedAt, cardRailWindow, now))
          .ToList();
        var youngIds = youngUnknown.Select(l => l.Id).ToHashSet();
        var youngPaidOut = loaded.Replay.Movements
          .Where(m => youngIds.Contains(m.LotId) && m.From == Domain.Wallet.Lots.LotContainer.WithdrawReserve && m.To == null)
          .Sum(m => m.Amount);
        youngUnknownHeld = youngUnknown.Sum(l => l.Usable + l.WithdrawReserve) + youngPaidOut;
      }
      if (trusted && loaded.Replay.State.Lots.All(l => l.Source != Domain.Wallet.Lots.LotSource.Unknown))
      {
        var promoLots = loaded.Replay.State.Lots.Where(l => l.Source == Domain.Wallet.Lots.LotSource.Promo).ToList();
        var promoIds = promoLots.Select(l => l.Id).ToHashSet();
        var paidOut = loaded.Replay.Movements
          .Where(m => promoIds.Contains(m.LotId) && m.From == Domain.Wallet.Lots.LotContainer.WithdrawReserve && m.To == null)
          .Sum(m => m.Amount);
        promo = promoLots.Sum(l => l.Usable + l.BookingReserve + l.WithdrawReserve) + paidOut;
        fromPieces = true;
      }
      return (new LegacyFunding(promo, wallet.Usable, wallet.WithdrawReserve, reservedFromPromo, fromPieces), youngUnknownHeld);
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed reading the legacy funding of wallet {WalletId}", walletId);
      return e;
    }
  }

  public async Task<Result<Unit?>> Delete(Guid id)
  {
    try
    {
      logger.LogInformation("Deleting Withdrawal '{Id}'", id);
      var a = await db.Withdrawals.Where(x => x.Id == id).FirstOrDefaultAsync();
      if (a == null)
        return (Unit?)null;

      db.Withdrawals.Remove(a);
      await db.SaveChangesAsync();

      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to delete Withdrawal '{Id}'", id);
      return e;
    }
  }
}
