using System.Globalization;
using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Smtp;
using App.Utility;
using CSharp_Result;
using Domain.Booking;
using Domain.Timings;
using Microsoft.Extensions.Options;

namespace App.Modules.Bookings.Data;

public class BookingEmailNotifierAdapter(
  ISmtpClientFactory smtpClientFactory,
  IOptionsMonitor<DomainOptions> options,
  IEmailRenderer emailRenderer,
  ILogger<BookingEmailNotifierAdapter> logger
) : IBookingEmailNotifier
{
  // CompletedAt is stored UTC but user-facing emails always speak SGT
  // (GMT+8); rendering the raw UTC value shows the wrong DAY near midnight
  private static string ToSgtDate(DateTime? utc) =>
    utc?.AddHours(8).ToString("ddd, MMM dd yyyy") ?? "Not Applicable";

  private static string Sgd(decimal amount) => "SGD " + amount.ToString("0.00", CultureInfo.InvariantCulture);

  public async Task<Result<(string, string)>> Rendering(BookingEmailNotificationRequest request)
  {
    logger.LogDebug("Rendering {NotificationType} email for user {UserId}", request.Type, request.User.Id);
    var o = options.CurrentValue;
    var email = request.Type switch
    {
      BookingEmailNotificationType.Cancelled => emailRenderer.RenderEmail("booking-cancelled", new
      {
        baseUrl = o.BaseUrl,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
        cancellationDate = ToSgtDate(request.Booking.Status.CompletedAt),
      }),
      BookingEmailNotificationType.Completed => emailRenderer.RenderEmail("booking-completed", new { 
        baseUrl = o.BaseUrl,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
        ticketNumber = request.Booking.Complete.TicketNumber,
        bookingNumber = request.Booking.Complete.BookingNumber,
      }),
      BookingEmailNotificationType.Refunded => emailRenderer.RenderEmail("booking-refunded", new
      {
        baseUrl = o.BaseUrl,
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
        refundDate = ToSgtDate(request.Booking.Status.CompletedAt),
      }),
      BookingEmailNotificationType.Terminated => emailRenderer.RenderEmail("booking-terminated", new
      {
        baseUrl = o.BaseUrl,
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
        terminationDate = ToSgtDate(request.Booking.Status.CompletedAt),
      }),
      BookingEmailNotificationType.Duplicate => emailRenderer.RenderEmail("booking-duplicate", new
      {
        baseUrl = o.BaseUrl,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
        duplicateDate = ToSgtDate(request.Booking.Status.CompletedAt),
      }),
      BookingEmailNotificationType.RequireManualIntervention => emailRenderer.RenderEmail("booking-manual-intervention", new
      {
        baseUrl = o.BaseUrl,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
      }),
      BookingEmailNotificationType.NotRunning when request.Refund is { } refund => emailRenderer.RenderEmail("booking-not-running", new
      {
        baseUrl = o.BaseUrl,
        whatsappUrl = o.WhatsAppUrl,
        telegramUrl = o.TelegramUrl,
        supportEmail = o.SupportEmail,
        userName = request.User.Record.Username.CapitalizeUsername(),
        userEmail = request.User.Record.Email,
        bookingId = request.Booking.Id,
        direction = request.Booking.Record.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
        bookingDate = request.Booking.Record.Date.ToString("ddd, MMM dd yyyy"),
        bookingTime = request.Booking.Record.Time.ToString("HH:mm"),
        refundDate = ToSgtDate(request.Booking.Status.CompletedAt),
        refunded = Sgd(refund.Refunded),
        boostNote = refund.BoostFee is { } boost ? $"This includes your boost fee of {Sgd(boost)}." : "",
      }),
      _ => throw new ArgumentOutOfRangeException(nameof(request.Type), request.Type, null)
    };

    
    
    return await email.Then(x =>
    {
      var subject = (request.Type) switch
      {
        BookingEmailNotificationType.Cancelled =>  "BunnyBooker - Cancelled Booking",
        BookingEmailNotificationType.Completed => "BunnyBooker - Confirmation",
        BookingEmailNotificationType.Refunded => "BunnyBooker - Refund",
        BookingEmailNotificationType.Terminated => "BunnyBooker - Terminated",
        BookingEmailNotificationType.Duplicate => "BunnyBooker - Duplicate Booking Refunded",
        BookingEmailNotificationType.RequireManualIntervention => "BunnyBooker - Booking Under Review",
        BookingEmailNotificationType.NotRunning => "BunnyBooker - KTMB cancelled your train, booking refunded",
        _ => throw new ArgumentOutOfRangeException(nameof(request.Type), request.Type, null)
      };
      return (subject, x);
    }, Errors.MapNone);
  }

  public async Task<Result<Unit>> SendNotification(BookingEmailNotificationRequest request)
  {
    logger.LogDebug("SMTP Sender trigger, sending {NotificationType} email for user {UserId}", request.Type, request.User.Id);
    if (string.IsNullOrWhiteSpace(request.User.Record.Email))
    {
      logger.LogWarning("Cannot send {NotificationType} email - user {UserId} has no email address",
        request.Type, request.User.Id);
      return new Unit();
    }

    if (!BookingEmailPolicy.ShouldSend(request.User.Record, request.Type, request.EvenIfOptedOut))
    {
      logger.LogInformation("Skipping {NotificationType} email - user {UserId} turned booking emails off",
        request.Type, request.User.Id);
      return new Unit();
    }

    try
    {
      var smtpClient = smtpClientFactory.Get(SmtpProviders.Transactional);

      // Generate email content using template service
      return await this.Rendering(request)
        .ThenAwait(async r =>
        {
          var (subject, html) = r;
          var smtpMessage = new SmtpEmailMessage
          {
            To = request.User.Record.Email, 
            Subject = subject, 
            Body = html, 
            IsHtml = true
          };
          logger.LogInformation("Sending {NotificationType} email notification to user {UserId}",
            request.Type, request.User.Id);
          return await smtpClient.SendAsync(smtpMessage);
          // no error mapper: with one, a RETURNED failure would be wrapped as a success
        });
     
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Failed to send {NotificationType} email notification to user {UserId}",
        request.Type, request.User.Id);
      return ex;
    }
  }
}
