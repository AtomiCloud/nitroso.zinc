using App.Modules.Bookings.API.V1;
using CSharp_Result;
using Domain.Booking;
using Domain.Schedule;
using Domain.Timings;
using FluentAssertions;

namespace UnitTest.Bookings;

public class NotRunningBookingTests
{
  private static readonly DateOnly Released = new(2026, 12, 13);
  private static readonly DateOnly Unreleased = new(2027, 5, 1);
  private static readonly DateOnly NoRow = new(2027, 6, 1);
  private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
  private static readonly TimeOnly T1900 = new(19, 0);
  private static readonly TimeOnly T2015 = new(20, 15);
  private static readonly TimeOnly T2130 = new(21, 30);

  private static readonly SchedulePrincipal[] Schedules =
  [
    Row(Released, jToW: [T2015]),
    Row(Unreleased, jToW: [T1900, T2015, T2130], wToJ: [T1900, T2015]),
  ];

  private static SchedulePrincipal Row(DateOnly date, TimeOnly[]? jToW = null, TimeOnly[]? wToJ = null) =>
    new()
    {
      Date = date,
      Record = new ScheduleRecord { Confirmed = true, JToWExcluded = jToW ?? [], WToJExcluded = wToJ ?? [] },
    };

  private static WaitingBooking At(
    DateOnly date,
    TimeOnly time,
    TrainDirection direction = TrainDirection.JToW,
    int minute = 0
  ) =>
    new()
    {
      Id = Guid.NewGuid(),
      UserId = "u1",
      Date = date,
      Time = time,
      Direction = direction,
      Status = BookStatus.Pending,
      CreatedAt = new DateTime(2026, 11, 1, 0, minute, 0, DateTimeKind.Utc),
    };

  // the list never refunds or mails, so those parts are left out
  private static NotRunningBookingService Service(
    IWaitingBookingRepository waiting, ITimingRepository timings, IScheduleRepository schedules, params MissingTrain[] missing
  ) => Service(waiting, timings, schedules, 3, missing);

  // KTMB lists every train on so many other days
  private static NotRunningBookingService Service(
    IWaitingBookingRepository waiting, ITimingRepository timings, IScheduleRepository schedules, int others, params MissingTrain[] missing
  )
  {
    var evidence = new MemoryMissingTrains();
    evidence.Rows.AddRange(missing);
    foreach (var direction in Enum.GetValues<TrainDirection>())
      foreach (var i in new[] { 1, 2, 7 }.Take(others))
        evidence.Kept.Add(new TrainList { Date = Released.AddDays(i), Direction = direction, Times = [T1900, T2015, T2130], ReadAt = Now.UtcDateTime });
    return new NotRunningBookingService(waiting, timings, schedules, evidence, null!, null!, null!, null!, new FixedClock(Now));
  }

  private static async Task<NotRunningPage> List(WaitingBooking[] waiting, int limit = 50, int skip = 0, bool timetable = true)
  {
    var r = await Service(new Waiting(waiting), new Timings(timetable), new ScheduleRows(Schedules)).List(limit, skip);
    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    return r.SuccessOrDefault()!;
  }

  [Fact]
  public async Task Only_a_train_that_does_not_run_on_a_released_date_is_listed()
  {
    var gone = At(Released, T2015);
    var page = await List(
    [
      gone,
      At(Released, T1900),
      // the same time in the other direction runs
      At(Released, T2015, TrainDirection.WToJ),
      // every time excluded, or no row at all: not released yet, so still a normal pre-order
      At(Unreleased, T2015),
      At(NoRow, T2015),
    ]);

    page.Total.Should().Be(1);
    page.Items.Should().ContainSingle().Which.Booking.Id.Should().Be(gone.Id);
  }

  [Fact]
  public async Task A_time_outside_the_directions_timetable_is_listed_on_any_date()
  {
    var wrong = At(NoRow, T2130, TrainDirection.WToJ);
    (await List([wrong])).Items.Should().ContainSingle().Which.Booking.Id.Should().Be(wrong.Id);
  }

  [Fact]
  public async Task The_list_agrees_with_the_purchase_rule_for_every_slot()
  {
    var waiting =
      from date in new[] { Released, Unreleased, NoRow }
      from time in new[] { T1900, T2015, T2130 }
      from direction in new[] { TrainDirection.JToW, TrainDirection.WToJ }
      select At(date, time, direction);
    var all = waiting.ToArray();

    var expected = all.Where(b =>
        !BookingTimeslot.Runs(
          b.Direction,
          b.Time,
          Timings.For(b.Direction),
          Schedules.SingleOrDefault(s => s.Date == b.Date)?.Record
        )
      )
      .Select(b => b.Id);

    (await List(all)).Items.Select(b => b.Booking.Id).Should().BeEquivalentTo(expected);
  }

  [Fact]
  public async Task Pages_are_ordered_by_departure_then_purchase_and_total_counts_all()
  {
    var later = At(Released, T2015, minute: 2);
    var earlier = At(Released, T2015, minute: 1);
    var first = At(Released, new TimeOnly(5, 0), minute: 3);
    WaitingBooking[] all = [later, first, earlier];

    var one = await List(all, limit: 2);
    var two = await List(all, limit: 2, skip: 2);

    (one.Total, two.Total).Should().Be((3, 3));
    one.Items.Concat(two.Items).Select(b => b.Booking.Id).Should().Equal(first.Id, earlier.Id, later.Id);
  }

  [Fact]
  public async Task Without_a_timetable_only_the_days_exclusions_count()
  {
    var gone = At(Released, T2015);
    var page = await List([gone, At(NoRow, new TimeOnly(5, 0))], timetable: false);
    page.Items.Should().ContainSingle().Which.Booking.Id.Should().Be(gone.Id);
  }

