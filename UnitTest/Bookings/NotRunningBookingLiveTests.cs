using App.Modules.Bookings.Data;
using App.Modules.Schedules.Data;
using App.Modules.Timings.Data;
using App.Modules.Transactions.Data;
using CSharp_Result;
using Domain.Booking;
using Domain.Timings;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Wallets;
using UnitTest.Withdrawals;

namespace UnitTest.Bookings;

// The list on REAL Postgres (opt-in: ZINC_TEST_POSTGRES_BIN), through the real booking and schedule
// repositories. Timings normally come from the cache, so those are fixed here.
public class NotRunningBookingLiveTests(WalletPiecesLivePostgres pg) : IClassFixture<WalletPiecesLivePostgres>
{
  private static readonly TimeOnly Early = new(8, 30);
  private static readonly TimeOnly Late = new(20, 15);

  [LocalPostgresFact]
  public async Task Lists_waiting_bookings_on_a_train_that_does_not_run_and_leaves_them_alone()
  {
    var released = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(20);
    var unreleased = released.AddDays(100);
    BookStatus[] waiting = [BookStatus.Pending, BookStatus.Buying, BookStatus.Recovering];
    var (wallet, user) = await new LegLiveKit(pg).NewWallet();
    var expected = new List<Guid>();

    await using (var db = pg.Context())
    {
      db.Schedules.Add(new ScheduleData { Date = released, Confirmed = true, JToWExcluded = [Late], WToJExcluded = [] });
      db.Schedules.Add(new ScheduleData { Date = unreleased, Confirmed = true, JToWExcluded = [Early, Late], WToJExcluded = [Early, Late] });
      await db.SaveChangesAsync();

      Guid Add(DateOnly date, TimeOnly time, TrainDirection direction, BookStatus status)
      {
        var tx = new TransactionData { Id = Guid.NewGuid(), WalletId = wallet };
        var booking = new BookingData
        {
          Id = Guid.NewGuid(), UserId = user, Date = date, Time = time, Direction = direction.ToData(),
          Status = (byte)status, TransactionId = tx.Id,
          Passenger = new BookingPassengerData
          {
            FullName = "Test Passenger", Gender = 0, PassportExpiry = new DateOnly(2035, 1, 1), PassportNumber = "T0",
          },
        };
        db.Transactions.Add(tx);
        db.Bookings.Add(booking);
        return booking.Id;
      }

      foreach (var status in Enum.GetValues<BookStatus>())
      {
        var id = Add(released, Late, TrainDirection.JToW, status);
        if (waiting.Contains(status)) expected.Add(id);
      }
      Add(released, Early, TrainDirection.JToW, BookStatus.Pending);
      Add(released, Late, TrainDirection.WToJ, BookStatus.Pending);
      Add(unreleased, Late, TrainDirection.JToW, BookStatus.Pending);
      Add(unreleased.AddDays(1), Late, TrainDirection.JToW, BookStatus.Pending);
      await db.SaveChangesAsync();
    }

    var before = await Snapshot();
    var all = await List(50, 0);
    var second = await List(2, 2);

    all.Total.Should().Be(3);
    all.Items.Select(b => b.Booking.Id).Should().BeEquivalentTo(expected);
    all.Items.Should().OnlyContain(b => b.Booking.UserId == user && b.Booking.Date == released && b.Booking.Time == Late && b.Booking.CreatedAt != default);
    all.Items.Select(b => b.Booking.Status).Should().BeEquivalentTo(waiting);
    (second.Total, second.Items.Length).Should().Be((3, 1));
    second.Items[0].Booking.Id.Should().Be(all.Items[2].Booking.Id);
    (await Snapshot()).Should().Equal(before, "the list only reads");
  }

  private async Task<NotRunningPage> List(int limit, int skip)
  {
    await using var db = pg.Context();
    var r = await new NotRunningBookingService(
      new WaitingBookingRepository(db, NullLogger<WaitingBookingRepository>.Instance),
      new FixedTimings(),
      new ScheduleRepository(db, NullLogger<ScheduleRepository>.Instance),
      new MissingTrainRepository(db, NullLogger<MissingTrainRepository>.Instance),
      null!, null!, null!, null!
    ).List(limit, skip);
    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    return r.SuccessOrDefault()!;
  }

  private async Task<(Guid, byte)[]> Snapshot()
  {
    await using var db = pg.Context();
    var rows = await db.Bookings.AsNoTracking().OrderBy(b => b.Id).Select(b => new { b.Id, b.Status }).ToListAsync();
    return rows.Select(b => (b.Id, b.Status)).ToArray();
  }

  private sealed class FixedTimings : ITimingRepository
  {
    public Task<Result<Timing?>> Get(TrainDirection direction) =>
      Task.FromResult<Result<Timing?>>(new Timing
      {
        Principal = new TimingPrincipal { Direction = direction, Record = new TimingRecord { Timings = [Early, Late] } },
      });

    public Task<Result<TimingPrincipal>> Update(TrainDirection direction, TimingRecord record) =>
      throw new NotSupportedException();
  }
}
