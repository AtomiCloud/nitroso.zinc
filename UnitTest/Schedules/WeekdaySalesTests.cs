using System.Security.Claims;
using App.Error.V1;
using App.Modules.Bookings.API.V1;
using App.Modules.Schedules;
using App.Modules.Schedules.API.V1;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Passenger;
using Domain.Schedule;
using Domain.Timings;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Bookings;
using UnitTest.Withdrawals;

namespace UnitTest.Schedules;

public class WeekdaySalesTests
{
  private static readonly TimeOnly[] Trains = MissingTrainTests.Trains;
  private static readonly TimeOnly Gone = Trains[3];
  private static readonly TimingRecord Timetable = new() { Timings = Trains };
  // a Monday some two months from now, because a purchase is checked against the real clock
  private static readonly DateOnly Monday = NextMonday(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(60));
  private static readonly DateOnly Last = Monday.AddDays(-17); // in this test the last date KTMB has opened, a Friday

  private static DateOnly NextMonday(DateOnly d) => d.DayOfWeek == DayOfWeek.Monday ? d : NextMonday(d.AddDays(1));

  private static SchedulePrincipal Row(DateOnly date, TimeOnly[]? jToW = null, TimeOnly[]? wToJ = null, bool confirmed = true) =>
    new() { Date = date, Record = new ScheduleRecord { Confirmed = confirmed, JToWExcluded = jToW ?? [], WToJExcluded = wToJ ?? [] } };

  // every day of the 12 weeks up to Last; the n-th last Monday (0 = the last one) lacks what `gone` says
  private static SchedulePrincipal[] Opened(Func<int, TimeOnly[]> gone) =>
    Enumerable.Range(0, 84).Select(n => Last.AddDays(-n))
      .Select(d => Row(d, d.DayOfWeek == DayOfWeek.Monday ? gone((Last.DayNumber - d.DayNumber) / 7) : []))
      .ToArray();

  private static TimeOnly[] NotSold(SchedulePrincipal[] rows, DateOnly? date = null, TrainDirection direction = TrainDirection.JToW,
    TimingRecord? timing = null, params TrainList[] lists) => WeekdaySales.NotSold(date ?? Monday, direction, timing ?? Timetable, rows, lists);

  private static TrainList List(DateOnly date, params TimeOnly[] gone) =>
    new() { Date = date, Direction = TrainDirection.JToW, Times = Trains.Except(gone).ToArray(), ReadAt = DateTime.UnixEpoch };

  [Fact]
  public void A_train_missing_on_four_of_the_last_eight_such_weekdays_is_not_sold()
  {
    NotSold(Opened(_ => [Gone])).Should().Equal(Gone);
    // spread, as after a month of moved holidays
    NotSold(Opened(n => n is 1 or 3 or 5 or 7 ? [Gone] : [])).Should().Equal(Gone);
    NotSold(Opened(n => n is 1 or 3 or 5 ? [Gone] : [])).Should().BeEmpty("only three");
    NotSold(Opened(n => n is 1 or 3 or 5 or 8 or 9 ? [Gone] : [])).Should().BeEmpty("the ninth last and older do not count");
    NotSold(Opened(_ => [Gone, Trains[7]])).Should().Equal(Gone, Trains[7]);
  }

  [Fact]
  public void Only_that_weekday_and_direction()
  {
    var rows = Opened(_ => [Gone]);
    for (var d = 1; d < 7; d++) NotSold(rows, Monday.AddDays(d)).Should().BeEmpty();
    NotSold(rows, direction: TrainDirection.WToJ).Should().BeEmpty();
    NotSold(rows.Select(r => Row(r.Date, [], r.Record.JToWExcluded.ToArray())).ToArray(), direction: TrainDirection.WToJ).Should().Equal(Gone);
  }

  [Fact]
  public void A_date_KTMB_has_opened_follows_its_own_list_only()
  {
    var rows = Opened(_ => [Gone]);
    NotSold([.. rows, Row(Monday)]).Should().BeEmpty();
    // a hole between opened dates: nothing is known, so it is sold
    NotSold([.. rows, Row(Monday.AddDays(1))]).Should().BeEmpty();
  }

  [Fact]
  public void Too_little_known_means_sold()
  {
    var rows = Opened(_ => [Gone]);
    NotSold([]).Should().BeEmpty();
    NotSold(rows.Where(r => r.Date > Last.AddDays(-49)).ToArray()).Should().BeEmpty("only seven Mondays");
    NotSold(rows.Where(r => r.Date > Last.AddDays(-56)).ToArray()).Should().Equal(Gone);
    NotSold(rows, timing: new TimingRecord { Timings = [] }).Should().BeEmpty();
    WeekdaySales.NotSold(Monday, TrainDirection.JToW, null, rows, []).Should().BeEmpty();
    NotSold(rows.Select(r => r with { Record = r.Record with { Confirmed = false } }).ToArray()).Should().BeEmpty();
    // every train missing = KTMB had not opened that date
    NotSold(Opened(_ => Trains)).Should().BeEmpty();
    // no train of ours: nothing to refuse
    NotSold(Opened(_ => [new TimeOnly(5, 55)])).Should().BeEmpty();
  }

