using CSharp_Result;
using Domain.Schedule;
using Domain.Timings;

namespace Domain.Booking;

// A booking still waiting for the buyer (Pending / Buying / Recovering). It
// deliberately carries no passenger: the list below is about trains, not people.
public record WaitingBooking
{
  public required Guid Id { get; init; }

  public required string UserId { get; init; }

  public required DateOnly Date { get; init; }

  public required TimeOnly Time { get; init; }

  public required TrainDirection Direction { get; init; }

  public required BookStatus Status { get; init; }

  public required DateTime CreatedAt { get; init; }
}

public record NotRunningPage
{
  // every match, not only the ones on this page
  public required int Total { get; init; }

  public required WaitingBooking[] Items { get; init; }
}

public interface IWaitingBookingRepository
{
  Task<Result<WaitingBooking[]>> List();
}

public interface INotRunningBookingService
{
  Task<Result<NotRunningPage>> List(int limit, int skip);
}

// Waiting bookings whose train does not run, by the same rule a new purchase
// is checked against (BookingTimeslot.Runs). That rule only looks at new
// purchases; a pre-order made before the date was released is never looked at
// again. Read-only: nothing here changes a booking or moves money.
public class NotRunningBookingService(
  IWaitingBookingRepository waitingRepo,
  ITimingRepository timingRepo,
  IScheduleRepository scheduleRepo
) : INotRunningBookingService
{
  public Task<Result<NotRunningPage>> List(int limit, int skip) =>
    waitingRepo
      .List()
      .ThenAwait(waiting =>
        waiting.Length == 0
          ? Task.FromResult<Result<NotRunningPage>>(new NotRunningPage { Total = 0, Items = [] })
          : timingRepo
            .Get(TrainDirection.JToW)
            .ThenAwait(jToW =>
              timingRepo
                .Get(TrainDirection.WToJ)
                .ThenAwait(wToJ =>
                  scheduleRepo
                    .Range(waiting.Min(b => b.Date), waiting.Max(b => b.Date))
                    .Then(
                      schedules =>
                        Page(
                          waiting,
                          jToW?.Principal.Record,
                          wToJ?.Principal.Record,
                          schedules,
                          limit,
                          skip
                        ),
                      Errors.MapNone
                    )
                )
            )
      );

  private static NotRunningPage Page(
    IEnumerable<WaitingBooking> waiting,
    TimingRecord? jToW,
    TimingRecord? wToJ,
    IEnumerable<SchedulePrincipal> schedules,
    int limit,
    int skip
  )
  {
    var byDate = schedules.ToDictionary(s => s.Date, s => s.Record);
    var stuck = waiting
      .Where(b =>
        !BookingTimeslot.Runs(
          b.Direction,
          b.Time,
          b.Direction == TrainDirection.JToW ? jToW : wToJ,
          byDate.GetValueOrDefault(b.Date)
        )
      )
      // soonest departure first; Id makes the paging order total
      .OrderBy(b => b.Date)
      .ThenBy(b => b.Time)
      .ThenBy(b => b.CreatedAt)
      .ThenBy(b => b.Id)
      .ToArray();
    return new NotRunningPage
    {
      Total = stuck.Length,
      Items = stuck.Skip(skip).Take(limit).ToArray(),
    };
  }
}
