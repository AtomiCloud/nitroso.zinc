using App.Modules.Common;
using App.Modules.Withdrawals;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Payments;

namespace UnitTest.Withdrawals;

// Builds the ReconcileWorker on its production wiring over a live rig: every scope gets its own
// DbContext + WithdrawalService (like one request), the real backoff store, and either the in-memory
// lock or the real Postgres advisory lock. The live database is shared by a test class, so the store
// only ever sees the withdrawals a test names (rows other tests left in flight are not its business).
internal static class AutoReconcileKit
{
  internal sealed class Monitor<T>(T value) : IOptionsMonitor<T>
  {
    public T CurrentValue { get; set; } = value;
    public T Get(string? name) => this.CurrentValue;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
  }

  internal sealed class Tally
  {
    public int Lists;
  }

  internal sealed class OnlyThese(IAutoReconcileStore inner, IReadOnlyCollection<Guid> ids, Tally tally) : IAutoReconcileStore
  {
    public async Task<Result<IReadOnlyList<Guid>>> Due(DateTime sentBefore, DateTime now, int limit, CancellationToken ct = default)
    {
      Interlocked.Increment(ref tally.Lists);
      var all = await inner.Due(sentBefore, now, 10_000, ct);
      if (all.IsFailure()) return all;
      return all.Get().Where(ids.Contains).Take(limit).ToList();
    }

    public async Task<Result<IReadOnlyList<Guid>>> DuePayments(DateTime createdAfter, DateTime createdBefore, DateTime now, int limit, CancellationToken ct = default)
    {
      Interlocked.Increment(ref tally.Lists);
      var all = await inner.DuePayments(createdAfter, createdBefore, now, 10_000, ct);
      if (all.IsFailure()) return all;
      return all.Get().Where(ids.Contains).Take(limit).ToList();
    }

    public Task<Result<AutoReconcileBackoff?>> Get(string kind, Guid subjectId, CancellationToken ct = default) => inner.Get(kind, subjectId, ct);
    public Task<Result<Unit>> Save(AutoReconcileBackoff backoff, CancellationToken ct = default) => inner.Save(backoff, ct);
    public Task<Result<Unit>> Clear(string kind, Guid subjectId, CancellationToken ct = default) => inner.Clear(kind, subjectId, ct);
    public Task<Result<int>> Prune(DateTime paymentsCreatedAfter, CancellationToken ct = default) => inner.Prune(paymentsCreatedAfter, ct);
  }

  private sealed class OwnedPayments(Domain.Payment.IPaymentReconcileService svc, IAsyncDisposable db) : IAsyncDisposable
  {
    public Domain.Payment.IPaymentReconcileService Svc { get; } = svc;
    public ValueTask DisposeAsync() => db.DisposeAsync();
  }

  private sealed class Owned(IWithdrawalService svc, IAsyncDisposable db) : IAsyncDisposable
  {
    public IWithdrawalService Svc { get; } = svc;
    public ValueTask DisposeAsync() => db.DisposeAsync();
  }

  public static AutoReconcileOption Fast(int minAgeSeconds = 0) => new()
  {
    Enabled = true, IntervalSeconds = 60, MinAgeSeconds = minAgeSeconds, MaxPerRun = 50, MaxPerMinute = 60, ItemSpacingMs = 0,
    FreeMisses = 0, MaxBackoffMinutes = 30,
  };

  public sealed record Built(ReconcileWorker Worker, Tally Tally, Monitor<AppOption> App, BackgroundJobTests.FakeLock? Lock);

  // build(): one scope's WithdrawalService and the DbContext it owns
  public static Built Worker(Func<MainDbContext> context, Func<(IWithdrawalService Svc, IAsyncDisposable Db)> build,
    IReadOnlyCollection<Guid> only, AutoReconcileOption? options = null, bool realLock = false,
    Func<(Domain.Payment.IPaymentReconcileService Svc, IAsyncDisposable Db)>? payments = null)
  {
    var tally = new Tally();
    var fake = realLock ? null : new BackgroundJobTests.FakeLock();
    var services = new ServiceCollection().AddLogging()
      .AddScoped(_ => context())
      .AddScoped(_ => { var (svc, db) = build(); return new Owned(svc, db); })
      .AddScoped(sp => sp.GetRequiredService<Owned>().Svc)
      .AddScoped(_ => { var (svc, db) = payments!(); return new OwnedPayments(svc, db); })
      .AddScoped(sp => sp.GetRequiredService<OwnedPayments>().Svc)
      .AddScoped<IAutoReconcileStore>(sp =>
      {
        var real = new AutoReconcileRepository(sp.GetRequiredService<MainDbContext>(), NullLogger<AutoReconcileRepository>.Instance);
        return new OnlyThese(real, only, tally);
      });
    if (realLock)
      services.AddScoped<IBackgroundJobLock>(sp =>
        new PostgresBackgroundJobLock(sp.GetRequiredService<MainDbContext>(), NullLogger<PostgresBackgroundJobLock>.Instance));
    else
      services.AddSingleton<IBackgroundJobLock>(fake!);
    var provider = services.BuildServiceProvider();
    var app = new Monitor<AppOption>(new AppOption { AutoReconcile = options ?? Fast() });
    var worker = new ReconcileWorker(provider.GetRequiredService<IServiceScopeFactory>(), BackgroundJobTests.NoDelay(), app,
      NullLogger<ReconcileWorker>.Instance, delay: (_, _) => Task.CompletedTask);
    return new Built(worker, tally, app, fake);
  }

  // the next cycle: past the shared min gap of the in-memory lock
  public static void NextCycle(this Built b, TimeSpan? by = null)
  {
    if (b.Lock != null) b.Lock.DbNow = b.Lock.DbNow.Add(by ?? TimeSpan.FromMinutes(2));
  }

  public static async Task<AutoReconcileBackoff?> Backoff(MainDbContext db, Guid id, string kind = AutoReconcileKinds.Withdrawal)
  {
    var r = await new AutoReconcileRepository(db, NullLogger<AutoReconcileRepository>.Instance).Get(kind, id);
    r.IsSuccess().Should().BeTrue();
    return r.Get();
  }
}
