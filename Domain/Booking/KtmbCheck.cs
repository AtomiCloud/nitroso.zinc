using CSharp_Result;
using Domain.Audit;
using Domain.Exceptions;
using Domain.Timings;
using Microsoft.Extensions.Logging;

namespace Domain.Booking;

// An admin's "does OUR KTMB account hold a ticket for this booking's
// passenger/date/direction?" question. zinc cannot talk to KTMB: it records
// the request, queues it for tin's recoverer (which runs the same
// upcoming-ticket scan it uses to resolve Recovering bookings) and stores the
// answer tin writes back. READ-ONLY with respect to the booking — no status,
// money or ticket field is touched — except a check made with Attach (someone
// asked to cancel a booking in manual intervention): there tin first completes
// the booking with a live ticket it finds, instead of it being refunded.
public enum KtmbCheckStatus
{
  // queued, tin has not answered yet
  Pending,

  // a ticket for the passport at that departure+direction is on our account
  Found,

  // a definitive scan found no such ticket on our account
  NotFound,

  // departure has passed: the upcoming-ticket list can no longer verify it
  Departed,

  // the scan was inconclusive or failed (see Error)
  Error,
}

public record BookingKtmbCheck
{
  public required Guid Id { get; init; }

  public required Guid BookingId { get; init; }

  public required KtmbCheckStatus Status { get; init; }

  public required DateTime RequestedAt { get; init; }

  // the admin's sub
  public required string? RequestedBy { get; init; }

  public required DateTime? CheckedAt { get; init; }

  public required string? KtmbBookingNo { get; init; }

  public required string? KtmbTicketNo { get; init; }

  // the Completed zinc booking already recording this KTMB booking number
  // (may be the checked booking itself); null when unclaimed or not found
  public required Guid? ClaimedByBookingId { get; init; }

  public required string? Error { get; init; }
}

// what tin reports back for a check
public record BookingKtmbCheckResult
{
  public required KtmbCheckStatus Status { get; init; }

  public string? KtmbBookingNo { get; init; }

  public string? KtmbTicketNo { get; init; }

  public Guid? ClaimedByBookingId { get; init; }

  public string? Error { get; init; }
}

// the queue payload tin consumes: ids only, no passenger data — tin reads
// the booking from zinc itself
public record BookingKtmbCheckRequest
{
  public required Guid CheckId { get; init; }

  public required Guid BookingId { get; init; }

  // complete the booking with the ticket if KTMB has one (cancel requests)
  public bool Attach { get; init; }
}

// a refunded booking that KTMB still holds a ticket for
public record BookingTicketAfterRefund
{
  public required Guid BookingId { get; init; }

  public required DateOnly Date { get; init; }

  public required TimeOnly Time { get; init; }

  public required TrainDirection Direction { get; init; }

  public required BookStatus Status { get; init; }

  public required string? KtmbBookingNo { get; init; }

  public required string? KtmbTicketNo { get; init; }

  public required DateTime CheckedAt { get; init; }
}

public interface IBookingKtmbCheckRepository
{
  Task<Result<BookingKtmbCheck>> Create(Guid bookingId, string? requestedBy, DateTime requestedAt);

  // the most recently requested check for the booking; null if never checked
  Task<Result<BookingKtmbCheck?>> Latest(Guid bookingId);

  Task<Result<BookingKtmbCheck?>> Get(Guid checkId);

  // writes the answer onto a check only while it is still Pending (atomic:
  // the first answer wins) and returns the check as stored; null if the check
  // does not exist
  Task<Result<BookingKtmbCheck?>> Record(
    Guid checkId,
    BookingKtmbCheckResult result,
    DateTime checkedAt
  );

  // refunded bookings departing after `after` (Singapore wall clock) whose last
  // Found / NotFound answer is a ticket no booking claims, soonest train first.
  // Leaves out a ticket that another booking records by now, and a passenger who
  // has another booking for that train in progress: it may be about to use it
  Task<Result<IEnumerable<BookingTicketAfterRefund>>> TicketsAfterRefund(DateTime after);

  // refunded bookings departing after `after` that may have a paid ticket (a
  // payment was started, an admin refunded without KTMB's answer, or a check was
  // asked for after the refund), without a
  // clear answer since `lag` after the payment and not asked since `askedSince`
  Task<Result<IEnumerable<Guid>>> RefundsToRecheck(DateTime after, DateTime askedSince, TimeSpan lag, int limit);
}

