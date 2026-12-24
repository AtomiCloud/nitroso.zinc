using App.Modules.Bookings.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain;
using Domain.Audit;
using Domain.Booking;
using Domain.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Wallets;

namespace UnitTest.Admin;

// A booking whose KTMB payment has no clear answer, on real Postgres: it stays
// off sale until something settles it, and its money only goes back from manual
// intervention once KTMB has just said it holds no ticket (or an admin takes the
// risk, with a reason). Shares BookingAuditLiveTests' rig.
public class LocalPostgresTheoryAttribute : TheoryAttribute
{
  public LocalPostgresTheoryAttribute()
  {
    if (Environment.GetEnvironmentVariable("ZINC_TEST_POSTGRES_BIN") == null)
      Skip = "Set ZINC_TEST_POSTGRES_BIN to local PostgreSQL binaries to run the isolated database test";
  }
}

public partial class BookingAuditLiveTests
{
  private const string Reason = "Customer has a flight, KTMB is down";

  private sealed class NoQueue : IBookingKtmbCheckQueue
  {
    public List<BookingKtmbCheckRequest> Sent { get; } = [];
    public Task<Result<Unit>> Enqueue(BookingKtmbCheckRequest request)
    {
      this.Sent.Add(request);
      return Task.FromResult<Result<Unit>>(new Unit());
    }
  }

  private BookingKtmbCheckService CheckSvc(MainDbContext db, IBookingKtmbCheckQueue queue, IAdminAuditLog? audit = null) =>
    new(new BookingRepository(db, NullLogger<BookingRepository>.Instance, new NoCdc()), Checks(db), queue,
      NullLogger<BookingKtmbCheckService>.Instance, null, Manager(db), audit);

  // bought 30 min ago, payment started, then handed to staff
  private async Task<(Guid Wallet, string User, Guid Booking)> UnderReview()
  {
    var p = await Purchased();
    await using (var db = pg.Context()) await Ok(Svc(db, null).Buying(p.Booking));
    await using (var db = pg.Context()) await Ok(Svc(db, null).PaymentStarted(p.Booking));
    await using (var db = pg.Context()) await Ok(Svc(db, null).ManualIntervention(p.Booking));
    await BoughtAgo(p.Booking, TimeSpan.FromMinutes(30));
    await PaidAgo(p.Booking, TimeSpan.FromMinutes(28));
    return p;
  }

  private async Task BoughtAgo(Guid booking, TimeSpan ago)
  {
    await using var db = pg.Context();
    await db.Bookings.Where(b => b.Id == booking)
      .ExecuteUpdateAsync(s => s.SetProperty(b => b.LastBuyingAt, DateTime.UtcNow - ago));
  }

  private async Task PaidAgo(Guid booking, TimeSpan ago)
  {
    await using var db = pg.Context();
    await db.Bookings.Where(b => b.Id == booking)
      .ExecuteUpdateAsync(s => s.SetProperty(b => b.PaymentStartedAt, DateTime.UtcNow - ago));
  }

  private async Task Answer(Guid booking, KtmbCheckStatus status, TimeSpan ago, string? ticket = null)
  {
    await using var db = pg.Context();
    var c = (await Checks(db).Create(booking, null, DateTime.UtcNow - ago)).SuccessOrDefault();
    if (status == KtmbCheckStatus.Pending) return;
    await Ok(Checks(db).Record(c.Id,
      new BookingKtmbCheckResult { Status = status, KtmbBookingNo = ticket, KtmbTicketNo = ticket }, DateTime.UtcNow - ago));
  }

