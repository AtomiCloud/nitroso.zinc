using Domain.ServiceSwitch;

namespace App.Modules.ServiceSwitches.Data;

// Where the cache reads from (the database). Throws when the read fails.
public interface IServiceStatusSource
{
  Task<ServiceStatus> Read(CancellationToken ct);
}

// A scope per read: the cache is a singleton, the store (and its DbContext) is scoped.
public class ScopedServiceStatusSource(IServiceScopeFactory scopes) : IServiceStatusSource
{
  public async Task<ServiceStatus> Read(CancellationToken ct)
  {
    await using var scope = scopes.CreateAsyncScope();
    var read = await scope.ServiceProvider.GetRequiredService<IServiceSwitchStore>().ReadStatus(ct);
    return read.IsFailure() ? throw read.FailureOrDefault()! : read.Get();
  }
}

// GET Service/switches (anonymous, polled by the web app) reads this: one database read per pod per 5 s.
// A failed read keeps the last known value (and waits a period before trying again); with nothing known
// the answer is OPEN, so a database blip never closes sales by itself. The guards NEVER use this.
public class ServiceStatusCache(
  IServiceStatusSource source, TimeProvider clock, ILogger<ServiceStatusCache> logger, TimeSpan? readTimeout = null
) : IServiceStatusReader
{
  public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(5);

  private readonly SemaphoreSlim gate = new(1, 1);
  private readonly TimeSpan timeout = readTimeout ?? TimeSpan.FromSeconds(2);
  private ServiceStatus? known;
  private long validUntilTicks = long.MinValue;

  public async Task<ServiceStatus> Status()
  {
    if (Fresh()) return known ?? ServiceStatus.Open;
    await gate.WaitAsync();
    try
    {
      // another caller may have refreshed while this one waited
      if (Fresh()) return known ?? ServiceStatus.Open;
      try
      {
        using var cts = new CancellationTokenSource(timeout, clock);
        known = await source.Read(cts.Token);
      }
      catch (Exception e)
      {
        if (known == null)
          logger.LogError(e, "Could not read the service switches; no earlier value, so treating them as open");
        else
          logger.LogError(e, "Could not read the service switches; using the last known value");
      }
      Volatile.Write(ref validUntilTicks, clock.GetUtcNow().UtcTicks + Ttl.Ticks);
      return known ?? ServiceStatus.Open;
    }
    finally
    {
      gate.Release();
    }
  }

  public void Invalidate() => Volatile.Write(ref validUntilTicks, long.MinValue);

  private bool Fresh() => clock.GetUtcNow().UtcTicks < Volatile.Read(ref validUntilTicks);
}
