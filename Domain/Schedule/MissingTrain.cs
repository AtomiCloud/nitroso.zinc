using CSharp_Result;
using Domain.Timings;

namespace Domain.Schedule;

// One successful look at KTMB's list for a released date and direction: every
// departure it showed. Reported as read; what to believe is decided here.
public record TrainReading
{
  public required DateOnly Date { get; init; }

  public required TrainDirection Direction { get; init; }

  public required IEnumerable<TimeOnly> Times { get; init; }
}

// KTMB's newest list for a date and direction, exactly as it was read
public record TrainList
{
  public required DateOnly Date { get; init; }

  public required TrainDirection Direction { get; init; }

  public required TimeOnly[] Times { get; init; }

  public required DateTime ReadAt { get; init; }
}

// A timetable train KTMB does not list, and how well that is established
public record MissingTrain
{
  public required DateOnly Date { get; init; }

  public required TrainDirection Direction { get; init; }

  public required TimeOnly Time { get; init; }

  // the first of an unbroken row of readings without it
  public required DateTime Since { get; init; }

  // the last believable reading without it
  public required DateTime LastReadAt { get; init; }

  // the last one that added to Reads (readings close together count once)
  public required DateTime LastCountedAt { get; init; }

  public required int Reads { get; init; }

  // the newest reading of this date and direction missed too many trains at once
  public required bool Suspicious { get; init; }

  public bool Proven(DateTime now) =>
    !this.Suspicious && this.Fresh(now) && this.Reads >= MissingTrains.MinReads && this.LastReadAt - this.Since >= MissingTrains.MinAge;

  public bool Fresh(DateTime now) => now - this.LastReadAt <= MissingTrains.MaxAge;
}

public static class MissingTrains
{
  public static readonly TimeSpan MinAge = TimeSpan.FromHours(24);
  public const int MinReads = 3;

  // more missing than this in one reading is a bad answer, not a timetable
  public const int MaxMissing = 4;

  // readings closer together than this count once
  public static readonly TimeSpan CountGap = TimeSpan.FromHours(1);

  // a longer silence starts the count again
  public static readonly TimeSpan MaxGap = TimeSpan.FromHours(24);

  // evidence older than this proves nothing about today
  public static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);

  // Whether a list can say that a train does not run: not when it is empty, not
  // our timetable at all, or misses too many trains.
  public static bool Believable(TimingRecord? timetable, IReadOnlyCollection<TimeOnly> listed)
  {
    var trains = timetable?.Timings.ToArray() ?? [];
    return trains.Any(listed.Contains) && trains.Count(t => !listed.Contains(t)) <= MaxMissing;
  }

  // What is known about one date and direction after a reading. A train the
  // reading shows is never missing any more, however bad the rest of it is.
  public static MissingTrain[] After(
    IReadOnlyCollection<MissingTrain> known,
    TrainReading reading,
    TimingRecord? timetable,
    DateTime now
  )
  {
    var listed = reading.Times.ToHashSet();
    var trains = timetable?.Timings.ToArray() ?? [];
    // empty, or not our timetable at all: it says nothing
    if (!trains.Any(listed.Contains))
      return known.ToArray();

    var missing = trains.Where(t => !listed.Contains(t)).ToArray();
    var before = known.ToDictionary(k => k.Time);
    if (missing.Length > MaxMissing)
      return missing
        .Where(before.ContainsKey)
        .Select(t => before[t] with { Suspicious = true })
        .ToArray();

    return missing
      .Select(t =>
        before.TryGetValue(t, out var k) && now - k.LastReadAt <= MaxGap
          ? Again(k, now)
          : new MissingTrain
          {
            Date = reading.Date,
            Direction = reading.Direction,
            Time = t,
            Since = now,
            LastReadAt = now,
            LastCountedAt = now,
            Reads = 1,
            Suspicious = false,
          }
      )
      .ToArray();
  }

  private static MissingTrain Again(MissingTrain k, DateTime now)
  {
    var counts = now - k.LastCountedAt >= CountGap;
    return k with
    {
      LastReadAt = now,
      LastCountedAt = counts ? now : k.LastCountedAt,
      Reads = k.Reads + (counts ? 1 : 0),
      Suspicious = false,
    };
  }
}

public interface IMissingTrainRepository
{
  Task<Result<MissingTrain[]>> List();

  Task<Result<MissingTrain[]>> Of(DateOnly date, TrainDirection direction);

  // everything known about one date and direction, replaced
  Task<Result<Unit>> Replace(DateOnly date, TrainDirection direction, MissingTrain[] trains);

  // the newest list read for each date and direction
  Task<Result<TrainList[]>> Lists();

  Task<Result<Unit>> StoreList(TrainList list);

  // missing trains and lists
  Task<Result<Unit>> DeleteBefore(DateOnly date);
}

public interface ITrainReadingService
{
  Task<Result<Unit>> Record(IEnumerable<TrainReading> readings);
}

public class TrainReadingService(
  IMissingTrainRepository repo,
  ITimingRepository timings,
  ITransactionManager transaction,
  TimeProvider? timeProvider = null
) : ITrainReadingService
{
  private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

  public Task<Result<Unit>> Record(IEnumerable<TrainReading> readings) =>
    transaction.Start<Unit>(async () =>
    {
      var now = this.clock.GetUtcNow().UtcDateTime;
      var today = DateOnly.FromDateTime(now.AddHours(8)); // Singapore
      var cleaned = await repo.DeleteBefore(today);
      if (cleaned.IsFailure())
        return cleaned;

      foreach (var reading in readings)
      {
        // KTMB no longer lists today's trains once they have left
        if (reading.Date <= today)
          continue;
        var r = await repo.Of(reading.Date, reading.Direction)
          .ThenAwait(known =>
            timings
              .Get(reading.Direction)
              .ThenAwait(t =>
                repo.Replace(
                  reading.Date,
                  reading.Direction,
                  MissingTrains.After(known, reading, t?.Principal.Record, now)
                )
              )
          )
          .ThenAwait(_ =>
            repo.StoreList(
              new TrainList
              {
                Date = reading.Date,
                Direction = reading.Direction,
                Times = reading.Times.Distinct().Order().ToArray(),
                ReadAt = now,
              }
            )
          );
        if (r.IsFailure())
          return r;
      }
      return new Unit();
    });
}
