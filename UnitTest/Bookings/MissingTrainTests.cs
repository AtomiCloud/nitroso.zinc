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
    double at = 25, bool noEvidence = false, bool noRow = false, TrainPattern pattern = TrainPattern.OneOff) =>
    NotRunningRule.Of(status, Day, Gone, TrainDirection.JToW, Timetable, noRow ? null : schedule ?? Excluded,
      noEvidence ? null : evidence ?? Good, pattern, T0.AddHours(at));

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
    State(pattern: Unknown).Should().Be(NotRunningState.NotRegular);
    State(pattern: Weekly).Should().Be(NotRunningState.Due);
    State(pattern: Weekly, evidence: Good with { Reads = 2 }).Should().Be(NotRunningState.Counting);
    State(schedule: Runs, noEvidence: true).Should().BeNull();
  }

  // ---- "KTMB cancelled it" is only true for a train KTMB otherwise runs

  // KTMB's list for the day so many days from Day, read a while ago
  private static TrainList On(int days, params TimeOnly[] gone) =>
    new() { Date = Day.AddDays(days), Direction = TrainDirection.JToW, Times = Trains.Except(gone).ToArray(), ReadAt = T0.AddHours(-1) };

  private static TrainPattern Pattern(TimeOnly time, params TrainList[] lists) =>
    TrainPatterns.Of(Day, time, TrainDirection.JToW, Timetable, lists, new DateTimeOffset(T0));

  private const TrainPattern OneOff = TrainPattern.OneOff, Weekly = TrainPattern.Weekly, Unknown = TrainPattern.Unknown;

  [Fact]
  public void A_train_is_missing_when_KTMB_lists_it_on_three_other_days()
  {
    Pattern(Gone, On(-2), On(1), On(7)).Should().Be(OneOff);
    Pattern(Gone, On(1), On(2), On(56), On(7)).Should().Be(OneOff);
    Pattern(Gone, On(1), On(7)).Should().Be(Unknown, "only two");
    Pattern(Gone, On(1), On(7), On(3, Gone)).Should().Be(Unknown, "the third list does not have it");
    Pattern(Gone, On(1), On(2), On(3)).Should().Be(OneOff, "no other such weekday was read, so nothing says weekly");
  }

  [Fact]
  public void A_train_that_does_not_run_on_that_weekday_is_told_apart()
  {
    // three weeks: missing on Day's weekday every time, listed on the six others
    var lists = Enumerable.Range(1, 21).Select(n => n % 7 == 0 ? On(n, Gone) : On(n)).ToArray();
    Pattern(Gone, [On(0, Gone), .. lists]).Should().Be(Weekly);
    // missing on another weekday says nothing about this one
    Pattern(Gone, On(1), On(2), On(7), On(3, Gone)).Should().Be(OneOff);
    // a list for that weekday that nobody believes says nothing either; four missing is still believed
    Pattern(Gone, On(1), On(2), On(3), On(7) with { Times = [] }).Should().Be(OneOff);
    Pattern(Gone, On(1), On(2), On(3), On(7) with { Times = [new TimeOnly(5, 55)] }).Should().Be(OneOff);
    Pattern(Gone, On(1), On(2), On(3), On(7, Trains[3..8])).Should().Be(OneOff);
    Pattern(Gone, On(1), On(2), On(3), On(7, Trains[3..7])).Should().Be(Weekly);
    // also when the whole timetable is no longer than what one bad day may miss
    TrainPatterns.Of(Day, Gone, TrainDirection.JToW, new TimingRecord { Timings = Trains[..4] },
      [On(1), On(2), On(3), On(7) with { Times = [] }], new DateTimeOffset(T0)).Should().Be(OneOff);
    // around a holiday it does run on that weekday: still weekly
    Pattern(Gone, [.. lists, On(28), On(35)]).Should().Be(Weekly);
    // nothing is known of the pattern on too few days
    Pattern(Gone, On(1), On(2), On(7, Gone)).Should().Be(Unknown);
  }

  [Fact]
  public void A_time_KTMB_never_listed_is_never_called_cancelled()
  {
    var lists = Enumerable.Range(1, 40).Select(n => On(n)).ToArray();
    Pattern(new TimeOnly(5, 55), lists).Should().Be(Unknown);
    Pattern(Gone, Enumerable.Range(1, 40).Select(n => On(n, Gone)).ToArray()).Should().Be(Unknown);
    Pattern(Gone).Should().Be(Unknown, "nothing was read");
  }

  [Fact]
  public void Only_lists_that_say_something_about_this_train_count()
  {
    TrainList one = On(1), two = On(2), week = On(7);
    Pattern(Gone, one, two, week).Should().Be(OneOff);
    Pattern(Gone, one, week, On(0)).Should().Be(Unknown, "the day itself");
    Pattern(Gone, one, week, On(57)).Should().Be(Unknown, "too far away");
    Pattern(Gone, one, week, two with { Direction = TrainDirection.WToJ }).Should().Be(Unknown, "the other direction");
    Pattern(Gone, one, week, two with { ReadAt = T0.AddHours(-24) }).Should().Be(OneOff);
    Pattern(Gone, one, week, two with { ReadAt = T0.AddHours(-24).AddSeconds(-1) }).Should().Be(Unknown, "read too long ago");
    Pattern(Gone, one, week, two with { Times = [] }).Should().Be(Unknown, "an empty answer");
    // and neither may the same things make a cancelled train look weekly
    Pattern(Gone, one, two, week, On(14, Gone) with { Direction = TrainDirection.WToJ }, On(63, Gone), On(0, Gone),
      On(21, Gone) with { ReadAt = T0.AddHours(-25) }).Should().Be(OneOff);
  }

  [Fact]
  public void A_day_that_has_begun_in_Singapore_does_not_count()
  {
    // 15:59 UTC on the 18th is still the 18th in Singapore, a minute later it is the 19th
    var before = new DateTimeOffset(2027, 1, 18, 15, 59, 0, TimeSpan.Zero);
    TrainList[] lists = [.. new[] { On(-1), On(1), On(7) }.Select(l => l with { ReadAt = before.UtcDateTime })];
    TrainPatterns.Of(Day, Gone, TrainDirection.JToW, Timetable, lists, before).Should().Be(OneOff);
    TrainPatterns.Of(Day, Gone, TrainDirection.JToW, Timetable, lists, before.AddMinutes(1)).Should().Be(Unknown);
  }

  [Fact]
  public void A_train_that_has_left_is_never_due()
  {
    var departure = BookingPurchaseTiming.DepartureUtc(Day, Gone);
    NotRunningState? At(DateTime now) => NotRunningRule.Of(BookStatus.Pending, Day, Gone, TrainDirection.JToW, Timetable, Excluded,
      Good with { Since = now.AddDays(-2), LastReadAt = now.AddHours(-1) }, OneOff, now);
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
    repo.Kept.Should().ContainSingle().Which.Date.Should().Be(Day);

    clock.Now = clock.Now.AddMinutes(1); // the 20th: today's trains leave the list one by one
    (await service.Record([reading with { Times = Trains[5..] }])).IsSuccess().Should().BeTrue();
    repo.Rows.Should().ContainSingle().Which.LastReadAt.Should().Be(new DateTime(2027, 1, 19, 15, 59, 0));
    clock.Now = clock.Now.AddDays(1);
    (await service.Record([])).IsSuccess().Should().BeTrue();
    repo.Rows.Should().BeEmpty();
    repo.Kept.Should().BeEmpty();
  }

  [Fact]
  public async Task The_newest_list_is_kept_as_KTMB_gave_it_even_when_it_proves_nothing_missing()
  {
    var repo = new MemoryMissingTrains();
    var service = new TrainReadingService(repo, new FixedTimings(), new Straight(), new FixedClock(T0));
    var extra = new TimeOnly(5, 55); // not in our timetable
    await service.Record([Without() with { Times = [Trains[1], extra, Trains[0], Trains[0]] }]);
    repo.Rows.Should().BeEmpty("too many are missing to be believed");
    var kept = repo.Kept.Should().ContainSingle().Which;
    (kept.Date, kept.Direction, kept.ReadAt).Should().Be((Day, TrainDirection.JToW, T0));
    kept.Times.Should().BeEquivalentTo([Trains[0], Trains[1], extra]).And.BeInAscendingOrder();
    await service.Record([Without() with { Times = [] }]);
    repo.Kept.Should().ContainSingle().Which.Times.Should().BeEmpty();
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
  public List<TrainList> Kept { get; } = [];

  public Task<Result<TrainList[]>> Lists() => Task.FromResult<Result<TrainList[]>>(this.Kept.ToArray());

  public Task<Result<Unit>> StoreList(TrainList list)
  {
    this.Kept.RemoveAll(l => l.Date == list.Date && l.Direction == list.Direction);
    this.Kept.Add(list);
    return Task.FromResult<Result<Unit>>(new Unit());
  }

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
    this.Kept.RemoveAll(l => l.Date < date);
    return Task.FromResult<Result<Unit>>(new Unit());
  }
}
