using CSharp_Result;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Wallet.Lots;
using FluentAssertions;
using UnitTest.Wallets;

namespace UnitTest.Admin;

// The same purchase sent twice, on real Postgres: one booking, one hold.
public partial class BookingAuditLiveTests
{
  [LocalPostgresFact]
  public async Task The_same_purchase_twice_reserves_the_money_once()
  {
    var record = OwnSlot();
    var (wallet, user, first) = await PurchasedAt(record);

    await using (var db = pg.Context())
      (await Svc(db, null).Create(user, Cost, record)).FailureOrDefault()
        .Should().BeOfType<InvalidBookingOperationException>();
    var books = await Books(wallet, first);
    books.Usable.Should().Be(100m - Cost);
    books.Reserve.Should().Be(Cost);

    // another passenger on the same train is a different purchase
    await using (var db = pg.Context()) await Ok(Svc(db, null).Create(user, Cost, OtherPassenger(record)));

    // and after a cancel the same passenger may be booked again
    await using (var db = pg.Context()) await Ok(Svc(db, null).Cancel(user, first));
    await using (var db = pg.Context()) await Ok(Svc(db, null).Create(user, Cost, record));
  }

  [LocalPostgresFact]
  public async Task Many_identical_purchases_at_once_make_one_booking()
  {
    for (var round = 0; round < 10; round++)
    {
      var record = OwnSlot();
      var (wallet, user) = await kit.NewWallet();
      await kit.Deposit(wallet, 200m, LotSource.AdminCredit);

      var made = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
      {
        await using var db = pg.Context();
        try { return (await Svc(db, null).Create(user, Cost, record)).IsSuccess(); }
        catch (Exception) { return false; } // the losing writer may surface at commit
      }));

      made.Count(x => x).Should().Be(1);
      await using var read = pg.Context();
      read.Bookings.Count(b => b.UserId == user).Should().Be(1);
      read.Wallets.Single(w => w.Id == wallet).BookingReserve.Should().Be(Cost);
    }
  }

  private static BookingRecord OtherPassenger(BookingRecord record) =>
    record with { Passenger = record.Passenger with { PassportNumber = Record().Passenger.PassportNumber } };
}
