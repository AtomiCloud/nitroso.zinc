using App.Modules.Common;
using App.Modules.Timings.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using App.StartUp.Registry;
using CSharp_Result;
using Domain.Audit;
using Domain.Booking;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using StackExchange.Redis.Extensions.Core.Abstractions;

namespace App.Modules.Bookings.Data;

public static class BookingKtmbCheckMapper
{
  public static BookingKtmbCheck ToDomain(this BookingKtmbCheckData d) =>
    new()
    {
      Id = d.Id,
      BookingId = d.BookingId,
      Status = (KtmbCheckStatus)d.Status,
      RequestedAt = d.RequestedAt,
      RequestedBy = d.RequestedBy,
      CheckedAt = d.CheckedAt,
      KtmbBookingNo = d.KtmbBookingNo,
      KtmbTicketNo = d.KtmbTicketNo,
      ClaimedByBookingId = d.ClaimedByBookingId,
      Error = d.Error,
    };
}

public class BookingKtmbCheckRepository(
  MainDbContext db,
  ILogger<BookingKtmbCheckRepository> logger
) : IBookingKtmbCheckRepository
{
  private const int ErrorMax = 1024;

  public async Task<Result<BookingKtmbCheck>> Create(
    Guid bookingId,
    string? requestedBy,
    DateTime requestedAt
  )
  {
    try
    {
      var data = new BookingKtmbCheckData
      {
        BookingId = bookingId,
        Status = (byte)KtmbCheckStatus.Pending,
        RequestedAt = requestedAt,
        RequestedBy = requestedBy,
      };
      db.BookingKtmbChecks.Add(data);
      await db.SaveChangesAsync();
      return data.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to create KTMB check for Booking '{BookingId}'", bookingId);
      return e;
    }
  }

  public async Task<Result<BookingKtmbCheck?>> Latest(Guid bookingId)
  {
    try
    {
      var data = await db
        .BookingKtmbChecks.Where(x => x.BookingId == bookingId)
        .OrderByDescending(x => x.RequestedAt)
        .FirstOrDefaultAsync();
      return data?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to get latest KTMB check for Booking '{BookingId}'", bookingId);
      return e;
    }
  }

  public async Task<Result<BookingKtmbCheck?>> Get(Guid checkId)
  {
    try
    {
      var data = await db.BookingKtmbChecks.Where(x => x.Id == checkId).FirstOrDefaultAsync();
      return data?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to get KTMB check '{CheckId}'", checkId);
      return e;
    }
  }

  public async Task<Result<BookingKtmbCheck?>> Record(
    Guid checkId,
    BookingKtmbCheckResult result,
    DateTime checkedAt
  )
  {
    try
    {
      var error = result.Error is { Length: > ErrorMax } ? result.Error[..ErrorMax] : result.Error;
      // conditional write: only a still-Pending check takes an answer, so two
      // concurrent answers cannot overwrite each other (the first one wins)
      await db
        .BookingKtmbChecks.Where(x =>
          x.Id == checkId && x.Status == (byte)KtmbCheckStatus.Pending
        )
        .ExecuteUpdateAsync(s =>
          s.SetProperty(x => x.Status, (byte)result.Status)
            .SetProperty(x => x.CheckedAt, checkedAt)
            .SetProperty(x => x.KtmbBookingNo, result.KtmbBookingNo)
            .SetProperty(x => x.KtmbTicketNo, result.KtmbTicketNo)
            .SetProperty(x => x.ClaimedByBookingId, result.ClaimedByBookingId)
            .SetProperty(x => x.Error, error)
        );
      var data = await db
        .BookingKtmbChecks.AsNoTracking()
        .Where(x => x.Id == checkId)
        .FirstOrDefaultAsync();
      return data?.ToDomain();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to record KTMB check '{CheckId}'", checkId);
      return e;
    }
  }

  private static readonly byte[] Refunded =
  [
    (byte)BookStatus.Cancelled, (byte)BookStatus.Refunded, (byte)BookStatus.Duplicate,
  ];

  public async Task<Result<IEnumerable<Guid>>> RefundsToRecheck(
    DateTime after,
    DateTime askedSince,
    TimeSpan lag,
    int limit
  )
  {
    try
    {
      var refunded = Refunded;
      var date = DateOnly.FromDateTime(after);
      var time = TimeOnly.FromDateTime(after);
      return await db
        .Bookings.AsNoTracking()
        .Where(b =>
          refunded.Contains(b.Status)
          && (b.Date > date || (b.Date == date && b.Time > time))
          && (
            b.PaymentStartedAt != null
            || db.AdminAuditEvents.Any(a =>
              a.SubjectId == b.Id && a.Type == AdminAuditTypes.BookingCancelOverride
            )
            // somebody (tin, with an unclear payment on its hands) asked after the refund
            || db.BookingKtmbChecks.Any(c => c.BookingId == b.Id && c.RequestedAt >= b.CompletedAt)
          )
          && !db.BookingKtmbChecks.Any(c =>
            c.BookingId == b.Id
            && (
              c.RequestedAt > askedSince
              || c.Status == (byte)KtmbCheckStatus.Found
              || (
                c.Status == (byte)KtmbCheckStatus.NotFound
                && ((b.PaymentStartedAt ?? b.LastBuyingAt) == null || c.RequestedAt >= (b.PaymentStartedAt ?? b.LastBuyingAt) + lag)
              )
            )
          )
        )
        .OrderBy(b => b.Date)
        .ThenBy(b => b.Time)
        .ThenBy(b => b.Id)
        .Select(b => b.Id)
        .Take(limit)
        .ToArrayAsync();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list refunds to check at KTMB again");
      return e;
    }
  }

  public async Task<Result<IEnumerable<BookingTicketAfterRefund>>> TicketsAfterRefund(DateTime after)
  {
    try
    {
      byte[] inProgress =
      [
        (byte)BookStatus.Pending, (byte)BookStatus.Buying, (byte)BookStatus.Recovering,
        (byte)BookStatus.RequireManualIntervention,
      ];
      var refunded = Refunded;
      var date = DateOnly.FromDateTime(after);
      var time = TimeOnly.FromDateTime(after);
      var rows = await db
        .BookingKtmbChecks.AsNoTracking()
        .Where(c =>
          c.Status == (byte)KtmbCheckStatus.Found
          && c.ClaimedByBookingId == null
          && refunded.Contains(c.Booking.Status)
          && (c.Booking.Date > date || (c.Booking.Date == date && c.Booking.Time > time))
          // the ticket belongs to another booking by now (which gives it back itself
          // when it is terminated), or the passenger booked again and may get it
          && !db.Bookings.Any(b => b.Id != c.BookingId && b.BookingNo == c.KtmbBookingNo)
          && !db.Bookings.Any(b =>
            b.Id != c.BookingId
            && inProgress.Contains(b.Status)
            && b.Date == c.Booking.Date
            && b.Time == c.Booking.Time
            && b.Direction == c.Booking.Direction
            && b.Passenger.PassportNumber.Trim().ToUpper() == c.Booking.Passenger.PassportNumber.Trim().ToUpper()
          )
          // a later failed or unanswered check does not take the notice away
          && !db.BookingKtmbChecks.Any(n =>
            n.BookingId == c.BookingId
            && n.RequestedAt > c.RequestedAt
            && (n.Status == (byte)KtmbCheckStatus.Found || n.Status == (byte)KtmbCheckStatus.NotFound)
          )
        )
        .OrderBy(c => c.Booking.Date)
        .ThenBy(c => c.Booking.Time)
        .ThenBy(c => c.Id)
        .Select(c => new
        {
          c.BookingId, c.Booking.Date, c.Booking.Time, c.Booking.Direction, c.Booking.Status,
          c.KtmbBookingNo, c.KtmbTicketNo, c.CheckedAt, c.RequestedAt,
        })
        .ToListAsync();
      return rows
        .Select(r => new BookingTicketAfterRefund
        {
          BookingId = r.BookingId,
          Date = r.Date,
          Time = r.Time,
          Direction = r.Direction.ToTrainDirection(),
          Status = (BookStatus)r.Status,
          KtmbBookingNo = r.KtmbBookingNo,
          KtmbTicketNo = r.KtmbTicketNo,
          CheckedAt = r.CheckedAt ?? r.RequestedAt,
        })
        .ToArray();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list KTMB tickets of refunded bookings");
      return e;
    }
  }
}

// pushes check requests onto the stream-cache list tin's recoverer pops (same
// envelope and cache as the terminator queue)
public class BookingKtmbCheckQueue(
  IOptions<KtmbCheckOption> options,
  IRedisClientFactory factory,
  ILogger<BookingKtmbCheckQueue> logger
) : IBookingKtmbCheckQueue
{
  private IRedisDatabase Redis => factory.GetRedisClient(Caches.Stream).Db0;

  public Task<Result<Unit>> Enqueue(BookingKtmbCheckRequest request)
  {
    try
    {
      new OtelRedisDatabase(this.Redis).QueuePush(options.Value.QueueName, request);
      return Task.FromResult((Result<Unit>)new Unit());
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to queue KTMB check {CheckId}", request.CheckId);
      return Task.FromResult((Result<Unit>)e);
    }
  }
}
