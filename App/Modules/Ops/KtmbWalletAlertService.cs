using App.StartUp.Database;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Smtp;
using CSharp_Result;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace App.Modules.Ops;

// What tin tells zinc when KTMB refuses a payment because the KTM e-wallet is empty.
public record KtmbWalletLowSpec
{
  // when the refusals started (UTC); null = "now"
  public DateTime? FirstRefusalAt { get; init; }

  // a dry run for the owner: the subject says [TEST]
  public bool Test { get; init; }
}

public interface IKtmbWalletAlertService
{
  // Emails the one configured alert user; returns 1 when sent, 0 when nobody could be told.
  Task<Result<int>> Alert(KtmbWalletLowSpec spec);
}

// Owner alert: "KTMB wallet is empty, ticket buying has stopped". Goes to ONE account only: the user id in
// App:KtmbWalletAlert:OwnerUserId, looked up at send time so the address is always the current one (no email in
// git). Never to customers, admins or other owners. If the key is empty, or the user is missing, wiped or has no
// email, nothing is sent and an ERROR says exactly which. No customer data in the body.
// tin sends it once per episode; zinc keeps no state, so this is safe to call again.
public class KtmbWalletAlertService(
  MainDbContext db,
  ISmtpClientFactory smtpClientFactory,
  IOptionsMonitor<AppOption> options,
  ILogger<KtmbWalletAlertService> logger
) : IKtmbWalletAlertService
{
  public async Task<Result<int>> Alert(KtmbWalletLowSpec spec)
  {
    try
    {
      var userId = options.CurrentValue.KtmbWalletAlert?.OwnerUserId?.Trim();
      if (string.IsNullOrEmpty(userId))
      {
        logger.LogError(
          "KTMB wallet is empty but nobody was told: App:KtmbWalletAlert:OwnerUserId is not set"
        );
        return 0;
      }

      var user = await db
        .Users.AsNoTracking()
        .Where(u => u.Id == userId)
        .Select(u => new
        {
          u.WipedAt,
          u.Email,
        })
        .FirstOrDefaultAsync();
      if (user == null)
      {
        logger.LogError(
          "KTMB wallet is empty but nobody was told: the configured alert user {UserId} does not exist",
          userId
        );
        return 0;
      }
      if (user.WipedAt != null)
      {
        logger.LogError(
          "KTMB wallet is empty but nobody was told: the configured alert user {UserId} was wiped",
          userId
        );
        return 0;
      }
      if (string.IsNullOrWhiteSpace(user.Email))
      {
        logger.LogError(
          "KTMB wallet is empty but nobody was told: the configured alert user {UserId} has no email",
          userId
        );
        return 0;
      }

      var started = spec.FirstRefusalAt ?? DateTime.UtcNow;
      var subject =
        (spec.Test ? "[TEST] " : "")
        + "BunnyBooker: KTMB wallet is empty, ticket buying has stopped";
      var r = await smtpClientFactory
        .Get(SmtpProviders.Transactional)
        .SendAsync(
          new SmtpEmailMessage
          {
            To = user.Email,
            Subject = subject,
            Body = Body(started),
            IsHtml = false,
          }
        );
      // a failed send is an error so tin retries later
      if (r.IsFailure())
      {
        logger.LogError(r.FailureOrDefault(), "KTMB wallet alert email to {UserId} failed", userId);
        return r.FailureOrDefault();
      }

      logger.LogWarning("KTMB wallet alert sent to {UserId} (test={Test})", userId, spec.Test);
      return 1;
    }
    catch (Exception e)
    {
      logger.LogError(e, "KTMB wallet alert failed");
      return e;
    }
  }

  private static string Sgt(DateTime utc) =>
    DateTime
      .SpecifyKind(utc, DateTimeKind.Utc)
      .AddHours(8)
      .ToString("d MMMM yyyy, h:mm tt 'SGT'", global::System.Globalization.CultureInfo.InvariantCulture);

  private static string Body(DateTime startedUtc) =>
    "KTMB has refused to take payment because the KTM wallet balance is too low.\n"
    + "\n"
    + $"This started at {Sgt(startedUtc)}. No tickets can be bought until the wallet is topped up.\n"
    + "\n"
    + "What happens to bookings: bookings that cannot be bought stay waiting and are retried automatically. "
    + "A booking whose train leaves before it is bought is refunded as usual, so please top up soon.\n"
    + "\n"
    + "What to do: top up the KTM wallet.\n"
    + "\n"
    + "You will not get another email about this while it continues. A new email only comes if payments fail again after at least an hour with no failures.\n";
}