public interface IBookingKtmbCheckQueue
{
  Task<Result<Unit>> Enqueue(BookingKtmbCheckRequest request);
}

public interface IBookingKtmbCheckService
{
  // queue a check (or return the one already in flight); null if the booking
  // does not exist
  // attach = complete the booking with a ticket that turns up; fresh = never
  // reuse a check that is still running (it may have looked before a refund)
  Task<Result<BookingKtmbCheck?>> Request(
    Guid bookingId,
    string? requestedBy,
    bool attach = false,
    bool fresh = false
  );

  // the refund of a booking (cancel, mark duplicate): if it is refused for want
  // of KTMB's answer, starts the check that gets it. The refusal is returned, so
  // the caller sees that the booking is being checked
  Task<Result<BookingPrincipal?>> OrCheck(
    Guid bookingId,
    string? requestedBy,
    Func<Task<Result<BookingPrincipal?>>> refund
  );

  // asks KTMB again about refunds that may have left a paid ticket behind, until
  // there is a clear answer (tin calls this regularly). Returns the bookings asked about
  Task<Result<IEnumerable<Guid>>> RecheckRefunds(string? requestedBy);

  // refunded bookings, train not gone yet, that KTMB still holds a ticket for
  Task<Result<IEnumerable<BookingTicketAfterRefund>>> TicketsAfterRefund();

  Task<Result<BookingKtmbCheck?>> Latest(Guid bookingId);

  // tin's answer; the first answer wins (a check that already has one is
  // returned unchanged); null if the check does not exist
  Task<Result<BookingKtmbCheck?>> Record(Guid checkId, BookingKtmbCheckResult result);
}

