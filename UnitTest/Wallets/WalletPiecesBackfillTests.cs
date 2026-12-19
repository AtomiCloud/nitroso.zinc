using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using App.Modules.Bookings.Data;
using App.Modules.Payments.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.API.V1;
using App.Modules.Wallets.Data;
using App.Modules.Wallets.Data.Lots;
using App.StartUp.Database;
using App.StartUp.Options;
using App.StartUp.Registry;
using CSharp_Result;
using Domain.Transaction;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Wallets;

public class LocalPostgresFactAttribute : FactAttribute
{
  public LocalPostgresFactAttribute()
  {
    if (Environment.GetEnvironmentVariable("ZINC_TEST_POSTGRES_BIN") == null)
      Skip = "Set ZINC_TEST_POSTGRES_BIN to local PostgreSQL binaries to run the isolated database test";
  }
}

public class WalletPiecesBackfillTests
{
  [Fact]
  public void Endpoint_requires_admin_and_defaults_to_dry_run()
  {
    new WalletPiecesBackfillRequest().DryRun.Should().BeTrue();
    var action = typeof(WalletPiecesController).GetMethod(nameof(WalletPiecesController.Backfill))!;
    action.GetCustomAttribute<AuthorizeAttribute>()!.Policy.Should().Be(AuthPolicies.OnlyAdmin);
  }

