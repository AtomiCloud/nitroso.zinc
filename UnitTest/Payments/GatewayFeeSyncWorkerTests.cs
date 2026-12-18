using App.Modules.Common;
using App.Modules.Payments;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Payment;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace UnitTest.Payments;

// The fee worker's tick wiring: the scoped pacer is the one the services get
// from DI, and once it is exhausted by 429s the tick skips its two sweeps.
public class GatewayFeeSyncWorkerTests
{
  private sealed class Gateway : IGatewayFeeSource, IGatewayAccountFeeSource, IKtmbTopupSource
  {
    public bool Throttle;
    public int BySourceCalls;
    public int AccountFeeCalls;
    public int TopupCalls;

    public Task<Result<IEnumerable<GatewayFeeLine>>> BySource(PendingFeeSource source)
    {
      this.BySourceCalls++;
      return Task.FromResult<Result<IEnumerable<GatewayFeeLine>>>(
        this.Throttle ? new GatewayRateLimitedException("429") : Array.Empty<GatewayFeeLine>()
      );
    }

    Task<Result<IEnumerable<GatewayAccountFeeLine>>> IGatewayAccountFeeSource.InRange(DateTime fromUtc, DateTime toUtc)
    {
      this.AccountFeeCalls++;
      return Task.FromResult<Result<IEnumerable<GatewayAccountFeeLine>>>(Array.Empty<GatewayAccountFeeLine>());
    }

    Task<Result<IEnumerable<KtmbTopupLine>>> IKtmbTopupSource.InRange(DateTime fromUtc, DateTime toUtc)
    {
      this.TopupCalls++;
      return Task.FromResult<Result<IEnumerable<KtmbTopupLine>>>(Array.Empty<KtmbTopupLine>());
    }
  }

  private sealed class Repo : IGatewayFeeRepository, IKtmbTopupRepository
  {
    public Task<Result<IEnumerable<PendingFeeSource>>> ListPendingSources(
      DateTime after,
      DateTime before,
      IReadOnlyCollection<string> exclude,
      int max
    ) =>
      Task.FromResult<Result<IEnumerable<PendingFeeSource>>>(
        new[] { "int_1", "int_2" }
          .Where(x => !exclude.Contains(x))
          .Select(x => new PendingFeeSource { SourceId = x, SourceType = GatewayFeeSourceType.Payment })
          .ToArray()
      );

    public Task<Result<int>> Upsert(IEnumerable<GatewayFeeRecord> records) => Task.FromResult<Result<int>>(records.Count());

    public Task<Result<DateTime?>> LatestAccountFeeTransactedAt() => Task.FromResult<Result<DateTime?>>((DateTime?)null);

    public Task<Result<int>> Upsert(IEnumerable<KtmbTopupRecord> records) => Task.FromResult<Result<int>>(records.Count());

    public Task<Result<DateTime?>> LatestGatewayPostedAt() => Task.FromResult<Result<DateTime?>>((DateTime?)null);
  }

  // the production registrations of the pacer and the fee services, over fakes
  private static (IServiceProvider Services, Gateway Gateway) Build(bool throttle)
  {
    var gateway = new Gateway { Throttle = throttle };
    var repo = new Repo();
    var pacing = new BackgroundSyncOption { GatewayCallSpacingMs = 0, RateLimitBaseBackoffMs = 0 }.ToPacing();
    var services = new ServiceCollection()
      .AddLogging()
      .AddSingleton<IBackgroundJobLock>(new BackgroundJobTests.FakeLock())
      .AddSingleton<IGatewayFeeSource>(gateway)
      .AddSingleton<IGatewayAccountFeeSource>(gateway)
      .AddSingleton<IKtmbTopupSource>(gateway)
      .AddSingleton<IGatewayFeeRepository>(repo)
      .AddSingleton<IKtmbTopupRepository>(repo)
      .AddScoped(_ => new GatewayCallPacer(pacing))
      .AddScoped<IGatewayFeeSyncService, GatewayFeeSyncService>()
      .AddScoped<GatewayFeeSyncRunner>()
      .AddScoped<GatewayAccountFeeSweep>()
      .AddScoped<KtmbTopupSweep>()
      .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    return (services, gateway);
  }

  private static GatewayFeeSyncWorker Worker(IServiceProvider services) =>
    new(
      services.GetRequiredService<IServiceScopeFactory>(),
      BackgroundJobTests.NoDelay(),
      services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<GatewayFeeSyncWorker>>()
    );

  [Fact]
  public async Task A_tick_runs_the_drain_and_both_sweeps()
  {
    var (services, gateway) = Build(throttle: false);

    (await Worker(services).TickOnce(CancellationToken.None)).Should().BeTrue();

    gateway.BySourceCalls.Should().Be(2);
    gateway.AccountFeeCalls.Should().Be(1);
    gateway.TopupCalls.Should().Be(1);
  }

  [Fact]
  public async Task When_the_gateway_keeps_throttling_the_tick_skips_both_sweeps()
  {
    var (services, gateway) = Build(throttle: true);

    (await Worker(services).TickOnce(CancellationToken.None)).Should().BeTrue();

    gateway.BySourceCalls.Should().Be(4, "one call + 3 retries on the first source, then the tick stops");
    gateway.AccountFeeCalls.Should().Be(0);
    gateway.TopupCalls.Should().Be(0);
  }

  [Fact]
  public async Task The_services_share_their_scopes_pacer_from_DI()
  {
    var (services, gateway) = Build(throttle: false);
    await using var scope = services.CreateAsyncScope();
    var pacer = scope.ServiceProvider.GetRequiredService<GatewayCallPacer>();

    // exhaust the scope's pacer: the DI-built service must see it
    gateway.Throttle = true;
    await pacer.Call(() => scope.ServiceProvider.GetRequiredService<IGatewayFeeSource>().BySource(
      new PendingFeeSource { SourceId = "x", SourceType = GatewayFeeSourceType.Payment }));
    pacer.Exhausted.Should().BeTrue();
    var before = gateway.BySourceCalls;

    var r = await scope.ServiceProvider.GetRequiredService<IGatewayFeeSyncService>().Sync(new GatewayFeeSyncQuery());

    r.SuccessOrDefault().RateLimited.Should().BeTrue();
    gateway.BySourceCalls.Should().Be(before, "the exhausted scoped pacer stops the call before the gateway");
  }
}
