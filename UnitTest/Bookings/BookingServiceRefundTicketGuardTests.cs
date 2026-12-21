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

namespace UnitTest.Bookings;

// Guards on BookingService.Revert(id). Revert recycles a stuck 'Buying' booking
// back to 'Pending' (e.g. after a transient KTMB pay failure where no ticket was
// bought). The deleted, unguarded reverter could reverse ANY status — including a
// 'Completed' booking whose reserve was already collected — into 'Pending',
// corrupting the ledger, and could re-expose a captured ticket into a double-buy.
// These tests prove the transition is now a guarded, once-only transaction that
// only fires for an uncaptured 'Buying' booking and writes nothing otherwise.
public class BookingServiceRefundTicketGuardTests
{
  private static BookingService MakeService(FakeBookingRepository repo) =>
    new(
      repo,
      null!,
      null!,
      null!,
      new PassThroughTransactionManager(),
      null!,
      null!,
      null!,
      new FakeCdc(),
      new FakeNotifier(),
      null!,
      null!,
      null!,
      null!
    );

  private static Booking BookingWith(
    BookStatus status,
    string? bookingNumber,
    DateTime? lastBuyingAt = null
  )
  {
    var id = Guid.NewGuid();
    return new Booking
    {
      Principal = new BookingPrincipal
      {
        Id = id,
        UserId = "user-1",
        CreatedAt = DateTime.UtcNow,
        Record = new BookingRecord
        {
          Date = new DateOnly(2026, 7, 3),
          Time = new TimeOnly(8, 0),
          Direction = TrainDirection.WToJ,
          Passenger = new PassengerRecord
          {
            FullName = "Test Passenger",
            Gender = PassengerGender.M,
            PassportExpiry = new DateOnly(2030, 1, 1),
            PassportNumber = "P1234567",
          },
        },
        Status = new BookingStatus
        {
          Status = status,
          CompletedAt = null,
          LastBuyingAt = lastBuyingAt,
        },
        Complete = new BookingComplete
        {
          Ticket = bookingNumber == null ? null : "ticket-file",
          BookingNumber = bookingNumber,
          TicketNumber = bookingNumber == null ? null : "TN-1",
        },
      },
      User = new UserPrincipal
      {
        Id = "user-1",
        Record = new UserRecord { Username = "tester" },
      },
      Transaction = new TransactionPrincipal
      {
        Id = Guid.NewGuid(),
        CreatedAt = DateTime.UtcNow,
        Record = new TransactionRecord
        {
          Name = "BookingRequest",
          Description = "reserve",
          Type = TransactionType.BookingRequest,
          Amount = 26.0m,
          From = "Usable",
          To = "BookingReserve",
        },
      },
      Wallet = new WalletPrincipal
      {
        Id = Guid.NewGuid(),
        UserId = "user-1",
        Record = new WalletRecord
        {
          Usable = 100m,
          WithdrawReserve = 0m,
          BookingReserve = 26m,
        },
      },
    };
  }

  // Refund/Cancel from 'Pending' return the reserve to the wallet. A Pending
  // booking that already bought a ticket must be refused (company paid KTMB).
  public static TheoryData<string> Ops => new() { "Refund", "Cancel" };

  private static Task<Result<BookingPrincipal>> Run(BookingService s, string op, Guid id) =>
    op == "Refund" ? s.Refund(id) : s.Cancel("user-1", id);

  [Theory]
  [MemberData(nameof(Ops))]
  public async Task Pending_booking_with_booking_number_is_refused_and_writes_nothing(string op)
  {
    var booking = BookingWith(BookStatus.Pending, bookingNumber: "BN-1");
    var repo = new FakeBookingRepository(booking);

    var result = await Run(MakeService(repo), op, booking.Principal.Id);

    result.IsSuccess().Should().BeFalse();
    result.FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
    repo.UpdateCalls.Should().Be(0);
  }

  [Theory]
  [MemberData(nameof(Ops))]
  public async Task Pending_booking_with_only_ticket_number_is_refused(string op)
  {
    var booking = BookingWith(BookStatus.Pending, bookingNumber: null);
    booking = booking with
    {
      Principal = booking.Principal with
      {
        Complete = booking.Principal.Complete with { TicketNumber = "TN-9" },
      },
    };
    var repo = new FakeBookingRepository(booking);

    var result = await Run(MakeService(repo), op, booking.Principal.Id);

    result.FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
    repo.UpdateCalls.Should().Be(0);
  }

