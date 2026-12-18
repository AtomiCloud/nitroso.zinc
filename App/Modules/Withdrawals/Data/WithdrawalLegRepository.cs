using App.Modules.Wallets.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Wallet;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

// This repository participates in the service's money transaction; it never
// starts a separate transaction or performs gateway I/O.
public class WithdrawalLegRepository(MainDbContext db, ILogger<WithdrawalLegRepository> logger)
  : IWithdrawalLegRepository
{
  private void RequireTransaction()
  {
    if (db.Database.CurrentTransaction == null && global::System.Transactions.Transaction.Current == null)
      throw new InvalidOperationException("Withdrawal leg persistence requires an enclosing money transaction.");
  }

  public async Task<Result<WalletPrincipal?>> LockWallet(string userId)
  {
    try
    {
      RequireTransaction();
      var row = await db.Wallets.FromSqlInterpolated(
        $"SELECT * FROM \"Wallets\" WHERE \"UserId\" = {userId} FOR UPDATE")
        .AsNoTracking().SingleOrDefaultAsync();
      return row?.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed locking withdrawal wallet for user {UserId}", userId);
      return e;
    }
  }

  public async Task<Result<Withdrawal?>> Lock(Guid id, string? userId = null)
  {
    try
    {
      RequireTransaction();
      // Authorization happens before any lock, and wallet always precedes
      // withdrawal so create, settlement and cancellation share one order.
      var walletId = await db.Withdrawals.AsNoTracking()
        .Where(x => x.Id == id && (userId == null || x.Wallet.UserId == userId))
        .Select(x => (Guid?)x.WalletId).SingleOrDefaultAsync();
      if (walletId == null) return (Withdrawal?)null;
      var wallet = await db.Wallets.FromSqlInterpolated(
        $"SELECT * FROM \"Wallets\" WHERE \"Id\" = {walletId.Value} FOR UPDATE")
        .AsNoTracking().SingleOrDefaultAsync();
      if (wallet == null || (userId != null && wallet.UserId != userId)) return (Withdrawal?)null;
      var row = await db.Withdrawals.FromSqlInterpolated(
        $"SELECT * FROM \"Withdrawals\" WHERE \"Id\" = {id} AND \"WalletId\" = {walletId.Value} FOR UPDATE")
        .AsNoTracking().SingleOrDefaultAsync();
      if (row == null) return (Withdrawal?)null;
      return (await Aggregate().SingleAsync(x => x.Id == id)).ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed locking withdrawal {WithdrawalId}", id);
      return e;
    }
  }

  private IQueryable<WithdrawalData> Aggregate() => db.Withdrawals.AsNoTracking()
    .Include(x => x.Wallet).ThenInclude(x => x.User)
    .Include(x => x.Completer).Include(x => x.Refunds)
    .Include(x => x.Legs).ThenInclude(x => x.Slices)
    .Include(x => x.Legs).ThenInclude(x => x.Refund);

  public async Task<Result<WithdrawalPrincipal>> Create(Guid walletId, WithdrawalPrincipal principal)
  {
    try
    {
      RequireTransaction();
      Validate(principal);
      if (walletId == Guid.Empty || await db.Withdrawals.AnyAsync(x => x.Id == principal.Id))
        throw new InvalidOperationException("Duplicate withdrawal or invalid wallet identity.");
      await ValidateReferences(walletId, principal);
      var row = new WithdrawalData { Id = principal.Id, WalletId = walletId }.Update(principal);
      db.Withdrawals.Add(row);
      foreach (var leg in principal.Legs)
      {
        var legRow = new WithdrawalLegData { Id = leg.Id }.Update(leg);
        row.Legs.Add(legRow);
        db.WithdrawalLegs.Add(legRow);
        foreach (var slice in leg.Slices)
          legRow.Slices.Add(new WithdrawalLegSliceData { LegId = leg.Id, LotId = slice.LotId }.Update(slice));
      }
      await db.SaveChangesAsync();
      return (await Aggregate().SingleAsync(x => x.Id == principal.Id)).ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed creating withdrawal legs for {WithdrawalId}", principal.Id);
      return e;
    }
  }

  public async Task<Result<WithdrawalPrincipal>> Save(WithdrawalPrincipal principal)
  {
    try
    {
      RequireTransaction();
      Validate(principal);
      // Reload scalar values and children rather than letting the identity map
      // supply an older instance tracked before the money locks were taken.
      var fresh = await Aggregate().SingleOrDefaultAsync(x => x.Id == principal.Id)
        ?? throw new InvalidOperationException("Withdrawal does not exist.");
      if (fresh.Flow != (byte)WithdrawalFlow.Pieces || fresh.CreatedAt != principal.CreatedAt)
        throw new InvalidOperationException("Cannot replace legacy withdrawal or change withdrawal identity.");
      var supplied = principal.Legs.ToDictionary(x => x.Id);
      foreach (var existing in fresh.Legs)
        if (!supplied.TryGetValue(existing.Id, out var leg) || leg.LegNo != existing.LegNo || (byte)leg.Rail != existing.Rail)
          throw new InvalidOperationException("Existing leg identity, rail and audit rows must be retained.");
      await ValidateReferences(fresh.WalletId, principal);
      var row = TrackFresh(fresh);
      row.Update(principal);
      foreach (var leg in principal.Legs)
      {
        var previous = fresh.Legs.SingleOrDefault(x => x.Id == leg.Id);
        var legRow = previous == null ? new WithdrawalLegData { Id = leg.Id } : TrackFresh(previous);
        legRow.Update(leg);
        if (previous == null) db.WithdrawalLegs.Add(legRow);
        var slices = leg.Slices.ToDictionary(x => x.LotId);
        foreach (var old in previous?.Slices.ToArray() ?? [])
          if (!slices.ContainsKey(old.LotId)) db.WithdrawalLegSlices.Remove(TrackFresh(old));
        foreach (var slice in leg.Slices)
        {
          var old = previous?.Slices.SingleOrDefault(x => x.LotId == slice.LotId);
          var sliceRow = old == null
            ? new WithdrawalLegSliceData { LegId = leg.Id, LotId = slice.LotId }
            : TrackFresh(old);
          sliceRow.Update(slice);
          if (old == null) db.WithdrawalLegSlices.Add(sliceRow);
        }
      }
      await db.SaveChangesAsync();
      return (await Aggregate().SingleAsync(x => x.Id == principal.Id)).ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed saving withdrawal legs for {WithdrawalId}", principal.Id);
      return e;
    }
  }

  private T TrackFresh<T>(T fresh) where T : class
  {
    var type = db.Model.FindEntityType(typeof(T))!;
    var keys = type.FindPrimaryKey()!.Properties;
    var entry = db.ChangeTracker.Entries<T>().SingleOrDefault(e => keys.All(k =>
      Equals(e.Property(k.Name).CurrentValue, db.Entry(fresh).Property(k.Name).CurrentValue)));
    if (entry == null)
    {
      // Entry.State attaches just this row, without traversing the detached graph.
      db.Entry(fresh).State = EntityState.Unchanged;
      return fresh;
    }
    entry.CurrentValues.SetValues(fresh);
    entry.OriginalValues.SetValues(fresh);
    entry.State = EntityState.Unchanged;
    return entry.Entity;
  }

  private static bool Money(decimal value) => value >= 0 && value < 100_000_000m && decimal.Round(value, 8) == value;

  private static void Validate(WithdrawalPrincipal principal)
  {
    if (principal.Id == Guid.Empty || principal.Flow != WithdrawalFlow.Pieces
      || principal.Record.Method != WithdrawalMethod.Pieces || !Money(principal.Record.Amount)
      || principal.Record.Amount == 0 || principal.Legs.Count == 0)
      throw new InvalidOperationException("Only valid pieces withdrawals may use the leg repository.");
    if (principal.Legs.Select(x => x.Id).Distinct().Count() != principal.Legs.Count
      || principal.Legs.Select(x => x.LegNo).Distinct().Count() != principal.Legs.Count)
      throw new InvalidOperationException("Duplicate withdrawal leg identity or number.");
    var refundIds = principal.Legs.Where(x => x.RefundFragmentId != null).Select(x => x.RefundFragmentId).ToArray();
    if (refundIds.Distinct().Count() != refundIds.Length)
      throw new InvalidOperationException("A refund fragment may belong to only one leg.");
    foreach (var leg in principal.Legs)
    {
      if (leg.Id == Guid.Empty || leg.WithdrawalId != principal.Id || leg.LegNo < 1 || leg.Attempt < 0
        || !Enum.IsDefined(leg.Rail) || !Enum.IsDefined(leg.Status)
        || !Money(leg.Gross) || leg.Gross == 0 || !Money(leg.Fee) || !Money(leg.Net)
        || leg.Gross != leg.Fee + leg.Net
        || leg.AbsorbedByFee != (leg.Net == 0)
        || (leg.Status == WithdrawalLegStatus.Skipped && !leg.AbsorbedByFee)
        || leg.Slices.Select(x => x.LotId).Distinct().Count() != leg.Slices.Count
        || leg.Slices.Any(x => x.LotId == Guid.Empty || !Money(x.Amount) || x.Amount == 0 || !Money(x.Fee) || x.Fee > x.Amount)
        || leg.Slices.Sum(x => x.Fee) != leg.Fee
        || leg.Slices.Sum(x => x.Amount) != (leg.Status == WithdrawalLegStatus.SwitchedToPayNow ? leg.Fee : leg.Gross)
        || (leg.Status == WithdrawalLegStatus.SwitchedToPayNow && leg.Rail != WithdrawalLegRail.Card)
        || (leg.RefundFragmentId != null && leg.Rail != WithdrawalLegRail.Card)
        || (leg.Refund != null && (leg.RefundFragmentId != leg.Refund.Id || leg.Refund.WithdrawalId != principal.Id || leg.Refund.Amount != leg.Net))
        || (leg.Payout != null && leg.Payout.Fee != leg.Fee))
        throw new InvalidOperationException("Withdrawal leg money, slices or linked identity is inconsistent.");
    }
    // Switching retains the original leg's gross/net audit. Summing every
    // leg's gross here would count the switched money twice; service ledger
    // accounting owns the aggregate reserve check.
  }

  private async Task ValidateReferences(Guid walletId, WithdrawalPrincipal principal)
  {
    var legIds = principal.Legs.Select(x => x.Id).ToArray();
    if (await db.WithdrawalLegs.AnyAsync(x => legIds.Contains(x.Id) && x.WithdrawalId != principal.Id))
      throw new InvalidOperationException("Leg belongs to another withdrawal.");
    var lotIds = principal.Legs.SelectMany(x => x.Slices).Select(x => x.LotId).Distinct().ToArray();
    if (await db.WalletLots.CountAsync(x => lotIds.Contains(x.Id) && x.WalletId == walletId) != lotIds.Length)
      throw new InvalidOperationException("Every withdrawal slice must reference a lot in the same wallet.");
    foreach (var leg in principal.Legs.Where(x => x.RefundFragmentId != null))
    {
      var refund = await db.WithdrawalRefunds.AsNoTracking().SingleOrDefaultAsync(x => x.Id == leg.RefundFragmentId);
      if (refund == null || refund.WithdrawalId != principal.Id || refund.Amount != leg.Net
        || (leg.Status != WithdrawalLegStatus.SwitchedToPayNow
          && !leg.Slices.Any(x => x.PaymentId == refund.PaymentId && x.PaymentIntentId == refund.PaymentIntentId)))
        throw new InvalidOperationException("Refund fragment must match the withdrawal, payment and net amount.");
      if (await db.WithdrawalLegs.AnyAsync(x => x.RefundFragmentId == leg.RefundFragmentId && x.Id != leg.Id))
        throw new InvalidOperationException("Refund fragment already belongs to another leg.");
    }
  }
}
