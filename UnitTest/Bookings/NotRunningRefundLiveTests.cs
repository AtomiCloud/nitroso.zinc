using System.Net.Mail;
using System.Text.Json;
using App.Modules.Admin.Data;
using App.Modules.Bookings;
using App.Modules.Bookings.API.V1;
using App.Modules.Bookings.Data;
using App.Modules.Roles.Data;
using App.Modules.Schedules.Data;
using App.Modules.Timings.Data;
using App.StartUp.Database;
using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain;
using Domain.Audit;
using Domain.Booking;
using Domain.Passenger;
using Domain.Roles;
using Domain.Schedule;
using Domain.Timings;
using Domain.Wallet.Lots;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Admin;
using UnitTest.Wallets;
using UnitTest.Withdrawals;
using TransactionManager = App.Modules.System.TransactionManager;

namespace UnitTest.Bookings;

// The whole automatic refund on REAL Postgres (opt-in: ZINC_TEST_POSTGRES_BIN): the real worker, services,
// repositories, wallet, ledger and audit trail. Only the clock, the timetable, the queue and the mail server are fakes.
public class NotRunningRefundLiveTests(WalletPiecesLivePostgres pg) : IClassFixture<WalletPiecesLivePostgres>
{
  private const decimal Cost = 20m;
  private const decimal Boost = 5m;
  private static readonly TimeOnly Gone = MissingTrainTests.Trains[3];
  private static readonly DateOnly Day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(20);
  // KTMB lists every train there, unless a test says otherwise
  private static readonly DateOnly[] Others = [Day.AddDays(-1), Day.AddDays(1), Day.AddDays(2), Day.AddDays(7)];
  private readonly LegLiveKit kit = new(pg);

  private sealed class World
  {
    public required ServiceProvider Services { get; init; }
    public required AutoReconcileKit.Monitor<AppOption> App { get; init; }
    public required FixedClock Clock { get; init; }
    public required Mail Mail { get; init; }
    public required Queue Queue { get; init; }
    public required Lines Lines { get; init; }
    public required Lines ReportLines { get; init; }

    public int GivenUp(Guid booking) => this.Lines.All.Count(x => x.Contains(booking.ToString()) && x.Contains("given up"));

    public NotRunningOption Settings => this.App.CurrentValue.NotRunning;

    public Task<int> Run() => new NotRunningRefundWorker(this.Services.GetRequiredService<IServiceScopeFactory>(),
      new AutoReconcileKit.Monitor<BackgroundSyncOption>(new BackgroundSyncOption()), this.App,
      NullLogger<NotRunningRefundWorker>.Instance).RunOnce(CancellationToken.None);

    public async Task<Result<T>> Do<S, T>(Func<S, Task<Result<T>>> f) where S : notnull
    {
      await using var scope = this.Services.CreateAsyncScope();
      return await f(scope.ServiceProvider.GetRequiredService<S>());
    }

    // what KTMB does not list on the other days
    public Func<DateOnly, TimeOnly[]> GoneElsewhere { get; set; } = _ => [];

    private static TrainReading List(DateOnly date, TimeOnly[] gone) =>
      new() { Date = date, Direction = TrainDirection.JToW, Times = MissingTrainTests.Trains.Except(gone).ToArray() };

    // KTMB's list without `gone`, read `hours` after the start of the test, and those of the other days
    public async Task Read(double hours, params TimeOnly[] gone)
    {
      var now = this.Clock.Now;
      this.Clock.Now = Start.AddHours(hours);
      (await this.Do<ITrainReadingService, Unit>(s => s.Record(
        [List(Day, gone), .. Others.Select(d => List(d, this.GoneElsewhere(d)))]))).IsSuccess().Should().BeTrue();
      this.Clock.Now = this.Clock.Now > now ? this.Clock.Now : now;
    }
  }

  private static readonly DateTimeOffset Start = new(DateTime.UtcNow.Date, TimeSpan.Zero);

