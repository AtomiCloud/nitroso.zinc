using Domain.User;

namespace Domain.Booking;

public static class BookingEmailPolicy
{
  // Completed carries the ticket, so it is sent even when the user turned
  // booking emails off; every other booking email honours the opt-out
  public static bool AlwaysSent(BookingEmailNotificationType type) =>
    type == BookingEmailNotificationType.Completed;

  public static bool ShouldSend(UserRecord user, BookingEmailNotificationType type) =>
    !string.IsNullOrWhiteSpace(user.Email) && (user.EmailNotifications || AlwaysSent(type));
}
