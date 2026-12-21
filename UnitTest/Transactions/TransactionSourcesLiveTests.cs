using System.Text.Json;
using App.Modules.Bookings.Data;
using App.Modules.Payments.Data;
using App.Modules.Transactions.API.V1;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Transaction;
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
    var unlinked = Row(wallet, TransactionType.Transfer);
    db.Transactions.Add(unlinked);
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
    results.Should().HaveCount(6);
    foreach (var row in rows)
    {
      var actual = results.Single(r => r.Id == row.Id);
      actual.SourceKind.Should().Be("Payment");
      actual.SourceId.Should().Be(row.PaymentId);
      actual.PaymentMethod.Should().Be(row.Payment!.Method);
      var detail = (await repo.Get(row.Id, owner)).SuccessOrDefault()!.Principal.ToRes();
      detail.Should().BeEquivalentTo(actual);
    }
    results.Where(r => r.PaymentMethod is "card" or "googlepay" or "applepay")
      .Should().HaveCount(3).And.OnlyContain(r => r.CardBrand == "visa" && r.CardLast4 == "5624");
    results.Single(r => r.PaymentMethod == "pay_now").CardLast4.Should().BeNull();
    results.Single(r => r.Id == unlinked.Id).SourceKind.Should().BeNull();
    results.Single(r => r.Id == unlinked.Id).SourceId.Should().BeNull();
    results.Single(r => r.Id == unlinked.Id).PaymentMethod.Should().BeNull();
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
