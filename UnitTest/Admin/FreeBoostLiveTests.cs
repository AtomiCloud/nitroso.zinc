using App.Modules.Bookings.Data;
using App.Modules.Invoices.API.V1;
using App.Modules.Invoices.Data;
using App.Modules.Users.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain;
using Domain.Audit;
using Domain.Booking;
using Domain.Exceptions;
using Domain.Invoice;
using Domain.User;
using Domain.Wallet.Lots;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Invoices;
using UnitTest.Wallets;

namespace UnitTest.Admin;

// A boost an admin gives away (POST Booking/{id}/prioritize/free), on real Postgres. Shares BookingAuditLiveTests'
// rig. The customer pays nothing, one row says who gave it, and no number of clicks or admins makes it two.
public partial class BookingAuditLiveTests
{
  private const string AlreadyPriority = "*already priority*";
  private const string QueueFull = "*queue is full*";

  // Holds the first `parties` writers inside their open transactions until all have arrived: by then each has
  // made its checks against a database where the other has not committed. Later writes (a retry) pass straight on.
  private sealed class Gate(int parties)
  {
    private readonly TaskCompletionSource open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int arrived;

    public async Task Pass()
    {
      if (Interlocked.Increment(ref this.arrived) >= parties) this.open.TrySetResult();
      await this.open.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }
  }

  // writes the real row, noting the isolation the action runs at, then waits at the gate
  private sealed class WatchedLog(MainDbContext db, IAdminAuditLog inner, Gate? gate = null) : IAdminAuditLog
  {
    public List<string> Isolation { get; } = [];

    public async Task<Result<Unit>> Record(AdminAuditEntry entry)
    {
      this.Isolation.AddRange(await db.Database.SqlQuery<string>($"SELECT current_setting('transaction_isolation') AS \"Value\"").ToListAsync());
      var r = await inner.Record(entry);
      if (gate != null) await gate.Pass();
      return r;
    }

    public Task<Result<AdminAuditPage>> Search(AdminAuditQuery query, CancellationToken ct = default) => inner.Search(query, ct);
  }

  private static int slots;