public class BookingKtmbCheckService(
  IBookingRepository bookings,
  IBookingKtmbCheckRepository checks,
  IBookingKtmbCheckQueue queue,
  ILogger<BookingKtmbCheckService> logger,
  TimeProvider? timeProvider = null,
  ITransactionManager? transaction = null,
  IAdminAuditLog? audit = null
) : IBookingKtmbCheckService
{
  // a Pending check younger than this is reused instead of queueing another
  // KTMB scan (double clicks, several admins on the same booking); matches
  // argon's 90s "no answer" timeout so the admin can ask again right after it
  public static readonly TimeSpan InFlightReuse = TimeSpan.FromSeconds(90);

  private TimeProvider Clock { get; } = timeProvider ?? TimeProvider.System;

  public async Task<Result<BookingPrincipal?>> OrCheck(
    Guid bookingId,
    string? requestedBy,
    Func<Task<Result<BookingPrincipal?>>> refund
  )
  {
    var result = await refund();
    if (result.IsSuccess() || result.FailureOrDefault() is not KtmbCheckRequiredException)
      return result;
    var check = await this.Request(bookingId, requestedBy, attach: true);
    if (check.IsFailure())
      logger.LogError(
        check.FailureOrDefault(),
        "Could not start the KTMB check a refund of Booking {BookingId} waits for",
        bookingId
      );
    return result;
  }

  private DateTime SingaporeNow =>
    this.Clock.GetUtcNow().UtcDateTime + BookingPurchaseTiming.SingaporeUtcOffset;

  public Task<Result<IEnumerable<BookingTicketAfterRefund>>> TicketsAfterRefund() =>
    checks.TicketsAfterRefund(this.SingaporeNow);

  public static readonly TimeSpan RecheckEvery = TimeSpan.FromHours(1);

  // few at a time: each one is a scan of our KTMB account
  public const int RecheckBatch = 10;

  public async Task<Result<IEnumerable<Guid>>> RecheckRefunds(string? requestedBy)
  {
    var dueR = await checks.RefundsToRecheck(
      this.SingaporeNow,
      this.Clock.GetUtcNow().UtcDateTime - RecheckEvery,
      BookingService.KtmbListLag,
      RecheckBatch
    );
    if (dueR.IsFailure())
      return dueR;
    var due = dueR.SuccessOrDefault().ToArray();
    foreach (var id in due)
    {
      var r = await this.Request(id, requestedBy, fresh: true);
      if (r.IsFailure())
        return r.FailureOrDefault()!;
    }
    return due;
  }

  public async Task<Result<BookingKtmbCheck?>> Request(
    Guid bookingId,
    string? requestedBy,
    bool attach = false,
    bool fresh = false
  )
  {
    var bookingR = await bookings.Get(null, bookingId);
    if (!bookingR.IsSuccess())
      return bookingR.FailureOrDefault();
    if (bookingR.SuccessOrDefault() == null)
      return (BookingKtmbCheck?)null;

    var now = this.Clock.GetUtcNow().UtcDateTime;
    var latestR = await checks.Latest(bookingId);
    if (!latestR.IsSuccess())
      return latestR.FailureOrDefault();
    var latest = latestR.SuccessOrDefault();
    if (
      !fresh
      && latest is { Status: KtmbCheckStatus.Pending }
      && now - DateTime.SpecifyKind(latest.RequestedAt, DateTimeKind.Utc) < InFlightReuse
    )
      return latest;

    var createdR = await checks.Create(bookingId, requestedBy, now);
    if (!createdR.IsSuccess())
      return createdR.FailureOrDefault();
    var created = createdR.SuccessOrDefault();

    var queued = await queue.Enqueue(
      new BookingKtmbCheckRequest { CheckId = created.Id, BookingId = bookingId, Attach = attach }
    );
    if (queued.IsSuccess())
      return created;

    // never leave a check Pending that tin will never see
    logger.LogError(
      queued.FailureOrDefault(),
      "Failed to queue KTMB check {CheckId} for Booking {BookingId}",
      created.Id,
      bookingId
    );
    return await checks.Record(
      created.Id,
      new BookingKtmbCheckResult
      {
        Status = KtmbCheckStatus.Error,
        Error = "Could not queue the check for tin; try again",
      },
      now
    );
  }

  public Task<Result<BookingKtmbCheck?>> Latest(Guid bookingId) => checks.Latest(bookingId);

  public async Task<Result<BookingKtmbCheck?>> Record(Guid checkId, BookingKtmbCheckResult result)
  {
    var existingR = await checks.Get(checkId);
    if (!existingR.IsSuccess())
      return existingR.FailureOrDefault();
    var existing = existingR.SuccessOrDefault();
    if (existing == null)
      return (BookingKtmbCheck?)null;
    // fast path; the repository write re-checks Pending atomically
    if (existing.Status != KtmbCheckStatus.Pending)
      return existing;

    Task<Result<BookingKtmbCheck?>> Store() =>
      checks.Record(checkId, result, this.Clock.GetUtcNow().UtcDateTime);

    if (result.Status != KtmbCheckStatus.Found || result.ClaimedByBookingId != null)
      return await Store();

    // KTMB has a ticket no booking claims. If this booking was already refunded
    // we paid for a ticket AND gave the money back: tell staff to give it back
    var bookingR = await bookings.Get(null, existing.BookingId);
    if (bookingR.IsFailure())
      return bookingR.FailureOrDefault()!;
    var booking = bookingR.SuccessOrDefault();
    if (booking?.Principal.Status.Status is not (BookStatus.Cancelled or BookStatus.Refunded or BookStatus.Duplicate))
      return await Store();

    logger.LogError(
      "Booking {BookingId} was refunded ({Status}) but KTMB holds ticket {KtmbTicketNo} (booking {KtmbBookingNo}) for it: give it back at KTMB unless the passenger booked again",
      existing.BookingId,
      booking.Principal.Status.Status,
      result.KtmbTicketNo,
      result.KtmbBookingNo
    );
    if (transaction == null)
      return await Store();
    return await transaction.Start(() =>
      Store()
        // another answer can win the write: only audit what is stored
        .ThenAwait(c => c?.Status != KtmbCheckStatus.Found ? Task.FromResult((Result<BookingKtmbCheck?>)c) : audit.Pass(c, new AdminAuditEntry
        {
          Type = AdminAuditTypes.BookingTicketAfterRefund, Outcome = "found", WalletId = booking.Wallet.Id,
          UserId = booking.Principal.UserId, SubjectId = booking.Principal.Id, SubjectKind = "Booking",
          Details = new Dictionary<string, string?>
          {
            ["bookingStatus"] = booking.Principal.Status.Status.ToString(),
            ["ktmbBookingNo"] = result.KtmbBookingNo,
            ["ktmbTicketNo"] = result.KtmbTicketNo,
          },
        }))
    );
  }
}
