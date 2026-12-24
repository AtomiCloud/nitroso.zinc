using CSharp_Result;
using Domain.Exceptions;
using Domain.Schedule;
using Domain.Timings;

namespace Domain.Booking;

// A booking still waiting for the buyer (Pending / Buying / Recovering). It
// deliberately carries no passenger: the list below is about trains, not people.
public record WaitingBooking
{
  public required Guid Id { get; init; }

  public required string UserId { get; init; }

  public required DateOnly Date { get; init; }

  public required TimeOnly Time { get; init; }

  public required TrainDirection Direction { get; init; }

  public required BookStatus Status { get; init; }

  public required DateTime CreatedAt { get; init; }
}

// Where a waiting booking on a train KTMB may not run stands. Only Due is ever
// refunded automatically.
public enum NotRunningState
{
  // the buyer has it right now (Buying / Recovering)
  BeingBought,

  // KTMB does not list the train, but our own schedule still has it
  ScheduleDisagrees,

  // no reading, or none lately
  NoRecentReading,

  // the newest reading missed too many trains to be believed
  TooManyMissing,

  // missing, but not for long enough or not read often enough yet
  Counting,

  // the train has left; the refund after departure takes it
  Departed,

  Due,
}

public record NotRunningBooking
{
  public required WaitingBooking Booking { get; init; }

  public required NotRunningState State { get; init; }

  public required MissingTrain? Evidence { get; init; }

  // the earliest time it can be refunded; only while Counting or Due
  public DateTime? RefundFrom =>
    this.State is NotRunningState.Counting or NotRunningState.Due ? this.Evidence?.Since + MissingTrains.MinAge : null;
}

public static class NotRunningRule
{
  // null = nothing is wrong with this booking's train
  public static NotRunningState? Of(
    BookStatus status,
    DateOnly date,
    TimeOnly time,
    TrainDirection direction,
    TimingRecord? timing,
    ScheduleRecord? schedule,
    MissingTrain? evidence,
    DateTimeOffset now
  )
  {
    // our own schedule; it also says "runs" for a date KTMB has not released
    var runs = BookingTimeslot.Runs(direction, time, timing, schedule);
    if (runs && evidence == null)
      return null;
    if (status != BookStatus.Pending)
      return NotRunningState.BeingBought;
    if (BookingPurchaseTiming.DepartureUtc(date, time) <= now.UtcDateTime)
      return NotRunningState.Departed;
    if (runs)
      return NotRunningState.ScheduleDisagrees;
    if (evidence == null || !evidence.Fresh(now.UtcDateTime))
      return NotRunningState.NoRecentReading;
    if (evidence.Suspicious)
      return NotRunningState.TooManyMissing;
    return evidence.Proven(now.UtcDateTime) ? NotRunningState.Due : NotRunningState.Counting;
  }
}

public record NotRunningPage
{
  // every match, not only the ones on this page
  public required int Total { get; init; }

  public required NotRunningBooking[] Items { get; init; }
}

public interface IWaitingBookingRepository
{
  Task<Result<WaitingBooking[]>> List();
}

public interface INotRunningBookingService
{
  Task<Result<NotRunningPage>> List(int limit, int skip);

  // every booking that may be refunded now, soonest departure first
  Task<Result<Guid[]>> Due();

  // Refund one, judged again from scratch in the refund's own transaction, and
  // note the mail it owes in that transaction too
  Task<Result<NotRunningRefund>> Refund(Guid id);
}

public record NotRunningRefund
{
  public required BookingPrincipal Booking { get; init; }

  // everything that went back to the wallet, the boost included
  public required decimal Refunded { get; init; }

  // the part of it that was a paid boost; null = none
  public required decimal? BoostFee { get; init; }
}

// The one mail each automatic refund owes, written with the refund itself
public record NotRunningEmail
{
  public required Guid BookingId { get; init; }

  public required decimal Refunded { get; init; }

  // the part of it that was a paid boost; null = none
  public required decimal? BoostFee { get; init; }

  public required int Attempts { get; init; }
}

public interface INotRunningEmailRepository
{
  Task<Result<Unit>> Add(Guid bookingId, decimal refunded, decimal? boostFee, DateTime now);

  // owed, never claimed, still worth sending; oldest first
  Task<Result<NotRunningEmail[]>> Owed(DateTime now, int limit);

  // false = somebody else has it
  Task<Result<bool>> Claim(Guid bookingId, DateTime now);

  // gives a claim back, for a mail that certainly did not go out
  Task<Result<Unit>> Release(Guid bookingId);

  Task<Result<Unit>> Close(Guid bookingId, string outcome);

  // closes the mails that will never be sent any more; gives back each booking once
  Task<Result<Guid[]>> GiveUp(DateTime now);
}

