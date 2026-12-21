using System.Text.Json;
using App.Modules.Bookings.Data;
using App.Modules.Payments.Data;
using App.Modules.Transactions.API.V1;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Transaction;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Wallets;

namespace UnitTest.Transactions;

public class TransactionSourcesLiveTests(WalletPiecesLivePostgres postgres)
  : IClassFixture<WalletPiecesLivePostgres>
{
  [Fact]
  public void A_principal_without_source_metadata_keeps_the_legacy_response_fields()
  {
    var row = Row(Guid.NewGuid(), TransactionType.Transfer);
    row.ToPrincipal().ToRes().Should().Be(new TransactionPrincipalRes(
      row.Id, row.CreatedAt, row.Name, row.Description, TransactionTypes.Transfer,
      row.Amount, row.From, row.To));
  }

  [Fact]
  public void Json_response_keeps_the_original_fields_and_adds_five_display_fields()
  {
    var source = new TransactionSource("Payment", Guid.NewGuid(), "googlepay", "visa", "2246");
    var principal = Row(Guid.NewGuid(), TransactionType.Deposit).ToPrincipal() with { Source = source };
    using var json = JsonDocument.Parse(JsonSerializer.Serialize(principal.ToRes(),
      new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    json.RootElement.EnumerateObject().Select(x => x.Name).Should().BeEquivalentTo(
      "id", "createdAt", "name", "description", "transactionType", "amount", "from", "to",
      "sourceKind", "sourceId", "paymentMethod", "cardBrand", "cardLast4");
    json.RootElement.GetProperty("sourceKind").GetString().Should().Be("Payment");
    json.RootElement.GetProperty("sourceId").GetGuid().Should().Be(source.Id);
    json.RootElement.GetProperty("paymentMethod").GetString().Should().Be("googlepay");
    json.RootElement.GetProperty("cardBrand").GetString().Should().Be("visa");
    json.RootElement.GetProperty("cardLast4").GetString().Should().Be("2246");
  }

  [LocalPostgresFact]
  public async Task Search_joins_payment_display_fields_and_preserves_source_less_rows_and_ownership()
  {
    using var commands = new Commands();
    using var logging = LoggerFactory.Create(builder => builder.AddProvider(commands));
    await using var db = postgres.Context(logging);
    var (wallet, owner) = await NewWallet(db);
    var rows = new List<TransactionData>();
    foreach (var method in new string?[] { "card", "googlepay", "applepay", "pay_now", null })
    {
      var payment = new PaymentData
      {
        Id = Guid.NewGuid(), WalletId = wallet, CreatedAt = DateTime.UtcNow,
        LastUpdated = DateTime.UtcNow, ExternalReference = "synthetic", Gateway = "synthetic",
        Currency = "SGD", Status = "SUCCEEDED", AdditionalData = JsonDocument.Parse("{}"),
        Statuses = new() { Statuses = [] }, Method = method,
        CardBrand = method is "card" or "googlepay" or "applepay" ? "visa" : null,
        CardLast4 = method is "card" or "googlepay" or "applepay" ? "5624" : null,
      };
      db.Payments.Add(payment);
      var row = Row(wallet, TransactionType.Deposit);
      row.PaymentId = payment.Id;
      rows.Add(row);
      db.Transactions.Add(row);
    }
    var unlinked = new[] { TransactionType.Transfer, TransactionType.WithdrawRequest,
      TransactionType.BookingRefund, TransactionType.DepositFee }.Select(t => Row(wallet, t)).ToArray();
    db.Transactions.AddRange(unlinked);
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    var repo = new TransactionRepository(db, NullLogger<TransactionRepository>.Instance);
    commands.Sql.Clear();
    var results = (await repo.Search(new() { userId = owner, WalletId = wallet, Limit = 20 }))
      .SuccessOrDefault().Select(x => x.ToRes()).ToArray();
    commands.Sql.Should().ContainSingle();
    commands.Sql[0].Should().Contain("LEFT JOIN").And.Contain("\"Payments\"")
      .And.Contain("LIMIT").And.NotContain("\"AdditionalData\"")
      .And.NotContain("\"CardFingerprint\"");
    results.Should().HaveCount(9);
    foreach (var row in rows)
    {
      var actual = results.Single(r => r.Id == row.Id);
      actual.SourceKind.Should().Be("Payment");
      actual.SourceId.Should().Be(row.PaymentId);
      actual.PaymentMethod.Should().Be(row.Payment!.Method);
      commands.Sql.Clear();
      var detail = (await repo.Get(row.Id, owner)).SuccessOrDefault()!.Principal.ToRes();
      detail.Should().BeEquivalentTo(actual);
      commands.Sql.Should().ContainSingle();
      commands.Sql[0].Should().NotContain("\"AdditionalData\"")
        .And.NotContain("\"CardFingerprint\"").And.NotContain("\"ExternalReference\"")
        .And.NotContain("\"Statuses\"").And.NotContain("\"Status\"");
    }
    results.Where(r => r.PaymentMethod is "card" or "googlepay" or "applepay")
      .Should().HaveCount(3).And.OnlyContain(r => r.CardBrand == "visa" && r.CardLast4 == "5624");
    results.Single(r => r.PaymentMethod == "pay_now").CardLast4.Should().BeNull();
    foreach (var row in unlinked)
    {
      var actual = results.Single(r => r.Id == row.Id);
      actual.SourceKind.Should().BeNull();
      actual.SourceId.Should().BeNull();
      actual.PaymentMethod.Should().BeNull();
      (await repo.Get(row.Id, owner)).SuccessOrDefault()!.Principal.ToRes().Should().Be(actual);
    }
    (await repo.Search(new() { userId = "another-owner", WalletId = wallet, Limit = 20 }))
      .SuccessOrDefault().Should().BeEmpty();
    (await repo.Get(rows[0].Id, "another-owner")).SuccessOrDefault().Should().BeNull();

    var first = (await repo.Search(new() { userId = owner, Limit = 2 })).SuccessOrDefault().ToArray();
    var second = (await repo.Search(new() { userId = owner, Limit = 2, Skip = 2 })).SuccessOrDefault().ToArray();
    first.Select(x => x.Id).Should().Equal(results.Take(2).Select(x => x.Id));
    second.Select(x => x.Id).Should().Equal(results.Skip(2).Take(2).Select(x => x.Id));
  }

  [LocalPostgresFact]
  public async Task Search_and_detail_expose_booking_withdrawal_refund_fee_and_legacy_booking_links()
  {
    await using var db = postgres.Context();
    var (wallet, owner) = await NewWallet(db);
    var anchor = Row(wallet, TransactionType.BookingRequest);
    db.Transactions.Add(anchor);
    var booking = new BookingData
    {
      Id = Guid.NewGuid(), UserId = owner, TransactionId = anchor.Id,
      CreatedAt = DateTime.UtcNow, Date = new(2026, 1, 1), Time = new(5, 0),
      Passenger = new() { FullName = "Synthetic", PassportNumber = "synthetic", Gender = 0,
        PassportExpiry = new(2030, 1, 1) },
    };
    db.Bookings.Add(booking);
    await db.SaveChangesAsync();
    var withdrawal = Guid.NewGuid();
    db.Withdrawals.Add(new WithdrawalData { Id = withdrawal, WalletId = wallet, CreatedAt = DateTime.UtcNow });
    var linked = new[]
    {
      (TransactionType.BookingComplete, "Booking", booking.Id),
      (TransactionType.BookingRefund, "Booking", booking.Id),
      (TransactionType.PriorityFee, "Booking", booking.Id),
      (TransactionType.WithdrawRequest, "Withdrawal", withdrawal),
      (TransactionType.WithdrawComplete, "Withdrawal", withdrawal),
      (TransactionType.WithdrawFee, "Withdrawal", withdrawal),
      (TransactionType.WithdrawReturned, "Withdrawal", withdrawal),
    }.Select(x =>
    {
      var row = Row(wallet, x.Item1);
      if (x.Item2 == "Booking") row.BookingId = x.Item3;
      else row.WithdrawalId = x.Item3;
      db.Transactions.Add(row);
      return (Row: row, Kind: x.Item2, Source: x.Item3);
    }).ToArray();
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    var repo = new TransactionRepository(db, NullLogger<TransactionRepository>.Instance);
    var results = (await repo.Search(new() { userId = owner, Limit = 20 })).SuccessOrDefault()
      .Select(x => x.ToRes()).ToArray();
    foreach (var (row, kind, source) in linked.Append((anchor, "Booking", booking.Id)))
    {
      var actual = results.Single(r => r.Id == row.Id);
      actual.SourceKind.Should().Be(kind);
      actual.SourceId.Should().Be(source);
      actual.PaymentMethod.Should().BeNull();
      actual.Amount.Should().Be(row.Amount);
      actual.CreatedAt.Should().Be(row.CreatedAt);
      actual.TransactionType.Should().Be(((TransactionType)row.TransactionType).ToRes());
      (await repo.Get(row.Id, owner)).SuccessOrDefault()!.Principal.ToRes()
        .Should().BeEquivalentTo(actual);
    }
  }

  [LocalPostgresFact]
  public async Task Cross_wallet_payment_withdrawal_and_booking_links_expose_no_source_metadata()
  {
    await using var db = postgres.Context();
    var (wallet, owner) = await NewWallet(db);
    var (foreignWallet, foreignOwner) = await NewWallet(db);
    var payment = new PaymentData
    {
      Id = Guid.NewGuid(), WalletId = foreignWallet, CreatedAt = DateTime.UtcNow,
      LastUpdated = DateTime.UtcNow, ExternalReference = "synthetic-private", Gateway = "synthetic",
      Currency = "SGD", Status = "SUCCEEDED", AdditionalData = JsonDocument.Parse("{}"),
      Statuses = new() { Statuses = [] }, Method = "googlepay", CardBrand = "visa", CardLast4 = "9999",
    };
    db.Payments.Add(payment);
    var withdrawal = new WithdrawalData { Id = Guid.NewGuid(), WalletId = foreignWallet, CreatedAt = DateTime.UtcNow };
    db.Withdrawals.Add(withdrawal);
    var anchor = Row(foreignWallet, TransactionType.BookingRequest);
    db.Transactions.Add(anchor);
    var booking = Booking(foreignOwner, anchor.Id);
    db.Bookings.Add(booking);
    await db.SaveChangesAsync();
    var paymentRow = Row(wallet, TransactionType.Deposit);
    paymentRow.PaymentId = payment.Id;
    var withdrawalRow = Row(wallet, TransactionType.WithdrawRequest);
    withdrawalRow.WithdrawalId = withdrawal.Id;
    var bookingRow = Row(wallet, TransactionType.BookingRefund);
    bookingRow.BookingId = booking.Id;
    db.Transactions.AddRange(paymentRow, withdrawalRow, bookingRow);
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    var repo = new TransactionRepository(db, NullLogger<TransactionRepository>.Instance);
    var results = (await repo.Search(new() { userId = owner, WalletId = wallet, Limit = 20 }))
      .SuccessOrDefault().Select(x => x.ToRes()).ToArray();
    results.Should().HaveCount(3);
    foreach (var row in new[] { paymentRow, withdrawalRow, bookingRow })
    {
      var expected = new TransactionPrincipalRes(row.Id, row.CreatedAt, row.Name, row.Description,
        ((TransactionType)row.TransactionType).ToRes(), row.Amount, row.From, row.To);
      results.Single(x => x.Id == row.Id).Should().Be(expected);
      (await repo.Get(row.Id, owner)).SuccessOrDefault()!.Principal.ToRes().Should().Be(expected);
    }
  }

  [LocalPostgresFact]
  public async Task Legacy_booking_lookup_requires_exactly_one_same_owner_match()
  {
    await using var db = postgres.Context();
    var (wallet, owner) = await NewWallet(db);
    var (_, foreignOwner) = await NewWallet(db);
    var unique = Row(wallet, TransactionType.BookingRequest);
    var ambiguous = Row(wallet, TransactionType.BookingRequest);
    var foreign = Row(wallet, TransactionType.BookingRequest);
    db.Transactions.AddRange(unique, ambiguous, foreign);
    await db.SaveChangesAsync();
    var ownBooking = Booking(owner, unique.Id);
    db.Bookings.AddRange(ownBooking, Booking(foreignOwner, unique.Id),
      Booking(owner, ambiguous.Id), Booking(owner, ambiguous.Id), Booking(foreignOwner, foreign.Id));
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    var repo = new TransactionRepository(db, NullLogger<TransactionRepository>.Instance);
    var results = (await repo.Search(new() { userId = owner, WalletId = wallet, Limit = 20 }))
      .SuccessOrDefault().Select(x => x.ToRes()).ToArray();
    results.Single(x => x.Id == unique.Id).SourceId.Should().Be(ownBooking.Id);
    results.Single(x => x.Id == ambiguous.Id).SourceId.Should().BeNull();
    results.Single(x => x.Id == foreign.Id).SourceId.Should().BeNull();
    foreach (var row in results)
      (await repo.Get(row.Id, owner)).SuccessOrDefault()!.Principal.ToRes().Should().Be(row);
  }

  private static BookingData Booking(string owner, Guid anchor) => new()
  {
    Id = Guid.NewGuid(), UserId = owner, TransactionId = anchor,
    CreatedAt = DateTime.UtcNow, Date = new(2026, 1, 1), Time = new(5, 0),
    Passenger = new() { FullName = "Synthetic", PassportNumber = "synthetic", Gender = 0,
      PassportExpiry = new(2030, 1, 1) },
  };

  [LocalPostgresFact]
  public async Task Mixed_links_choose_the_movement_types_source_and_only_payments_have_card_metadata()
  {
    await using var db = postgres.Context();
    var (wallet, owner) = await NewWallet(db);
    var anchor = Row(wallet, TransactionType.BookingRequest);
    db.Transactions.Add(anchor);
    var booking = Booking(owner, anchor.Id);
    db.Bookings.Add(booking);
    var withdrawal = new WithdrawalData { Id = Guid.NewGuid(), WalletId = wallet, CreatedAt = DateTime.UtcNow };
    db.Withdrawals.Add(withdrawal);
    await db.SaveChangesAsync();
    var mixed = new[]
    {
      (TransactionType.Deposit, "Payment"),
      (TransactionType.BookingRefund, "Booking"),
      (TransactionType.WithdrawRequest, "Withdrawal"),
    }.Select(x =>
    {
      var payment = new PaymentData
      {
        Id = Guid.NewGuid(), WalletId = wallet, CreatedAt = DateTime.UtcNow,
        LastUpdated = DateTime.UtcNow, ExternalReference = "synthetic", Gateway = "synthetic",
        Currency = "SGD", Status = "SUCCEEDED", AdditionalData = JsonDocument.Parse("{}"),
        Statuses = new() { Statuses = [] }, Method = "googlepay", CardBrand = "visa", CardLast4 = "2246",
      };
      db.Payments.Add(payment);
      var row = Row(wallet, x.Item1);
      row.PaymentId = payment.Id;
      row.BookingId = booking.Id;
      row.WithdrawalId = withdrawal.Id;
      db.Transactions.Add(row);
      return (Row: row, Kind: x.Item2, Source: x.Item2 == "Payment" ? payment.Id
        : x.Item2 == "Booking" ? booking.Id : withdrawal.Id);
    }).ToArray();
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    var repo = new TransactionRepository(db, NullLogger<TransactionRepository>.Instance);
    var results = (await repo.Search(new() { userId = owner, WalletId = wallet, Limit = 20 }))
      .SuccessOrDefault().Select(x => x.ToRes()).ToArray();
    using var assertions = new AssertionScope();
    foreach (var (row, kind, source) in mixed)
    {
      var expected = new TransactionPrincipalRes(row.Id, row.CreatedAt, row.Name, row.Description,
        ((TransactionType)row.TransactionType).ToRes(), row.Amount, row.From, row.To, kind, source,
        kind == "Payment" ? "googlepay" : null, kind == "Payment" ? "visa" : null,
        kind == "Payment" ? "2246" : null);
      results.Single(x => x.Id == row.Id).Should().Be(expected);
      (await repo.Get(row.Id, owner)).SuccessOrDefault()!.Principal.ToRes().Should().Be(expected);
    }
  }

  private static TransactionData Row(Guid wallet, TransactionType type) => new()
  {
    Id = Guid.NewGuid(), WalletId = wallet,
    // Equal timestamps exercise the stable id tie-breaker between pages.
    CreatedAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    Name = "Synthetic", Description = "Synthetic", Amount = 5,
    TransactionType = (short)type, From = Accounts.BunnyBooker.DisplayName,
    To = Accounts.Usable.DisplayName,
  };

  private static async Task<(Guid Wallet, string Owner)> NewWallet(MainDbContext db)
  {
    var owner = $"synthetic-{Guid.NewGuid():N}";
    var wallet = Guid.NewGuid();
    db.Users.Add(new UserData { Id = owner, Username = owner });
    db.Wallets.Add(new WalletData { Id = wallet, UserId = owner });
    await db.SaveChangesAsync();
    return (wallet, owner);
  }

  private sealed class Commands : ILoggerProvider, ILogger
  {
    public List<string> Sql { get; } = [];
    public ILogger CreateLogger(string categoryName) => this;
    public bool IsEnabled(LogLevel level) => true;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
      Func<TState, Exception?, string> formatter)
    {
      if (id == RelationalEventId.CommandExecuted) Sql.Add(formatter(state, error));
    }
    public void Dispose() { }
  }
}
