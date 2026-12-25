using CSharp_Result;

namespace Domain.ServiceSwitch;

// Two operator switches that pause customer features without a release: new top-ups ("deposits")
// and new customer bookings ("new_bookings"). One row per switch in the ServiceSwitches table; a
// missing row means the feature is open. Every flip is one transaction: the row and an admin audit
// row (who, when, why) commit together or not at all.
public static class ServiceSwitchKeys
{
  public const string Deposits = "deposits";
  public const string NewBookings = "new_bookings";

  public static readonly IReadOnlyList<string> All = [Deposits, NewBookings];

  public static bool IsKnown(string? key) => key is Deposits or NewBookings;
}

public static class ServiceSwitchCodes
{
  public const string Unchanged = "unchanged";
  public const string UnknownKey = "service_switch_unknown";
  public const string ReasonInvalid = "service_switch_reason";
}

public static class ServiceSwitchRules
{
  public const int MinReason = 3;
  public const int MaxReason = 500;
  // the history list is the last 50 flips
  public const int MaxHistory = 50;

  // trimmed reason, or null when it is not 3-500 characters
  public static string? CleanReason(string? reason)
  {
    var r = (reason ?? "").Trim();
    return r.Length is >= MinReason and <= MaxReason ? r : null;
  }
}

public class ServiceSwitchException(string code, int status, string message) : Exception(message)
{
  public string Code => code;
  public int Status => status;

  public static ServiceSwitchException Unchanged(string key, bool enabled) =>
    new(ServiceSwitchCodes.Unchanged, 409, $"The '{key}' switch is already {(enabled ? "on" : "off")}");
}

// One switch as stored. A missing row is Enabled with every other field null.
public record ServiceSwitchState(string Key, bool Enabled, DateTime? ChangedAt, string? ChangedBy, string? Reason)
{
  public static ServiceSwitchState Open(string key) => new(key, true, null, null, null);
}

// One past flip, newest first, read from the admin audit rows. Action is "paused" or "resumed".
public record ServiceSwitchHistoryItem(string Key, bool Enabled, string Action, DateTime ChangedAt, string ChangedBy, string Reason);

public record ServiceSwitchView(
  ServiceSwitchState Deposits,
  ServiceSwitchState NewBookings,
  IReadOnlyList<ServiceSwitchHistoryItem> History
);

// What the database says (config is applied by the callers): true = open.
public record ServiceStatus(bool DepositsEnabled, bool NewBookingsEnabled)
{
  public static readonly ServiceStatus Open = new(true, true);
}

public interface IServiceSwitchStore
{
  // The guards' read: ONE fresh primary-key read, no cache, so a pause is effective at once. A failed
  // read is logged as an error and counts as OPEN: a database blip never closes sales by itself.
  Task<bool> IsOpen(string key);

  // both switches as stored (missing row = open); a failure is a failure (the cache decides what to do)
  Task<Result<ServiceStatus>> ReadStatus(CancellationToken ct = default);

  // both switches (with the actor's username where known) and the last `limit` flips
  Task<Result<ServiceSwitchView>> View(int limit);

  // one transaction: lock, compare, upsert the row, write the audit row. Same state again = 409 unchanged.
  Task<Result<ServiceSwitchState>> Flip(string key, bool enabled, string reason, string actorId);
}

// The public status read (polled by the web app): a 5 s per-pod cache over the store. Never throws.
public interface IServiceStatusReader
{
  Task<ServiceStatus> Status();

  // the next Status() reads the database again (called after a flip on this pod)
  void Invalidate();
}
