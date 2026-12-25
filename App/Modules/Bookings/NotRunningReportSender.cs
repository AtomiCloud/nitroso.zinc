using System.Globalization;
using System.Net;
using System.Net.Mail;
using App.Modules.Withdrawals.Data;
using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Booking;
using Domain.Roles;
using Domain.Timings;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;

namespace App.Modules.Bookings;

// Tells every admin and owner, in ONE mail, which trains KTMB cancelled and how many bookings were cancelled for them.
// Sums only, no people. Each refund is reported once: a mail whose fate is unknown is never sent again.
public class NotRunningReportSender(
  INotRunningEmailRepository repo,
  IRoleGrantRepository roles,
  IEmailRenderer renderer,
  ISmtpClientFactory smtp,
  IOptionsMonitor<AppOption> app,
  IOptionsMonitor<DomainOptions> domain,
  ILogger<NotRunningReportSender> logger,
  TimeProvider? time = null
)
{
  private readonly TimeProvider time = time ?? TimeProvider.System;

  public TimeSpan Deadline { get; init; } = WithdrawalEmailSend.SendDeadline;

  public async Task Send()
  {
    if (!app.CurrentValue.NotRunning.Email) return;
    var found = await repo.Unreported();
    if (found.IsFailure() || found.Get() is not { Trains.Length: > 0 } report) return;

    if (await this.Recipients() is not { } to) return;
    if (to.Length == 0)
    {
      // not claimed, so the next run tries again; until then the admins' list says so (NobodyToTell)
      logger.LogError("Train-not-running report: nobody with an admin or owner grant has an email address, so nobody was told");
      return;
    }

    var html = await renderer.RenderEmail("trains-cancelled-admin", Variables(report.Trains, domain.CurrentValue));
    if (html.IsFailure())
    {
      logger.LogError("Train-not-running report: the mail could not be made ({Failure})", html.FailureOrDefault()!.GetType().Name);
      return;
    }
    var claimed = await repo.ClaimReport(report.Bookings, this.time.GetUtcNow().UtcDateTime);
    if (claimed.IsFailure() || !claimed.Get()) return;

    Result<Unit> sent;
    try
    {
      sent = await smtp.Get(SmtpProviders.Transactional)
        .SendAsync(new SmtpEmailMessage { To = string.Join(",", to), Subject = Subject(report.Trains), Body = html.Get() })
        .WaitAsync(this.Deadline);
    }
    catch (Exception e) { sent = e; }
    if (sent.IsSuccess()) return;

    // by TYPE only: messages can echo an address
    var failure = sent.FailureOrDefault()!;
    if (ReachedNobody(failure, to.Length))
    {
      await repo.ReleaseReport(report.Bookings);
      logger.LogError("Train-not-running report was refused ({Failure}); the next run tries again", failure.GetType().Name);
      return;
    }
    logger.LogError("Train-not-running report: unknown whether everybody got it ({Failure}); not sent again", failure.GetType().Name);
  }

  // a report is owed right now, and there is nobody to send it to
  public async Task<bool> NobodyToTell()
  {
    if (!app.CurrentValue.NotRunning.Email) return false;
    var owed = await repo.Unreported();
    return owed.IsSuccess() && owed.Get().Trains.Length > 0 && await this.Recipients() is { Length: 0 };
  }

  // null = could not be read
  private async Task<string[]?> Recipients()
  {
    var staff = await roles.StaffEmails();
    return staff.IsFailure()
      ? null
      : staff.Get().Select(e => e.Trim()).Where(Plain).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
  }

  // one refused address among several: the others may well have it. All refused: nothing was sent
  public static bool ReachedNobody(Exception failure, int recipients)
  {
    for (var e = failure; e != null; e = e.InnerException)
    {
      if (e is SmtpFailedRecipientsException several) return several.InnerExceptions.Length >= recipients;
      if (e is SmtpFailedRecipientException && recipients > 1) return false;
    }
    return SmtpSendFailure.Classify(failure) == EmailAttemptResult.DefinitelyFailed;
  }

  // the addresses are joined with commas
  private static bool Plain(string email) =>
    MailAddress.TryCreate(email, out var a) && a.Address == email && email.IndexOfAny([',', ';', '"', ' ']) < 0;

  private static string Count(int n, string one) => n == 1 ? $"1 {one}" : $"{n} {one}s";

  private static string Sgd(decimal amount) => string.Create(CultureInfo.InvariantCulture, $"SGD {amount:0.00}");

  public static string Subject(CancelledTrain[] trains) =>
    $"BunnyBooker - KTMB cancelled {Count(trains.Length, "train")}, {Count(trains.Sum(t => t.Bookings), "booking")} refunded";

  public static object Variables(CancelledTrain[] trains, DomainOptions o)
  {
    var bookings = trains.Sum(t => t.Bookings);
    var told = trains.Sum(t => t.Told);
    return new
    {
      baseUrl = o.BaseUrl, whatsappUrl = o.WhatsAppUrl, telegramUrl = o.TelegramUrl, supportEmail = o.SupportEmail,
      userEmail = "all admins and owners",
      trains = Count(trains.Length, "train"),
      summary = $"{Count(bookings, "booking")} {(bookings == 1 ? "was" : "were")} cancelled. {Sgd(trains.Sum(t => t.Refunded))} went back to the customers' wallets.",
      told = told == bookings
        ? "The customers were told by e-mail."
        : $"The customer was told by e-mail for {Count(told, "booking")}, and not for {bookings - told} (they turned e-mails off, or the mail did not go out).",
      rows = string.Concat(trains.Select(Row)),
    };
  }

  // put into the page as it is, so everything is encoded here
  private static string Row(CancelledTrain t)
  {
    var weekly = t.Weekly
      ? $"<br><span style=\"color:#6b7280;font-size:12px\">KTMB does not run this time on this weekday ({t.Date.ToString("dddd", CultureInfo.InvariantCulture)})</span>"
      : "";
    string[] cells =
    [
      t.Date.ToString("ddd, MMM dd yyyy", CultureInfo.InvariantCulture), t.Time.ToString("HH:mm", CultureInfo.InvariantCulture),
      t.Direction == TrainDirection.JToW ? "Johor Bahru → Singapore" : "Singapore → Johor Bahru",
      t.Bookings.ToString(CultureInfo.InvariantCulture), Sgd(t.Refunded),
    ];
    return $"<tr>{string.Concat(cells.Select((c, i) => $"<td style=\"padding:8px;border-bottom:1px solid #e5e7eb;font-size:14px;color:#111827\">{WebUtility.HtmlEncode(c)}{(i == 1 ? weekly : "")}</td>"))}</tr>";
  }
}