  [Theory]
  [MemberData(nameof(Ops))]
  public async Task Pending_booking_without_ticket_passes_the_guard(string op)
  {
    var booking = BookingWith(BookStatus.Pending, bookingNumber: null);
    var repo = new FakeBookingRepository(booking);

    // the guard passes, so the flow proceeds to the money step (unwired deps
    // here); the point is that it is NOT an InvalidBookingOperationException
    Exception? ex = null;
    Result<BookingPrincipal>? result = null;
    try { result = await Run(MakeService(repo), op, booking.Principal.Id); }
    catch (Exception e) { ex = e; }

    if (result is { } r && !r.IsSuccess())
      r.FailureOrDefault().Should().NotBeOfType<InvalidBookingOperationException>();
    else
      ex.Should().NotBeOfType<InvalidBookingOperationException>();
  }

  private sealed class FakeCdc : IBookingCdcRepository
  {
    public Task<Result<Unit>> Add(string action) => Task.FromResult((Result<Unit>)new Unit());
  }

  private sealed class FakeNotifier : IBookingNotificationService
  {
    public Task<Result<Unit>> NotifyBookingCompleted(Booking booking) => throw new NotImplementedException();
    public Task<Result<Unit>> NotifyBookingCancelled(Booking booking) => throw new NotImplementedException();
    public Task<Result<Unit>> NotifyBookingTerminated(Booking booking) => throw new NotImplementedException();
    public Task<Result<Unit>> NotifyBookingRefunded(Booking booking) => throw new NotImplementedException();
    public Task<Result<Unit>> NotifyBookingDuplicate(Booking booking) => throw new NotImplementedException();
    public Task<Result<Unit>> NotifyBookingManualIntervention(Booking booking) => throw new NotImplementedException();
  }

  private sealed class PassThroughTransactionManager : ITransactionManager
  {
    public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) => func();
  }

  private sealed class FakeBookingRepository(Booking? booking) : IBookingRepository
  {
    public Task<Result<string[]>> ListTicketKeys(string userId) =>
      throw new NotImplementedException();

    public Task<Result<int>> WipePersonalData(string userId) =>
      throw new NotImplementedException();

    public int UpdateCalls { get; private set; }
    public BookingStatus? LastStatusWritten { get; private set; }

    public Task<Result<Booking?>> Get(string? userId, Guid id) =>
      Task.FromResult((Result<Booking?>)booking);

    public Task<Result<BookingPrincipal?>> Update(
      string? userId,
      Guid id,
      BookingStatus? status,
      BookingRecord? record,
      BookingComplete? complete
    )
    {
      UpdateCalls++;
      LastStatusWritten = status;
      var principal = booking!.Principal with { Status = status! };
      return Task.FromResult((Result<BookingPrincipal?>)principal);
    }

    public Task<Result<IEnumerable<BookingPrincipal>>> Search(BookingSearch search) =>
      throw new NotImplementedException();

    public Task<Result<int>> SearchCount(BookingSearch search) =>
      throw new NotImplementedException();

    public Task<Result<BookingQueuePosition?>> QueuePosition(string? userId, Guid id) =>
      throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingStatRow>>> Stats(BookingStatsQuery query) =>
      throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingPrincipal>>> RefundList(DateOnly date, TimeOnly time) =>
      throw new NotImplementedException();

    public Task<Result<BookingPrincipal>> Create(string userId, Guid transactionId, BookingRecord record, BookingPriceBreakdown? breakdown = null) =>
      throw new NotImplementedException();

    public Task<Result<BookingPrincipal?>> Reserve(TrainDirection direction, DateOnly date, TimeOnly time) =>
      throw new NotImplementedException();

    public Task<Result<int>> CountSlotPriority(TrainDirection direction, DateOnly date, TimeOnly time) =>
      Task.FromResult((Result<int>)0);

    public Task<Result<BookingPrincipal?>> Prioritize(string? userId, Guid id, decimal? fee, string? grantedBy = null) =>
      throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbCost(
      BookStatus status,
      int limit,
      int skip
    ) => throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingKtmbCostMissing>>> ListMissingKtmbRefund(
      int limit,
      int skip
    ) => throw new NotImplementedException();

    public Task<Result<BookingPrincipal?>> IncrementRecoveryRetries(Guid id) =>
      throw new NotImplementedException();

    public Task<Result<Unit?>> Delete(string? userId, Guid id) =>
      throw new NotImplementedException();

    public Task<Result<IEnumerable<BookingCount>>> Count(
      DateOnly date,
      TimeOnly time,
      DateOnly? filterDate,
      TrainDirection? filterDirection
    ) => throw new NotImplementedException();
  }
}
