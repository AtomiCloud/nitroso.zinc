using System.Net.Mail;
using System.Text.Json;
using App.Modules.Admin.Data;
using App.Modules.Bookings;
using App.Modules.Bookings.Data;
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
  private readonly LegLiveKit kit = new(pg);

  private sealed class World
  {
    public required ServiceProvider Services { get; init; }
    public required AutoReconcileKit.Monitor<AppOption> App { get; init; }
    public required FixedClock Clock { get; init; }
    public required Mail Mail { get; init; }
    public required Queue Queue { get; init; }
    public required Lines Lines { get; init; }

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

    // KTMB's list without `gone`, read `hours` after the start of the test
    public async Task Read(double hours, params TimeOnly[] gone)
    {
      var now = this.Clock.Now;
      this.Clock.Now = Start.AddHours(hours);
      (await this.Do<ITrainReadingService, Unit>(s => s.Record([
        new TrainReading { Date = Day, Direction = TrainDirection.JToW, Times = MissingTrainTests.Trains.Except(gone).ToArray() },
      ]))).IsSuccess().Should().BeTrue();
      this.Clock.Now = this.Clock.Now > now ? this.Clock.Now : now;
    }
  }

  private static readonly DateTimeOffset Start = new(DateTime.UtcNow.Date, TimeSpan.Zero);

  private async Task<World> NewWorld(IAdminAuditActor? actor = null, bool brokenAudit = false)
  {
    await using (var db = pg.Context())
    {
      await db.MissingTrains.ExecuteDeleteAsync();
      await db.NotRunningEmails.ExecuteDeleteAsync();
      await db.Schedules.ExecuteDeleteAsync();
      await db.Bookings.ExecuteUpdateAsync(s => s.SetProperty(b => b.Status, (byte)BookStatus.Cancelled));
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
    var lines = new Lines();
    s.AddLogging();
    s.AddSingleton<ILogger<NotRunningEmailSender>>(lines);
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
    s.AddScoped<IBookingService>(p =>
    {
      var db = p.GetRequiredService<MainDbContext>();
      return new BookingService(p.GetRequiredService<IBookingRepository>(), null!, this.kit.Wallets(db), this.kit.Txs(db),
        p.GetRequiredService<ITransactionManager>(), LegLiveKit.Generator, null!, null!, queue, null!,
        new PrioritySettingsRepository(db, NullLogger<PrioritySettingsRepository>.Instance),
        new PriorityAccessRepository(db, NullLogger<PriorityAccessRepository>.Instance),
        null!, NullLogger<BookingService>.Instance, audit: p.GetRequiredService<IAdminAuditLog>());
    });
    return new World { Services = s.BuildServiceProvider(), App = app, Clock = clock, Mail = mail, Queue = queue, Lines = lines };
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
    (mail.To, mail.Subject).Should().Be(("someone@example.test", "BunnyBooker - Train not running, booking refunded"));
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
    await using (var db = pg.Context()) await db.Schedules.ExecuteUpdateAsync(s => s.SetProperty(x => x.JToWExcluded, Array.Empty<TimeOnly>()));
    await Refused();
    await using (var db = pg.Context()) await db.Schedules.ExecuteUpdateAsync(s => s.SetProperty(x => x.JToWExcluded, new[] { Gone }));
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

  internal sealed class Queue : IBookingCdcRepository
  {
    public List<string> Actions { get; } = [];
    public Task<Result<Unit>> Add(string action)
    {
      lock (this.Actions) this.Actions.Add(action);
      return Task.FromResult<Result<Unit>>(new Unit());
    }
  }

  internal sealed class Lines : ILogger<NotRunningEmailSender>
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
    public string Template { get; private set; } = "";
    public string Variables { get; private set; } = "";
    public List<SmtpEmailMessage> Sent { get; } = [];
    public string Mailbox => "transactional";
    public ISmtpClient Get(string mailbox) => this;

    public Task<Result<string>> RenderEmail(string id, object variables)
    {
      (this.Template, this.Variables) = (id, JsonSerializer.Serialize(variables));
      return Task.FromResult<Result<string>>("<p>ok</p>");
    }

    public Task<Result<Unit>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
    {
      this.Tries++;
      // the real client throws; a returned failure must count just the same
      if (this.Fails != null && this.Tries % 2 == 0) throw this.Fails;
      if (this.Fails != null) return Task.FromResult<Result<Unit>>(this.Fails);
      this.Sent.Add(email);
      this.OnSent?.Invoke();
      return Task.FromResult<Result<Unit>>(new Unit());
    }
  }
}