// Waiting bookings whose train does not run, by the same rule a new purchase
// is checked against (BookingTimeslot.Runs). That rule only looks at new
// purchases; a pre-order made before the date was released is never looked at
// again. The list is read-only; only Refund moves money.
public class NotRunningBookingService(
  IWaitingBookingRepository waitingRepo,
  ITimingRepository timingRepo,
  IScheduleRepository scheduleRepo,
  IMissingTrainRepository missingRepo,
  INotRunningEmailRepository emailRepo,
  IBookingService bookings,
  IBookingCdcRepository cdc,
  ITransactionManager transaction,
  TimeProvider? timeProvider = null
) : INotRunningBookingService
{
  private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

  public Task<Result<NotRunningPage>> List(int limit, int skip) =>
    this.All()
      .Then(
        all => new NotRunningPage { Total = all.Length, Items = all.Skip(skip).Take(limit).ToArray() },
        Errors.MapNone
      );

  public Task<Result<Guid[]>> Due() =>
    this.All()
      .Then(
        all => all.Where(b => b.State == NotRunningState.Due).Select(b => b.Booking.Id).ToArray(),
        Errors.MapNone
      );

  public Task<Result<NotRunningRefund>> Refund(Guid id) =>
    transaction
      .Start(
        () =>
          bookings
            .RefundNotRunning(id, this.StillDue)
            .DoAwait(
              DoType.MapErrors,
              r => emailRepo.Add(id, r.Refunded, r.BoostFee, this.clock.GetUtcNow().UtcDateTime)
            )
      )
      .DoAwait(DoType.Ignore, _ => cdc.Add("refund"));

  private Task<Result<MissingTrain>> StillDue(BookingPrincipal b)
  {
    var r = b.Record;
    return timingRepo
      .Get(r.Direction)
      .ThenAwait(timing =>
        scheduleRepo
          .Get(r.Date)
          .ThenAwait(schedule =>
            missingRepo
              .Of(r.Date, r.Direction)
              .ThenAwait(known =>
              {
                var evidence = known.SingleOrDefault(k => k.Time == r.Time);
                var state = NotRunningRule.Of(
                  b.Status.Status,
                  r.Date,
                  r.Time,
                  r.Direction,
                  timing?.Principal.Record,
                  schedule?.Principal.Record,
                  evidence,
                  this.clock.GetUtcNow()
                );
                return Task.FromResult<Result<MissingTrain>>(
                  state == NotRunningState.Due
                    ? evidence!
                    : new InvalidBookingOperationException(
                      $"The train is not proven missing any more ({state?.ToString() ?? "it runs"})",
                      b.Status.Status,
                      BookingOperations.Refund
                    )
                );
              })
          )
      );
  }

  private Task<Result<NotRunningBooking[]>> All() =>
    waitingRepo
      .List()
      .ThenAwait(waiting =>
        waiting.Length == 0
          ? Task.FromResult<Result<NotRunningBooking[]>>(Array.Empty<NotRunningBooking>())
          : timingRepo
            .Get(TrainDirection.JToW)
            .ThenAwait(jToW =>
              timingRepo
                .Get(TrainDirection.WToJ)
                .ThenAwait(wToJ =>
                  scheduleRepo
                    .Range(waiting.Min(b => b.Date), waiting.Max(b => b.Date))
                    .ThenAwait(schedules =>
                      missingRepo
                        .List()
                        .Then(
                          missing =>
                            Judge(
                              waiting,
                              jToW?.Principal.Record,
                              wToJ?.Principal.Record,
                              schedules,
                              missing,
                              this.clock.GetUtcNow()
                            ),
                          Errors.MapNone
                        )
                    )
                )
            )
      );

  private static NotRunningBooking[] Judge(
    IEnumerable<WaitingBooking> waiting,
    TimingRecord? jToW,
    TimingRecord? wToJ,
    IEnumerable<SchedulePrincipal> schedules,
    IEnumerable<MissingTrain> missing,
    DateTimeOffset now
  )
  {
    var byDate = schedules.ToDictionary(s => s.Date, s => s.Record);
    var evidence = missing.ToDictionary(m => (m.Date, m.Direction, m.Time));
    return waiting
      .Select(b =>
      {
        var e = evidence.GetValueOrDefault((b.Date, b.Direction, b.Time));
        var state = NotRunningRule.Of(
          b.Status,
          b.Date,
          b.Time,
          b.Direction,
          b.Direction == TrainDirection.JToW ? jToW : wToJ,
          byDate.GetValueOrDefault(b.Date),
          e,
          now
        );
        return (Booking: b, Evidence: e, State: state);
      })
      .Where(x => x.State != null)
      .Select(x => new NotRunningBooking { Booking = x.Booking, Evidence = x.Evidence, State = x.State!.Value })
      // soonest departure first; Id makes the paging order total
      .OrderBy(b => b.Booking.Date)
      .ThenBy(b => b.Booking.Time)
      .ThenBy(b => b.Booking.CreatedAt)
      .ThenBy(b => b.Booking.Id)
      .ToArray();
  }
}