  private async Task<World> NewWorld(IAdminAuditActor? actor = null, bool brokenAudit = false)
  {
    await using (var db = pg.Context())
    {
      await db.MissingTrains.ExecuteDeleteAsync();
      await db.TrainLists.ExecuteDeleteAsync();
      await db.NotRunningEmails.ExecuteDeleteAsync();
      await db.Schedules.ExecuteDeleteAsync();
      await db.Bookings.ExecuteUpdateAsync(s => s.SetProperty(b => b.Status, (byte)BookStatus.Cancelled));
      await db.UserRoleGrants.ExecuteDeleteAsync();
      await db.RoleSightings.ExecuteDeleteAsync();
      db.Schedules.Add(new ScheduleData { Date = Day, Confirmed = true, JToWExcluded = [Gone], WToJExcluded = [] });
      await db.SaveChangesAsync();
    }
    var app = new AutoReconcileKit.Monitor<AppOption>(new AppOption
    {
      WalletPiecesEnabled = true, NotRunning = new NotRunningOption { AutoCancel = true, Email = true },
    });
    var clock = new FixedClock(Start);
    var mail = new Mail();
    var queue = new Queue();
    var s = new ServiceCollection();
    var (lines, reportLines) = (new Lines(), new Lines());
    s.AddLogging();
    s.AddSingleton<ILogger<NotRunningEmailSender>>(lines);
    s.AddSingleton<ILogger<NotRunningReportSender>>(reportLines);
    s.AddSingleton<TimeProvider>(clock);
    s.AddSingleton<IOptionsMonitor<AppOption>>(app);
    s.AddSingleton<IOptionsMonitor<DomainOptions>>(new AutoReconcileKit.Monitor<DomainOptions>(new DomainOptions { BaseUrl = "https://example.test" }));
    s.AddSingleton<ISmtpClientFactory>(mail);
    s.AddSingleton<IEmailRenderer>(mail);
    s.AddSingleton<IBookingCdcRepository>(queue);
    s.AddSingleton<ITimingRepository>(new FixedTimings());
    s.AddScoped(_ => pg.Context());
    s.AddScoped<ITransactionManager>(p => new TransactionManager(NullLogger<TransactionManager>.Instance, p.GetRequiredService<MainDbContext>(), Options.Create(app.CurrentValue)));
    s.AddScoped<IAdminAuditLog>(p => brokenAudit ? new FailingAuditLog()
      : AdminAuditKit.Log(p.GetRequiredService<MainDbContext>(), actor ?? new SystemAdminAuditActor()));
    s.AddScoped<IBookingRepository, BookingRepository>();
    s.AddScoped<IScheduleRepository, ScheduleRepository>();
    s.AddScoped<IWaitingBookingRepository, WaitingBookingRepository>();
    s.AddScoped<IMissingTrainRepository, MissingTrainRepository>();
    s.AddScoped<INotRunningEmailRepository, NotRunningEmailRepository>();
    s.AddScoped<ITrainReadingService, TrainReadingService>();
    s.AddScoped<INotRunningBookingService, NotRunningBookingService>();
    s.AddScoped<IBookingEmailNotifier, BookingEmailNotifierAdapter>();
    s.AddScoped<NotRunningEmailSender>();
    s.AddScoped<IRoleGrantRepository, RoleGrantRepository>();
    s.AddScoped<NotRunningReportSender>();
    s.AddScoped<IBookingService>(p =>
    {
      var db = p.GetRequiredService<MainDbContext>();
      return new BookingService(p.GetRequiredService<IBookingRepository>(), null!, this.kit.Wallets(db), this.kit.Txs(db),
        p.GetRequiredService<ITransactionManager>(), LegLiveKit.Generator, null!, null!, queue, null!,
        new PrioritySettingsRepository(db, NullLogger<PrioritySettingsRepository>.Instance),
        new PriorityAccessRepository(db, NullLogger<PriorityAccessRepository>.Instance),
        null!, NullLogger<BookingService>.Instance, audit: p.GetRequiredService<IAdminAuditLog>());
    });
    return new World { Services = s.BuildServiceProvider(), App = app, Clock = clock, Mail = mail, Queue = queue, Lines = lines, ReportLines = reportLines };
  }

  private async Task<(Guid Wallet, Guid Booking)> Buy(World w, TimeOnly? time = null, bool boost = false, Guid? wallet = null, bool emails = true)
  {
    string user;
    Guid id;
    if (wallet is { } known)
    {
      await using var db = pg.Context();
      (id, user) = (known, await db.Wallets.Where(x => x.Id == known).Select(x => x.UserId).SingleAsync());
    }
    else
    {
      (id, user) = await this.kit.NewWallet();
      await this.kit.Deposit(id, 500m, LotSource.AdminCredit);
      await using var db = pg.Context();
      await db.Users.Where(u => u.Id == user).ExecuteUpdateAsync(s => s
        .SetProperty(u => u.Email, "someone@example.test").SetProperty(u => u.EmailNotifications, emails));
    }
    var made = await w.Do<IBookingService, BookingPrincipal>(s => s.Create(user, Cost, new BookingRecord
    {
      Date = Day, Time = time ?? Gone, Direction = TrainDirection.JToW,
      Passenger = new PassengerRecord
      {
        FullName = "Test Passenger", Gender = PassengerGender.M, PassportExpiry = new DateOnly(2035, 1, 1),
        PassportNumber = "T" + Random.Shared.Next(1_000_000, 9_999_999),
      },
    }));
    made.IsSuccess().Should().BeTrue(made.FailureOrDefault()?.ToString());
    var booking = made.SuccessOrDefault()!.Id;
    if (boost)
    {
      await using var db = pg.Context();
      (await new PrioritySettingsRepository(db, NullLogger<PrioritySettingsRepository>.Instance).Create(new PrioritySettingsRecord
      {
        Policies = [new PriorityPolicyRecord { Name = "everyone", Allow = true, FeeKind = PriorityFeeKind.Flat, FeeValue = Boost }],
      })).IsSuccess().Should().BeTrue();
      var boosted = await w.Do<IBookingService, BookingPrincipal?>(s => s.Prioritize(user, booking, user));
      boosted.IsSuccess().Should().BeTrue(boosted.FailureOrDefault()?.ToString());
    }
    return (id, booking);
  }

  private static async Task Proven(World w)
  {
    foreach (var h in new[] { 0, 12, 24 }) await w.Read(h, Gone);
  }

  private async Task<(decimal Usable, decimal Reserve, BookStatus Status, string? Why)> Books(Guid wallet, Guid booking)
  {
    await using var db = pg.Context();
    var x = await db.Wallets.AsNoTracking().SingleAsync(v => v.Id == wallet);
    var b = await db.Bookings.AsNoTracking().SingleAsync(v => v.Id == booking);
    return (x.Usable, x.BookingReserve, (BookStatus)b.Status, b.EndReason);
  }

