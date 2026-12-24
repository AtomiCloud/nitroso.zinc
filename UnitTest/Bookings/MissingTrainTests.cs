using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Schedule;
using Domain.Timings;
using FluentAssertions;

namespace UnitTest.Bookings;

// When a train counts as "KTMB does not run it", one guard per test.
public class MissingTrainTests
{
  internal static readonly DateOnly Day = new(2027, 1, 20);
  private static readonly DateTime T0 = new(2027, 1, 10, 0, 0, 0, DateTimeKind.Utc);
  internal static readonly TimeOnly[] Trains = Enumerable.Range(0, 10).Select(i => new TimeOnly(6 + i, 0)).ToArray();
  private static readonly TimeOnly Gone = Trains[3];
  private static readonly TimingRecord Timetable = new() { Timings = Trains };

  private static TrainReading Without(params TimeOnly[] gone) =>
    new() { Date = Day, Direction = TrainDirection.JToW, Times = Trains.Except(gone).ToArray() };

  // the readings, each `hours` after the start, folded in order
  private static MissingTrain[] Read(params (double Hours, TrainReading Reading)[] readings) =>
    readings.Aggregate(Array.Empty<MissingTrain>(), (known, r) => MissingTrains.After(known, r.Reading, Timetable, T0.AddHours(r.Hours)));

  private static bool Proven(double atHours, params (double, TrainReading)[] readings) =>
    Read(readings).SingleOrDefault(m => m.Time == Gone)?.Proven(T0.AddHours(atHours)) ?? false;

  [Fact]
  public void Missing_in_every_reading_for_a_day_is_proven()
  {
    Proven(24, (0, Without(Gone)), (6, Without(Gone)), (12, Without(Gone)), (18, Without(Gone)), (24, Without(Gone))).Should().BeTrue();
    Read((0, Without(Gone)), (12, Without(Gone)), (24, Without(Gone))).Should().ContainSingle()
      .Which.Should().Be(new MissingTrain
      {
        Date = Day, Direction = TrainDirection.JToW, Time = Gone, Since = T0, LastReadAt = T0.AddHours(24),
        LastCountedAt = T0.AddHours(24), Reads = 3, Suspicious = false,
      });
  }

  [Fact]
  public void The_day_is_measured_between_readings_not_until_now() =>
    Proven(30, (0, Without(Gone)), (12, Without(Gone)), (23.9, Without(Gone))).Should().BeFalse();

  [Fact]
  public void Two_readings_a_day_apart_are_not_enough() =>
    Proven(24, (0, Without(Gone)), (24, Without(Gone))).Should().BeFalse();

  [Fact]
  public void Readings_close_together_count_once()
  {
    Proven(24.2, (0, Without(Gone)), (24, Without(Gone)), (24.2, Without(Gone))).Should().BeFalse();
    // several in a row, each soon after the last, still add up once an hour has passed
    Read((0, Without(Gone)), (0.5, Without(Gone)), (1, Without(Gone)), (1.5, Without(Gone))).Single().Reads.Should().Be(2);
  }

  [Fact]
  public void One_reading_that_shows_the_train_starts_it_all_again()
  {
    Read((0, Without(Gone)), (12, Without(Gone)), (18, Without())).Should().BeEmpty();
    Proven(30, (0, Without(Gone)), (12, Without(Gone)), (18, Without()), (24, Without(Gone)), (27, Without(Gone)), (30, Without(Gone)))
      .Should().BeFalse();
  }

  [Fact]
  public void An_empty_or_foreign_list_changes_nothing()
  {
    var before = Read((0, Without(Gone)), (6, Without(Gone)));
    foreach (var times in new TimeOnly[][] { [], [new(3, 33)] })
      MissingTrains.After(before, Without() with { Times = times }, Timetable, T0.AddHours(12)).Should().Equal(before);
    MissingTrains.After(before, Without(), null, T0.AddHours(12)).Should().Equal(before);
  }