  [Fact]
  public void The_newest_list_counts_before_what_was_stored_unless_it_is_a_bad_answer()
  {
    var mondays = Enumerable.Range(0, 8).Select(n => Monday.AddDays(-21 - 7 * n)).ToArray();
    // KTMB put the train back on five of them
    NotSold(Opened(_ => [Gone]), lists: mondays[..5].Select(d => List(d)).ToArray()).Should().BeEmpty();
    NotSold(Opened(_ => [Gone]), lists: mondays[..4].Select(d => List(d)).ToArray()).Should().Equal(Gone);
    // or took it off on four
    NotSold(Opened(_ => []), lists: mondays[..4].Select(d => List(d, Gone)).ToArray()).Should().Equal(Gone);
    // five trains gone at once, or none listed at all: not believed
    NotSold(Opened(_ => []), lists: mondays.Select(d => List(d, Trains[3..8])).ToArray()).Should().BeEmpty();
    NotSold(Opened(_ => []), lists: mondays.Select(d => List(d, Trains)).ToArray()).Should().BeEmpty();
    // then what was stored for that day counts
    NotSold(Opened(_ => [Gone]), lists: mondays.Select(d => List(d, Trains[3..8])).ToArray()).Should().Equal(Gone);
    NotSold(Opened(_ => [Gone]), lists: mondays.Select(d => List(d, Trains)).ToArray()).Should().Equal(Gone);
    // the other direction's list says nothing
    NotSold(Opened(_ => [Gone]), lists: mondays.Select(d => List(d) with { Direction = TrainDirection.WToJ }).ToArray()).Should().Equal(Gone);
  }

  [Fact]
  public void A_stored_row_that_lacks_too_many_trains_is_not_believed_either()
  {
    NotSold(Opened(_ => Trains[2..8])).Should().BeEmpty("six of ten missing is a bad answer");
    NotSold(Opened(_ => Trains[1..])).Should().BeEmpty("a time added to the timetable after the day was stored as not opened");
    NotSold(Opened(_ => Trains[2..7])).Should().BeEmpty("five is one too many");
    NotSold(Opened(_ => Trains[2..6])).Should().Equal(Trains[2..6]);
    // also when the whole timetable is no longer than what one bad day may miss
    NotSold(Opened(_ => Trains), timing: new TimingRecord { Timings = Trains[..4] }).Should().BeEmpty();
    // such a day is passed over, and an older one counts instead
    NotSold(Opened(n => n < 2 ? Trains[2..8] : n < 6 ? [Gone] : [])).Should().Equal(Gone);
    NotSold(Opened(n => n < 2 ? Trains[2..8] : n < 5 ? [Gone] : [])).Should().BeEmpty();
  }

  // ---- behind the switch, over the stored rows

  private sealed class Rows(SchedulePrincipal[]? rows) : IScheduleRepository
  {
    public int Reads { get; private set; }
    public int Ranges { get; private set; }

    public Task<Result<DateOnly?>> Latest()
    {
      this.Reads++;
      return Task.FromResult<Result<DateOnly?>>(rows == null ? new Exception("no database") : rows.Max(r => (DateOnly?)r.Date));
    }

    public Task<Result<IEnumerable<SchedulePrincipal>>> Range(DateOnly start, DateOnly end)
    {
      this.Ranges++;
      return Task.FromResult<Result<IEnumerable<SchedulePrincipal>>>(rows!.Where(r => r.Date >= start && r.Date <= end).ToArray());
    }

    public Task<Result<Schedule?>> Get(DateOnly date) =>
      Task.FromResult<Result<Schedule?>>(rows!.Where(r => r.Date == date).Select(r => new Schedule { Principal = r }).SingleOrDefault());
    public Task<Result<SchedulePrincipal>> Update(DateOnly date, ScheduleRecord record) => throw new NotSupportedException();
    public Task<Result<Unit>> BulkUpdate(IEnumerable<SchedulePrincipal> record) => throw new NotSupportedException();
    public Task<Result<Unit?>> Delete(DateOnly date) => throw new NotSupportedException();
  }

  private static WeekdaySalesGuard Guard(Rows rows, bool stop = true) =>
    new(new WeekdaySalesService(rows, new FixedTimings(), new MemoryMissingTrains()),
      new AutoReconcileKit.Monitor<AppOption>(new AppOption { WeekdaySales = new WeekdaySalesOption { Stop = stop } }),
      NullLogger<WeekdaySalesGuard>.Instance);