  private async Task<List<AdminAuditEventData>> Notes(Guid wallet)
  {
    await using var db = pg.Context();
    return await AdminAuditKit.Rows(db, q => q.Where(x => x.WalletId == wallet && x.Type == AdminAuditTypes.BookingNotRunningRefund));
  }

  private async Task<string?> MailOutcome(Guid booking)
  {
    await using var db = pg.Context();
    return await db.NotRunningEmails.Where(m => m.BookingId == booking).Select(m => m.Outcome).SingleAsync();
  }

  private static readonly (decimal, decimal, BookStatus, string?) Back = (500m, 0m, BookStatus.Refunded, "not_running");
  private static readonly (decimal, decimal, BookStatus, string?) Untouched = (480m, 20m, BookStatus.Pending, null);

  [LocalPostgresFact]
  public async Task Everything_goes_back_with_the_boost_one_note_and_one_mail_and_never_twice()
  {
    var w = await this.NewWorld();
    var (wallet, booking) = await this.Buy(w, boost: true);
    var (other, running) = await this.Buy(w, time: MissingTrainTests.Trains[5]);
    (await this.Books(wallet, booking)).Should().Be((475m, 20m, BookStatus.Pending, null));
    await Proven(w);
    w.Queue.Actions.Clear();

    (await w.Run()).Should().Be(1);
    (await w.Run()).Should().Be(0);
    (await w.Do<INotRunningBookingService, NotRunningRefund>(s => s.Refund(booking))).IsFailure().Should().BeTrue();

    (await this.Books(wallet, booking)).Should().Be(Back);
    (await this.Books(other, running)).Should().Be(Untouched);
    w.Queue.Actions.Should().Equal("refund");

    var note = (await this.Notes(wallet)).Should().ContainSingle().Subject;
    (note.ActorKind, note.Outcome, note.Direction, note.Amount, note.SubjectId).Should()
      .Be((AdminAuditActorKinds.System, "refunded", AdminAuditDirections.Credit, Cost, booking));
    note.Reason.Should().Be("KTMB's timetable does not list this train");
    var details = JsonSerializer.Deserialize<Dictionary<string, string?>>(note.Details)!;
    (details["reads"], details["statusBefore"], details["priorityFee"]).Should().Be(("3", "Pending", AdminAuditEntry.Money(Boost)));
    DateTimeOffset.Parse(details["missingSince"]!).Should().Be(Start);

    var mail = w.Mail.Sent.Should().ContainSingle().Subject;
    (mail.To, mail.Subject).Should().Be(("someone@example.test", "BunnyBooker - KTMB cancelled your train, booking refunded"));
    w.Mail.Template.Should().Be("booking-not-running");
    w.Mail.Variables.Should().Contain("\"refunded\":\"SGD 25.00\"").And.Contain("This includes your boost fee of SGD 5.00.");
    (await this.MailOutcome(booking)).Should().Be("sent");

    await using var db = pg.Context();
    var ledger = await db.Transactions.AsNoTracking().SingleAsync(t => t.Id == note.LedgerTransactionId);
    ledger.Description.Should().Contain("does not list the train").And.Contain("SGD 20.00").And.NotContain("by you");
  }

  [LocalPostgresFact]
  public async Task Both_switches_are_needed()
  {
    var w = await this.NewWorld();
    var (wallet, booking) = await this.Buy(w);
    await Proven(w);
    foreach (var (cancel, email) in new[] { (false, true), (true, false), (false, false) })
    {
      (w.Settings.AutoCancel, w.Settings.Email) = (cancel, email);
      (await w.Run()).Should().Be(0);
    }
    (await this.Books(wallet, booking)).Should().Be(Untouched);
    w.Mail.Sent.Should().BeEmpty();
    // the admin list works all the same
    (await w.Do<INotRunningBookingService, NotRunningPage>(s => s.List(50, 0))).SuccessOrDefault()!.Items.Single().State.Should().Be(NotRunningState.Due);
  }

  [Fact]
  public void The_shipped_settings_are_off() => NotRunningRefundWorker.On(new AppOption().NotRunning).Should().BeFalse();

  [LocalPostgresFact]
  public async Task What_changed_after_the_list_was_made_counts()
  {
    var w = await this.NewWorld();
    var (wallet, booking) = await this.Buy(w);
    await Proven(w);
    Task<Result<NotRunningRefund>> Refund() => w.Do<INotRunningBookingService, NotRunningRefund>(s => s.Refund(booking));
    async Task Refused()
    {
      (await Refund()).IsFailure().Should().BeTrue();
      var now = await this.Books(wallet, booking);
      (now.Usable, now.Reserve, now.Why).Should().Be((480m, 20m, null));
      (await this.Notes(wallet)).Should().BeEmpty();
    }
    async Task Set(BookStatus status, string? ticket)
    {
      await using var db = pg.Context();
      await db.Bookings.Where(b => b.Id == booking).ExecuteUpdateAsync(s => s.SetProperty(b => b.Status, (byte)status).SetProperty(b => b.BookingNo, ticket));
    }

    // the buyer took it, or it has a ticket
    await Set(BookStatus.Buying, null);
    await Refused();
    await Set(BookStatus.Pending, "BN-1");
    await Refused();
    await Set(BookStatus.Pending, null);
    // too many missing in the newest reading; the train is back; no reading lately
    await w.Read(25, MissingTrainTests.Trains[..5]);
    await Refused();
    await w.Read(26);
    await Refused();
    foreach (var h in new[] { 27, 40, 51 }) await w.Read(h, Gone);
    w.Clock.Now = Start.AddHours(64);
    await Refused();
    // our own schedule was corrected
    w.Clock.Now = Start.AddHours(52);
    await using (var db = pg.Context()) await db.Schedules.Where(x => x.Date == Day).ExecuteUpdateAsync(s => s.SetProperty(x => x.JToWExcluded, Array.Empty<TimeOnly>()));
    await Refused();
    await using (var db = pg.Context()) await db.Schedules.Where(x => x.Date == Day).ExecuteUpdateAsync(s => s.SetProperty(x => x.JToWExcluded, new[] { Gone }));
    (await Refund()).IsSuccess().Should().BeTrue();
    (await this.Books(wallet, booking)).Should().Be(Back);
  }

