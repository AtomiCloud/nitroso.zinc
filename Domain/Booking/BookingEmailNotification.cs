using Domain.User;

namespace Domain.Booking;

public enum BookingEmailNotificationType
{
  Completed,
  Cancelled,
  Terminated,
  Refunded,
  Duplicate,
  RequireManualIntervention,
  NotRunning
}

public record BookingEmailNotificationRequest
{
  public required UserPrincipal User { get; init; }
  public required BookingPrincipal Booking { get; init; }
  public required BookingEmailNotificationType Type { get; init; }

  // send it although the user turned booking emails off
  public bool EvenIfOptedOut { get; init; }

  // what went back to the wallet; only for NotRunning
  public NotRunningEmail? Refund { get; init; }
}
