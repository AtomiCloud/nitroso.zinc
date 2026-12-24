using Domain.User;

namespace Domain.Booking;

public static class BookingEmailPolicy
{
  // Completed carries the ticket, so it is sent even when the user turned
  // booking emails off; every other booking email honours the opt-out
  public static bool AlwaysSent(BookingEmailNotificationType type) =>
    type == BookingEmailNotificationType.Completed;

  // evenIfOptedOut: a setting made this one email go to everybody
  public static bool ShouldSend(UserRecord user, BookingEmailNotificationType type, bool evenIfOptedOut = false) =>
    !string.IsNullOrWhiteSpace(user.Email) && (user.EmailNotifications || evenIfOptedOut || AlwaysSent(type));
}