  [Fact]
  public void Four_missing_at_once_is_believed_five_is_not()
  {
    Read((0, Without(Trains[..4]))).Should().HaveCount(4);
    Read((0, Without(Trains[..5]))).Should().BeEmpty();
  }

  [Fact]
  public void Too_many_missing_blocks_a_proven_train_until_a_good_reading()
  {
    (double, TrainReading)[] proven = [(0, Without(Gone)), (12, Without(Gone)), (24, Without(Gone))];
    var bad = Trains[..5];
    Proven(25, proven).Should().BeTrue();
    Proven(25, [.. proven, (25, Without(bad))]).Should().BeFalse();
    // it adds no evidence either
    Read([.. proven, (25, Without(bad))]).Single().Should().Be(Read(proven).Single() with { Suspicious = true });
    Proven(26, [.. proven, (25, Without(bad)), (26, Without(Gone))]).Should().BeTrue();
  }

  [Fact]
  public void A_train_shown_in_an_answer_with_too_many_missing_is_not_missing() =>
    Read((0, Without(Gone)), (6, Without(Trains[4..9]))).Should().BeEmpty();

  [Fact]
  public void A_long_silence_starts_the_count_again()
  {
    Proven(73, (0, Without(Gone)), (72, Without(Gone)), (73, Without(Gone))).Should().BeFalse();
    Read((0, Without(Gone)), (24.1, Without(Gone))).Single().Reads.Should().Be(1);
  }

  [Fact]
  public void Old_evidence_proves_nothing()
  {
    (double, TrainReading)[] proven = [(0, Without(Gone)), (12, Without(Gone)), (24, Without(Gone))];
    Proven(36, proven).Should().BeTrue();
    Proven(36.1, proven).Should().BeFalse();
  }

  // ---- the booking on top of the evidence

  private static readonly MissingTrain Good = Read((0, Without(Gone)), (12, Without(Gone)), (24, Without(Gone))).Single();
  private static readonly ScheduleRecord Excluded = new() { Confirmed = true, JToWExcluded = [Gone], WToJExcluded = [] };
  private static readonly ScheduleRecord Runs = Excluded with { JToWExcluded = [] };
  private static readonly ScheduleRecord Unreleased = Excluded with { JToWExcluded = Trains };

  private static NotRunningState? State(BookStatus status = BookStatus.Pending, ScheduleRecord? schedule = null, MissingTrain? evidence = null,
    double at = 25, bool noEvidence = false, bool noRow = false) =>
    NotRunningRule.Of(status, Day, Gone, TrainDirection.JToW, Timetable, noRow ? null : schedule ?? Excluded,
      noEvidence ? null : evidence ?? Good, T0.AddHours(at));

  [Fact]
  public void Only_a_pending_booking_with_good_evidence_on_a_train_our_schedule_also_leaves_out_is_due()
  {
    State().Should().Be(NotRunningState.Due);
    State(status: BookStatus.Buying).Should().Be(NotRunningState.BeingBought);
    State(status: BookStatus.Recovering).Should().Be(NotRunningState.BeingBought);
    State(schedule: Runs).Should().Be(NotRunningState.ScheduleDisagrees);
    // KTMB has not released the date, or we know nothing about it
    State(schedule: Unreleased).Should().Be(NotRunningState.ScheduleDisagrees);
    State(noRow: true).Should().Be(NotRunningState.ScheduleDisagrees);
    State(noEvidence: true).Should().Be(NotRunningState.NoRecentReading);
    State(at: 40).Should().Be(NotRunningState.NoRecentReading);
    State(evidence: Good with { Suspicious = true }).Should().Be(NotRunningState.TooManyMissing);
    State(evidence: Good with { Reads = 2 }).Should().Be(NotRunningState.Counting);
    State(schedule: Runs, noEvidence: true).Should().BeNull();
  }

