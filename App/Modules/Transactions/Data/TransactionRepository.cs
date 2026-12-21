using App.StartUp.Database;
using App.Utility;
using CSharp_Result;
using Domain;
using Domain.Transaction;
using Domain.Wallet.Lots;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Transactions.Data;

public class TransactionRepository(MainDbContext db, ILogger<TransactionRepository> logger)
  : ITransactionRepository
{
  public async Task<Result<IEnumerable<TransactionPrincipal>>> Search(TransactionSearch search)
  {
    try
    {
      var tz = TimeZoneInfo.FindSystemTimeZoneById("Asia/Singapore");
      logger.LogInformation("Searching for Transaction with '{@Search}'", search.ToJson());

      var query = db.Transactions.AsNoTracking();
      if (!string.IsNullOrWhiteSpace(search.Search))
        query = query.Where(x => EF.Functions.ILike(x.Name, $"%{search.Search}%"));
      if (search.Id is not null)
        query = query.Where(x => search.Id == x.Id);
      if (search.TransactionType is not null)
        query = query.Where(x => (int)search.TransactionType == x.TransactionType);
      if (!string.IsNullOrWhiteSpace(search.userId))
        query = query.Where(x => x.Wallet.UserId == search.userId);
      if (search.WalletId is not null)
        query = query.Where(x => x.WalletId == search.WalletId);
      if (search.Before is not null)
      {
        var b = search.Before?.ToZonedDateTime(TimeOnly.MaxValue, tz);
        query = query.Where(x => x.CreatedAt <= b);
      }

      if (search.After is not null)
      {
        var a = search.After?.ToZonedDateTime(TimeOnly.MinValue, tz);
        query = query.Where(x => x.CreatedAt >= a);
      }

      var result = await query
        .OrderByDescending(x => x.CreatedAt)
        .ThenByDescending(x => x.Id)
        .Skip(search.Skip)
        .Take(search.Limit)
        // Project just the display metadata: EF joins Payments in this query,
        // without loading its gateway payload or issuing a query per row.
        .Select(x => new
        {
          Transaction = x,
          PaymentMethod = x.Payment == null ? null : x.Payment.Method,
          CardBrand = x.Payment == null ? null : x.Payment.CardBrand,
          CardLast4 = x.Payment == null ? null : x.Payment.CardLast4,
          // Older booking requests predate Transactions.BookingId, but still
          // have the unique Bookings.TransactionId link. Never guess by text.
          BookingId = x.BookingId ?? db.Bookings.Where(b => b.TransactionId == x.Id)
            .Select(b => (Guid?)b.Id).FirstOrDefault(),
        })
        .ToArrayAsync();

      return result.Select(x => x.Transaction.ToPrincipal(
        x.PaymentMethod, x.CardBrand, x.CardLast4, x.BookingId)).ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed search for Wallet with {@Search}", search.ToJson());
      throw;
    }
  }

  public async Task<Result<Transaction?>> Get(Guid id, string? userId)
  {
    try
    {
      logger.LogInformation(
        "Retrieving Transaction '{Id}' with optional owner '{userId}'",
        id,
        userId ?? "null"
      );
      var wallet = await db
        .Transactions.AsNoTracking().Include(x => x.Wallet).Include(x => x.Payment)
        .Where(x => x.Id == id && (userId == null || x.Wallet.UserId == userId))
        .Select(x => new
        {
          Transaction = x,
          BookingId = x.BookingId ?? db.Bookings.Where(b => b.TransactionId == x.Id)
            .Select(b => (Guid?)b.Id).FirstOrDefault(),
        })
        .FirstOrDefaultAsync();
      return wallet == null ? null : wallet.Transaction.ToDomain() with
      {
        Principal = wallet.Transaction.ToPrincipal(bookingId: wallet.BookingId),
      };
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed retrieving Wallet with Id: {Id}", id);
      throw;
    }
  }

  public async Task<Result<Guid?>> ResolvePriorityFeeCharge(Guid walletId, Guid bookingId, decimal amount)
  {
    var charges = await db.Transactions.AsNoTracking().Where(t => t.WalletId == walletId
      && t.TransactionType == (short)TransactionType.PriorityFee && t.From == Accounts.Usable.DisplayName
      && !db.Transactions.Any(r => r.ReversesTransactionId == t.Id)).ToArrayAsync();
    var stored = decimal.Round(amount, 8, MidpointRounding.AwayFromZero);
    var matches = charges.Where(t => t.BookingId == bookingId && t.Amount == stored).ToArray();
    // Descriptions can change after an admin reschedules a booking. Only an
    // authoritative booking identity is sufficient for a live exact reversal.
    return matches.Length == 1 ? matches[0].Id : (Guid?)null;
  }

  public async Task<Result<TransactionPrincipal>> Create(
    Guid walletId,
    TransactionRecord record,
    Guid? paymentId = null
  )
  {
    try
    {
      logger.LogInformation(
        "Creating Transaction: {@Record} in Wallet '{WalletId}",
        record.ToJson(),
        walletId
      );
      if (record.ReversesTransactionId == null && record.WithdrawalId != null && record.Type != TransactionType.WithdrawRequest)
      {
        var stagedRequests = db.Transactions.Local.Where(t => t.WalletId == walletId
          && t.WithdrawalId == record.WithdrawalId && t.TransactionType == (short)TransactionType.WithdrawRequest)
          .Select(t => t.Id).Take(2).ToArray();
        Guid? request = null;
        if (stagedRequests.Length == 1) request = stagedRequests[0];
        else if (stagedRequests.Length == 0)
        {
          var requests = await db.Transactions.AsNoTracking().Where(t => t.WalletId == walletId
              && t.WithdrawalId == record.WithdrawalId && t.TransactionType == (short)TransactionType.WithdrawRequest)
            .Select(t => t.Id).Take(2).ToArrayAsync();
          if (requests.Length == 1) request = requests[0];
        }
        record = record with { ReversesTransactionId = request };
      }
      // a late-credited deposit carries its paid time (TransactionRecord.OccurredAt)
      var data = new TransactionData { Id = record.Id, CreatedAt = record.OccurredAt ?? DateTime.UtcNow, WalletId = walletId };

      if (paymentId != null)
        data.PaymentId = paymentId;
      data = data.Update(record);

      var r = db.Transactions.Add(data);
      await db.SaveChangesAsync();

      return r.Entity.ToPrincipal();
    }
    catch (Exception e)
    {
      logger.LogError(
        e,
        "Failed creating transaction with wallet '{WalletId}' and record {@Record} ",
        walletId,
        record.ToJson()
      );
      throw;
    }
  }

  public async Task<Result<Unit?>> Delete(Guid id)
  {
    try
    {
      logger.LogInformation("Deleting Transaction '{Id}'", id);
      var a = await db.Transactions.Where(x => x.Id == id).FirstOrDefaultAsync();
      if (a == null)
        return (Unit?)null;

      db.Transactions.Remove(a);
      await db.SaveChangesAsync();
      return new Unit();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to delete Transaction record with ID '{Id}", id);
      throw;
    }
  }
}
