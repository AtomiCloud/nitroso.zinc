using System.Diagnostics;
using System.Text.Json;
using System.Transactions;
using App.Modules.Payments.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Payment;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Payments;

public class PaymentRacePostgresFactAttribute : FactAttribute
{
  public PaymentRacePostgresFactAttribute()
  {
    if (Environment.GetEnvironmentVariable("ZINC_TEST_POSTGRES_BIN") == null)
      Skip = "Set ZINC_TEST_POSTGRES_BIN to local PostgreSQL binaries to run the isolated database test";
  }
}

// Provider-backed races for PaymentRepository's status guard, on a throwaway
// Unix-socket-only PostgreSQL (opt-in: ZINC_TEST_POSTGRES_BIN). Each update
// runs exactly as production does: inside a RepeatableRead TransactionScope.
public class PaymentRepositoryRaceTests
{
  [PaymentRacePostgresFact]
  public async Task Stale_event_never_overwrites_a_succeeded_committed_concurrently()
  {
    await WithDatabase(async options =>
    {
      // (1) a context that loaded (and tracks) the payment while it was still
      // pending, then a SUCCEEDED is committed elsewhere, then the stale
      // event is applied through the tracking context
      var id = await SeedPending(options);
      await using (var stale = Ctx(options))
      {
        (await stale.Payments.SingleAsync(x => x.Id == id)).Status.Should().Be("REQUIRES_CUSTOMER_ACTION");
        await Apply(options, id, "SUCCEEDED", 20m);
        await InScope(() => Repo(stale).UpdateById(id, Event("REQUIRES_PAYMENT_METHOD", 0m)));
      }
      await AssertRow(options, id, "SUCCEEDED", 20m);

      // (2) the stale writer is blocked on the row lock while SUCCEEDED is
      // uncommitted; it must then fail (serialization) or see SUCCEEDED,
      // never write over it
      var id2 = await SeedPending(options);
      await using var a = Ctx(options);
      var scopeA = Scope();
      var succeeded = await Repo(a).UpdateById(id2, Event("SUCCEEDED", 40m));
      succeeded.IsSuccess().Should().BeTrue();
      var staleTask = Task.Run(() => InScope(() => Repo(Ctx(options)).UpdateById(id2, Event("REQUIRES_PAYMENT_METHOD", 0m))));
      await Task.Delay(500);
      staleTask.IsCompleted.Should().BeFalse("the stale writer must wait on the row lock");
      scopeA.Complete();
      scopeA.Dispose();
      await staleTask; // fails or is ignored; either way no overwrite
      await AssertRow(options, id2, "SUCCEEDED", 40m);
    });
  }

  private static PaymentRecord Event(string status, decimal captured) =>
    new()
    {
      Amount = 40m,
      CapturedAmount = captured,
      Currency = "SGD",
      LastUpdated = DateTime.UtcNow,
      Status = status,
      AdditionalData = JsonDocument.Parse("{}"),
    };

  // RequiresNew: each call is its own request in production; the async flow
  // option would otherwise let a concurrently started task join scope A
  private static TransactionScope Scope() =>
    new(
      TransactionScopeOption.RequiresNew,
      new TransactionOptions { IsolationLevel = IsolationLevel.RepeatableRead },
      TransactionScopeAsyncFlowOption.Enabled
    );

  // runs like ITransactionManager.Start: commit only on success, swallow
  // the expected serialization failure of the losing writer
  private static async Task InScope(Func<Task<Result<Payment?>>> f)
  {
    try
    {
      using var scope = Scope();
      var r = await f();
      if (r.IsSuccess())
        scope.Complete();
    }
    catch (Exception)
    {
      // a losing concurrent writer: rolled back, the webhook would retry
    }
  }

  private static async Task Apply(LocalOptions o, Guid id, string status, decimal captured)
  {
    await using var c = Ctx(o);
    await InScope(() => Repo(c).UpdateById(id, Event(status, captured)));
  }

  private static async Task AssertRow(LocalOptions o, Guid id, string status, decimal captured)
  {
    await using var c = Ctx(o);
    var row = await c.Payments.AsNoTracking().SingleAsync(x => x.Id == id);
    row.Status.Should().Be(status);
    row.CapturedAmount.Should().Be(captured);
  }

  internal static async Task<Guid> SeedPending(LocalOptions o)
  {
    await using var c = Ctx(o);
    var user = $"race-{Guid.NewGuid():N}";
    var wallet = Guid.NewGuid();
    var id = Guid.NewGuid();
    c.Users.Add(new UserData { Id = user, Username = user });
    c.Wallets.Add(new WalletData { Id = wallet, UserId = user });
    c.Payments.Add(
      new PaymentData
      {
        Id = id,
        WalletId = wallet,
        CreatedAt = DateTime.UtcNow,
        ExternalReference = $"int_{id:N}",
        Gateway = "Airwallex",
        Currency = "SGD",
        Amount = 40m,
        CapturedAmount = 0m,
        Status = "REQUIRES_CUSTOMER_ACTION",
        LastUpdated = DateTime.UtcNow,
        AdditionalData = JsonDocument.Parse("{}"),
        Statuses = new() { Statuses = [] },
      }
    );
    await c.SaveChangesAsync();
    return id;
  }

  internal static MainDbContext Ctx(LocalOptions o) => new(o, NullLoggerFactory.Instance);

  private static PaymentRepository Repo(MainDbContext c) =>
    new(c, NullLogger<PaymentRepository>.Instance);

  internal static async Task WithDatabase(Func<LocalOptions, Task> body)
  {
    var bin = Environment.GetEnvironmentVariable("ZINC_TEST_POSTGRES_BIN")!;
    var root = Path.Combine(Path.GetTempPath(), $"zinc-payrace-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    var data = Path.Combine(root, "data");
    var started = false;
    try
    {
      await Run(bin, "initdb", "-D", data, "-U", "race_test", "-A", "trust", "--no-locale", "--encoding=UTF8");
      // Unix socket only: this test cannot reach a remote database
      await Run(bin, "pg_ctl", "-D", data, "-l", Path.Combine(root, "postgres.log"), "-o", $"-h '' -k {root}", "-w", "start");
      started = true;
      var options = new LocalOptions(root);
      await using (var c = Ctx(options))
        await c.Database.MigrateAsync();
      await body(options);
    }
    finally
    {
      if (started)
        await Run(bin, "pg_ctl", "-D", data, "-m", "immediate", "-w", "stop");
      Directory.Delete(root, recursive: true);
    }
  }

  private static async Task Run(string bin, string command, params string[] args)
  {
    var start = new ProcessStartInfo(Path.Combine(bin, command))
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
    };
    foreach (var arg in args)
      start.ArgumentList.Add(arg);
    using var process = Process.Start(start)!;
    var output = process.StandardOutput.ReadToEndAsync();
    var error = process.StandardError.ReadToEndAsync();
    await process.WaitForExitAsync();
    process.ExitCode.Should().Be(0, await output + await error);
  }

  internal sealed class LocalOptions(string socket) : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue { get; } =
      new()
      {
        [MainDbContext.Key] = new()
        {
          Host = socket,
          Port = 5432,
          Database = "postgres",
          User = "race_test",
        },
      };

    public Dictionary<string, DatabaseOption> Get(string? name) => CurrentValue;

    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) =>
      null;
  }
}