  [LocalPostgresFact]
  public async Task Two_at_the_same_moment_give_the_money_back_once()
  {
    var w = await this.NewWorld();
    await Proven(w);
    for (var round = 0; round < 10; round++)
    {
      var (wallet, booking) = await this.Buy(w);
      await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
      {
        try { await w.Do<INotRunningBookingService, NotRunningRefund>(s => s.Refund(booking)); }
        catch (Exception) { /* lost at commit */ }
      }));
      (await this.Books(wallet, booking)).Should().Be(Back);
      (await this.Notes(wallet)).Should().ContainSingle();
    }
  }

  [LocalPostgresFact]
  public async Task Without_its_note_nothing_moves()
  {
    var w = await this.NewWorld(brokenAudit: true);
    // the purchase must be able to happen: it is the owner's own and is made without the broken log
    var ok = await this.NewWorld();
    var (wallet, booking) = await this.Buy(ok);
    await Proven(w);
    (await w.Run()).Should().Be(0);
    (await this.Books(wallet, booking)).Should().Be(Untouched);
    w.Mail.Sent.Should().BeEmpty();
    await using var db = pg.Context();
    (await db.NotRunningEmails.CountAsync()).Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task At_most_so_many_a_run_and_nobody_when_far_too_many_are_due()
  {
    var w = await this.NewWorld();
    var (wallet, _) = await this.Buy(w);
    for (var i = 0; i < 4; i++) await this.Buy(w, wallet: wallet);
    await Proven(w);

    (w.Settings.MaxPerRun, w.Settings.MaxDue) = (2, 4);
    (await w.Run()).Should().Be(0, "five are due");
    w.Settings.MaxDue = 5;
    (await w.Run()).Should().Be(2);
    (await w.Run()).Should().Be(2);
    (await w.Run()).Should().Be(1);
    w.Mail.Sent.Should().HaveCount(5);
  }

  [LocalPostgresFact]
  public async Task A_user_who_turned_booking_emails_off_gets_the_money_and_no_mail_unless_a_setting_says_so()
  {
    var w = await this.NewWorld();
    var (wallet, booking) = await this.Buy(w, emails: false);
    await Proven(w);
    (await w.Run()).Should().Be(1);
    (await this.Books(wallet, booking)).Should().Be(Back);
    w.Mail.Sent.Should().BeEmpty();
    (await this.MailOutcome(booking)).Should().Be("not_wanted");

    w.Settings.EmailOptedOut = true;
    var (_, second) = await this.Buy(w, emails: false);
    (await w.Run()).Should().Be(1);
    w.Mail.Sent.Should().ContainSingle("the first one is not sent afterwards");
    (await this.MailOutcome(second)).Should().Be("sent");
  }

  [LocalPostgresFact]
  public async Task A_refused_mail_is_tried_again_an_unclear_one_never()
  {
    var w = await this.NewWorld();
    var (_, refused) = await this.Buy(w);
    await Proven(w);
    w.Mail.Fails = new SmtpException(SmtpStatusCode.MailboxBusy);
    await w.Run();
    (await this.MailOutcome(refused)).Should().BeNull();
    w.Mail.Fails = null;
    await w.Run();
    w.Mail.Sent.Should().ContainSingle();

    var (_, always) = await this.Buy(w);
    w.Mail.Fails = new SmtpException(SmtpStatusCode.MailboxBusy);
    w.Mail.Tries = 0;
    for (var i = 0; i < 4; i++) await w.Run();
    w.GivenUp(always).Should().Be(0);
    for (var i = 0; i < 4; i++) await w.Run();
    w.Mail.Tries.Should().Be(5);
    w.GivenUp(always).Should().Be(1);

    var (_, unclear) = await this.Buy(w);
    (w.Mail.Fails, w.Mail.Tries) = (new TimeoutException(), 0);
    await w.Run();
    w.Mail.Fails = null;
    await w.Run();
    w.Mail.Tries.Should().Be(1);
    (await this.MailOutcome(unclear)).Should().Be("uncertain");
    (await this.MailOutcome(always)).Should().Be("gave_up");
    w.GivenUp(unclear).Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task Switching_refunds_off_still_sends_the_mails_that_are_owed()
  {
    var w = await this.NewWorld();
    var (_, refunded) = await this.Buy(w);
    await Proven(w);
    w.Mail.Fails = new SmtpException(SmtpStatusCode.MailboxBusy);
    (await w.Run()).Should().Be(1);
    w.Mail.Fails = null;
    var (wallet, waiting) = await this.Buy(w);

    (w.Settings.AutoCancel, w.Settings.Email) = (false, false);
    (await w.Run()).Should().Be(0);
    w.Mail.Sent.Should().BeEmpty();

    w.Settings.Email = true;
    (await w.Run()).Should().Be(0);
    (await w.Run()).Should().Be(0);
    w.Mail.Sent.Should().ContainSingle();
    (await this.MailOutcome(refunded)).Should().Be("sent");
    (await this.Books(wallet, waiting)).Should().Be(Untouched);
  }

  [LocalPostgresFact]
  public async Task Switching_mails_off_stops_a_run_that_is_sending()
  {
    var w = await this.NewWorld();
    var bookings = new List<Guid>();
    for (var i = 0; i < 3; i++) bookings.Add((await this.Buy(w)).Booking);
    await Proven(w);
    w.Mail.OnSent = () => w.Settings.Email = false;
    (await w.Run()).Should().Be(3);
    w.Mail.Sent.Should().ContainSingle();
    (await w.Run()).Should().Be(0);
    w.Mail.Sent.Should().ContainSingle();

    (w.Mail.OnSent, w.Settings.Email) = (null, true);
    await w.Run();
    w.Mail.Sent.Should().HaveCount(3);
    foreach (var b in bookings) (await this.MailOutcome(b)).Should().Be("sent");
  }

  // refunded but never told: somebody has to see it, also while everything is switched off
  [LocalPostgresFact]
  public async Task A_mail_that_got_too_old_is_given_up_with_one_line()
  {
    var w = await this.NewWorld();
    var (_, refused) = await this.Buy(w);
    var (_, died) = await this.Buy(w);
    await Proven(w);
    w.Mail.Fails = new SmtpException(SmtpStatusCode.MailboxBusy);
    (await w.Run()).Should().Be(2);
    (await w.Do<INotRunningEmailRepository, bool>(r => r.Claim(died, w.Clock.Now.UtcDateTime))).SuccessOrDefault().Should().BeTrue();
    (w.Settings.AutoCancel, w.Settings.Email) = (false, false);
    var refunded = w.Clock.Now;

    w.Clock.Now = refunded.AddHours(71);
    await w.Run();
    (w.GivenUp(refused), w.GivenUp(died)).Should().Be((0, 0));
    (await this.MailOutcome(refused)).Should().BeNull();

    w.Clock.Now = refunded.AddHours(73);
    await w.Run();
    await w.Run();
    (w.GivenUp(refused), w.GivenUp(died)).Should().Be((1, 1));
    (await this.MailOutcome(refused)).Should().Be("gave_up");
    (await this.MailOutcome(died)).Should().Be("gave_up");
    w.Mail.Sent.Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task Only_one_sender_gets_a_mail()
  {
    var w = await this.NewWorld();
    var (_, booking) = await this.Buy(w);
    await Proven(w);
    (await w.Do<INotRunningBookingService, NotRunningRefund>(s => s.Refund(booking))).IsSuccess().Should().BeTrue();
    var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
      w.Do<INotRunningEmailRepository, bool>(r => r.Claim(booking, DateTime.UtcNow))));
    claims.Count(c => c.SuccessOrDefault()).Should().Be(1);
  }

  // our own schedule still says it runs there: a time put into our timetable after those days were opened
  [LocalPostgresFact]
  public async Task A_time_KTMB_does_not_list_on_other_days_is_shown_but_never_refunded()
  {
    await this.NotCalledCancelled(1);
    // so many missing that the reading proves nothing about any train: it does not prove that this one runs either
    await this.NotCalledCancelled(6);
  }

  private async Task NotCalledCancelled(int missingThere)
  {
    var w = await this.NewWorld();
    w.GoneElsewhere = _ => MissingTrainTests.Trains[3..(3 + missingThere)];
    w.GoneElsewhere(Day).Should().Contain(Gone);
    var (wallet, booking) = await this.Buy(w);
    await Proven(w);
    (await w.Run()).Should().Be(0);
    (await w.Do<INotRunningBookingService, NotRunningRefund>(s => s.Refund(booking))).IsFailure().Should().BeTrue();
    (await this.Books(wallet, booking)).Should().Be(Untouched);
    (await w.Do<INotRunningBookingService, NotRunningPage>(s => s.List(50, 0))).SuccessOrDefault()!.Items.Single().State.Should().Be(NotRunningState.NotRegular);
  }

  // both the list for staff and the stored reason
  [LocalPostgresFact]
  public async Task A_bad_list_for_that_weekday_does_not_make_the_train_look_weekly()
  {
    foreach (var times in new TimeOnly[][] { [], [MissingTrainTests.Trains[0]] })
    {
      var w = await this.NewWorld();
      var (wallet, booking) = await this.Buy(w);
      await Proven(w);
      (await w.Do<ITrainReadingService, Unit>(s => s.Record(
        [new TrainReading { Date = Day.AddDays(7), Direction = TrainDirection.JToW, Times = times }]))).IsSuccess().Should().BeTrue();
      var row = (await w.Do<INotRunningBookingService, NotRunningPage>(s => s.List(50, 0))).SuccessOrDefault()!.Items.Single();
      (row.State, row.Weekly).Should().Be((NotRunningState.Due, false));
      (await w.Run()).Should().Be(1);
      (await this.Books(wallet, booking)).Should().Be(Back);
    }
  }

  [LocalPostgresFact]
  public async Task A_list_that_stops_showing_the_train_stops_counting_at_once()
  {
    var w = await this.NewWorld();
    var old = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-3);
    await using (var db = pg.Context())
    {
      db.TrainLists.Add(new TrainListData { Date = old, Direction = 0, Times = [Gone], ReadAt = DateTime.UtcNow });
      await db.SaveChangesAsync();
    }
    var (wallet, booking) = await this.Buy(w);
    await Proven(w);
    (await w.Do<ITrainReadingService, Unit>(s => s.Record(Others[..2].Select(d =>
      new TrainReading { Date = d, Direction = TrainDirection.JToW, Times = MissingTrainTests.Trains.Except([Gone]).ToArray() }).ToArray()))).IsSuccess().Should().BeTrue();
    await using (var db = pg.Context()) (await db.TrainLists.Select(l => l.Date).ToArrayAsync()).Should().BeEquivalentTo([Day, .. Others]);
    (await w.Run()).Should().Be(0);
    (await this.Books(wallet, booking)).Should().Be(Untouched);
  }

  // the customer hears the same words either way
  [LocalPostgresFact]
  public async Task A_train_that_never_runs_on_that_weekday_is_refunded_and_told_like_any_other_and_staff_see_why()
  {
    async Task<(World W, Guid Wallet, Guid Booking)> Bought(bool weekly)
    {
      var w = await this.NewWorld();
      w.GoneElsewhere = d => weekly && d.DayOfWeek == Day.DayOfWeek ? [Gone] : [];
      await this.Staff("staff@example.test");
      var (wallet, booking) = await this.Buy(w);
      await Proven(w);
      var listed = (await w.Do<INotRunningBookingService, NotRunningPage>(s => s.List(50, 0))).SuccessOrDefault()!.ToRes(true).Items.Single();
      (listed.State, listed.Weekly).Should().Be(("Due", weekly));
      (await w.Run()).Should().Be(1);
      return (w, wallet, booking);
    }

    var once = await Bought(false);
    (await this.Books(once.Wallet, once.Booking)).Should().Be(Back);
    var weekly = await Bought(true);
    (await this.Books(weekly.Wallet, weekly.Booking)).Should().Be(Back with { Item4 = "not_running_weekly" });

    weekly.W.Mail.Templates.Should().Equal("booking-not-running", "trains-cancelled-admin").And.Equal(once.W.Mail.Templates);
    weekly.W.Mail.Sent.Select(m => m.Subject).Should().Equal(
      "BunnyBooker - KTMB cancelled your train, booking refunded", "BunnyBooker - KTMB cancelled 1 train, 1 booking refunded")
      .And.Equal(once.W.Mail.Sent.Select(m => m.Subject));
    const string why = "KTMB does not run this time on this weekday";
    JsonDocument.Parse(weekly.W.Mail.Variables).RootElement.GetProperty("rows").GetString().Should().Contain($"{why} ({Day.DayOfWeek})");
    JsonDocument.Parse(once.W.Mail.Variables).RootElement.GetProperty("rows").GetString().Should().NotContain(why);
  }

  // ---- the mail to admins and owners

  private async Task Staff(string? email, bool granted = true, bool revoked = false, double? seenDaysAgo = null, bool wiped = false)
  {
    var (_, user) = await this.kit.NewWallet();
    await using var db = pg.Context();
    await db.Users.Where(u => u.Id == user).ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, email)
      .SetProperty(u => u.EmailNotifications, false).SetProperty(u => u.WipedAt, wiped ? DateTime.UtcNow : (DateTime?)null));
    if (granted)
      foreach (var role in StaffRoles.All)
        db.UserRoleGrants.Add(new UserRoleGrantData
        {
          Id = Guid.NewGuid(), UserId = user, Role = role, GrantedBy = "test", GrantedAt = DateTime.UtcNow,
          RevokedAt = revoked ? DateTime.UtcNow : null, RevokedBy = revoked ? "test" : null,
        });
    if (seenDaysAgo is { } d)
      db.RoleSightings.Add(new RoleSightingData { Id = Guid.NewGuid(), UserId = user, Role = StaffRoles.Admin, LastSeenAt = DateTime.UtcNow.AddDays(-d) });
    await db.SaveChangesAsync();
  }

  private static SmtpEmailMessage[] Reports(World w) => w.Mail.Sent.Where(m => m.To != "someone@example.test").ToArray();

  [LocalPostgresFact]
  public async Task Every_admin_and_owner_gets_one_mail_with_all_trains_and_no_names()
  {
    var w = await this.NewWorld();
    var other = MissingTrainTests.Trains[5];
    await using (var db = pg.Context())
      await db.Schedules.Where(x => x.Date == Day).ExecuteUpdateAsync(s => s.SetProperty(x => x.JToWExcluded, new[] { Gone, other }));
    await this.Staff("granted@example.test");
    await this.Staff("GRANTED@example.test");
    // the role was taken away, or only a sign-in once showed it: nothing says it still holds
    await this.Staff("revoked@example.test", revoked: true, seenDaysAgo: 0);
    await this.Staff("seen@example.test", granted: false, seenDaysAgo: 0);
    await this.Staff("wiped@example.test", wiped: true);
    await this.Staff(null);
    // valid on its own, but it would break the list
    await this.Staff("\"two,three\"@example.test");
    await this.Buy(w, boost: true);
    await this.Buy(w, emails: false);
    await this.Buy(w, other);
    foreach (var h in new[] { 0, 12, 24 }) await w.Read(h, Gone, other);

    (await w.Run()).Should().Be(3);
    var mail = Reports(w).Should().ContainSingle().Which;
    mail.To.ToLowerInvariant().Should().Be("granted@example.test");
    mail.Subject.Should().Be("BunnyBooker - KTMB cancelled 2 trains, 3 bookings refunded");
    w.Mail.Template.Should().Be("trains-cancelled-admin");
    var v = JsonDocument.Parse(w.Mail.Variables).RootElement;
    v.GetProperty("trains").GetString().Should().Be("2 trains");
    v.GetProperty("summary").GetString().Should().Be("3 bookings were cancelled. SGD 65.00 went back to the customers' wallets.");
    v.GetProperty("told").GetString().Should().StartWith("The customer was told by e-mail for 2 bookings, and not for 1 (");
    var rows = v.GetProperty("rows").GetString()!.Split("<tr>", StringSplitOptions.RemoveEmptyEntries);
    rows.Should().HaveCount(2);
    rows[0].Should().Contain($">{Gone:HH:mm}<").And.Contain(">2<").And.Contain(">SGD 45.00<");
    rows[1].Should().Contain($">{other:HH:mm}<").And.Contain(">1<").And.Contain(">SGD 20.00<");
    w.Mail.Variables.Should().NotContain("Test Passenger").And.NotContain("someone@example.test");

    await w.Run();
    Reports(w).Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task A_cancellation_that_takes_several_runs_is_reported_once_at_the_end()
  {
    var w = await this.NewWorld();
    await this.Staff("staff@example.test");
    for (var i = 0; i < 3; i++) await this.Buy(w);
    await Proven(w);
    w.Settings.MaxPerRun = 2;
    (await w.Run()).Should().Be(2);
    Reports(w).Should().BeEmpty();
    (await w.Run()).Should().Be(1);
    Reports(w).Should().ContainSingle().Which.Subject.Should().Be("BunnyBooker - KTMB cancelled 1 train, 3 bookings refunded");
    JsonDocument.Parse(w.Mail.Variables).RootElement.GetProperty("told").GetString().Should().Be("The customers were told by e-mail.");

    // one that comes later is told on its own
    await this.Buy(w);
    (await w.Run()).Should().Be(1);
    Reports(w).Select(m => m.Subject).Should().HaveCount(2).And.EndWith("BunnyBooker - KTMB cancelled 1 train, 1 booking refunded");
  }

  [LocalPostgresFact]
  public async Task A_refused_report_is_tried_again_and_one_that_may_have_arrived_never()
  {
    async Task<World> Refunded(Exception reportFails, bool two = false)
    {
      var w = await this.NewWorld();
      await this.Staff("staff@example.test");
      if (two) await this.Staff("gone@example.test");
      await this.Buy(w);
      await Proven(w);
      // the customer's mail goes out, the report does not
      w.Mail.OnSent = () => (w.Mail.Fails, w.Mail.OnSent) = (reportFails, null);
      (await w.Run()).Should().Be(1);
      Reports(w).Should().BeEmpty();
      w.Mail.Fails = null;
      await w.Run();
      await w.Run();
      return w;
    }

    Reports(await Refunded(new SmtpException(SmtpStatusCode.MailboxBusy))).Should().ContainSingle();
    Reports(await Refunded(new TimeoutException())).Should().BeEmpty();
    // one address was refused: another may have it, but the only one certainly has not
    var refused = new SmtpFailedRecipientException(SmtpStatusCode.MailboxUnavailable, "gone@example.test");
    Reports(await Refunded(refused, two: true)).Should().BeEmpty();
    Reports(await Refunded(refused)).Should().ContainSingle();
    Reports(await Refunded(new SmtpFailedRecipientsException("all refused", [refused, refused]), two: true)).Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task A_report_waits_for_the_mail_switch_and_for_somebody_to_tell()
  {
    var w = await this.NewWorld();
    async Task<bool> Nobody()
    {
      await using var scope = w.Services.CreateAsyncScope();
      return await scope.ServiceProvider.GetRequiredService<NotRunningReportSender>().NobodyToTell();
    }

    // admins sign in, but nobody has a grant
    await this.Staff("seen@example.test", granted: false, seenDaysAgo: 0);
    await this.Buy(w);
    await Proven(w);
    (await Nobody()).Should().BeFalse("nothing is owed yet");
    (await w.Run()).Should().Be(1);
    Reports(w).Should().BeEmpty();
    w.ReportLines.All.Should().ContainSingle().Which.Should().Contain("so nobody was told");
    (await Nobody()).Should().BeTrue();
    w.Settings.Email = false;
    (await Nobody()).Should().BeFalse("the mail is switched off");
    w.Settings.Email = true;
    // not taken as sent: every run tries again, and says so again
    await w.Run();
    w.ReportLines.All.Should().HaveCount(2);

    await this.Staff("staff@example.test");
    (await Nobody()).Should().BeFalse();
    (w.Settings.AutoCancel, w.Settings.Email) = (false, false);
    await w.Run();
    Reports(w).Should().BeEmpty();
    w.Settings.Email = true;
    await w.Run();
    Reports(w).Should().ContainSingle();
    (await Nobody()).Should().BeFalse("it was sent");
  }

  [LocalPostgresFact]
  public async Task Refunds_that_keep_failing_do_not_hold_the_report_of_earlier_ones_back()
  {
    var w = await this.NewWorld();
    await this.Staff("staff@example.test");
    await this.Buy(w);
    await Proven(w);
    // the report of the first refund is refused, so it is still owed
    w.Mail.OnSent = () => (w.Mail.Fails, w.Mail.OnSent) = (new SmtpException(SmtpStatusCode.MailboxBusy), null);
    (await w.Run()).Should().Be(1);
    w.Mail.Fails = null;
    var broken = new List<Guid>();
    for (var i = 0; i < 3; i++) broken.Add((await this.Buy(w)).Wallet);
    await using (var db = pg.Context())
      await db.Wallets.Where(x => broken.Contains(x.Id)).ExecuteUpdateAsync(s => s.SetProperty(x => x.BookingReserve, 0m));
    w.Settings.MaxPerRun = 2;
    Reports(w).Should().BeEmpty();
    (await w.Run()).Should().Be(0);
    Reports(w).Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task Bookings_that_keep_failing_do_not_hold_back_those_after_them()
  {
    var w = await this.NewWorld();
    await this.Staff("staff@example.test");
    var walletOf = new Dictionary<Guid, Guid>();
    for (var i = 0; i < 6; i++)
    {
      var (wallet, booking) = await this.Buy(w);
      walletOf[booking] = wallet;
    }
    await Proven(w);
    var due = (await w.Do<INotRunningBookingService, Guid[]>(s => s.Due())).SuccessOrDefault()!;
    due.Should().HaveCount(6);
    var broken = due[..3].Select(id => walletOf[id]).ToArray();
    await using (var db = pg.Context())
      await db.Wallets.Where(x => broken.Contains(x.Id)).ExecuteUpdateAsync(s => s.SetProperty(x => x.BookingReserve, 0m));
    w.Settings.MaxPerRun = 2;

    (await w.Run()).Should().Be(2, "never more than the limit");
    foreach (var id in due[3..5]) (await this.Books(walletOf[id], id)).Item3.Should().Be(BookStatus.Refunded);
    Reports(w).Should().BeEmpty("one is still to come");
    (await w.Run()).Should().Be(1);
    (await this.Books(walletOf[due[5]], due[5])).Item3.Should().Be(BookStatus.Refunded);
    Reports(w).Should().ContainSingle().Which.Subject.Should().Contain("3 bookings refunded");
    (await w.Run()).Should().Be(0);
    foreach (var id in due[..3]) (await this.Books(walletOf[id], id)).Item3.Should().Be(BookStatus.Pending);
  }

  [LocalPostgresFact]
  public async Task Senders_at_once_give_one_report()
  {
    var w = await this.NewWorld();
    await this.Staff("staff@example.test");
    for (var i = 0; i < 3; i++) await this.Buy(w);
    await Proven(w);
    (await w.Run()).Should().Be(3);
    for (var round = 1; round <= 5; round++)
    {
      Reports(w).Should().HaveCount(round);
      await using (var db = pg.Context()) await db.NotRunningEmails.ExecuteUpdateAsync(s => s.SetProperty(x => x.ReportedAt, (DateTime?)null));
      await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
      {
        await using var scope = w.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<NotRunningReportSender>().Send();
      })));
    }
    Reports(w).Should().HaveCount(6);
  }

  internal sealed class Queue : IBookingCdcRepository
  {
    public List<string> Actions { get; } = [];
    public Task<Result<Unit>> Add(string action)
    {
      lock (this.Actions) this.Actions.Add(action);
      return Task.FromResult<Result<Unit>>(new Unit());
    }
  }

  internal sealed class Lines : ILogger<NotRunningEmailSender>, ILogger<NotRunningReportSender>
  {
    public List<string> All { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      this.All.Add(formatter(state, exception));
  }

  internal sealed class Mail : ISmtpClientFactory, ISmtpClient, IEmailRenderer
  {
    public Exception? Fails { get; set; }
    public int Tries { get; set; }
    public Action? OnSent { get; set; }
    public string Template => this.Templates.LastOrDefault() ?? "";
    public List<string> Templates { get; } = [];
    public string Variables { get; private set; } = "";
    public List<SmtpEmailMessage> Sent { get; } = [];
    public string Mailbox => "transactional";
    public ISmtpClient Get(string mailbox) => this;

    public Task<Result<string>> RenderEmail(string id, object variables)
    {
      this.Templates.Add(id);
      this.Variables = JsonSerializer.Serialize(variables);
      return Task.FromResult<Result<string>>("<p>ok</p>");
    }

    public Task<Result<Unit>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
    {
      this.Tries++;
      // the real client throws; a returned failure must count just the same
      if (this.Fails != null && this.Tries % 2 == 0) throw this.Fails;
      if (this.Fails != null) return Task.FromResult<Result<Unit>>(this.Fails);
      lock (this.Sent) this.Sent.Add(email);
      this.OnSent?.Invoke();
      return Task.FromResult<Result<Unit>>(new Unit());
    }
  }
}