  [Fact]
  public async Task Each_booking_says_what_is_known_and_when_it_could_be_refunded()
  {
    var since = Now.UtcDateTime.AddHours(-30);
    MissingTrain Missing(TimeOnly time, int reads) => new()
    {
      Date = Released, Direction = TrainDirection.JToW, Time = time, Since = since, LastReadAt = Now.UtcDateTime.AddHours(-1),
      LastCountedAt = Now.UtcDateTime.AddHours(-1), Reads = reads, Suspicious = false,
    };
    var due = At(Released, T2015);
    // KTMB does not list it, our schedule still does: shown, never refunded
    var disagrees = At(Released, T1900);
    var service = Service(new Waiting([due, disagrees]), new Timings(true), new ScheduleRows(Schedules), Missing(T2015, 5), Missing(T1900, 5));

    var page = (await service.List(50, 0)).SuccessOrDefault()!.ToRes(autoRefund: true);
    (page.AutoRefund, page.AdminMailNobody).Should().Be((true, false));
    new NotRunningPage { Total = 0, Items = [] }.ToRes(false, adminMailNobody: true).AdminMailNobody.Should().BeTrue();
    page.Items.Select(i => (i.Id, i.State, i.MissingSince, i.Reads, i.RefundFrom)).Should().Equal(
      (disagrees.Id, "ScheduleDisagrees", since, 5, null),
      (due.Id, "Due", since, 5, since.AddHours(24)));
    (await service.Due()).SuccessOrDefault().Should().Equal(due.Id);

    var none = (await List([due])).ToRes(autoRefund: false).Items.Single();
    (none.State, none.MissingSince, none.Reads, none.RefundFrom).Should().Be(("NoRecentReading", null, 0, null));

    // the same proof, but KTMB lists the time on too few other days, whatever our own schedule says
    var alone = Service(new Waiting([due]), new Timings(true), new ScheduleRows(Schedules), 2, Missing(T2015, 5));
    (await alone.List(50, 0)).SuccessOrDefault()!.ToRes(autoRefund: true).Items.Single().State.Should().Be("NotRegular");
    (await alone.Due()).SuccessOrDefault().Should().BeEmpty();
  }

  [Fact]
  public async Task Nothing_waiting_is_an_empty_page()
  {
    var page = await List([]);
    (page.Total, page.Items.Length).Should().Be((0, 0));
  }

  [Fact]
  public async Task A_failed_read_is_a_failure_not_an_empty_list()
  {
    var r = await Service(new Waiting([At(Released, T2015)]), new Timings(true), new ScheduleRows(null)).List(50, 0);
    r.IsFailure().Should().BeTrue();
  }

  [Fact]
  public void The_response_has_no_passenger_fields()
  {
    typeof(NotRunningBookingRes).GetProperties().Select(p => p.Name).Should()
      .BeEquivalentTo("Id", "UserId", "Date", "Time", "Direction", "Status", "CreatedAt",
        "State", "MissingSince", "Reads", "LastReadAt", "RefundFrom", "Weekly");

    var res = new NotRunningBooking
    {
      Booking = At(Released, T2015) with { Status = BookStatus.Recovering }, State = NotRunningState.BeingBought, Weekly = false, Evidence = null,
    }.ToRes();
    (res.Date, res.Time, res.Direction, res.Status).Should().Be(("13-12-2026", "20:15:00", "JToW", "Recovering"));
  }

  [Theory]
  [InlineData(null, null, true)]
  [InlineData(200, 0, true)]
  [InlineData(201, 0, false)]
  [InlineData(-1, 0, false)]
  [InlineData(50, -1, false)]
  public void Paging_is_capped(int? limit, int? skip, bool valid)
  {
    new NotRunningBookingQueryReqValidator()
      .Validate(new NotRunningBookingQueryReq(limit, skip)).IsValid.Should().Be(valid);
  }

  private sealed class Waiting(WaitingBooking[] rows) : IWaitingBookingRepository
  {
    public Task<Result<WaitingBooking[]>> List() => Task.FromResult<Result<WaitingBooking[]>>(rows);
  }

  private sealed class Timings(bool known) : ITimingRepository
  {
    public static TimingRecord For(TrainDirection direction) =>
      new() { Timings = direction == TrainDirection.JToW ? [T1900, T2015, T2130] : [T1900, T2015] };

    public Task<Result<Timing?>> Get(TrainDirection direction) =>
      Task.FromResult<Result<Timing?>>(
        known
          ? new Timing { Principal = new TimingPrincipal { Direction = direction, Record = For(direction) } }
          : (Timing?)null
      );

    public Task<Result<TimingPrincipal>> Update(TrainDirection direction, TimingRecord record) =>
      throw new NotSupportedException();
  }

  private sealed class ScheduleRows(SchedulePrincipal[]? rows) : IScheduleRepository
  {
    public Task<Result<IEnumerable<SchedulePrincipal>>> Range(DateOnly start, DateOnly end) =>
      Task.FromResult<Result<IEnumerable<SchedulePrincipal>>>(
        rows == null
          ? new Exception("no database")
          : rows.Where(s => s.Date >= start && s.Date <= end).ToArray()
      );

    public Task<Result<DateOnly?>> Latest() => throw new NotSupportedException();

    public Task<Result<Schedule?>> Get(DateOnly date) => throw new NotSupportedException();

    public Task<Result<SchedulePrincipal>> Update(DateOnly date, ScheduleRecord record) =>
      throw new NotSupportedException();

    public Task<Result<Unit>> BulkUpdate(IEnumerable<SchedulePrincipal> record) =>
      throw new NotSupportedException();

    public Task<Result<Unit?>> Delete(DateOnly date) => throw new NotSupportedException();
  }
}
