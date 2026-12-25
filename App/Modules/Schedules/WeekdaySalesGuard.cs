using App.Modules.Schedules.API.V1;
using App.StartUp.Options;
using App.Utility;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Schedule;
using Domain.Timings;
using Microsoft.Extensions.Options;

namespace App.Modules.Schedules;

// WeekdaySales behind its switch. Off, or not readable: everything is sold as before.
public class WeekdaySalesGuard(
  IWeekdaySalesService service,
  IOptionsMonitor<AppOption> app,
  ILogger<WeekdaySalesGuard> logger
)
{
  public async Task<TimeOnly[]> NotSold(DateOnly date, TrainDirection direction)
  {
    if (!app.CurrentValue.WeekdaySales.Stop) return [];
    var times = await service.NotSold(date, direction);
    if (times.IsSuccess()) return times.Get();
    logger.LogWarning(times.FailureOrDefault(), "Could not read which trains KTMB does not run on that weekday; all are sold");
    return [];
  }

  public async Task<SchedulePrincipalRes> Mark(SchedulePrincipal day)
  {
    var (j, w) = (await this.NotSold(day.Date, TrainDirection.JToW), await this.NotSold(day.Date, TrainDirection.WToJ));
    return j.Length + w.Length == 0
      ? day.ToRes()
      : day.ToRes() with
      {
        JToWNotSold = j.Select(t => t.ToStandardTimeFormat()).ToArray(),
        WToJNotSold = w.Select(t => t.ToStandardTimeFormat()).ToArray(),
      };
  }

  public async Task<Result<BookingRecord>> Validate(BookingRecord record)
  {
    if (!(await this.NotSold(record.Date, record.Direction)).Contains(record.Time)) return record;
    return new InvalidBookingOperationException(
      $"KTMB does not run the {record.Time:HH\\:mm} {record.Direction} train on {record.Date.DayOfWeek}s",
      BookStatus.Pending,
      BookingOperations.Purchase
    );
  }
}