  [Fact]
  public void A_train_that_has_left_is_never_due()
  {
    var departure = BookingPurchaseTiming.DepartureUtc(Day, Gone);
    NotRunningState? At(DateTime now) => NotRunningRule.Of(BookStatus.Pending, Day, Gone, TrainDirection.JToW, Timetable, Excluded,
      Good with { Since = now.AddDays(-2), LastReadAt = now.AddHours(-1) }, now);
    At(departure.AddMinutes(-1)).Should().Be(NotRunningState.Due);
    At(departure).Should().Be(NotRunningState.Departed);
  }

  // ---- which readings are taken at all

  [Fact]
  public async Task Readings_of_today_or_earlier_in_Singapore_are_not_taken_and_old_rows_go()
  {
    var repo = new MemoryMissingTrains();
    var clock = new FixedClock(new DateTimeOffset(2027, 1, 19, 15, 59, 0, TimeSpan.Zero)); // still the 19th in Singapore
    var service = new TrainReadingService(repo, new FixedTimings(), new Straight(), clock);
    var reading = Without(Gone);
    (await service.Record([reading with { Date = Day.AddDays(-1) }, reading])).IsSuccess().Should().BeTrue();
    repo.Rows.Should().ContainSingle().Which.Date.Should().Be(Day);

    clock.Now = clock.Now.AddMinutes(1); // the 20th: today's trains leave the list one by one
    (await service.Record([reading with { Times = Trains[5..] }])).IsSuccess().Should().BeTrue();
    repo.Rows.Should().ContainSingle().Which.LastReadAt.Should().Be(new DateTime(2027, 1, 19, 15, 59, 0));
    clock.Now = clock.Now.AddDays(1);
    (await service.Record([])).IsSuccess().Should().BeTrue();
    repo.Rows.Should().BeEmpty();
  }

  [Fact]
  public async Task Each_direction_is_kept_apart()
  {
    var repo = new MemoryMissingTrains();
    var service = new TrainReadingService(repo, new FixedTimings(), new Straight(), new FixedClock(T0));
    await service.Record([Without(Gone), Without(Trains[7]) with { Direction = TrainDirection.WToJ }]);
    await service.Record([Without()]);
    repo.Rows.Should().ContainSingle().Which.Should().Match<MissingTrain>(m => m.Direction == TrainDirection.WToJ && m.Time == Trains[7]);
  }
}

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
  public DateTimeOffset Now { get; set; } = now;
  public override DateTimeOffset GetUtcNow() => this.Now;
}

internal sealed class Straight : ITransactionManager
{
  public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) => func();
}

internal sealed class FixedTimings : ITimingRepository
{
  public Task<Result<Timing?>> Get(TrainDirection direction) =>
    Task.FromResult<Result<Timing?>>(new Timing
    {
      Principal = new TimingPrincipal { Direction = direction, Record = new TimingRecord { Timings = MissingTrainTests.Trains } },
    });

  public Task<Result<TimingPrincipal>> Update(TrainDirection direction, TimingRecord record) => throw new NotSupportedException();
}

internal sealed class MemoryMissingTrains : IMissingTrainRepository
{
  public List<MissingTrain> Rows { get; } = [];

  public Task<Result<MissingTrain[]>> List() => Task.FromResult<Result<MissingTrain[]>>(this.Rows.ToArray());

  public Task<Result<MissingTrain[]>> Of(DateOnly date, TrainDirection direction) =>
    Task.FromResult<Result<MissingTrain[]>>(this.Rows.Where(r => r.Date == date && r.Direction == direction).ToArray());

  public Task<Result<Unit>> Replace(DateOnly date, TrainDirection direction, MissingTrain[] trains)
  {
    this.Rows.RemoveAll(r => r.Date == date && r.Direction == direction);
    this.Rows.AddRange(trains);
    return Task.FromResult<Result<Unit>>(new Unit());
  }

  public Task<Result<Unit>> DeleteBefore(DateOnly date)
  {
    this.Rows.RemoveAll(r => r.Date < date);
    return Task.FromResult<Result<Unit>>(new Unit());
  }
}
