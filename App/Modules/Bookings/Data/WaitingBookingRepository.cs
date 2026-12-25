using App.Modules.Timings.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Booking;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Bookings.Data;

public class WaitingBookingRepository(MainDbContext db, ILogger<WaitingBookingRepository> logger)
  : IWaitingBookingRepository
{
  public async Task<Result<WaitingBooking[]>> List()
  {
    try
    {
      // only the columns the list shows: passenger columns never leave the database
      var rows = await db
        .Bookings.AsNoTracking()
        .Where(x =>
          x.Status == (byte)BookStatus.Pending
          || x.Status == (byte)BookStatus.Buying
          || x.Status == (byte)BookStatus.Recovering
        )
        .Select(x => new
        {
          x.Id,
          x.UserId,
          x.Date,
          x.Time,
          x.Direction,
          x.Status,
          x.CreatedAt,
        })
        .ToArrayAsync();

      return rows
        .Select(x => new WaitingBooking
        {
          Id = x.Id,
          UserId = x.UserId,
          Date = x.Date,
          Time = x.Time,
          Direction = x.Direction.ToTrainDirection(),
          Status = (BookStatus)x.Status,
          CreatedAt = x.CreatedAt,
        })
        .ToArray();
    }
    catch (Exception e)
    {
      logger.LogError(e, "Failed to list waiting bookings");
      return e;
    }
  }
}
