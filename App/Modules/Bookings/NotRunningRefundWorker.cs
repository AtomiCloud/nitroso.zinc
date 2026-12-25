using App.Modules.Common;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Booking;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;

namespace App.Modules.Bookings;

// Gives the money back for waiting bookings whose train KTMB does not run, and tells the customer. One pod per hour
// (SingleRunnerJob). What counts as "does not run" is NotRunningRule + MissingTrains; each booking is judged again inside
// its own refund transaction, in its own scope, so nothing read earlier in the run decides over money.
public class NotRunningRefundWorker(
  IServiceScopeFactory scopeFactory,
  IOptionsMonitor<BackgroundSyncOption> options,
  IOptionsMonitor<AppOption> app,
  ILogger<NotRunningRefundWorker> logger
) : SingleRunnerJob(scopeFactory, options, logger)
{
  public const string LockKey = "not-running-refund";

  private readonly IServiceScopeFactory scopes = scopeFactory;

  protected override string JobKey => LockKey;

  protected override TimeSpan Interval => TimeSpan.FromSeconds(Settings(app.CurrentValue.NotRunning).IntervalSeconds);

  // no mail, no refund
  public static bool On(NotRunningOption? o) => o is { AutoCancel: true, Email: true };

  // nested options are not annotation-validated at startup: clamp here
  public static NotRunningOption Settings(NotRunningOption? o)
  {
    o ??= new NotRunningOption();
    return new NotRunningOption
    {
      AutoCancel = o.AutoCancel,
      Email = o.Email,
      EmailOptedOut = o.EmailOptedOut,
      IntervalSeconds = Math.Clamp(o.IntervalSeconds, 600, 86400),
      MaxPerRun = Math.Clamp(o.MaxPerRun, 1, 100),
      MaxDue = Math.Clamp(o.MaxDue, 1, 1000),
    };
  }

  protected override Task Run(IServiceProvider services, CancellationToken ct) => this.RunOnce(ct);

  // returns how many bookings were refunded
  public async Task<int> RunOnce(CancellationToken ct)
  {
    var o = Settings(app.CurrentValue.NotRunning);
    var (refunded, more) = (0, false);
    if (On(o))
      (refunded, more) = await this.RefundDue(o, ct);
    else
      logger.LogDebug("Train-not-running refund skipped: App:NotRunning is off");
    // also with refunds switched off: whoever was refunded before is still told
    await this.SendOwed(o.MaxPerRun, ct);
    // the rest of a big cancellation follows in the next run: tell staff once, about all of it
    if (!more)
      await this.Report();
    return refunded;
  }

  // more = the limit of one run left some for the next, and refunds are getting through: a run in which every one
  // failed must not hold back the mail to staff about those made before
  private async Task<(int Refunded, bool More)> RefundDue(NotRunningOption o, CancellationToken ct)
  {
    var due = await this.InScope(s => s.GetRequiredService<INotRunningBookingService>().Due());
    if (due.IsFailure())
    {
      logger.LogError(due.FailureOrDefault(), "Train-not-running refund: could not list the bookings that are due");
      return (0, false);
    }
    var ids = due.Get();
    if (ids.Length > o.MaxDue)
    {
      logger.LogError("Train-not-running refund: {Due} bookings are due at once, more than {Max}; nobody was refunded, please check by hand",
        ids.Length, o.MaxDue);
      return (0, false);
    }

    // the limit counts refunds, not tries: a booking that keeps failing must not hold back those after it
    var (refunded, failed) = (0, 0);
    foreach (var id in ids)
    {
      ct.ThrowIfCancellationRequested();
      if (refunded == o.MaxPerRun) break;
      // the switch also stops a run that is under way
      if (!On(app.CurrentValue.NotRunning)) break;
      var r = await this.InScope(s => s.GetRequiredService<INotRunningBookingService>().Refund(id));
      if (r.IsSuccess())
      {
        refunded++;
        logger.LogInformation("Refunded booking '{Id}': KTMB does not list its train", id);
      }
      else
      {
        failed++;
        logger.LogWarning(r.FailureOrDefault(), "Did not refund booking '{Id}' for a train that does not run", id);
      }
    }
    if (ids.Length > 0)
      logger.LogInformation("Train-not-running refund: {Due} due, {Done} refunded, {Failed} failed", ids.Length, refunded, failed);
    return (refunded, refunded == o.MaxPerRun && refunded + failed < ids.Length);
  }

  private async Task SendOwed(int limit, CancellationToken ct)
  {
    await using var scope = this.scopes.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<NotRunningEmailSender>().SendOwed(limit, ct);
  }

  private async Task Report()
  {
    await using var scope = this.scopes.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<NotRunningReportSender>().Send();
  }

  private async Task<Result<T>> InScope<T>(Func<IServiceProvider, Task<Result<T>>> f)
  {
    await using var scope = this.scopes.CreateAsyncScope();
    try { return await f(scope.ServiceProvider); }
    // a conflict found at COMMIT is thrown, not returned
    catch (Exception e) when (e is not OperationCanceledException) { return e; }
  }
}