  [LocalPostgresFact]
  public async Task Isolated_postgres_backfill_dry_run_apply_idempotency_mismatch_and_regressed_payment()
  {
    var bin = Environment.GetEnvironmentVariable("ZINC_TEST_POSTGRES_BIN")!;
    var root = Path.Combine(Path.GetTempPath(), $"zinc-lots-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    var data = Path.Combine(root, "data");
    var started = false;
    try
    {
      await Run(bin, "initdb", "-D", data, "-U", "lots_test", "-A", "trust", "--no-locale", "--encoding=UTF8");
      // Unix socket only: this test cannot connect to a remote database.
      await Run(bin, "pg_ctl", "-D", data, "-l", Path.Combine(root, "postgres.log"), "-o", $"-h '' -k {root}", "-w", "start");
      started = true;
      await using var db = new MainDbContext(new LocalOptions(root), NullLoggerFactory.Instance);
      await db.Database.MigrateAsync();
      var valid = new LedgerReplayTests.Ledger(101);
      valid.Deposit(10, "googlepay");
      valid.Add(TransactionType.BookingRequest, 3);
      var reversal = valid.Add(TransactionType.BookingCancel, 3);
      valid.Add(TransactionType.WithdrawRequest, 2);
      valid.Add(TransactionType.WithdrawComplete, 1.9m);
      valid.Add(TransactionType.WithdrawFee, 0.1m);
      var mismatch = new LedgerReplayTests.Ledger(102);
      mismatch.Deposit(5, "pay_now");
      var bookingId = Guid.NewGuid();
      await Seed(db, valid, valid.Balance.Usable);
      await Seed(db, mismatch, 8);
      (await db.Payments.SingleAsync(p => p.WalletId == mismatch.WalletId)).Method = null;
      var requestRow = valid.Rows.Single(r => r.Type == TransactionType.BookingRequest);
      db.Bookings.Add(new BookingData
      {
        Id = bookingId, UserId = "synthetic-101", TransactionId = requestRow.Id,
        CreatedAt = requestRow.CreatedAt, Date = new(2026, 1, 1), Time = new(5, 0),
        Passenger = new() { FullName = "Synthetic", PassportNumber = "synthetic", Gender = 0, PassportExpiry = new(2030, 1, 1) },
      });
      await db.SaveChangesAsync();
      db.ChangeTracker.Clear();
      var runner = new WalletPiecesBackfill(db, UnitTest.Admin.AdminAuditKit.Log(db, new UnitTest.Admin.TestAuditActor()));
      var dryRun = (await runner.Run(new())).SuccessOrDefault();
      (await db.AdminAuditEvents.CountAsync()).Should().Be(0, "a dry run is not an admin money action");
      dryRun.Wallets.Single(w => w.WalletId == valid.WalletId).Status.Should().Be("would-apply");
      dryRun.Wallets.Single(w => w.WalletId == mismatch.WalletId).Status.Should().Be("mismatch");
      dryRun.Wallets.Single(w => w.WalletId == mismatch.WalletId).NullMethodDeposits.Should().Be(1);
      dryRun.Wallets.Single(w => w.WalletId == valid.WalletId).NullMethodDeposits.Should().Be(0);
      (await db.WalletLots.CountAsync()).Should().Be(0);
      (await db.Transactions.SingleAsync(t => t.Id == requestRow.Id)).BookingId.Should().BeNull();
      db.ChangeTracker.Clear();
      var applied = (await runner.Run(new() { DryRun = false })).SuccessOrDefault();
      applied.Wallets.Single(w => w.WalletId == valid.WalletId).Status.Should().Be("applied");
      (await db.WalletLots.SingleAsync()).Source.Should().Be((short)Domain.Wallet.Lots.LotSource.Card);
      var movements = await db.LotMovements.CountAsync();
      movements.Should().BeGreaterThan(0);
      (await db.Transactions.SingleAsync(t => t.Id == reversal.Id)).ReversesTransactionId.Should().Be(requestRow.Id);
      (await db.Transactions.SingleAsync(t => t.Id == reversal.Id)).BookingId.Should().Be(bookingId);
      (await db.Wallets.SingleAsync(w => w.Id == valid.WalletId)).Usable.Should().Be(valid.Balance.Usable);
      (await runner.Run(new() { DryRun = false })).SuccessOrDefault().Wallets.Single(w => w.WalletId == valid.WalletId).Status.Should().Be("already-has-lots");
      // the activation is audited once per applied wallet (in its transaction); nothing for a mismatch or a re-run
      var audit = await db.AdminAuditEvents.AsNoTracking().ToListAsync();
      audit.Should().ContainSingle().Which.Should().Match<App.Modules.Admin.Data.AdminAuditEventData>(a =>
        a.Type == Domain.Audit.AdminAuditTypes.WalletPiecesBackfill && a.WalletId == valid.WalletId && a.Amount == valid.Balance.Usable);
      (await db.LotMovements.CountAsync()).Should().Be(movements);
      (await db.WalletLots.CountAsync(l => l.WalletId == mismatch.WalletId)).Should().Be(0);
      // Explicit empty selection never expands into all wallets.
      (await runner.Run(new() { WalletIds = [] })).SuccessOrDefault().Wallets.Should().BeEmpty();

      var concurrent = new LedgerReplayTests.Ledger(103);
      concurrent.Deposit(7, "pay_now");
      await Seed(db, concurrent, 7);
      db.ChangeTracker.Clear();
      await using var first = new MainDbContext(new LocalOptions(root), NullLoggerFactory.Instance);
      await using var second = new MainDbContext(new LocalOptions(root), NullLoggerFactory.Instance);
      var parallel = await Task.WhenAll(
        new WalletPiecesBackfill(first).Run(new() { DryRun = false, WalletIds = [concurrent.WalletId] }),
        new WalletPiecesBackfill(second).Run(new() { DryRun = false, WalletIds = [concurrent.WalletId] }));
      parallel.Select(r => r.SuccessOrDefault().Wallets.Single().Status).Should().BeEquivalentTo(["applied", "already-has-lots"]);
      (await db.WalletLots.CountAsync(l => l.WalletId == concurrent.WalletId)).Should().Be(1);

      // Equal net balance changes still alter funding attribution.
      valid.Add(TransactionType.Transfer, 1);
      valid.Add(TransactionType.Transfer, 1, inflow: true);
      foreach (var row in valid.Rows.TakeLast(2))
        db.Transactions.Add(new() { Id = row.Id, WalletId = valid.WalletId, CreatedAt = row.CreatedAt, Amount = row.Amount,
          TransactionType = (short)row.Type, From = row.From, To = row.To, Description = row.Description });
      await db.SaveChangesAsync();
      db.ChangeTracker.Clear();
      var changedLedger = (await runner.Run(new() { WalletIds = [valid.WalletId] })).SuccessOrDefault().Wallets.Single();
      changedLedger.Status.Should().Be("existing-lots-stale");
      changedLedger.Issues.Should().HaveCount(2);
      changedLedger.Replayed.Should().BeEquivalentTo(changedLedger.Expected);
      await db.Payments.Where(p => p.WalletId == valid.WalletId).ExecuteUpdateAsync(s => s.SetProperty(p => p.Method, "pay_now"));
      var changedSource = (await runner.Run(new() { WalletIds = [valid.WalletId] })).SuccessOrDefault().Wallets.Single();
      changedSource.Status.Should().Be("existing-lots-stale");
      changedSource.Issues.Should().Contain(i => i.Reason.Contains("method changed"));

      // Z3 does not wire ordinary wallet writes yet. A rerun must expose stale
      // lots instead of presenting the current wallet row as a verified replay.
      await db.Wallets.Where(w => w.Id == valid.WalletId).ExecuteUpdateAsync(s => s.SetProperty(w => w.Usable, w => w.Usable + 1));
      var stale = (await runner.Run(new() { WalletIds = [valid.WalletId] })).SuccessOrDefault().Wallets.Single();
      stale.Status.Should().Be("existing-lots-mismatch");
      stale.Replayed.Usable.Should().Be(valid.Balance.Usable);
      stale.Expected.Usable.Should().Be(valid.Balance.Usable + 1);

      // Optional new links must preserve existing booking/account deletion.
      db.ChangeTracker.Clear();
      await db.Bookings.Where(b => b.Id == bookingId).ExecuteDeleteAsync();
      (await db.Transactions.SingleAsync(t => t.Id == reversal.Id)).BookingId.Should().BeNull();
      (await db.LotMovements.CountAsync()).Should().BeGreaterThan(0);
      db.ChangeTracker.Clear();
      await db.Users.Where(u => u.Id == "synthetic-101").ExecuteDeleteAsync();
      (await db.WalletLots.CountAsync(l => l.WalletId == valid.WalletId)).Should().Be(0);
      (await db.Transactions.CountAsync(t => t.WalletId == valid.WalletId)).Should().Be(0);
      (await db.LotMovements.CountAsync()).Should().Be(1); // only concurrent wallet's deposit remains
    }
    finally
    {
      if (started) await Run(bin, "pg_ctl", "-D", data, "-m", "immediate", "-w", "stop");
      Directory.Delete(root, recursive: true);
    }
  }

  private static async Task Seed(MainDbContext db, LedgerReplayTests.Ledger ledger, decimal usable)
  {
    var user = $"synthetic-{ledger.WalletId.ToByteArray()[0]}";
    db.Users.Add(new UserData { Id = user, Username = user });
    db.Wallets.Add(new WalletData { Id = ledger.WalletId, UserId = user, Usable = usable, BookingReserve = ledger.Balance.BookingReserve, WithdrawReserve = ledger.Balance.WithdrawReserve });
    foreach (var payment in ledger.Payments)
      db.Payments.Add(new PaymentData
      {
        Id = payment.Key, WalletId = ledger.WalletId, CreatedAt = ledger.Rows[0].CreatedAt,
        ExternalReference = "synthetic-intent", Gateway = "synthetic", Currency = "SGD",
        // Deliberately regressed. The credited ledger deposit remains funding.
        Status = "REQUIRES_PAYMENT_METHOD", CapturedAmount = 0,
        Method = payment.Value.Source == Domain.Wallet.Lots.LotSource.Card ? "googlepay" : "pay_now",
        AdditionalData = JsonDocument.Parse("{}"), Statuses = new() { Statuses = [] },
      });
    foreach (var row in ledger.Rows)
      db.Transactions.Add(new() { Id = row.Id, WalletId = ledger.WalletId, CreatedAt = row.CreatedAt, Amount = row.Amount, TransactionType = (short)row.Type, From = row.From, To = row.To, Description = row.Description, PaymentId = row.PaymentId });
    await db.SaveChangesAsync();
  }

  private static async Task Run(string bin, string command, params string[] args)
  {
    var start = new ProcessStartInfo(Path.Combine(bin, command)) { RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var arg in args) start.ArgumentList.Add(arg);
    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEndAsync();
    var error = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    process.ExitCode.Should().Be(0, await output + await error);
  }

  private sealed class LocalOptions(string socket) : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue { get; } = new()
    {
      [MainDbContext.Key] = new() { Host = socket, Port = 5432, Database = "postgres", User = "lots_test" },
    };
    public Dictionary<string, DatabaseOption> Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }
}