  private static BookingRecord Trip(TimeOnly time, DateOnly? date = null) => new()
  {
    Date = date ?? Monday, Time = time, Direction = TrainDirection.JToW,
    Passenger = new PassengerRecord { FullName = "A", Gender = PassengerGender.F, PassportExpiry = new DateOnly(2035, 1, 1), PassportNumber = "K1" },
  };

  [Fact]
  public async Task A_purchase_of_such_a_train_is_refused_with_its_own_reason_and_others_go_through()
  {
    var guard = Guard(new Rows(Opened(_ => [Gone])));
    var refused = (await guard.Validate(Trip(Gone))).FailureOrDefault();
    refused.Should().BeOfType<InvalidBookingOperationException>().Which.Message
      .Should().Be($"KTMB does not run the {Gone:HH\\:mm} JToW train on Mondays");
    (await guard.Validate(Trip(Trains[4]))).IsSuccess().Should().BeTrue();
    (await guard.Validate(Trip(Gone, Monday.AddDays(1)))).IsSuccess().Should().BeTrue();

    var opened = new Rows(Opened(_ => [Gone]));
    (await Guard(opened).Validate(Trip(Gone, Last))).IsSuccess().Should().BeTrue("an opened date is not this rule's business");
    opened.Ranges.Should().Be(0, "so the weeks before it are not read");
  }

  [Fact]
  public async Task Off_nothing_is_read_and_everything_is_sold()
  {
    new AppOption().WeekdaySales.Stop.Should().BeFalse();
    var rows = new Rows(Opened(_ => [Gone]));
    (await Guard(rows, stop: false).Validate(Trip(Gone))).IsSuccess().Should().BeTrue();
    (await Guard(rows, stop: false).Mark(Row(Monday))).JToWNotSold.Should().BeNull();
    rows.Reads.Should().Be(0);
  }

  [Fact]
  public async Task When_it_cannot_be_read_everything_is_sold()
  {
    (await Guard(new Rows(null)).Validate(Trip(Gone))).IsSuccess().Should().BeTrue();
    (await Guard(new Rows([])).Validate(Trip(Gone))).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public async Task The_day_says_which_times_are_not_sold_and_keeps_its_stored_row()
  {
    var day = Row(Monday, confirmed: false);
    var res = await Guard(new Rows(Opened(_ => [Gone]))).Mark(day);
    res.JToWNotSold.Should().Equal(Gone.ToString("HH:mm:ss"));
    res.WToJNotSold.Should().BeEmpty();
    (res.Confirmed, res.JToWExcluded.Length, res.WToJExcluded.Length).Should().Be((false, 0, 0));
    (await Guard(new Rows(Opened(_ => []))).Mark(day)).JToWNotSold.Should().BeNull();
  }

  // ---- the two endpoints that must ask

  private sealed class Admin : IAuthHelper
  {
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => true;
    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => true;
    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => [AuthRoles.Admin];
    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }

  // the controller with these parts; whatever else it wants is left out, so touching it would fail
  private static T Controller<T>(params object[] parts) where T : ControllerBase
  {
    var ctor = typeof(T).GetConstructors().Single();
    var controller = (T)ctor.Invoke(ctor.GetParameters().Select(p =>
      parts.FirstOrDefault(p.ParameterType.IsInstanceOfType)
      ?? (p.ParameterType is { IsClass: true } c && c.GetConstructor([]) != null ? Activator.CreateInstance(c) : null)).ToArray());
    controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
    return controller;
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task Buying_stops_at_the_guard_only_when_it_is_on(bool stop)
  {
    var rows = new Rows(Opened(_ => [Gone]));
    var controller = Controller<BookingController>(new Admin(), new FixedTimings(), rows, NullLogger<BookingController>.Instance);
    var req = new CreateBookingReq(Monday.ToString("dd-MM-yyyy"), Gone.ToString("HH:mm:ss"), "JToW",
      new BookingPassengerReq("A", "F", "01-01-2035", "K1234567"), null);
    var buy = () => controller.Purchase("someone", req, Guard(rows, stop));
    if (stop)
    {
      (await buy()).Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(400);
      controller.HttpContext.Items.Values.Should().ContainSingle().Which.Should().BeOfType<InvalidBookingOperation>()
        .Which.Detail.Should().Be($"KTMB does not run the {Gone:HH\\:mm} JToW train on Mondays");
    }
    else
      await buy.Should().ThrowAsync<NullReferenceException>("it went on to the price, which this test leaves out");
  }

  [Fact]
  public async Task The_schedule_of_one_date_names_the_times()
  {
    var rows = new Rows(Opened(_ => [Gone]));
    var controller = Controller<ScheduleController>(new Admin(), new ScheduleService(rows));
    var res = await controller.Get(new ScheduleDateReq(Monday.ToString("dd-MM-yyyy")), Guard(rows));
    var day = (res.Value ?? (res.Result as ObjectResult)?.Value).Should().BeOfType<SchedulePrincipalRes>().Subject;
    day.JToWNotSold.Should().Equal(Gone.ToString("HH:mm:ss"));
  }
}
