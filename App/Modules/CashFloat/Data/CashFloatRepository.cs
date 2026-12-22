using System.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Audit;
using Domain.CashFloat;
using EntityFramework.Exceptions.Common;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.CashFloat.Data;

public class CashFloatRepository(MainDbContext db, IAdminAuditLog audit, ILogger<CashFloatRepository> logger)
  : ICashFloatRepository
{
  public const int MaxNote = 512;

  public async Task<Result<CashFloatOverview>> Overview(IAirwallexBalanceSource gateway, CancellationToken ct = default)
  {
    try
    {
      var excludedIds = await db.Set<CashFloatExclusionData>().AsNoTracking().Select(x => x.UserId).ToListAsync(ct);
      // one grouped read each side; decimals summed in the database (exact numeric(16,8))
      var customers = await Totals(db.Wallets.AsNoTracking().Where(w => !excludedIds.Contains(w.UserId)), ct);
      var excludedTotals = await Totals(db.Wallets.AsNoTracking().Where(w => excludedIds.Contains(w.UserId)), ct);

      var rows = await db.Set<CashFloatExclusionData>().AsNoTracking().OrderBy(x => x.AddedAt).ThenBy(x => x.UserId).ToListAsync(ct);
      var wallets = await db.Wallets.AsNoTracking().Where(w => excludedIds.Contains(w.UserId))
        .Select(w => new { w.UserId, w.Id, w.Usable, w.WithdrawReserve, w.BookingReserve }).ToListAsync(ct);
      var users = await db.Users.AsNoTracking().Where(u => excludedIds.Contains(u.Id))
        .Select(u => new { u.Id, u.Username, u.Email }).ToListAsync(ct);

      var exclusions = rows.Select(r =>
      {
        var w = wallets.FirstOrDefault(x => x.UserId == r.UserId);
        var u = users.FirstOrDefault(x => x.Id == r.UserId);
        return new CashFloatExclusion
        {
          UserId = r.UserId, Username = u?.Username, Email = u?.Email, Note = r.Note, AddedBy = r.AddedBy,
          AddedAt = r.AddedAt, WalletId = w?.Id, Usable = w?.Usable ?? 0, WithdrawReserve = w?.WithdrawReserve ?? 0,
          BookingReserve = w?.BookingReserve ?? 0,
        };
      }).ToArray();

      var airwallex = await gateway.Current(ct);
      return new CashFloatOverview
      {
        GeneratedAt = DateTime.UtcNow, Currency = CashFloatMath.Currency, Customers = customers,
        Excluded = excludedTotals, Exclusions = exclusions, Airwallex = airwallex,
        Cover = CashFloatMath.Cover(airwallex, customers),
      };
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to build the cash float overview");
      return e;
    }
  }

  private static async Task<CashFloatTotals> Totals(IQueryable<App.Modules.Wallets.Data.WalletData> wallets, CancellationToken ct)
  {
    var g = await wallets.GroupBy(_ => 1).Select(x => new
    {
      Count = x.Count(), Usable = x.Sum(w => w.Usable), Withdraw = x.Sum(w => w.WithdrawReserve), Booking = x.Sum(w => w.BookingReserve),
      // wallets holding a non-zero amount in each part, and in any part (COUNT(*) FILTER in SQL)
      UsableN = x.Count(w => w.Usable != 0), WithdrawN = x.Count(w => w.WithdrawReserve != 0),
      BookingN = x.Count(w => w.BookingReserve != 0),
      AnyN = x.Count(w => w.Usable != 0 || w.WithdrawReserve != 0 || w.BookingReserve != 0),
    }).FirstOrDefaultAsync(ct);
    return new CashFloatTotals
    {
      WalletCount = g?.Count ?? 0, Usable = g?.Usable ?? 0, WithdrawReserve = g?.Withdraw ?? 0, BookingReserve = g?.Booking ?? 0,
      UsableWallets = g?.UsableN ?? 0, WithdrawingWallets = g?.WithdrawN ?? 0, InBookingsWallets = g?.BookingN ?? 0,
      AnyMoneyWallets = g?.AnyN ?? 0,
    };
  }

  public async Task<Result<CashFloatExclusion>> Exclude(string identifier, string note, string actorId)
  {
    try
    {
      var cleanNote = (note ?? "").Trim();
      if (cleanNote.Length == 0) throw CashFloatException.NoteRequired();
      if (cleanNote.Length > MaxNote) cleanNote = cleanNote[..MaxNote];
      var key = identifier.Trim();

      await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
      // a user id, or an email (case-insensitive, exact); an email shared by several users is refused as not found
      var matches = await db.Users.AsNoTracking()
        .Where(u => u.WipedAt == null && (u.Id == key || (u.Email != null && u.Email.ToLower() == key.ToLower())))
        .Select(u => new { u.Id, u.Username, u.Email }).Take(2).ToListAsync();
      var user = matches.FirstOrDefault(m => m.Id == key) ?? (matches.Count == 1 ? matches[0] : null);
      if (user == null) throw CashFloatException.UserNotFound(key);
      if (await db.Set<CashFloatExclusionData>().AnyAsync(x => x.UserId == user.Id))
        throw CashFloatException.AlreadyExcluded(user.Id);

      var row = new CashFloatExclusionData { UserId = user.Id, Note = cleanNote, AddedBy = actorId, AddedAt = DateTime.UtcNow };
      db.Add(row);
      await db.SaveChangesAsync();
      var wallet = await db.Wallets.AsNoTracking().Where(w => w.UserId == user.Id).FirstOrDefaultAsync();
      var recorded = await audit.Record(new AdminAuditEntry
      {
        Type = AdminAuditTypes.CashFloatExclude, UserId = user.Id, WalletId = wallet?.Id, SubjectKind = "CashFloatExclusion",
        Reason = cleanNote,
      });
      if (recorded.IsFailure())
      {
        db.ChangeTracker.Clear();
        return recorded.FailureOrDefault()!;
      }
      await tx.CommitAsync();
      return new CashFloatExclusion
      {
        UserId = user.Id, Username = user.Username, Email = user.Email, Note = cleanNote, AddedBy = actorId, AddedAt = row.AddedAt,
        WalletId = wallet?.Id, Usable = wallet?.Usable ?? 0, WithdrawReserve = wallet?.WithdrawReserve ?? 0,
        BookingReserve = wallet?.BookingReserve ?? 0,
      };
    }
    catch (CashFloatException e)
    {
      db.ChangeTracker.Clear();
      return e;
    }
    catch (UniqueConstraintException)
    {
      db.ChangeTracker.Clear();
      return CashFloatException.AlreadyExcluded(identifier.Trim());
    }
    catch (Exception e)
    {
      db.ChangeTracker.Clear();
      logger.LogError(e, "Failed to exclude a wallet from the cash float");
      return e;
    }
  }

  public async Task<Result<CashFloatExclusion>> Include(string userId, string actorId)
  {
    try
    {
      await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
      var row = await db.Set<CashFloatExclusionData>().FirstOrDefaultAsync(x => x.UserId == userId);
      if (row == null) throw CashFloatException.NotExcluded(userId);
      var wallet = await db.Wallets.AsNoTracking().Where(w => w.UserId == userId).FirstOrDefaultAsync();
      db.Remove(row);
      await db.SaveChangesAsync();
      var recorded = await audit.Record(new AdminAuditEntry
      {
        Type = AdminAuditTypes.CashFloatInclude, UserId = userId, WalletId = wallet?.Id, SubjectKind = "CashFloatExclusion",
        // no Reason: the old exclusion note says why it was left out, not why it is back (and Details is ids only)
      });
      if (recorded.IsFailure())
      {
        db.ChangeTracker.Clear();
        return recorded.FailureOrDefault()!;
      }
      await tx.CommitAsync();
      return new CashFloatExclusion
      {
        UserId = userId, Note = row.Note, AddedBy = row.AddedBy, AddedAt = row.AddedAt, WalletId = wallet?.Id,
        Usable = wallet?.Usable ?? 0, WithdrawReserve = wallet?.WithdrawReserve ?? 0, BookingReserve = wallet?.BookingReserve ?? 0,
      };
    }
    catch (CashFloatException e)
    {
      db.ChangeTracker.Clear();
      return e;
    }
    catch (Exception e)
    {
      db.ChangeTracker.Clear();
      logger.LogError(e, "Failed to put a wallet back into the cash float");
      return e;
    }
  }
}