// At most once: a mail whose fate is unknown is never sent again. Only a definite refusal is tried again, on a later run.
public class NotRunningEmailSender(
  INotRunningEmailRepository repo,
  IBookingService bookings,
  IBookingEmailNotifier notifier,
  IOptionsMonitor<AppOption> app,
  ILogger<NotRunningEmailSender> logger,
  TimeProvider? time = null
)
{
  private readonly TimeProvider time = time ?? TimeProvider.System;

  public TimeSpan Deadline { get; init; } = WithdrawalEmailSend.SendDeadline;

  public async Task SendOwed(int limit, CancellationToken ct)
  {
    var owed = await repo.Owed(this.time.GetUtcNow().UtcDateTime, limit);
    foreach (var mail in owed.IsSuccess() ? owed.Get() : [])
    {
      ct.ThrowIfCancellationRequested();
      // asked before every mail: the switch also stops a run that is under way
      if (!app.CurrentValue.NotRunning.Email) break;
      await this.Send(mail);
    }
    // also with mails switched off: that is when they get too old
    var givenUp = await repo.GiveUp(this.time.GetUtcNow().UtcDateTime);
    foreach (var id in givenUp.IsSuccess() ? givenUp.Get() : [])
      logger.LogError("Train-not-running mail for booking '{Id}' is given up: refunded, but nothing shows the user was told; please check by hand", id);
  }

  private async Task Send(NotRunningEmail mail)
  {
    var id = mail.BookingId;
    var found = await bookings.Get(null, id);
    if (found.IsFailure()) return; // not claimed: a later run tries again
    var claimed = await repo.Claim(id, this.time.GetUtcNow().UtcDateTime);
    if (claimed.IsFailure() || !claimed.Get()) return;
    if (found.SuccessOrDefault() is not { } b)
    {
      await repo.Close(id, "no_booking");
      return;
    }
    var optedOutToo = app.CurrentValue.NotRunning.EmailOptedOut;
    if (!BookingEmailPolicy.ShouldSend(b.User.Record, BookingEmailNotificationType.NotRunning, optedOutToo))
    {
      await repo.Close(id, "not_wanted");
      return;
    }

    Result<Unit> sent;
    try
    {
      sent = await notifier.SendNotification(new BookingEmailNotificationRequest
      {
        User = b.User, Booking = b.Principal, Type = BookingEmailNotificationType.NotRunning, Refund = mail,
        EvenIfOptedOut = optedOutToo,
      }).WaitAsync(this.Deadline);
    }
    catch (Exception e) { sent = e; }

    if (sent.IsSuccess())
    {
      await repo.Close(id, "sent");
      return;
    }
    // by TYPE only: messages can echo the recipient address
    var failure = sent.FailureOrDefault()!;
    if (SmtpSendFailure.Classify(failure) == EmailAttemptResult.DefinitelyFailed)
    {
      await repo.Release(id);
      logger.LogError("Train-not-running mail for booking '{Id}' was refused ({Failure}), attempt {Attempt}", id, failure.GetType().Name, mail.Attempts + 1);
      return;
    }
    await repo.Close(id, "uncertain");
    logger.LogError("Train-not-running mail for booking '{Id}': unknown whether it went out ({Failure}); not sent again", id, failure.GetType().Name);
  }
}
