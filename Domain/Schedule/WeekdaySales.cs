using CSharp_Result;
using Domain.Timings;

namespace Domain.Schedule;

// Some trains never run on one weekday (say, Mondays), and KTMB only shows
// that once it opens a date. For a date it has NOT opened, this tells which
// times not to sell, from the newest dates it did open. When too little is
// known nothing is held back: a wrong guess would refuse a good sale.
public static class WeekdaySales
{
  // of the last Dates opened dates with that weekday, this many without the train
  public const int Dates = 8;
  public const int MinMissing = 4;

  // enough days for Dates of each weekday, and some that say nothing
  public const int LookBackDays = 12 * 7;

  public static TimeOnly[] NotSold(
    DateOnly date,
    TrainDirection direction,
    TimingRecord? timing,
    IReadOnlyCollection<SchedulePrincipal> schedules,
    IEnumerable<TrainList> lists
  )
  {
    var trains = timing?.Timings.ToArray() ?? [];
    // a date with a row, or in between: KTMB's own list decides, not a pattern
    if (trains.Length == 0 || schedules.Count == 0 || schedules.Max(s => s.Date) >= date)
      return [];

    var newest = lists.Where(l => l.Direction == direction).ToDictionary(l => l.Date, l => l.Times);
    var opened = schedules
      .Where(s => s.Record.Confirmed && s.Date.DayOfWeek == date.DayOfWeek)
      .OrderByDescending(s => s.Date)
      .Select(s => Missing(timing!, s.Record, direction, newest.GetValueOrDefault(s.Date)))
      // every train missing = not opened after all; too many = a bad answer, stored or not
      .Where(missing => missing.Count < trains.Length && missing.Count <= MissingTrains.MaxMissing)
      .Take(Dates)
      .ToArray();
    if (opened.Length < Dates)
      return [];
    return trains.Where(t => opened.Count(missing => missing.Contains(t)) >= MinMissing).ToArray();
  }

  // The list read last if it can be believed, else what was stored when the date opened
  private static HashSet<TimeOnly> Missing(TimingRecord timing, ScheduleRecord stored, TrainDirection direction, TimeOnly[]? list) =>
    list != null && MissingTrains.Believable(timing, list)
      ? timing.Timings.Except(list).ToHashSet()
      : (direction == TrainDirection.JToW ? stored.JToWExcluded : stored.WToJExcluded).Intersect(timing.Timings).ToHashSet();
}

public interface IWeekdaySalesService
{
  // the times of the timetable not to sell on that date; none for a date KTMB has opened
  Task<Result<TimeOnly[]>> NotSold(DateOnly date, TrainDirection direction);
}

public class WeekdaySalesService(
  IScheduleRepository schedules,
  ITimingRepository timings,
  IMissingTrainRepository lists
) : IWeekdaySalesService
{
  public Task<Result<TimeOnly[]>> NotSold(DateOnly date, TrainDirection direction) =>
    schedules
      .Latest()
      .ThenAwait(latest =>
        latest == null || latest >= date
          ? Task.FromResult<Result<TimeOnly[]>>(Array.Empty<TimeOnly>())
          : schedules
            .Range(latest.Value.AddDays(-WeekdaySales.LookBackDays), latest.Value)
            .ThenAwait(rows =>
              timings
                .Get(direction)
                .ThenAwait(timing =>
                  lists
                    .Lists()
                    .Then(
                      newest => WeekdaySales.NotSold(date, direction, timing?.Principal.Record, rows.ToArray(), newest),
                      Errors.MapNone
                    )
                )
            )
      );
}