  // a departure nobody else in this class uses, so its priority count starts at 0
  private static BookingRecord OwnSlot() =>
    Record() with { Date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30 + Interlocked.Increment(ref slots)) };

  private async Task<(Guid Wallet, string User, Guid Booking)> PurchasedAt(BookingRecord record)
  {
    var (wallet, user) = await kit.NewWallet();
    await kit.Deposit(wallet, 100m, LotSource.AdminCredit);
    await using var db = pg.Context();
    var made = await Svc(db, null).Create(user, Cost, record);
    made.IsSuccess().Should().BeTrue(made.FailureOrDefault()?.ToString());
    return (wallet, user, made.SuccessOrDefault().Id);
  }

  private async Task AllowCapped(decimal fee, int cap, decimal? minHours = null)
  {
    await using var db = pg.Context();
    var set = await new PrioritySettingsRepository(db, NullLogger<PrioritySettingsRepository>.Instance).Create(
      new PrioritySettingsRecord { Policies = [new PriorityPolicyRecord { Name = "capped", Allow = true, FeeKind = PriorityFeeKind.Flat, FeeValue = fee, SlotCap = cap, MinHoursToDeparture = minHours }] });
    set.IsSuccess().Should().BeTrue();
  }

  private async Task<Result<BookingPrincipal?>> Gift(Guid booking, string admin = "admin-ops-1", Gate? gate = null)
  {
    await using var db = pg.Context();
    return await Svc(db, new WatchedLog(db, Log(db, Admin(admin)), gate)).PrioritizeFree(booking, admin);
  }

  // a paid boost that loses to another write throws the database's own error: a failure like any other here
  private static async Task<Result<BookingPrincipal?>> Paid(BookingService svc, string user, Guid booking, string admin)
  {
    try { return await svc.Prioritize(user, booking, admin); }
    catch (Exception e) { return e; }
  }

  private async Task<BookingData> Row(Guid booking)
  {
    await using var db = pg.Context();
    return await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == booking);
  }

  private static void Refused(Result<BookingPrincipal?> r, string why)
  {
    r.IsFailure().Should().BeTrue();
    r.FailureOrDefault().Should().BeOfType<InvalidBookingOperationException>().Which.Message.Should().Match(why);
  }

  // ---- one gift ----

  [LocalPostgresFact]
  public async Task A_gift_charges_nothing_and_writes_one_row_with_giver_time_booking_and_customer()
  {
    await Allow(Fee);
    var (wallet, user, booking) = await Purchased();
    var before = await Books(wallet, booking);

    await Ok(Gift(booking));

    var row = await OneRow(wallet, AdminAuditTypes.BookingPrioritize);
    (row.Outcome, row.Direction, row.Amount, row.Fee, row.LedgerTransactionId)
      .Should().Be(("granted_free", AdminAuditDirections.None, 0m, null, null));
    (row.UserId, row.SubjectId, row.SubjectKind).Should().Be((user, booking, "Booking"));
    Det(row).Should().Contain(new KeyValuePair<string, string?>("gift", "true"))
      .And.Contain(new KeyValuePair<string, string?>("policy", "everyone"));
    (await Books(wallet, booking)).Should().Be(before, "no wallet change and no ledger row");

    var b = await Row(booking);
    (b.Priority, b.PriorityFee, b.PrioritizedBy).Should().Be((true, null, "admin-ops-1"));
    b.PrioritizedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
  }

  [LocalPostgresFact]
  public async Task A_gift_to_an_admins_own_booking_is_still_named_and_recorded()
  {
    await Allow(Fee);
    var (wallet, user, booking) = await Purchased();

    await Ok(Gift(booking, user));

    (await OneRow(wallet, AdminAuditTypes.BookingPrioritize, user)).Outcome.Should().Be("granted_free");
    (await Row(booking)).PrioritizedBy.Should().Be(user);
  }

  [LocalPostgresFact]
  public async Task A_second_click_is_refused_like_the_paid_boost_and_leaves_the_first_as_it_was()
  {
    await Allow(Fee);
    var (wallet, user, booking) = await Purchased();
    await Ok(Gift(booking));
    var first = await Row(booking);

    Refused(await Gift(booking, "admin-ops-2"), AlreadyPriority);
    await using (var db = pg.Context()) Refused(await Svc(db, Log(db, Admin())).Prioritize(user, booking, "admin-ops-1"), AlreadyPriority);

    await OneRow(wallet, AdminAuditTypes.BookingPrioritize);
    var after = await Row(booking);
    (after.PrioritizedBy, after.PrioritizedAt, after.PriorityFee).Should().Be((first.PrioritizedBy, first.PrioritizedAt, null));
  }

  [LocalPostgresFact]
  public async Task Cancelling_a_gifted_booking_returns_the_ticket_only()
  {
    await Allow(Fee);
    var (wallet, user, booking) = await Purchased();
    await Ok(Gift(booking));

    await using (var db = pg.Context()) await Ok(Svc(db, null).Cancel(user, booking));

    (await Books(wallet, booking)).Should().Be((100m, 0m, 3, BookStatus.Cancelled), "there was no boost fee to give back");
  }

  [LocalPostgresFact]
  public async Task A_gift_without_its_audit_row_does_not_happen()
  {
    await Allow(Fee);
    var (wallet, _, booking) = await Purchased();
    await using (var db = pg.Context()) (await Svc(db, new FailingAuditLog()).PrioritizeFree(booking, "admin-ops-1")).IsFailure().Should().BeTrue();

    (await Rows(wallet)).Should().BeEmpty();
    (await Row(booking)).Priority.Should().BeFalse();
  }

  [LocalPostgresFact]
  public async Task A_booking_the_buyer_has_taken_is_refused()
  {
    await Allow(Fee);
    var (wallet, _, booking) = await Purchased();
    await using (var db = pg.Context()) await Ok(Svc(db, null).Buying(booking));

    Refused(await Gift(booking), "*'Pending' Status*");
    (await Rows(wallet)).Should().BeEmpty();
  }

  // ---- the slot cap ----

  [LocalPostgresFact]
  public async Task A_full_timeslot_refuses_a_gift_and_says_so() => await FullSlot(minHours: null);

  [LocalPostgresFact]
  public async Task The_cap_holds_where_the_customer_could_not_buy_a_boost_at_all() => await FullSlot(minHours: 1_000_000m);

  private async Task FullSlot(decimal? minHours)
  {
    await AllowCapped(Fee, 1, minHours);
    var slot = OwnSlot();
    var (_, _, first) = await PurchasedAt(slot);
    var (wallet, _, second) = await PurchasedAt(slot);
    (await Slots(second)).Should().Be((true, 1, 1));
    await Ok(Gift(first));
    (await Slots(second)).Should().Be((false, 1, 0));

    Refused(await Gift(second), QueueFull);

    (await Rows(wallet)).Should().BeEmpty();
    (await Row(second)).Priority.Should().BeFalse();
  }

  private async Task<(bool Eligible, int? Cap, int? Left)> Slots(Guid booking)
  {
    await using var db = pg.Context();
    var e = (await Svc(db, null).FreeBoostEligibility(booking)).Get()!;
    (e.Fee, e.Free).Should().Be((0m, true));
    return (e.Eligible, e.SlotCap, e.SlotsLeft);
  }

  // ---- at the same moment ----

  [LocalPostgresFact]
  public async Task Two_admins_at_once_give_one_boost_and_one_row()
  {
    await Allow(Fee);
    for (var i = 0; i < 10; i++)
    {
      var (wallet, _, booking) = await Purchased();
      var gate = new Gate(2);

      var both = await Task.WhenAll(Gift(booking, "admin-ops-1", gate), Gift(booking, "admin-ops-2", gate));

      both.Count(r => r.IsSuccess()).Should().Be(1);
      Refused(both.Single(r => r.IsFailure()), AlreadyPriority);
      var row = (await Rows(wallet)).Should().ContainSingle().Subject;
      (await Row(booking)).PrioritizedBy.Should().Be(row.ActorId, "the row names the admin whose boost stands");
    }
  }

  [LocalPostgresFact]
  public async Task Two_admins_at_once_cannot_both_take_the_last_slot()
  {
    await AllowCapped(Fee, 1);
    for (var i = 0; i < 10; i++)
    {
      var slot = OwnSlot();
      var (walletA, _, a) = await PurchasedAt(slot);
      var (walletB, _, b) = await PurchasedAt(slot);
      var gate = new Gate(2);

      var both = await Task.WhenAll(Gift(a, "admin-ops-1", gate), Gift(b, "admin-ops-2", gate));

      both.Count(r => r.IsSuccess()).Should().Be(1);
      Refused(both.Single(r => r.IsFailure()), QueueFull);
      ((await Rows(walletA)).Count + (await Rows(walletB)).Count).Should().Be(1);
    }
  }

  [LocalPostgresFact]
  public async Task A_gift_and_a_paid_boost_at_once_leave_one_of_them_and_its_money()
  {
    await Allow(Fee);
    for (var i = 0; i < 10; i++)
    {
      var (wallet, user, booking) = await Purchased();
      var gate = new Gate(2);
      await using var db = pg.Context();

      var paid = Paid(Svc(db, new WatchedLog(db, Log(db, Admin("admin-ops-2")), gate)), user, booking, "admin-ops-2");
      var both = await Task.WhenAll(Gift(booking, "admin-ops-1", gate), paid);

      both.Count(r => r.IsSuccess()).Should().Be(1);
      var row = (await Rows(wallet)).Should().ContainSingle().Subject;
      var charged = row.Outcome == "charged";
      (await Row(booking)).PriorityFee.Should().Be(charged ? Fee : null);
      (await Books(wallet, booking)).Usable.Should().Be(100m - Cost - (charged ? Fee : 0m));
    }
  }

  // ---- the paid route is as it was ----

  [LocalPostgresFact]
  public async Task Only_the_gift_runs_serializable()
  {
    await Allow(Fee);
    var (_, user, paid) = await Purchased();
    var (_, _, gifted) = await Purchased();
    await using var db = pg.Context();
    var log = new WatchedLog(db, Log(db, Admin()));

    await Ok(Svc(db, log).Prioritize(user, paid, "admin-ops-1"));
    await Ok(Svc(db, log).PrioritizeFree(gifted, "admin-ops-1"));

    log.Isolation.Should().Equal("repeatable read", "serializable");
  }

  [LocalPostgresFact]
  public async Task Two_paid_boosts_at_once_still_charge_once_and_the_loser_is_not_tried_again()
  {
    await Allow(Fee);
    var (wallet, user, booking) = await Purchased();
    var gate = new Gate(2);
    await using var db1 = pg.Context();
    await using var db2 = pg.Context();
    var log1 = new WatchedLog(db1, Log(db1, Admin("admin-ops-1")), gate);
    var log2 = new WatchedLog(db2, Log(db2, Admin("admin-ops-2")), gate);

    // the wallet row already makes the second wait, so it never reaches the gate
    var both = Task.WhenAll(
      Paid(Svc(db1, log1), user, booking, "admin-ops-1"), Paid(Svc(db2, log2), user, booking, "admin-ops-2"));
    await Task.Delay(500);
    await gate.Pass();
    var results = await both;

    results.Count(r => r.IsSuccess()).Should().Be(1);
    (log1.Isolation.Count + log2.Isolation.Count).Should().Be(1, "the loser failed on the wallet and was not run again");
    (await Rows(wallet)).Should().ContainSingle(r => r.Outcome == "charged");
    (await Books(wallet, booking)).Usable.Should().Be(100m - Cost - Fee);
  }

  // ---- where a gift shows, and where it must not count ----

  // three completed tickets of one partner: a boost they paid for, one they took free, one an admin gave
  private async Task<(string User, DateOnly Month, Guid Gifted)> PartnerMonth(DateOnly month)
  {
    var record = OwnSlot();
    await Allow(Fee);
    var (_, user, paid) = await PurchasedAt(record);
    Guid free, gifted;
    await using (var db = pg.Context())
    {
      free = (await Svc(db, null).Create(user, Cost, OtherPassenger(record))).SuccessOrDefault().Id;
      gifted = (await Svc(db, null).Create(user, Cost, OtherPassenger(record))).SuccessOrDefault().Id;
    }
    await using (var db = pg.Context()) await Ok(Svc(db, null).Prioritize(user, paid, user));
    await Ok(Gift(gifted));
    await Allow(0m);
    await using (var db = pg.Context()) await Ok(Svc(db, null).Prioritize(user, free, user));
    foreach (var id in new[] { paid, free, gifted })
      await using (var db = pg.Context()) await Ok(Svc(db, null).Complete(id, $"BN-{id:N}"[..12], $"TN-{id:N}"[..12], new MemoryStream([1])));
    await using (var db = pg.Context())
    {
      var at = DateTime.SpecifyKind(month.AddDays(9).ToDateTime(new TimeOnly(4, 0)), DateTimeKind.Utc);
      await db.Bookings.Where(b => b.UserId == user).ExecuteUpdateAsync(s => s.SetProperty(b => b.CompletedAt, at));
    }
    return (user, month, gifted);
  }

  [LocalPostgresFact]
  public async Task Partner_pnl_tells_a_gift_from_a_boost_the_partner_took_free()
  {
    var (user, month, _) = await PartnerMonth(new DateOnly(2025, 3, 1));
    await using var db = pg.Context();

    var rows = await new PartnerEconomicsRepository(db, NullLogger<PartnerEconomicsRepository>.Instance)
      .Pnl(user, new PartnerPnlQuery { After = month, Before = month.AddMonths(1).AddDays(-1) });

    var row = rows.Get().Should().ContainSingle().Subject;
    (row.Bookings, row.BoostCount, row.GiftedBoostCount, row.BoostAmount).Should().Be((3, 3, 1, Fee));
  }

  [LocalPostgresFact]
  public async Task The_boost_ledger_and_the_booking_name_the_giver()
  {
    var (user, _, gifted) = await PartnerMonth(new DateOnly(2025, 4, 1));
    await using var db = pg.Context();
    var repo = new BookingAnalysisRepository(db, NullLogger<BookingAnalysisRepository>.Instance);

    var one = (await repo.Boost(gifted, null)).Get();
    (one!.UserId, one.Fee, one.Free, one.GrantedBy).Should().Be((user, null, true, "admin-ops-1"));
    var ledger = (await repo.Boosts(new BookingBoostQuery { Limit = 500, Skip = 0 })).Get();
    ledger.Items.Should().ContainSingle(b => b.BookingId == gifted).Which.Should().Be(one);

    var (_, _, plain) = await Purchased();
    (await repo.Boost(plain, null)).Get().Should().BeNull();
  }

  // the same edge the list uses: midnight in Singapore on the floor date
  [LocalPostgresFact]
  public async Task One_bookings_boost_and_the_ledger_share_the_history_floor()
  {
    var (_, _, gifted) = await PartnerMonth(new DateOnly(2025, 6, 1));
    var floor = RangeClamp.NonOwnerFloor;
    var midnight = floor.ToZonedDateTime(TimeOnly.MinValue, TimeZoneInfo.FindSystemTimeZoneById("Asia/Singapore"));
    await using var db = pg.Context();
    var repo = new BookingAnalysisRepository(db, NullLogger<BookingAnalysisRepository>.Instance);

    foreach (var (at, visible) in new[] { (midnight.AddSeconds(-1), false), (midnight, true) })
    {
      await db.Bookings.Where(b => b.Id == gifted).ExecuteUpdateAsync(s => s.SetProperty(b => b.PrioritizedAt, at));

      ((await repo.Boost(gifted, floor)).Get() != null).Should().Be(visible);
      (await repo.Boosts(new BookingBoostQuery { After = floor, Limit = 500, Skip = 0 })).Get()
        .Items.Any(b => b.BookingId == gifted).Should().Be(visible);
      (await repo.Boost(gifted, null)).Get().Should().NotBeNull();
    }
  }

  [LocalPostgresFact]
  public async Task An_issued_invoice_does_not_change_when_boosts_are_given()
  {
    var month = new DateOnly(2025, 5, 1);
    Guid id;
    await using (var db = pg.Context())
    {
      var repo = new InvoiceDocumentRepository(db, NullLogger<InvoiceDocumentRepository>.Instance);
      var draft = (await repo.SaveDraft(
        new InvoiceDocumentDraft
        {
          PeriodMonth = month, Seq = "0501", TicketBasis = InvoiceTicketBasis.StatusToday,
          IssueDate = new DateOnly(2025, 6, 1), DueDate = new DateOnly(2025, 6, 15), Inputs = InvoiceFixture.Input("2026-08"),
        },
        "o")).Get();
      id = draft.Id;
      (await repo.Issue(id, "o")).IsSuccess().Should().BeTrue();
    }
    var before = await Stored(id);

    await PartnerMonth(month);

    // the gift is in the month's live figures: a free boost, worth nothing
    await using (var db = pg.Context())
    {
      var live = (await new InvoiceInputRepository(db, NullLogger<InvoiceInputRepository>.Instance)
        .Gather(new InvoiceInputQuery { Month = month })).Get();
      (live.Routes.Sum(r => r.Priority.Paid), live.Routes.Sum(r => r.Priority.Free), live.Routes.Sum(r => r.Priority.Fee))
        .Should().Be((1, 2, Fee));
    }
    // and nothing of it reached the invoice already sent
    (await Stored(id)).Should().Be(before);
  }

  // every stored column, every partner's rendered document, and today's engine over the frozen inputs
  private async Task<string> Stored(Guid id)
  {
    await using var db = pg.Context();
    var row = (await db.Database.SqlQuery<string>(
      $"SELECT row_to_json(d)::text AS \"Value\" FROM \"InvoiceDocuments\" d WHERE d.\"Id\" = {id}").ToListAsync()).Single();
    var doc = (await new InvoiceDocumentRepository(db, NullLogger<InvoiceDocumentRepository>.Instance).Get(id)).Get()!;
    var html = InvoiceHtml.RenderAll(doc.ToComputed()).Select(x => x.ToString());
    InvoiceDriftCheck.Compare(doc.Id, doc.Record.EngineVersion, doc.Figures, doc.ToInputs()).HasDrift.Should().BeFalse();
    return string.Join("\n", html.Prepend(row));
  }
}
