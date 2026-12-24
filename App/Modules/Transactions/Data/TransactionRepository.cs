using App.Modules.Wallets.Data;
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
      logger.LogInformation("Searching for Transaction '{Id}' of User '{UserId}' in Wallet '{WalletId}', Limit {Limit}, Skip {Skip}",
        search.Id, search.userId, search.WalletId, search.Limit, search.Skip);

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

      var page = query
        .OrderByDescending(x => x.CreatedAt)
        .ThenByDescending(x => x.Id)
        .Skip(search.Skip)
        .Take(search.Limit);
      var result = await ReadSources(page).ToArrayAsync();

      return result.Select(ReadPrincipal).ToResult();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed search for Transaction '{Id}' of User '{UserId}' in Wallet '{WalletId}'", search.Id, search.userId, search.WalletId);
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
      var row = await ReadSources(db.Transactions.AsNoTracking()
        .Where(x => x.Id == id && (userId == null || x.Wallet.UserId == userId))).FirstOrDefaultAsync();
      return row == null ? null : new Transaction
      {
        Principal = ReadPrincipal(row),
        Wallet = row.Wallet.ToPrincipal(),
        Payment = null,
      };
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed retrieving Wallet with Id: {Id}", id);
      throw;
    }
  }

  // Shared by list and detail: only select payment display columns, never the
  // gateway payload, status history or fingerprint. All links are checked
  // against the ledger's wallet/owner, including malformed historical links.
  private IQueryable<SourceRow> ReadSources(IQueryable<TransactionData> query) =>
    query.Select(x => new SourceRow
    {
      Transaction = x,
      Wallet = x.Wallet,
      PaymentId = x.Payment != null && x.Payment.WalletId == x.WalletId ? x.PaymentId : null,
      PaymentMethod = x.Payment != null && x.Payment.WalletId == x.WalletId ? x.Payment.Method : null,
      CardBrand = x.Payment != null && x.Payment.WalletId == x.WalletId ? x.Payment.CardBrand : null,
      CardLast4 = x.Payment != null && x.Payment.WalletId == x.WalletId ? x.Payment.CardLast4 : null,
      WithdrawalId = db.Withdrawals.Where(w => w.Id == x.WithdrawalId && w.WalletId == x.WalletId)
        .Select(w => (Guid?)w.Id).FirstOrDefault(),
      BookingId = x.BookingId != null
        ? x.Booking != null && x.Booking.UserId == x.Wallet.UserId ? x.BookingId : null
        // The reverse link is non-unique. Only one same-owner match is
        // authoritative; never pick an arbitrary booking or infer from text.
        : db.Bookings.Count(b => b.TransactionId == x.Id && b.UserId == x.Wallet.UserId) == 1
          ? db.Bookings.Where(b => b.TransactionId == x.Id && b.UserId == x.Wallet.UserId)
            .Select(b => (Guid?)b.Id).FirstOrDefault()
          : null,
    });

  private static TransactionPrincipal ReadPrincipal(SourceRow row)
  {
    var tx = row.Transaction;
    // A movement's type determines its source, even if historical data has
    // several links. Never fall through to an unrelated entity/card label.
    TransactionSource? source = (TransactionType)tx.TransactionType switch
    {
      TransactionType.Deposit or TransactionType.DepositFee when row.PaymentId is { } payment =>
        new("Payment", payment, row.PaymentMethod, row.CardBrand, row.CardLast4),
      TransactionType.BookingRequest or TransactionType.BookingComplete or TransactionType.BookingRefund
        or TransactionType.BookingCancel or TransactionType.BookingTerminated or TransactionType.BookingDuplicate
        or TransactionType.PriorityFee when row.BookingId is { } booking => new("Booking", booking),
      TransactionType.WithdrawRequest or TransactionType.WithdrawComplete or TransactionType.WithdrawRejected
        or TransactionType.WithdrawCancelled or TransactionType.WithdrawFee or TransactionType.WithdrawReturned
        when row.WithdrawalId is { } withdrawal => new("Withdrawal", withdrawal),
      _ => null,
    };
    return tx.ToPrincipal(source);
  }

  private sealed class SourceRow
  {
    public required TransactionData Transaction { get; init; }
    public required WalletData Wallet { get; init; }
    public Guid? PaymentId { get; init; }
    public Guid? WithdrawalId { get; init; }
    public Guid? BookingId { get; init; }
    public string? PaymentMethod { get; init; }
    public string? CardBrand { get; init; }
    public string? CardLast4 { get; init; }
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
        "Creating Transaction '{Id}' ({Type}, {Amount}) in Wallet '{WalletId}' for Booking '{BookingId}', Withdrawal '{WithdrawalId}'",
        record.Id,
        record.Type,
        record.Amount,
        walletId,
        record.BookingId,
        record.WithdrawalId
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
        "Failed creating Transaction '{Id}' ({Type}, {Amount}) in Wallet '{WalletId}'",
        record.Id,
        record.Type,
        record.Amount,
        walletId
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