  [LocalPostgresFact]
  public async Task A_started_payment_keeps_the_booking_off_sale_and_out_of_the_stuck_list_until_it_is_settled()
  {
    var (_, _, booking) = await Purchased();
    var search = new BookingSearch { Status = BookStatus.Buying, BuyingBefore = DateTime.UtcNow.AddMinutes(-5), Limit = 1000, Skip = 0 };
    async Task<bool> Listed()
    {
      await using var db = pg.Context();
      return (await Svc(db, null).Search(search)).SuccessOrDefault().Any(b => b.Id == booking);
    }

    await using (var db = pg.Context()) await Ok(Svc(db, null).Buying(booking));
    await BoughtAgo(booking, TimeSpan.FromHours(1));
    (await Listed()).Should().BeTrue("no payment was started: the reverter may have it");

    await using (var db = pg.Context()) await Ok(Svc(db, null).PaymentStarted(booking));
    (await Listed()).Should().BeFalse();
    await using (var db = pg.Context())
      (await Svc(db, null).Revert(booking, force: false)).FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();

    // the recoverer found no ticket: back on sale although the budget is spent, stamp gone
    await using (var db = pg.Context()) await Ok(Svc(db, null).Recovering(booking));
    await using (var db = pg.Context())
      (await Svc(db, null).RecoverRevert(booking, Budget)).FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>("the payment just started");
    await PaidAgo(booking, TimeSpan.FromMinutes(11));
    await using (var db = pg.Context()) await Ok(Svc(db, null).RecoverRevert(booking, Spent));
    await using (var db = pg.Context())
    {
      var row = await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == booking);
      ((BookStatus)row.Status, row.PaymentStartedAt, row.FirstRecoveringAt, row.RecoveryRetries).Should().Be((BookStatus.Pending, null, null, 0));
    }
  }

  [LocalPostgresFact]
  public async Task Cancel_from_manual_intervention_refunds_after_a_fresh_no_ticket_answer()
  {
    var (wallet, user, booking) = await UnderReview();
    await Answer(booking, KtmbCheckStatus.NotFound, TimeSpan.FromMinutes(1));

    await using (var db = pg.Context()) await Ok(Svc(db, null).Cancel(user, booking));

    (await Books(wallet, booking)).Should().Be((100m, 0m, 3, BookStatus.Cancelled));
  }

  public static TheoryData<string> NoProof => new() { "none", "old", "Pending", "Found", "Departed", "Error", "superseded", "too-early" };

  [LocalPostgresTheory, MemberData(nameof(NoProof))]
  public async Task Cancel_and_duplicate_from_manual_intervention_move_nothing_without_a_fresh_no_ticket_answer(string answer)
  {
    var (wallet, user, booking) = await UnderReview();
    switch (answer)
    {
      case "none": break;
      case "old": await Answer(booking, KtmbCheckStatus.NotFound, TimeSpan.FromMinutes(11)); break;
      case "superseded":
        await Answer(booking, KtmbCheckStatus.NotFound, TimeSpan.FromMinutes(2));
        await Answer(booking, KtmbCheckStatus.Error, TimeSpan.FromMinutes(1));
        break;
      case "too-early":
        // KTMB's list may not show a payment from 9 minutes ago yet, even if the
        // attempt itself began earlier
        await BoughtAgo(booking, TimeSpan.FromMinutes(11));
        await PaidAgo(booking, TimeSpan.FromMinutes(9));
        await Answer(booking, KtmbCheckStatus.NotFound, TimeSpan.Zero);
        break;
      default: await Answer(booking, Enum.Parse<KtmbCheckStatus>(answer), TimeSpan.FromMinutes(1), "KT1"); break;
    }

    await using (var db = pg.Context())
      (await Svc(db, null).Cancel(user, booking)).FailureOrDefault().Should().BeOfType<KtmbCheckRequiredException>();
    await using (var db = pg.Context())
      (await Svc(db, null).Duplicate(booking)).FailureOrDefault().Should().BeOfType<KtmbCheckRequiredException>();

    (await Books(wallet, booking)).Should().Be((80m, Cost, 2, BookStatus.RequireManualIntervention));
  }

  [LocalPostgresFact]
  public async Task An_admin_override_refunds_without_an_answer_and_always_keeps_the_reason()
  {
    var (wallet, user, booking) = await UnderReview();
    // even on the admin's own booking: this is never self-service
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, Admin(user))).CancelOverride(booking, Reason));

    var row = await OneRow(wallet, AdminAuditTypes.BookingCancelOverride, actor: user);
    (row.Reason, row.Amount, row.Direction).Should().Be((Reason, Cost, AdminAuditDirections.Credit));
    await LedgerRowIsOurs(row);
    (await Books(wallet, booking)).Should().Be((100m, 0m, 3, BookStatus.Cancelled));
  }

  [LocalPostgresFact]
  public async Task An_override_is_refused_outside_manual_intervention()
  {
    var (wallet, _, booking) = await Purchased();
    await using (var db = pg.Context())
      (await Svc(db, Log(db, Admin())).CancelOverride(booking, Reason)).FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>();
    (await Rows(wallet)).Should().BeEmpty();
    (await Books(wallet, booking)).Status.Should().Be(BookStatus.Pending);
  }

  [LocalPostgresFact]
  public async Task A_ticket_found_after_the_refund_is_audited_and_listed_until_KTMB_no_longer_has_it()
  {
    var (wallet, _, booking) = await UnderReview();
    await using (var db = pg.Context()) await Ok(Svc(db, null).CancelOverride(booking, Reason));

    async Task Check(BookingKtmbCheckResult result)
    {
      await using var db = pg.Context();
      var svc = CheckSvc(db, new NoQueue(), Log(db, new TestAuditActor { Id = "tin-1", Kind = AdminAuditActorKinds.Tin }));
      var c = (await svc.Request(booking, "admin-ops-1")).SuccessOrDefault()!;
      await Ok(svc.Record(c.Id, result));
    }
    async Task<BookingTicketAfterRefund?> Notice()
    {
      await using var db = pg.Context();
      return (await CheckSvc(db, new NoQueue()).TicketsAfterRefund()).SuccessOrDefault().SingleOrDefault(t => t.BookingId == booking);
    }

    await Check(new BookingKtmbCheckResult { Status = KtmbCheckStatus.NotFound });
    (await Notice()).Should().BeNull();

    await Check(new BookingKtmbCheckResult { Status = KtmbCheckStatus.Found, KtmbBookingNo = "KTB1", KtmbTicketNo = "KTT1" });
    var notice = await Notice();
    (notice!.KtmbBookingNo, notice.KtmbTicketNo, notice.Status).Should().Be(("KTB1", "KTT1", BookStatus.Cancelled));
    var row = await OneRow(wallet, AdminAuditTypes.BookingTicketAfterRefund, "tin-1", AdminAuditActorKinds.Tin);
    row.SubjectId.Should().Be(booking);
    (Det(row)["ktmbTicketNo"], Det(row)["bookingStatus"]).Should().Be(("KTT1", "Cancelled"));

    // a failed look later must not hide it; "no ticket" (it was given back) does
    await Check(new BookingKtmbCheckResult { Status = KtmbCheckStatus.Error, Error = "ktmb down" });
    (await Notice()).Should().NotBeNull();
    await Check(new BookingKtmbCheckResult { Status = KtmbCheckStatus.NotFound });
    (await Notice()).Should().BeNull();
  }

  // a second booking of the same passenger on the same train, by the same user
  private async Task<Guid> BookedAgain(string user, Guid first)
  {
    await using var db = pg.Context();
    var b = await db.Bookings.AsNoTracking().SingleAsync(x => x.Id == first);
    var record = Record();
    var made = await Svc(db, null).Create(user, Cost, record with
    {
      Passenger = record.Passenger with { PassportNumber = b.Passenger.PassportNumber.ToLowerInvariant() + " " },
    });
    made.IsSuccess().Should().BeTrue(made.FailureOrDefault()?.ToString());
    return made.SuccessOrDefault().Id;
  }

  [LocalPostgresFact]
  public async Task A_ticket_the_passenger_uses_again_is_never_listed_to_give_back()
  {
    var (_, user, refunded) = await UnderReview();
    await using (var db = pg.Context()) await Ok(Svc(db, null).CancelOverride(refunded, Reason));
    await Answer(refunded, KtmbCheckStatus.Found, TimeSpan.Zero, "K9");
    async Task<bool> Listed()
    {
      await using var db = pg.Context();
      return (await CheckSvc(db, new NoQueue()).TicketsAfterRefund()).SuccessOrDefault().Any(t => t.BookingId == refunded);
    }
    (await Listed()).Should().BeTrue();

    // the new booking may be completed with that very ticket
    var again = await BookedAgain(user, refunded);
    (await Listed()).Should().BeFalse("a booking for the same passenger and train is in progress");
    await using (var db = pg.Context()) await Ok(Svc(db, null).Complete(again, "K9", "K9", new MemoryStream([1])));
    (await Listed()).Should().BeFalse("the ticket is in use");
    await using (var db = pg.Context()) await Ok(Svc(db, null).Terminate(user, again, DateTime.UtcNow));
    (await Listed()).Should().BeFalse("terminating the new booking gives the ticket back");

    // bought another ticket instead: the first one is still ours to give back
    await using (var db = pg.Context())
      await db.Bookings.Where(b => b.Id == again).ExecuteUpdateAsync(s => s.SetProperty(b => b.BookingNo, "K10"));
    (await Listed()).Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task A_refund_without_a_clear_answer_is_checked_again_every_hour_until_there_is_one()
  {
    // no payment stamp: known only through the override's audit row
    var (_, _, booking) = await UnderReview();
    await using (var db = pg.Context())
      await db.Bookings.Where(b => b.Id == booking).ExecuteUpdateAsync(s => s.SetProperty(b => b.PaymentStartedAt, (DateTime?)null));
    await BoughtAgo(booking, TimeSpan.FromHours(6));
    async Task<bool> Asked()
    {
      await using var db = pg.Context();
      var queue = new NoQueue();
      var asked = (await CheckSvc(db, queue).RecheckRefunds("tin-1")).SuccessOrDefault().Contains(booking);
      queue.Sent.Any(s => s.BookingId == booking).Should().Be(asked);
      return asked;
    }
    (await Asked()).Should().BeFalse("not refunded yet");
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, Admin())).CancelOverride(booking, Reason));

    (await Asked()).Should().BeTrue();
    (await Asked()).Should().BeFalse("asked just now");
    async Task Age()
    {
      await using var db = pg.Context();
      await db.BookingKtmbChecks.Where(c => c.BookingId == booking)
        .ExecuteUpdateAsync(s => s.SetProperty(c => c.RequestedAt, c => c.RequestedAt.AddMinutes(-61)));
    }
    await Age();
    (await Asked()).Should().BeTrue("KTMB never answered");
    await Answer(booking, KtmbCheckStatus.Error, TimeSpan.Zero);
    await Age();
    (await Asked()).Should().BeTrue("a failed check is no answer");
    await Answer(booking, KtmbCheckStatus.NotFound, TimeSpan.Zero);
    await Age();
    (await Asked()).Should().BeFalse("KTMB clearly has no ticket");
  }

  [LocalPostgresFact]
  public async Task A_check_asked_for_after_a_refund_is_repeated_until_it_is_answered()
  {
    // unclear payment, an admin reverted it by force, the customer cancelled: only
    // tin still knows, and asks once
    var (_, user, booking) = await Purchased();
    await using (var db = pg.Context()) await Ok(Svc(db, null).Cancel(user, booking));
    async Task<bool> Asked()
    {
      await using var db = pg.Context();
      return (await CheckSvc(db, new NoQueue()).RecheckRefunds("tin-1")).SuccessOrDefault().Contains(booking);
    }
    (await Asked()).Should().BeFalse("a plain cancel gives no reason to ask");

    await Answer(booking, KtmbCheckStatus.Error, TimeSpan.Zero);
    await using (var db = pg.Context())
    {
      await db.Bookings.Where(b => b.Id == booking).ExecuteUpdateAsync(s => s.SetProperty(b => b.CompletedAt, b => b.CompletedAt!.Value.AddHours(-2)));
      await db.BookingKtmbChecks.Where(c => c.BookingId == booking).ExecuteUpdateAsync(s => s.SetProperty(c => c.RequestedAt, c => c.RequestedAt.AddMinutes(-61)));
    }
    (await Asked()).Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task A_no_that_was_asked_for_too_early_but_arrived_late_does_not_count()
  {
    var (_, user, booking) = await UnderReview();
    await PaidAgo(booking, TimeSpan.FromMinutes(12));
    // asked 3 minutes after the payment, answered just now
    await using (var db = pg.Context())
    {
      var c = (await Checks(db).Create(booking, null, DateTime.UtcNow.AddMinutes(-9))).SuccessOrDefault();
      await Ok(Checks(db).Record(c.Id, new BookingKtmbCheckResult { Status = KtmbCheckStatus.NotFound }, DateTime.UtcNow));
    }
    await using (var db = pg.Context())
      (await Svc(db, null).Cancel(user, booking)).FailureOrDefault().Should().BeOfType<KtmbCheckRequiredException>();

    await using (var db = pg.Context()) await Ok(Svc(db, null).CancelOverride(booking, Reason));
    await using var after = pg.Context();
    await after.BookingKtmbChecks.Where(c => c.BookingId == booking)
      .ExecuteUpdateAsync(s => s.SetProperty(c => c.RequestedAt, c => c.RequestedAt.AddMinutes(-61)));
    await after.Bookings.Where(b => b.Id == booking)
      .ExecuteUpdateAsync(s => s.SetProperty(b => b.PaymentStartedAt, b => b.PaymentStartedAt!.Value.AddMinutes(-61)));
    (await CheckSvc(after, new NoQueue()).RecheckRefunds(null)).SuccessOrDefault().Should().Contain(booking);
  }

  [LocalPostgresFact]
  public async Task A_no_from_before_KTMB_could_list_the_ticket_is_no_clear_answer()
  {
    var (_, _, booking) = await UnderReview();
    await using (var db = pg.Context()) await Ok(Svc(db, null).CancelOverride(booking, Reason));
    await PaidAgo(booking, TimeSpan.FromMinutes(70));
    await Answer(booking, KtmbCheckStatus.NotFound, TimeSpan.FromMinutes(65));

    await using var db1 = pg.Context();
    (await CheckSvc(db1, new NoQueue()).RecheckRefunds(null)).SuccessOrDefault().Should().Contain(booking);
  }

  [LocalPostgresFact]
  public async Task Only_an_unclaimed_ticket_of_a_refunded_booking_with_a_train_to_come_is_listed()
  {
    var (wallet, _, review) = await UnderReview();
    var (_, user, claimed) = await Purchased();
    var (_, user2, departed) = await Purchased();
    await using (var db = pg.Context()) await Ok(Svc(db, null).Cancel(user, claimed));
    await using (var db = pg.Context()) await Ok(Svc(db, null).Cancel(user2, departed));
    await using (var db = pg.Context())
      await db.Bookings.Where(b => b.Id == departed).ExecuteUpdateAsync(s => s.SetProperty(b => b.Date, new DateOnly(2026, 1, 1)));
    await using (var db = pg.Context())
    {
      var svc = CheckSvc(db, new NoQueue(), Log(db, Admin()));
      foreach (var (id, claimant) in new[] { (review, (Guid?)null), (claimed, Guid.NewGuid()), (departed, null) })
      {
        var c = (await svc.Request(id, null)).SuccessOrDefault()!;
        await Ok(svc.Record(c.Id, new BookingKtmbCheckResult { Status = KtmbCheckStatus.Found, KtmbBookingNo = "K", ClaimedByBookingId = claimant }));
      }
      (await svc.TicketsAfterRefund()).SuccessOrDefault().Select(t => t.BookingId).Should().NotContain([review, claimed, departed]);
    }
    (await Rows(wallet)).Should().BeEmpty("a booking under review was not refunded");
  }
}
