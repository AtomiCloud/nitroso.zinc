using Domain.Booking;
using Domain.User;
using FluentAssertions;

namespace UnitTest.Bookings;

public class BookingEmailPolicyTests
{
  private static UserRecord User(bool notifications, string? email = "a@b.c") =>
    new() { Username = "u", Email = email, EmailNotifications = notifications };

  public static TheoryData<BookingEmailNotificationType> OptOutable =>
    new()
    {
      BookingEmailNotificationType.Cancelled,
      BookingEmailNotificationType.Refunded,
      BookingEmailNotificationType.Terminated,
      BookingEmailNotificationType.Duplicate,
      BookingEmailNotificationType.RequireManualIntervention,
    };

  [Theory]
  [MemberData(nameof(OptOutable))]
  public void Opted_out_user_gets_no_email_for_non_ticket_events(BookingEmailNotificationType type)
  {
    BookingEmailPolicy.ShouldSend(User(false), type).Should().BeFalse();
  }

  [Theory]
  [MemberData(nameof(OptOutable))]
  public void Opted_in_user_gets_every_email(BookingEmailNotificationType type)
  {
    BookingEmailPolicy.ShouldSend(User(true), type).Should().BeTrue();
  }

  [Fact]
  public void Ticket_bought_email_is_always_sent_even_when_opted_out()
  {
    BookingEmailPolicy.ShouldSend(User(false), BookingEmailNotificationType.Completed).Should().BeTrue();
  }

  [Fact]
  public void No_email_address_means_no_email()
  {
    BookingEmailPolicy.ShouldSend(User(true, null), BookingEmailNotificationType.Completed).Should().BeFalse();
    BookingEmailPolicy.ShouldSend(User(true, " "), BookingEmailNotificationType.Cancelled).Should().BeFalse();
  }

  [Fact]
  public void New_users_default_to_receiving_emails()
  {
    new UserRecord { Username = "u" }.EmailNotifications.Should().BeTrue();
  }
}
