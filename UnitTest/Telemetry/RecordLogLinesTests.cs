using App.Modules.Bookings.Data;
using App.Modules.Discounts.Data;
using App.Modules.Passengers.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Booking;
using Domain.Discount;
using Domain.Passenger;
using Domain.Timings;
using Domain.Transaction;
using Domain.User;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace UnitTest.Telemetry;

// Every line a repository or the mail client writes about a record names it by id and says what happened to it; the
// fields of the record stay out. Nothing listens on the port, so each call also writes its failure line.
public class RecordLogLinesTests
{
  internal sealed class Closed : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue { get; } = new()
    {
      [MainDbContext.Key] = new() { Host = "127.0.0.1", Port = 1, Database = "none", User = "none", Password = "none" },
    };

    public Dictionary<string, DatabaseOption> Get(string? name) => this.CurrentValue;
    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }

  private sealed class NoCdc : IBookingCdcRepository
  {
    public Task<Result<Unit>> Add(string action) => Task.FromResult<Result<Unit>>(new Unit());
  }

  private const string UserId = "user-1";
  private static readonly Guid Id = new("11111111-1111-1111-1111-111111111111");
  private static readonly Guid Other = new("22222222-2222-2222-2222-222222222222");

  private static readonly string[] Fields =
    ["field-name", "field-number", "2031-07-19", "field-login", "field-mail", "field-payee", "field-note", "field-title", "field-search"];

  private static readonly PassengerRecord Passenger = new()
  {
    FullName = "field-name",
    Gender = PassengerGender.F,
    PassportExpiry = new(2031, 7, 19),
    PassportNumber = "field-number",
  };

  private static readonly BookingRecord Booking = new()
  {
    Date = new(2030, 1, 2),
    Time = new(8, 30),
    Direction = TrainDirection.JToW,
    Passenger = Passenger,
  };

  private static readonly UserRecord User = new() { Username = "field-login", Email = "field-mail@example.invalid" };

  private static readonly WithdrawalRecord Withdrawal = new()
  {
    Amount = 12.5m,
    Method = WithdrawalMethod.PayNow,
    PayNowNumber = "field-number",
    PayeeName = "field-payee",
  };

  private static readonly TransactionRecord Transaction = new()
  {
    Id = Id,
    Name = "field-title",
    Description = "field-note",
    Type = TransactionType.BookingRequest,
    Amount = 12.5m,
    From = "field-name",
    To = "field-name",
    BookingId = Other,
  };

  private static readonly DiscountRecord Discount = new() { Name = "field-name", Description = "field-note", Type = DiscountType.Flat, Amount = 1 };

  private static readonly DiscountTarget Target = new()
  {
    MatchMode = DiscountMatchMode.Any,
    Matches = [new() { Type = DiscountMatchType.UserId, Value = "field-search" }],
  };

  public static TheoryData<string, string[]> Calls => new()
  {
    { "booking search", [] },
    { "booking count", [] },
    { "booking create", [UserId, $"{Other}"] },
    { "booking update", [UserId, $"{Id}"] },
    { "passenger search", [] },
    { "passenger create", [UserId] },
    { "passenger update", [UserId, $"{Id}"] },
    { "user search", [] },
    { "user by name", [] },
    { "user exists", [] },
    { "user create", [UserId] },
    { "user update", [UserId] },
    { "transaction search", [] },
    { "transaction create", [$"{Id}", $"{Other}"] },
    { "wallet search", [] },
    { "wallet by user", [] },
    { "withdrawal search", [] },
    { "withdrawal export", [] },
    { "discount search", [] },
    { "discount create", [] },
    { "discount update", [$"{Id}"] },
    { "withdrawal create", [$"{Id}", $"{Other}"] },
    { "withdrawal update", [UserId, $"{Id}"] },
    { "mail", ["message-1"] },
  };

  [Theory]
  [MemberData(nameof(Calls))]
  public async Task Lines_name_the_record_by_id(string call, string[] ids)
  {
    using var capture = new LogCapture();
    using var factory = LoggerFactory.Create(x => x.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
    await using var db = new MainDbContext(new Closed(), factory);
    try
    {
      await Call(call, db, factory);
    }
    catch (Exception e) when (e is not Xunit.Sdk.XunitException and not ArgumentOutOfRangeException)
    {
      // some calls throw, some return the failure
    }

    var own = capture.Lines.Where(x => x.Category.StartsWith("App.", StringComparison.Ordinal)).ToArray();
    var failures = own.Where(x => x.Level == LogLevel.Error).ToArray();
    failures.Should().NotBeEmpty("nothing listens on the port");
    foreach (var id in ids)
      failures.Should().Contain(x => x.Text.Contains(id), $"the failure line of {call} names {id}");
    foreach (var field in Fields)
      capture.Lines.Should().NotContain(x => x.Text.Contains(field), field);
  }

  internal static Task Call(string call, MainDbContext db, ILoggerFactory f)
  {
    var bookings = new BookingRepository(db, f.CreateLogger<BookingRepository>(), new NoCdc());
    var passengers = new PassengerRepository(db, f.CreateLogger<PassengerRepository>());
    var users = new UserRepository(db, f.CreateLogger<UserRepository>());
    var transactions = new TransactionRepository(db, f.CreateLogger<TransactionRepository>());
    var withdrawals = new WithdrawalRepository(db, f.CreateLogger<WithdrawalRepository>());
    var discounts = new DiscountRepository(db, f.CreateLogger<DiscountRepository>());
    var search = new BookingSearch { UserId = "field-search", PassportNumber = "field-number", PassengerName = "field-name", Limit = 5 };
    return call switch
    {
      "booking search" => bookings.Search(search),
      "booking count" => bookings.SearchCount(search),
      "booking create" => bookings.Create(UserId, Other, Booking, null),
      "booking update" => bookings.Update(UserId, Id, new() { Status = BookStatus.Completed, CompletedAt = null }, Booking,
        new() { Ticket = "field-title", BookingNumber = "field-number", TicketNumber = "field-number" }),
      "passenger search" => passengers.Search(new() { UserId = "field-search", Name = "field-name", Limit = 5 }),
      "passenger create" => passengers.Create(UserId, Passenger),
      "passenger update" => passengers.Update(UserId, Id, Passenger),
      "user search" => users.Search(new() { Id = "field-search", Username = "field-login", Email = "field-mail", Limit = 5 }),
      "user by name" => users.GetByUsername("field-login"),
      "user exists" => users.Exists("field-login"),
      "user create" => users.Create(UserId, User),
      "user update" => users.Update(UserId, User),
      "transaction search" => transactions.Search(new() { Search = "field-title", userId = "field-search", Limit = 5 }),
      "transaction create" => transactions.Create(Other, Transaction),
      "wallet search" => new WalletRepository(db, f.CreateLogger<WalletRepository>()).Search(new() { UserId = "field-search", Limit = 5, Skip = 81234567 }),
      "wallet by user" => new WalletRepository(db, f.CreateLogger<WalletRepository>()).GetByUserId("field-user-U3bfj90tnUDRKlL1ZFl"),
      "withdrawal search" => withdrawals.Search(new() { UserId = "field-search", CompleterId = "field-search", Limit = 5 }),
      "withdrawal export" => withdrawals.SearchExport(new() { UserId = "field-search", CompleterId = "field-search" }, 5),
      "discount search" => discounts.Search(new() { Search = "field-search", MatchTarget = ["field-search"] }),
      "discount create" => discounts.Create(Discount, Target),
      "discount update" => discounts.Update(Id, new() { Disabled = true }, Discount, Target),
      "withdrawal create" => withdrawals.Create(Other, Withdrawal, Id),
      "withdrawal update" => withdrawals.Update(UserId, Id, Withdrawal, new() { Status = WithdrawStatus.Completed },
        new() { CompletedAt = DateTime.UnixEpoch, CompleterId = "user-2", Note = "field-note", Receipt = "field-title" },
        new() { ConfirmationNumber = "transfer-1", Fee = 0, Attempt = 1, Remarks = "field-note" }),
      "mail" => new NativeSmtpClient(
          new() { Host = "127.0.0.1", Port = 1, Username = "none", Password = "none", FromEmail = "none@example.invalid", FromName = "none", EnableSsl = false },
          "BOX", f.CreateLogger<NativeSmtpClient>())
        .SendAsync(new() { To = "field-mail@example.invalid", Subject = "A subject", Body = "field-note", MessageId = "message-1" }),
      _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
    };
  }
}
