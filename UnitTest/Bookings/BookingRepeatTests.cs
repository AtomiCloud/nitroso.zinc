using System.Reflection;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Passenger;
using Domain.Timings;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace UnitTest.Bookings;

public class BookingRepeatTests
{
  private static readonly DateOnly Date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(7);

  private static BookingRecord Record(string passport = "TEST123", int hour = 8) =>
    new()
    {
      Date = Date,
      Time = new TimeOnly(hour, 30),
      Direction = TrainDirection.JToW,
      Passenger = new PassengerRecord
      {
        FullName = "Test Passenger",
        Gender = PassengerGender.M,
        PassportExpiry = new DateOnly(2035, 1, 1),
        PassportNumber = passport,
      },
    };

  private static BookingPrincipal Booked(BookStatus status, BookingRecord? record = null) =>
    new()
    {
      Id = Guid.NewGuid(),
      UserId = "user",
      CreatedAt = DateTime.UtcNow,
      Record = record ?? Record(),
      Status = new BookingStatus { Status = status, CompletedAt = null },
      Complete = new BookingComplete { Ticket = null, BookingNumber = null, TicketNumber = null },
    };

  [Theory]
  [InlineData(BookStatus.Pending)]
  [InlineData(BookStatus.Buying)]
  [InlineData(BookStatus.Completed)]
  [InlineData(BookStatus.Recovering)]
  [InlineData(BookStatus.RequireManualIntervention)]
  public void A_standing_booking_refuses_the_same_purchase(BookStatus status)
  {
    var result = BookingRepeat.Validate(Record(" test123 "), [Booked(status)]);

    result.FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>()
      .Which.BookStatus.Should().Be(status);
  }

  [Theory]
  [InlineData(BookStatus.Cancelled)]
  [InlineData(BookStatus.Refunded)]
  [InlineData(BookStatus.Terminated)]
  [InlineData(BookStatus.Duplicate)]
  public void An_ended_booking_does_not(BookStatus status) =>
    BookingRepeat.Validate(Record(), [Booked(status)]).IsSuccess().Should().BeTrue();

  [Fact]
  public void Another_passenger_or_another_train_is_not_a_repeat() =>
    BookingRepeat
      .Validate(Record(), [Booked(BookStatus.Pending, Record("OTHER1")), Booked(BookStatus.Pending, Record(hour: 9))])
      .IsSuccess().Should().BeTrue();

  [Fact]
  public async Task A_repeat_is_refused_before_any_money_is_reserved()
  {
    var repo = Only<IBookingRepository>(nameof(IBookingRepository.Search), args =>
    {
      var search = (BookingSearch)args[0]!;
      search.UserId.Should().Be("user");
      search.PassportNumber.Should().BeNull("the search is by buyer and train");
      return Task.FromResult((Result<IEnumerable<BookingPrincipal>>)new[] { Booked(BookStatus.Pending) });
    });
    var wallet = Only<IWalletRepository>(nameof(IWalletRepository.GetByUserId), _ =>
      Task.FromResult((Result<Wallet?>)new Wallet
      {
        Principal = new WalletPrincipal
        {
          Id = Guid.NewGuid(), UserId = "user",
          Record = new WalletRecord { Usable = 100m, WithdrawReserve = 0m, BookingReserve = 0m },
        },
        User = new UserPrincipal { Id = "user", Record = new UserRecord { Username = "user" } },
      }));
    // every collaborator that is null! or not listed above throws when it is used
    var service = new BookingService(repo, null!, wallet, null!, new Immediate(), null!, null!, null!, null!, null!,
      null!, null!, null!, NullLogger<BookingService>.Instance);

    var result = await service.Create("user", 10m, Record());

    result.FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
  }

  private sealed class Immediate : ITransactionManager
  {
    public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) => func();
  }

  internal static T Only<T>(string method, Func<object?[], object> answer)
    where T : class
  {
    var proxy = DispatchProxy.Create<T, OnlyProxy>();
    ((OnlyProxy)(object)proxy).Method = method;
    ((OnlyProxy)(object)proxy).Answer = answer;
    return proxy;
  }

  public class OnlyProxy : DispatchProxy
  {
    public string Method { get; set; } = "";
    public Func<object?[], object> Answer { get; set; } = _ => throw new InvalidOperationException();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
      targetMethod?.Name == this.Method
        ? this.Answer(args ?? [])
        : throw new InvalidOperationException($"Unexpected call to {targetMethod?.Name}");
  }
}
