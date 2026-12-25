using CSharp_Result;
using Domain.ServiceSwitch;

namespace UnitTest.ServiceSwitches;

// The switch store without a database: what the guards, the status cache and the controller see.
// Closed = the database says paused. Failing = every read fails (the real store logs and answers open).
internal sealed class FakeSwitchStore : IServiceSwitchStore
{
  public HashSet<string> Closed { get; } = [];
  public bool Failing { get; set; }
  public int Reads { get; private set; }
  public List<string> Asked { get; } = [];
  public List<(string Key, bool Enabled, string Reason, string Actor)> Flips { get; } = [];

  public static FakeSwitchStore Paused(params string[] keys)
  {
    var s = new FakeSwitchStore();
    foreach (var k in keys) s.Closed.Add(k);
    return s;
  }

  public Task<bool> IsOpen(string key)
  {
    Reads++;
    Asked.Add(key);
    return Task.FromResult(Failing || !Closed.Contains(key));
  }

  public Task<Result<ServiceStatus>> ReadStatus(CancellationToken ct = default)
  {
    Reads++;
    return Task.FromResult<Result<ServiceStatus>>(Failing
      ? new InvalidOperationException("database down")
      : new ServiceStatus(!Closed.Contains(ServiceSwitchKeys.Deposits), !Closed.Contains(ServiceSwitchKeys.NewBookings)));
  }

  private ServiceSwitchState State(string key) => Closed.Contains(key)
    ? new ServiceSwitchState(key, false, new DateTime(2026, 12, 25, 1, 0, 0, DateTimeKind.Utc), "alice", "because")
    : ServiceSwitchState.Open(key);

  public Task<Result<ServiceSwitchView>> View(int limit) =>
    Task.FromResult<Result<ServiceSwitchView>>(new ServiceSwitchView(
      State(ServiceSwitchKeys.Deposits), State(ServiceSwitchKeys.NewBookings),
      Flips.AsEnumerable().Reverse().Select(f => new ServiceSwitchHistoryItem(
        f.Key, f.Enabled, f.Enabled ? "resumed" : "paused", new DateTime(2026, 12, 25, 1, 0, 0, DateTimeKind.Utc), f.Actor, f.Reason)).ToArray()));

  public Task<Result<ServiceSwitchState>> Flip(string key, bool enabled, string reason, string actorId)
  {
    if (enabled == !Closed.Contains(key))
      return Task.FromResult<Result<ServiceSwitchState>>(ServiceSwitchException.Unchanged(key, enabled));
    if (enabled) Closed.Remove(key); else Closed.Add(key);
    Flips.Add((key, enabled, reason, actorId));
    return Task.FromResult<Result<ServiceSwitchState>>(new ServiceSwitchState(key, enabled, DateTime.UtcNow, actorId, reason));
  }
}
