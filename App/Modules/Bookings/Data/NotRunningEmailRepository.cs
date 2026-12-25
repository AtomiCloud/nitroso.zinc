using System.ComponentModel.DataAnnotations;
using App.Modules.Timings.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Booking;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Bookings.Data;

// The one mail an automatic refund owes. No address, name or text: ids, amounts and an outcome word. No foreign key
// (a wiped user's booking leaves an inert row).
public class NotRunningEmailData
{
  [Key]
  public Guid BookingId { get; set; }

  public DateTime RefundedAt { get; set; }

  [Precision(16, 8)]
  public decimal Refunded { get; set; }

  [Precision(16, 8)]
  public decimal? BoostFee { get; set; }

  // taken just before the send; only a mail that certainly did not go out gives it back
  public DateTime? ClaimedAt { get; set; }

  public int Attempts { get; set; }

  // sent / uncertain / not_wanted (no address, or booking emails turned off) / no_booking / gave_up; null = still owed
  [MaxLength(16)]
  public string? Outcome { get; set; }

  // taken just before admins and owners are told about this refund; null = not told yet
  public DateTime? ReportedAt { get; set; }
}

public class NotRunningEmailRepository(MainDbContext db, ILogger<NotRunningEmailRepository> logger)
  : INotRunningEmailRepository
{
  public const int MaxAttempts = 5;

  // later than this the mail would confuse more than it helps
  public static readonly TimeSpan MaxDelay = TimeSpan.FromDays(3);

  public Task<Result<Unit>> Add(Guid bookingId, decimal refunded, decimal? boostFee, DateTime now) =>
    this.Do(async () =>
    {
      db.NotRunningEmails.Add(new NotRunningEmailData { BookingId = bookingId, RefundedAt = now, Refunded = refunded, BoostFee = boostFee });
      await db.SaveChangesAsync();
      return new Unit();
    });

  public Task<Result<NotRunningEmail[]>> Owed(DateTime now, int limit) =>
    this.Do(async () =>
    {
      var since = now - MaxDelay;
      var rows = await db.NotRunningEmails.AsNoTracking()
        .Where(x => x.Outcome == null && x.ClaimedAt == null && x.Attempts < MaxAttempts && x.RefundedAt > since)
        .OrderBy(x => x.RefundedAt).ThenBy(x => x.BookingId)
        .Take(limit)
        .ToArrayAsync();
      return rows
        .Select(x => new NotRunningEmail { BookingId = x.BookingId, Refunded = x.Refunded, BoostFee = x.BoostFee, Attempts = x.Attempts })
        .ToArray();
    });

  public Task<Result<bool>> Claim(Guid bookingId, DateTime now) =>
    this.Do(async () =>
      await db.NotRunningEmails
        .Where(x => x.BookingId == bookingId && x.ClaimedAt == null && x.Outcome == null)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.ClaimedAt, now).SetProperty(x => x.Attempts, x => x.Attempts + 1)) == 1);

  public Task<Result<Unit>> Release(Guid bookingId) =>
    this.Do(async () =>
    {
      await db.NotRunningEmails.Where(x => x.BookingId == bookingId && x.Outcome == null)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.ClaimedAt, (DateTime?)null));
      return new Unit();
    });

  public Task<Result<Unit>> Close(Guid bookingId, string outcome) =>
    this.Do(async () =>
    {
      await db.NotRunningEmails.Where(x => x.BookingId == bookingId)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Outcome, outcome));
      return new Unit();
    });

  public Task<Result<Guid[]>> GiveUp(DateTime now) =>
    this.Do(async () =>
    {
      var since = now - MaxDelay;
      // refused too often, or too old; a claim that old belongs to a run that died
      var over = db.NotRunningEmails.Where(x => x.Outcome == null
        && (x.RefundedAt <= since || (x.ClaimedAt == null && x.Attempts >= MaxAttempts)));
      var closed = new List<Guid>();
      foreach (var id in await over.Select(x => x.BookingId).ToArrayAsync())
        if (await over.Where(x => x.BookingId == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Outcome, "gave_up")) == 1)
          closed.Add(id);
      return closed.ToArray();
    });

  public Task<Result<NotRunningReport>> Unreported() =>
    this.Do(async () =>
    {
      var rows = await (
        from m in db.NotRunningEmails.AsNoTracking()
        join b in db.Bookings.AsNoTracking() on m.BookingId equals b.Id
        where m.ReportedAt == null
        select new { m.BookingId, m.Refunded, m.Outcome, b.Date, b.Time, b.Direction, b.EndReason }
      ).ToArrayAsync();
      return new NotRunningReport
      {
        Bookings = rows.Select(x => x.BookingId).ToArray(),
        Trains = rows.GroupBy(x => (x.Date, x.Time, x.Direction))
          .OrderBy(g => g.Key.Date).ThenBy(g => g.Key.Time).ThenBy(g => g.Key.Direction)
          .Select(g => new CancelledTrain
          {
            Date = g.Key.Date, Time = g.Key.Time, Direction = g.Key.Direction.ToTrainDirection(),
            Bookings = g.Count(), Refunded = g.Sum(x => x.Refunded), Told = g.Count(x => x.Outcome == "sent"),
            Weekly = g.Any(x => x.EndReason == BookingEndReasons.NotRunningWeekly),
          })
          .ToArray(),
      };
    });

  public Task<Result<bool>> ClaimReport(Guid[] bookings, DateTime now) =>
    this.Do(async () =>
    {
      await using var tx = await db.Database.BeginTransactionAsync();
      var taken = await db.NotRunningEmails.Where(x => bookings.Contains(x.BookingId) && x.ReportedAt == null)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReportedAt, now));
      if (taken != bookings.Length) return false; // rolled back
      await tx.CommitAsync();
      return true;
    });

  public Task<Result<Unit>> ReleaseReport(Guid[] bookings) =>
    this.Do(async () =>
    {
      await db.NotRunningEmails.Where(x => bookings.Contains(x.BookingId))
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReportedAt, (DateTime?)null));
      return new Unit();
    });

  private async Task<Result<T>> Do<T>(Func<Task<T>> f)
  {
    try { return await f(); }
    catch (Exception e)
    {
      logger.LogError(e, "Train-not-running mail bookkeeping failed");
      return e;
    }
  }
}
