using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using App.Modules.Admin.Data;
using App.Modules.Withdrawals;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Audit;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Admin;
using UnitTest.Payments;
using UnitTest.Wallets;
namespace UnitTest.Withdrawals;

// Durable retry of the withdrawal money emails: the pure rules (schedule, SMTP failure classification, "still owed"),
// then the real repository + worker on Postgres.
public class WithdrawalEmailRetryRuleTests
{
  private static readonly DateTime T0 = new(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc);

  [Fact]
  public void The_schedule_is_1_5_30_minutes_2_6_hours_then_every_12_hours_with_a_last_try_on_the_three_day_deadline()
  {
    var now = T0;
    var delays = new List<TimeSpan>();
    var attempts = 1;
    DateTime? next;
    while ((next = WithdrawalEmailRetryPolicy.NextAttempt(WithdrawalEmailKind.Completed, attempts, T0, now)) != null)
    {
      delays.Add(next.Value - now);
      now = next.Value;
      attempts++;
    }
    delays.Should().Equal(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2),
      TimeSpan.FromHours(6), TimeSpan.FromHours(12), TimeSpan.FromHours(12), TimeSpan.FromHours(12), TimeSpan.FromHours(12),
      TimeSpan.FromHours(12), TimeSpan.FromHours(3) + TimeSpan.FromMinutes(24));
    now.Should().Be(T0.AddDays(3), "the last try lands exactly on the deadline, and then it gives up");
    attempts.Should().Be(12);
  }

  [Fact]
  public void The_emails_of_the_admin_migration_tools_are_never_retried()
  {
    foreach (var kind in new[] { WithdrawalEmailKind.Remade, WithdrawalEmailKind.CancelledUpgrade })
    {
      WithdrawalEmailRetryPolicy.Retries(kind).Should().BeFalse();
      WithdrawalEmailRetryPolicy.NextAttempt(kind, 1, T0, T0).Should().BeNull();
    }
    foreach (var kind in new[] { WithdrawalEmailKind.Completed, WithdrawalEmailKind.PayNowDetailsRequired,
      WithdrawalEmailKind.CardRefundReturned, WithdrawalEmailKind.CardRefundRejected })
      WithdrawalEmailRetryPolicy.Retries(kind).Should().BeTrue();
  }

  [Fact]
  public void A_refusal_or_a_failure_before_any_connection_is_definite_and_anything_that_may_have_been_sent_is_uncertain()
  {
    var definite = new Exception[]
    {
      new SmtpException(SmtpStatusCode.MailboxUnavailable),
      new SmtpFailedRecipientException(SmtpStatusCode.MailboxBusy, "x@example.invalid"),
      new SmtpException(SmtpStatusCode.ServiceNotAvailable),
      new SmtpException("no connection", new SocketException((int)SocketError.ConnectionRefused)),
      new SmtpException("no dns", new SocketException((int)SocketError.HostNotFound)),
      new FormatException("bad address"),
      new InvalidOperationException("the client said no"),
    };
    foreach (var e in definite) SmtpSendFailure.Classify(e).Should().Be(EmailAttemptResult.DefinitelyFailed, e.GetType().Name);
    var uncertain = new Exception[]
    {
      new TimeoutException("after DATA"),
      new TaskCanceledException(),
      new OperationCanceledException(),
      new IOException("connection reset"),
      new SmtpException("Failure sending mail", new IOException("unexpected end of stream")),
      new SmtpException(SmtpStatusCode.GeneralFailure, "Failure sending mail"),
      new SmtpException("reset", new SocketException((int)SocketError.ConnectionReset)),
    };
    foreach (var e in uncertain) SmtpSendFailure.Classify(e).Should().Be(EmailAttemptResult.Uncertain, e.GetType().Name);
  }

  private static Withdrawal W(WithdrawStatus status, string? note = null, string? reason = null, WithdrawalMethod method = WithdrawalMethod.PayNow,
    params WithdrawalLeg[] legs) => new()
  {
    Principal = new()
    {
      Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow, Status = new() { Status = status }, ManualReason = reason, Legs = legs, Payout = null,
      Record = new() { Amount = 10, Method = method, PayNowNumber = "" },
      Complete = note == null ? null : new() { CompletedAt = DateTime.UtcNow, CompleterId = null, Note = note, Receipt = null },
    },
    User = new() { Id = "u", Record = new() { Username = "u" } },
    Wallet = new() { Id = Guid.NewGuid(), UserId = "u", Record = new() { Usable = 0, BookingReserve = 0, WithdrawReserve = 0 } },
    Completer = null,
  };

  [Fact]
  public void A_retry_only_sends_an_email_that_still_describes_the_withdrawal()
  {
    static string? Why(WithdrawalEmailKind kind, Withdrawal w, Guid? leg = null) =>
      WithdrawalEmailOwed.NotOwedReason(new WithdrawalEmailKey(w.Principal.Id, kind, leg), w);
    Why(WithdrawalEmailKind.Completed, W(WithdrawStatus.Completed)).Should().BeNull();
    Why(WithdrawalEmailKind.Completed, W(WithdrawStatus.Cancel)).Should().Be("status_Cancel");
    Why(WithdrawalEmailKind.Completed, W(WithdrawStatus.Processing)).Should().Be("status_Processing");
    // a payout that failed after it settled is for a person, never for the retry job
    var settledThenFailed = new WithdrawalLeg { Id = Guid.NewGuid(), WithdrawalId = Guid.NewGuid(), LegNo = 1, Rail = WithdrawalLegRail.PayNow,
      Status = WithdrawalLegStatus.Completed, Gross = 5, Fee = 0, Net = 5, PostSettlementFailure = true };
    Why(WithdrawalEmailKind.Completed, W(WithdrawStatus.Completed, legs: settledThenFailed)).Should().Be("post_settlement_failure");
    Why(WithdrawalEmailKind.PayNowDetailsRequired, W(WithdrawStatus.RequireManualIntervention, reason: "paynow_details_required")).Should().BeNull();
    Why(WithdrawalEmailKind.PayNowDetailsRequired, W(WithdrawStatus.RequireManualIntervention, reason: "leg_failed")).Should().NotBeNull();
    Why(WithdrawalEmailKind.CardRefundRejected, W(WithdrawStatus.Rejected, method: WithdrawalMethod.CardRefund)).Should().BeNull();
    Why(WithdrawalEmailKind.CardRefundRejected, W(WithdrawStatus.Completed, method: WithdrawalMethod.CardRefund)).Should().Be("status_Completed");
    var leg = new WithdrawalLeg { Id = Guid.NewGuid(), WithdrawalId = Guid.NewGuid(), LegNo = 1, Rail = WithdrawalLegRail.Card,
      Status = WithdrawalLegStatus.ReturnedToWallet, Gross = 5, Fee = 0, Net = 5 };
    Why(WithdrawalEmailKind.CardRefundReturned, W(WithdrawStatus.Completed, legs: leg), leg.Id).Should().BeNull();
    Why(WithdrawalEmailKind.CardRefundReturned, W(WithdrawStatus.Completed, legs: leg with { Status = WithdrawalLegStatus.Processing }), leg.Id)
      .Should().Be("leg_Processing");
    Why(WithdrawalEmailKind.CardRefundReturned, W(WithdrawStatus.Completed), leg.Id).Should().Be("leg_missing");
  }
}

// Real Postgres: the repository, the service and the worker together. Only the mail server and the re-delivery path are fakes.
public class WithdrawalEmailRetryLiveTests(WalletPiecesLivePostgres pg) : IClassFixture<WalletPiecesLivePostgres>
{
  private sealed class Clock : TimeProvider
  {
    public DateTimeOffset Now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => this.Now;
  }

  private sealed class Mail : ISmtpClientFactory, ISmtpClient, IEmailRenderer
  {
    // what each next send does: null = succeeds, an exception = fails with it. Empty = succeeds.
    public Queue<Exception?> Script { get; } = new();
    public Exception? Always;
    public Exception? RenderFails;
    public bool ReturnInsteadOfThrow;
    public Func<Task>? Before;
    public List<SmtpEmailMessage> Sent { get; } = [];
    public string Mailbox => "transactional";
    public ISmtpClient Get(string mailbox) => this;
    public string LastVariables = "";
    public Task<Result<string>> RenderEmail(string id, object variables)
    {
      this.LastVariables = global::System.Text.Json.JsonSerializer.Serialize(variables);
      return Task.FromResult<Result<string>>(this.RenderFails != null ? this.RenderFails : "<p>ok</p>");
    }

    public async Task<Result<Unit>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
    {
      if (this.Before != null) await this.Before();
      Exception? fail;
      lock (this.Sent) fail = this.Script.TryDequeue(out var next) ? next : this.Always;
      if (fail != null)
      {
        if (this.ReturnInsteadOfThrow) return fail;
        throw fail;
      }
      lock (this.Sent) this.Sent.Add(email);
      return new Unit();
    }
  }

  private sealed class Logs : ILoggerProvider, ILogger
  {
    public List<(LogLevel Level, string Text)> Lines { get; } = [];
    public ILogger CreateLogger(string categoryName) => this;
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
      lock (this.Lines) this.Lines.Add((logLevel, formatter(state, exception)));
    }
    public ILogger<T> For<T>() => new Typed<T>(this);
    private sealed class Typed<T>(Logs inner) : ILogger<T>
    {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(LogLevel logLevel) => true;
      public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        inner.Log(logLevel, eventId, state, exception, formatter);
    }
  }

  // re-delivery path of the tests: the same re-read + re-send the real ones do, for the kinds the tests use
  private sealed class Redelivery(IWithdrawalEmailService emails, IWithdrawalPayoutDeliveryRepository repo, MainDbContext db,
    Func<(string? Arn, DateTime? SettledAt)>? arn = null) : IWithdrawalRedelivery
  {
    public int Calls;
    public async Task<Result<Unit>> Pieces(Guid withdrawalId, WithdrawalEmailKey only) => await this.Legacy(withdrawalId, only);
    public Task<Result<Unit>> Legacy(Guid withdrawalId) => this.Legacy(withdrawalId, new WithdrawalEmailKey(withdrawalId, WithdrawalEmailKind.Completed));
    public Task<Result<Unit>> CardRefusal(Guid withdrawalId) => Task.FromResult<Result<Unit>>(new Unit());

    private async Task<Result<Unit>> Legacy(Guid id, WithdrawalEmailKey key)
    {
      Interlocked.Increment(ref this.Calls);
      var w = (await repo.Get(id))!;
      Result<EmailSendOutcome> sent;
      if (key.Kind == WithdrawalEmailKind.CardRefundReturned)
      {
        var leg = await db.WithdrawalLegs.AsNoTracking().SingleAsync(x => x.Id == key.LegId);
        var domain = new WithdrawalLeg { Id = leg.Id, WithdrawalId = id, LegNo = 1, Rail = WithdrawalLegRail.Card,
          Status = WithdrawalLegStatus.ReturnedToWallet, Gross = leg.Gross, Fee = leg.Fee, Net = leg.Net };
        w = w with { Principal = w.Principal with { Legs = [domain] } };
        sent = await emails.SendCardRefundReturned(w, domain);
      }
      else sent = await emails.SendWithdrawalCompleted(w, [new WithdrawalEmailLeg { Rail = WithdrawalEmailLegRail.Card, CardBrand = "visa",
        CardLast4 = "4242", Gross = 10, Fee = 0, Net = 10, Status = WithdrawalEmailLegStatus.Completed,
        CardArn = arn?.Invoke().Arn, SettledAt = arn?.Invoke().SettledAt }]);
      return sent.IsFailure() ? sent.FailureOrDefault()! : new Unit();
    }
  }

  private sealed class Rig : IAsyncDisposable
  {
    public readonly WalletPiecesLivePostgres Pg;
    public readonly Clock Clock = new();
    public readonly Mail Mail = new();
    public readonly Logs Logs = new();
    public readonly MainDbContext Db;
    public readonly string User = "u" + Guid.NewGuid().ToString("N")[..12];
    public readonly Guid Wallet = Guid.NewGuid();
    public readonly bool OptIn;
    public readonly BackgroundJobTests.FakeLock Lock = new();
    // the ARN of the (single) settled card refund, as the backfill worker would write it, and when it settled
    public string? Arn = "74999999999999999999999";
    public DateTime? SettledAt;

    public Rig(WalletPiecesLivePostgres pg, bool optIn = true)
    {
      this.Pg = pg;
      this.OptIn = optIn;
      this.Db = pg.Context();
      // the fixture's database is shared by the tests of this class (run one after the other): start from no delivery rows,
      // so a worker tick of this test never picks up another test's leftovers
      this.Db.Database.ExecuteSqlRaw("DELETE FROM \"WithdrawalEmailDeliveries\"");
      this.Db.Users.Add(new() { Id = this.User, Username = this.User, Email = $"{this.User}@example.invalid", EmailNotifications = optIn });
      this.Db.Wallets.Add(new() { Id = this.Wallet, UserId = this.User });
      this.Db.SaveChanges();
    }

    public WithdrawalEmailClaimRepository Repo(MainDbContext? db = null)
    {
      db ??= this.Db;
      return new(db, AdminAuditKit.Log(db, new TestAuditActor { Id = "system", Kind = AdminAuditActorKinds.System }),
        this.Logs.For<WithdrawalEmailClaimRepository>(), this.Clock);
    }

    public WithdrawalEmailService Service(MainDbContext? db = null) =>
      new(this.Mail, this.Mail, new Monitor<DomainOptions>(new()), this.Repo(db), this.Logs.For<WithdrawalEmailService>(), this.Clock);

    public async Task<Guid> Seed(WithdrawStatus status, string? reason = null, string? note = null,
      WithdrawalMethod method = WithdrawalMethod.PayNow, bool legacyCardMarker = false)
    {
      var id = Guid.NewGuid();
      this.Db.Withdrawals.Add(new WithdrawalData { Id = id, CreatedAt = DateTime.UtcNow, Status = (byte)status, Amount = 10, WalletId = this.Wallet,
        Method = (byte)method, ManualReason = reason, Note = note, CompletedAt = note == null && status != WithdrawStatus.Completed ? null : DateTime.UtcNow,
        CardRefundEmailDueAt = legacyCardMarker ? DateTime.UtcNow : null });
      await this.Db.SaveChangesAsync();
      return id;
    }

    public async Task<Guid> SeedReturnedLeg(Guid withdrawalId)
    {
      var id = Guid.NewGuid();
      this.Db.WithdrawalLegs.Add(new WithdrawalLegData { Id = id, WithdrawalId = withdrawalId, LegNo = this.Db.WithdrawalLegs.Count(x => x.WithdrawalId == withdrawalId) + 1, Rail = (byte)WithdrawalLegRail.Card,
        Status = (byte)WithdrawalLegStatus.ReturnedToWallet, Gross = 5, Net = 5, ReturnedAt = DateTime.UtcNow });
      await this.Db.SaveChangesAsync();
      return id;
    }

    public async Task<Withdrawal> Load(Guid id)
    {
      await using var db = this.Pg.Context();
      return (await new WithdrawalPayoutDeliveryRepository(db).Get(id))!;
    }

    public async Task<WithdrawalEmailDeliveryData?> Row(Guid id, WithdrawalEmailKind kind, Guid? leg = null)
    {
      await using var db = this.Pg.Context();
      return await db.WithdrawalEmailDeliveries.AsNoTracking()
        .SingleOrDefaultAsync(x => x.WithdrawalId == id && x.Kind == kind.ToString() && x.LegId == (leg ?? Guid.Empty));
    }

    public async Task<WithdrawalData> Withdrawal(Guid id)
    {
      await using var db = this.Pg.Context();
      return await db.Withdrawals.AsNoTracking().SingleAsync(x => x.Id == id);
    }

    public async Task<List<AdminAuditEventData>> Audit(Guid id)
    {
      await using var db = this.Pg.Context();
      return await AdminAuditKit.Rows(db, q => q.Where(x => x.WithdrawalId == id && x.Type.StartsWith("withdrawal.email_")));
    }

    // the worker, wired like production: every tick in a fresh scope with its own DbContext
    public WithdrawalEmailRetryWorker Worker(bool realLock = false)
    {
      var services = new ServiceCollection().AddLogging()
        .AddScoped(_ => this.Pg.Context())
        .AddScoped(sp => this.Repo(sp.GetRequiredService<MainDbContext>()))
        .AddScoped<IWithdrawalEmailDeliveryStore>(sp => sp.GetRequiredService<WithdrawalEmailClaimRepository>())
        .AddScoped<IWithdrawalEmailClaimRepository>(sp => sp.GetRequiredService<WithdrawalEmailClaimRepository>())
        .AddScoped<IWithdrawalEmailService>(sp => this.Service(sp.GetRequiredService<MainDbContext>()))
        .AddScoped<IWithdrawalRepository>(sp => new WithdrawalRepository(sp.GetRequiredService<MainDbContext>(), NullLogger<WithdrawalRepository>.Instance))
        .AddScoped<IWithdrawalRedelivery>(sp => new Redelivery(sp.GetRequiredService<IWithdrawalEmailService>(),
          new WithdrawalPayoutDeliveryRepository(sp.GetRequiredService<MainDbContext>()), sp.GetRequiredService<MainDbContext>(),
          () => (this.Arn, this.SettledAt)))
        .AddScoped<IWithdrawalEmailRetrier>(sp => new WithdrawalEmailRetrier(sp.GetRequiredService<IWithdrawalRepository>(),
          sp.GetRequiredService<IWithdrawalEmailDeliveryStore>(), sp.GetRequiredService<IWithdrawalEmailClaimRepository>(),
          sp.GetRequiredService<IWithdrawalEmailService>(), sp.GetRequiredService<IWithdrawalRedelivery>(), this.Logs.For<WithdrawalEmailRetrier>(), this.Clock));
      services.AddScoped<WithdrawalEmailClaimRepository>(sp => this.Repo(sp.GetRequiredService<MainDbContext>()));
      if (realLock)
        services.AddScoped<App.Modules.Common.IBackgroundJobLock>(sp =>
          new App.Modules.Common.PostgresBackgroundJobLock(sp.GetRequiredService<MainDbContext>(), NullLogger<App.Modules.Common.PostgresBackgroundJobLock>.Instance));
      else
        services.AddSingleton<App.Modules.Common.IBackgroundJobLock>(this.Lock);
      var provider = services.BuildServiceProvider();
      return new WithdrawalEmailRetryWorker(provider.GetRequiredService<IServiceScopeFactory>(), BackgroundJobTests.NoDelay(),
        new Monitor<AppOption>(new AppOption()), this.Logs.For<WithdrawalEmailRetryWorker>(), this.Clock);
    }

    // run one tick of the worker at `Clock.Now` (past the shared minimum gap of the in-memory lock)
    public async Task Tick(WithdrawalEmailRetryWorker? worker = null)
    {
      this.Lock.DbNow = this.Lock.DbNow.AddMinutes(10);
      (await (worker ?? this.Worker()).TickOnce(CancellationToken.None)).Should().BeTrue();
    }

    public async ValueTask DisposeAsync() => await this.Db.DisposeAsync();
  }

  private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
  {
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
  }

  private static readonly WithdrawalEmailLeg CardLeg = new()
  {
    Rail = WithdrawalEmailLegRail.Card, CardBrand = "visa", CardLast4 = "4242", Gross = 10, Fee = 0, Net = 10,
    Status = WithdrawalEmailLegStatus.Completed, CardArn = "74999999999999999999999",
  };

  private static SmtpException Refused() => new(SmtpStatusCode.MailboxUnavailable);

  // ------------------------------------------------------------------ definite failure -> retry, exactly once

  [LocalPostgresFact]
  public async Task A_definite_smtp_failure_frees_the_claim_and_the_retry_job_sends_exactly_one_email()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.Mail.Script.Enqueue(Refused());
    var first = await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg]);
    first.IsFailure().Should().BeTrue();
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().BeNull("a definite failure must not burn the claim");
    var row = (await rig.Row(id, WithdrawalEmailKind.Completed))!;
    (row.State, row.Attempts, row.LastError).Should().Be(("Retry", 1, nameof(SmtpException)));
    row.NextAttemptAt.Should().BeCloseTo(rig.Clock.Now.UtcDateTime.AddMinutes(1), TimeSpan.FromSeconds(1));
    rig.Mail.Sent.Should().BeEmpty();

    await rig.Tick();                       // not due yet
    rig.Mail.Sent.Should().BeEmpty();
    rig.Clock.Now = rig.Clock.Now.AddMinutes(2);
    await rig.Tick();
    rig.Mail.Sent.Should().ContainSingle();
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().NotBeNull();
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Sent");
    // nothing more, however often the job runs or the email is asked for again
    rig.Clock.Now = rig.Clock.Now.AddDays(1);
    await rig.Tick();
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedAlreadySent);
    rig.Mail.Sent.Should().ContainSingle();
    (await rig.Audit(id)).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task A_client_that_returns_a_failure_instead_of_throwing_is_handled_the_same_way()
  {
    await using var rig = new Rig(pg);
    rig.Mail.ReturnInsteadOfThrow = true;
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.Mail.Script.Enqueue(Refused());
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).IsFailure().Should().BeTrue();
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().BeNull();
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Retry");
  }

  [LocalPostgresFact]
  public async Task A_render_failure_before_the_claim_is_retried_too()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.Mail.RenderFails = new IOException("template broken");
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).IsFailure().Should().BeTrue();
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().BeNull();
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Retry");
    rig.Mail.RenderFails = null;
    rig.Clock.Now = rig.Clock.Now.AddMinutes(2);
    await rig.Tick();
    rig.Mail.Sent.Should().ContainSingle();
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Sent");
  }

  [LocalPostgresFact]
  public async Task When_smtp_never_recovers_it_retries_on_schedule_then_audits_and_logs_once_and_sends_nothing_twice()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    var start = rig.Clock.Now;
    rig.Mail.Always = Refused();
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).IsFailure().Should().BeTrue();
    var times = new List<TimeSpan>();
    for (var i = 0; i < 40; i++)
    {
      var row = (await rig.Row(id, WithdrawalEmailKind.Completed))!;
      if (row.State != "Retry") break;
      rig.Clock.Now = new DateTimeOffset(row.NextAttemptAt!.Value, TimeSpan.Zero);
      times.Add(rig.Clock.Now - start);
      await rig.Tick();
    }
    var last = (await rig.Row(id, WithdrawalEmailKind.Completed))!;
    (last.State, last.Attempts).Should().Be(("GaveUp", 12));
    times.Last().Should().BeCloseTo(TimeSpan.FromDays(3), TimeSpan.FromSeconds(2));
    times.Take(5).Select(t => Math.Round(t.TotalMinutes)).Should().Equal(1, 6, 36, 156, 516);
    rig.Mail.Sent.Should().BeEmpty();
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().BeNull("after giving up the claim is free: an admin retry or the next delivery trigger can still send it");
    var audit = await rig.Audit(id);
    var gaveUp = audit.Should().ContainSingle().Which;
    (gaveUp.Type, gaveUp.Outcome, gaveUp.ActorKind).Should().Be((AdminAuditTypes.WithdrawalEmailGaveUp, "gave_up", AdminAuditActorKinds.System));
    gaveUp.Details.Should().Contain("Completed").And.Contain("12").And.NotContain("@").And.NotContain("example");
    rig.Logs.Lines.Should().Contain(l => l.Level == LogLevel.Error && l.Text.Contains("GAVE UP") && l.Text.Contains(id.ToString()));
    rig.Logs.Lines.Should().NotContain(l => l.Text.Contains("example.invalid"), "no address in a log line");
    // later runs do nothing
    rig.Clock.Now = rig.Clock.Now.AddDays(5);
    await rig.Tick();
    (await rig.Audit(id)).Should().ContainSingle();
    rig.Mail.Sent.Should().BeEmpty();
  }

  // ------------------------------------------------------------------ uncertain -> never resent, flagged

  [LocalPostgresFact]
  public async Task An_uncertain_outcome_keeps_the_claim_flags_it_for_a_human_and_is_never_resent()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.Mail.Script.Enqueue(new TimeoutException("after DATA"));
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).IsFailure().Should().BeTrue();
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().NotBeNull("the message may have been delivered: the claim stays");
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Uncertain");
    var audit = (await rig.Audit(id)).Should().ContainSingle().Which;
    (audit.Type, audit.Outcome).Should().Be((AdminAuditTypes.WithdrawalEmailUncertain, "uncertain"));
    rig.Logs.Lines.Should().Contain(l => l.Level == LogLevel.Error && l.Text.Contains("UNKNOWN") && l.Text.Contains(id.ToString()));
    rig.Clock.Now = rig.Clock.Now.AddDays(1);
    await rig.Tick();
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedAlreadySent);
    rig.Mail.Sent.Should().BeEmpty("nothing is ever resent automatically after an uncertain send");
    (await rig.Audit(id)).Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task A_crash_between_the_claim_and_the_send_is_flagged_after_a_while_and_never_resent()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    // the pod claims, then dies: no send, no outcome
    (await rig.Repo().Claim(id, WithdrawalEmailKind.Completed)).Should().NotBeNull();
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Sending");

    rig.Clock.Now = rig.Clock.Now.AddMinutes(5);
    await rig.Tick();
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Sending", "a send may simply still be running");
    (await rig.Audit(id)).Should().BeEmpty();

    rig.Clock.Now = rig.Clock.Now.AddMinutes(20);
    await rig.Tick();
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Uncertain");
    (await rig.Audit(id)).Should().ContainSingle().Which.Type.Should().Be(AdminAuditTypes.WithdrawalEmailUncertain);
    rig.Logs.Lines.Should().Contain(l => l.Level == LogLevel.Error && l.Text.Contains("never settled"));
    rig.Clock.Now = rig.Clock.Now.AddDays(1);
    await rig.Tick();
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedAlreadySent);
    rig.Mail.Sent.Should().BeEmpty();
    (await rig.Audit(id)).Should().ContainSingle("flagged once, not on every run");
  }

  // ------------------------------------------------------------------ concurrency

  [LocalPostgresFact]
  public async Task Many_pods_asking_for_the_same_email_send_one()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    var w = await rig.Load(id);
    var gate = new TaskCompletionSource();
    rig.Mail.Before = () => gate.Task;
    var sends = Enumerable.Range(0, 6).Select(async _ =>
    {
      await using var db = pg.Context();
      return await rig.Service(db).SendWithdrawalCompleted(w, [CardLeg]);
    }).ToArray();
    await Task.Delay(500);
    gate.SetResult();
    var done = await Task.WhenAll(sends);
    done.Count(r => r.SuccessOrDefault() == EmailSendOutcome.Sent).Should().Be(1);
    done.Count(r => r.SuccessOrDefault() == EmailSendOutcome.SkippedAlreadySent).Should().Be(5);
    rig.Mail.Sent.Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task Two_job_runs_at_once_send_a_due_retry_once()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.Mail.Script.Enqueue(Refused());
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).IsFailure().Should().BeTrue();
    rig.Clock.Now = rig.Clock.Now.AddMinutes(2);
    var a = rig.Worker(realLock: true);
    var b = rig.Worker(realLock: true);
    await Task.WhenAll(a.TickOnce(CancellationToken.None), b.TickOnce(CancellationToken.None));
    rig.Mail.Sent.Should().ContainSingle();
    // even with the job lock bypassed (two runs inside the claim window) the claim lets one through
    var c = rig.Worker(); var d = rig.Worker();
    var id2 = await rig.Seed(WithdrawStatus.Completed);
    rig.Mail.Script.Enqueue(Refused());
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id2), [CardLeg])).IsFailure().Should().BeTrue();
    rig.Clock.Now = rig.Clock.Now.AddMinutes(2);
    rig.Lock.DbNow = rig.Lock.DbNow.AddMinutes(10);
    var other = new BackgroundJobTests.FakeLock { DbNow = rig.Lock.DbNow.AddHours(1) };
    await Task.WhenAll(c.TickOnce(CancellationToken.None), d.TickOnce(CancellationToken.None));
    rig.Mail.Sent.Should().HaveCount(2);
    (await rig.Row(id2, WithdrawalEmailKind.Completed))!.State.Should().Be("Sent");
  }

  // ------------------------------------------------------------------ the per-leg returned email

  [LocalPostgresFact]
  public async Task The_per_leg_returned_email_has_the_same_guarantees_and_follows_the_opt_out()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    var leg = await rig.SeedReturnedLeg(id);
    async Task<WithdrawalLeg> Leg() => (await rig.Load(id)).Principal.Legs.FirstOrDefault(l => l.Id == leg)
      ?? new WithdrawalLeg { Id = leg, WithdrawalId = id, LegNo = 1, Rail = WithdrawalLegRail.Card, Status = WithdrawalLegStatus.ReturnedToWallet, Gross = 5, Fee = 0, Net = 5 };
    var principal = (await rig.Load(id));
    var domainLeg = await Leg();
    principal = principal with { Principal = principal.Principal with { Flow = WithdrawalFlow.Pieces, Legs = [domainLeg] } };
    async Task<DateTime?> Claim() { await using var db = pg.Context(); return (await db.WithdrawalLegs.AsNoTracking().SingleAsync(x => x.Id == leg)).ReturnEmailClaimedAt; }

    rig.Mail.Script.Enqueue(Refused());
    (await rig.Service().SendCardRefundReturned(principal, domainLeg)).IsFailure().Should().BeTrue();
    (await Claim()).Should().BeNull("a definite failure frees the leg's claim");
    (await rig.Row(id, WithdrawalEmailKind.CardRefundReturned, leg))!.State.Should().Be("Retry");
    rig.Clock.Now = rig.Clock.Now.AddMinutes(2);
    await rig.Tick();
    rig.Mail.Sent.Should().ContainSingle();
    (await Claim()).Should().NotBeNull();
    (await rig.Row(id, WithdrawalEmailKind.CardRefundReturned, leg))!.State.Should().Be("Sent");
    (await rig.Service().SendCardRefundReturned(principal, domainLeg)).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedAlreadySent);
    rig.Mail.Sent.Should().ContainSingle();

    // an uncertain per-leg send keeps ITS claim and is flagged for that leg
    var leg2 = await rig.SeedReturnedLeg(id);
    var domain2 = domainLeg with { Id = leg2 };
    var withTwo = principal with { Principal = principal.Principal with { Legs = [domainLeg, domain2] } };
    rig.Mail.Script.Enqueue(new IOException("connection reset"));
    (await rig.Service().SendCardRefundReturned(withTwo, domain2)).IsFailure().Should().BeTrue();
    (await rig.Row(id, WithdrawalEmailKind.CardRefundReturned, leg2))!.State.Should().Be("Uncertain");
    await using (var db = pg.Context())
      (await db.WithdrawalLegs.AsNoTracking().SingleAsync(x => x.Id == leg2)).ReturnEmailClaimedAt.Should().NotBeNull();
    (await rig.Audit(id)).Should().ContainSingle().Which.LegId.Should().Be(leg2);

    // an opted-out customer: no email, no claim, no row; the return itself is untouched
    await using var quiet = new Rig(pg, optIn: false);
    var qid = await quiet.Seed(WithdrawStatus.Completed);
    var qleg = await quiet.SeedReturnedLeg(qid);
    var qdomain = domainLeg with { Id = qleg, WithdrawalId = qid };
    var qw = await quiet.Load(qid);
    qw = qw with { Principal = qw.Principal with { Flow = WithdrawalFlow.Pieces, Legs = [qdomain] } };
    (await quiet.Service().SendCardRefundReturned(qw, qdomain)).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedOptOut);
    quiet.Mail.Sent.Should().BeEmpty();
    await using var qdb = pg.Context();
    var stored = await qdb.WithdrawalLegs.AsNoTracking().SingleAsync(x => x.Id == qleg);
    (stored.ReturnEmailClaimedAt, (WithdrawalLegStatus)stored.Status).Should().Be(((DateTime?)null, WithdrawalLegStatus.ReturnedToWallet));
    (await quiet.Row(qid, WithdrawalEmailKind.CardRefundReturned, qleg)).Should().BeNull();
  }

  // ------------------------------------------------------------------ the legacy PayNow payout email (#87 path)

  [LocalPostgresFact]
  public async Task The_legacy_PayNow_payout_email_frees_its_claim_on_a_definite_failure_and_keeps_it_when_uncertain()
  {
    await using var rig = new Rig(pg);
    foreach (var (failure, expected, claimKept) in new[]
    {
      ((Exception)Refused(), "Retry", false), (new TimeoutException("after DATA"), "Uncertain", true),
    })
    {
      var id = await rig.Seed(WithdrawStatus.Completed);
      await rig.Db.Withdrawals.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ConfirmationNumber, "tr-" + id)
        .SetProperty(x => x.GatewayStatus, "PAID"));
      var repo = rig.Repo();
      var legacy = new WithdrawalCompletedEmail(rig.Mail, rig.Mail, new Monitor<DomainOptions>(new()), repo, rig.Logs.For<WithdrawalCompletedEmail>());
      var claimedAt = await new WithdrawalPayoutDeliveryRepository(rig.Db).ClaimEmail(id, "tr-" + id);
      claimedAt.Should().NotBeNull();
      var message = new SmtpEmailMessage { To = "a.invalid", Subject = "s", Body = "b", IsHtml = true };
      rig.Mail.Script.Enqueue(failure);
      (await legacy.SendPrepared(message, new WithdrawalEmailKey(id, WithdrawalEmailKind.Completed), claimedAt!.Value)).IsFailure().Should().BeTrue();
      ((await rig.Withdrawal(id)).PayoutEmailClaimedAt != null).Should().Be(claimKept);
      (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be(expected);
      (await new WithdrawalPayoutDeliveryRepository(rig.Db).ClaimEmail(id, "tr-" + id) != null).Should().Be(!claimKept, "only a freed claim can be taken again");
    }
    rig.Mail.Sent.Should().BeEmpty();
  }

  // ------------------------------------------------------------------ CodeRabbit: ownership is part of the write

  private sealed class Interleave(Action fire) : ILoggerFactory
  {
    private bool armed = true;
    private Action fire { get; } = fire;
    public void AddProvider(ILoggerProvider provider) { }
    public ILogger CreateLogger(string categoryName) => new Hook(this);
    public void Dispose() { }
    private sealed class Hook(Interleave owner) : ILogger
    {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(LogLevel logLevel) => true;
      public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
      {
        // right after Settle READ the delivery row, and before it writes
        if (owner.armed && formatter(state, exception) is var text && text.Contains("Executed DbCommand") && text.Contains("SELECT")
            && text.Contains("FROM \"WithdrawalEmailDeliveries\""))
        {
          owner.armed = false;
          owner.fire();
        }
      }
    }
  }

  [LocalPostgresFact]
  public async Task A_pre_claim_failure_never_overwrites_a_claim_that_won_between_its_read_and_its_write()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.Mail.Script.Enqueue(Refused());
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).IsFailure().Should().BeTrue();
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Retry");

    DateTime? winner = null;
    var hook = new Interleave(() =>
    {
      // another pod claims the email exactly now
      using var other = pg.Context();
      winner = rig.Repo(other).Claim(id, WithdrawalEmailKind.Completed).GetAwaiter().GetResult();
    });
    await using var db = pg.Context(hook);
    var settled = await rig.Repo(db).Settle(new WithdrawalEmailKey(id, WithdrawalEmailKind.Completed), null, EmailAttemptResult.DefinitelyFailed, "IOException");
    winner.Should().NotBeNull("the interleaved claim ran");
    settled.Should().BeNull("the stale pre-claim failure must not write");
    var row = (await rig.Row(id, WithdrawalEmailKind.Completed))!;
    (row.State, row.Attempts).Should().Be(("Sending", 1));
    row.ClaimedAt.Should().BeCloseTo(winner!.Value, TimeSpan.FromMilliseconds(1));
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().NotBeNull();
    (await rig.Audit(id)).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task A_definite_failure_never_releases_a_claim_the_sweeper_flagged_between_its_read_and_its_write()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    var key = new WithdrawalEmailKey(id, WithdrawalEmailKind.Completed);
    var claim = await rig.Repo().Claim(id, WithdrawalEmailKind.Completed);
    var hook = new Interleave(() =>
    {
      // the sweeper decides this send was interrupted, exactly now
      using var other = pg.Context();
      rig.Repo(other).FlagStale(rig.Clock.Now.UtcDateTime.AddHours(1), 10).GetAwaiter().GetResult();
    });
    await using var db = pg.Context(hook);
    (await rig.Repo(db).Settle(key, claim, EmailAttemptResult.DefinitelyFailed, "SmtpException")).Should().BeNull();
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Uncertain");
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().NotBeNull("the claim stays: a human decides");
    (await rig.Audit(id)).Should().ContainSingle().Which.Type.Should().Be(AdminAuditTypes.WithdrawalEmailUncertain);
  }

  [LocalPostgresFact]
  public async Task Flagging_a_retry_row_only_acts_on_the_row_exactly_as_it_was_read_and_audits_only_when_it_wrote()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    var key = new WithdrawalEmailKey(id, WithdrawalEmailKind.Completed);
    rig.Mail.Script.Enqueue(Refused());
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).IsFailure().Should().BeTrue();
    var stale = (await rig.Repo().Get(key))!;
    // another attempt claims, fails definitely and re-schedules: a NEW Retry row
    rig.Clock.Now = rig.Clock.Now.AddSeconds(5);
    var claim = await rig.Repo().Claim(id, WithdrawalEmailKind.Completed);
    await rig.Repo().Settle(key, claim, EmailAttemptResult.DefinitelyFailed, "SmtpException");
    (await rig.Repo().Flag(stale, WithdrawalEmailDeliveryState.GaveUp, "expired")).Should().BeFalse();
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Retry", "the stale flag left the newer retry alone");
    (await rig.Audit(id)).Should().BeEmpty("nothing was written, nothing is audited");
    var fresh = (await rig.Repo().Get(key))!;
    (await rig.Repo().Flag(fresh, WithdrawalEmailDeliveryState.GaveUp, "expired")).Should().BeTrue();
    (await rig.Audit(id)).Should().ContainSingle().Which.Type.Should().Be(AdminAuditTypes.WithdrawalEmailGaveUp);
  }

  [LocalPostgresFact]
  public async Task Closing_a_retry_row_only_acts_on_the_row_exactly_as_it_was_read()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    var key = new WithdrawalEmailKey(id, WithdrawalEmailKind.Completed);
    rig.Mail.Script.Enqueue(Refused());
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).IsFailure().Should().BeTrue();
    var snapshot = (await rig.Row(id, WithdrawalEmailKind.Completed))!.UpdatedAt;
    // another attempt claims, fails definitely and re-schedules: the row is a NEW Retry row
    rig.Clock.Now = rig.Clock.Now.AddSeconds(5);
    var claim = await rig.Repo().Claim(id, WithdrawalEmailKind.Completed);
    await rig.Repo().Settle(key, claim, EmailAttemptResult.DefinitelyFailed, "SmtpException");
    var moved = (await rig.Row(id, WithdrawalEmailKind.Completed))!;
    (moved.State, moved.Attempts).Should().Be(("Retry", 2));
    (await rig.Repo().Close(key, WithdrawalEmailDeliveryState.Sent, "claimed_elsewhere", snapshot)).Should().BeFalse();
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Retry", "the stale close left the newer retry alone");
    (await rig.Repo().Close(key, WithdrawalEmailDeliveryState.Dropped, "x", moved.UpdatedAt)).Should().BeTrue();
  }

  // ------------------------------------------------------------------ owner !A343: the ARN of each card refund

  private static WithdrawalEmailLeg WithArn(string? arn, DateTime? settledAt) => CardLeg with { CardArn = arn, SettledAt = settledAt };
  private const string Arn = "74123456789012345678901";

  [LocalPostgresFact]
  public async Task An_arn_known_at_settle_means_no_hold_and_the_email_lists_it()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [WithArn(Arn, rig.Clock.Now.UtcDateTime)])).SuccessOrDefault().Should().Be(EmailSendOutcome.Sent);
    rig.Mail.Sent.Should().ContainSingle();
    rig.Mail.LastVariables.Should().Contain(Arn);
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Sent");
  }

  [LocalPostgresFact]
  public async Task A_settled_refund_without_an_arn_holds_the_email_until_the_arn_arrives_at_3_hours()
  {
    await using var rig = new Rig(pg) { Arn = null };
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.SettledAt = rig.Clock.Now.UtcDateTime;
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [WithArn(null, rig.SettledAt)])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedHeldForArn);
    var row = (await rig.Row(id, WithdrawalEmailKind.Completed))!;
    row.State.Should().Be("Held");
    row.HoldUntil.Should().BeCloseTo(rig.SettledAt!.Value.AddHours(24), TimeSpan.FromSeconds(1));
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().BeNull("a held email claims nothing");
    rig.Mail.Sent.Should().BeEmpty();
    foreach (var minutes in new[] { 6, 60, 120 })
    {
      rig.Clock.Now = new DateTimeOffset(rig.SettledAt.Value.AddMinutes(minutes), TimeSpan.Zero);
      await rig.Tick();
      rig.Mail.Sent.Should().BeEmpty($"still no ARN at {minutes} min");
      (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Held");
    }
    rig.Arn = Arn;                                                  // the hourly backfill fills it in
    rig.Clock.Now = new DateTimeOffset(rig.SettledAt.Value.AddHours(3), TimeSpan.Zero);
    await rig.Tick();
    rig.Mail.Sent.Should().ContainSingle();
    rig.Mail.LastVariables.Should().Contain(Arn);
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Sent");
    rig.Clock.Now = rig.Clock.Now.AddDays(2);
    await rig.Tick();
    rig.Mail.Sent.Should().ContainSingle("exactly once");
  }

  [LocalPostgresFact]
  public async Task An_arn_that_never_arrives_is_waited_for_24_hours_after_the_last_settle_then_the_email_goes_without_it()
  {
    await using var rig = new Rig(pg) { Arn = null };
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.SettledAt = rig.Clock.Now.UtcDateTime;
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [WithArn(null, rig.SettledAt)])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedHeldForArn);
    for (var hour = 1; hour <= 23; hour++)
    {
      rig.Clock.Now = new DateTimeOffset(rig.SettledAt.Value.AddHours(hour), TimeSpan.Zero);
      await rig.Tick();
    }
    rig.Mail.Sent.Should().BeEmpty("held for the whole 24 hours");
    rig.Clock.Now = new DateTimeOffset(rig.SettledAt.Value.AddHours(24).AddSeconds(30), TimeSpan.Zero);
    await rig.Tick();
    rig.Mail.Sent.Should().ContainSingle();
    rig.Mail.LastVariables.Should().NotContain("74123").And.Contain("\"arn\":null");
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Sent");
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().NotBeNull();
  }

  [LocalPostgresFact]
  public async Task An_opted_out_customer_is_never_held_or_sent_even_if_they_opt_out_during_the_hold()
  {
    await using var quiet = new Rig(pg, optIn: false);
    var qid = await quiet.Seed(WithdrawStatus.Completed);
    (await quiet.Service().SendWithdrawalCompleted(await quiet.Load(qid), [WithArn(null, quiet.Clock.Now.UtcDateTime)])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedOptOut);
    (await quiet.Row(qid, WithdrawalEmailKind.Completed)).Should().BeNull("no hold row for an opted-out customer");

    await using var rig = new Rig(pg) { Arn = null };
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.SettledAt = rig.Clock.Now.UtcDateTime;
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [WithArn(null, rig.SettledAt)])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedHeldForArn);
    await using (var db = pg.Context())
      await db.Users.Where(x => x.Id == rig.User).ExecuteUpdateAsync(s => s.SetProperty(x => x.EmailNotifications, false));
    rig.Clock.Now = new DateTimeOffset(rig.SettledAt.Value.AddHours(30), TimeSpan.Zero);
    await rig.Tick();
    rig.Mail.Sent.Should().BeEmpty();
    var row = (await rig.Row(id, WithdrawalEmailKind.Completed))!;
    (row.State, row.LastError).Should().Be(("Dropped", "opted_out"));
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task A_held_row_expires_after_its_hold_plus_the_window_even_if_the_job_was_off_for_weeks()
  {
    await using var rig = new Rig(pg) { Arn = null };
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.SettledAt = rig.Clock.Now.UtcDateTime;
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [WithArn(null, rig.SettledAt)])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedHeldForArn);
    var until = (await rig.Row(id, WithdrawalEmailKind.Completed))!.HoldUntil!.Value;
    // the job was off (or we rolled back) for 60 days
    rig.Clock.Now = new DateTimeOffset(until.AddDays(60), TimeSpan.Zero);
    await rig.Tick();
    rig.Mail.Sent.Should().BeEmpty("a 60 day old held email is never sent");
    var row = (await rig.Row(id, WithdrawalEmailKind.Completed))!;
    (row.State, row.LastError).Should().Be(("GaveUp", "expired"));
    (await rig.Audit(id)).Should().ContainSingle().Which.Type.Should().Be(AdminAuditTypes.WithdrawalEmailGaveUp);
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task A_very_old_held_row_is_given_up_even_when_the_first_read_of_the_withdrawal_fails()
  {
    await using var rig = new Rig(pg) { Arn = null };
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.SettledAt = rig.Clock.Now.UtcDateTime;
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [WithArn(null, rig.SettledAt)])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedHeldForArn);
    var until = (await rig.Row(id, WithdrawalEmailKind.Completed))!.HoldUntil!.Value;
    rig.Clock.Now = new DateTimeOffset(until.AddDays(60), TimeSpan.Zero);
    // the job was off for 60 days and the first read of the withdrawal fails (a null repository throws, like a DB blip)
    var due = (await rig.Repo().Due(rig.Clock.Now.UtcDateTime, 9)).Single(x => x.Key.WithdrawalId == id);
    var word = await new WithdrawalEmailRetrier(null!, rig.Repo(), rig.Repo(), rig.Service(), null!, NullLogger<WithdrawalEmailRetrier>.Instance, rig.Clock).Retry(due);
    word.Should().Be("gave_up", "an old held email fails closed: it is never retried into a fresh window");
    rig.Clock.Now = rig.Clock.Now.AddMinutes(2);
    await rig.Tick();
    rig.Mail.Sent.Should().BeEmpty();
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("GaveUp");
  }

  [LocalPostgresFact]
  public async Task A_very_old_held_row_whose_claim_an_old_pod_took_is_flagged_uncertain_not_called_expired()
  {
    await using var rig = new Rig(pg) { Arn = null };
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.SettledAt = rig.Clock.Now.UtcDateTime;
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [WithArn(null, rig.SettledAt)])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedHeldForArn);
    var until = (await rig.Row(id, WithdrawalEmailKind.Completed))!.HoldUntil!.Value;
    // during a rollback an old pod sent it (the claim is taken); much later the job runs again
    await using (var db = pg.Context())
      await db.Withdrawals.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.PayoutEmailClaimedAt, DateTime.UtcNow));
    rig.Clock.Now = new DateTimeOffset(until.AddDays(60), TimeSpan.Zero);
    await rig.Tick();
    rig.Mail.Sent.Should().BeEmpty();
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Uncertain", "\"expired\" would read as never delivered");
  }

  [LocalPostgresFact]
  public async Task A_held_row_a_failed_read_turned_into_a_retry_still_expires_on_its_hold()
  {
    await using var rig = new Rig(pg) { Arn = null };
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.SettledAt = rig.Clock.Now.UtcDateTime;
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [WithArn(null, rig.SettledAt)])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedHeldForArn);
    var until = (await rig.Row(id, WithdrawalEmailKind.Completed))!.HoldUntil!.Value;
    // a row an older build already turned into a fresh Retry (FirstFailedAt = now) after its read failed
    rig.Clock.Now = new DateTimeOffset(until.AddDays(60), TimeSpan.Zero);
    await rig.Repo().Settle(new WithdrawalEmailKey(id, WithdrawalEmailKind.Completed), null, EmailAttemptResult.DefinitelyFailed, "IOException");
    rig.Clock.Now = rig.Clock.Now.AddMinutes(2);
    await rig.Tick();
    rig.Mail.Sent.Should().BeEmpty("the hold ended 60 days ago");
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("GaveUp");
  }

  [LocalPostgresFact]
  public async Task A_two_hour_outage_at_the_end_of_the_hold_still_sends_the_held_email()
  {
    await using var rig = new Rig(pg) { Arn = null };
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.SettledAt = rig.Clock.Now.UtcDateTime;
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [WithArn(null, rig.SettledAt)])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedHeldForArn);
    var until = (await rig.Row(id, WithdrawalEmailKind.Completed))!.HoldUntil!.Value;
    rig.Clock.Now = new DateTimeOffset(until.AddHours(2), TimeSpan.Zero);
    await rig.Tick();
    rig.Mail.Sent.Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task A_completed_email_somebody_already_sent_is_not_held_and_never_becomes_a_false_alert()
  {
    await using var rig = new Rig(pg) { Arn = null };
    var id = await rig.Seed(WithdrawStatus.Completed);
    // an old pod sent it: the claim is set, there is no delivery row
    await using (var db = pg.Context())
      await db.Withdrawals.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.PayoutEmailClaimedAt, DateTime.UtcNow));
    rig.SettledAt = rig.Clock.Now.UtcDateTime;
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [WithArn(null, rig.SettledAt)])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedAlreadySent);
    (await rig.Row(id, WithdrawalEmailKind.Completed)).Should().BeNull("nothing is held");
    rig.Clock.Now = rig.Clock.Now.AddHours(30);
    await rig.Tick();
    (await rig.Audit(id)).Should().BeEmpty("no \"needs a human\" alert for an email that was already sent");
    rig.Mail.Sent.Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task With_the_retry_job_switched_off_nothing_is_held_the_email_goes_out_at_once()
  {
    await using var rig = new Rig(pg) { Arn = null };
    var id = await rig.Seed(WithdrawStatus.Completed);
    var off = new Monitor<AppOption>(new AppOption { EmailRetry = new EmailRetryOption { Enabled = false } });
    var service = new WithdrawalEmailService(rig.Mail, rig.Mail, new Monitor<DomainOptions>(new()), rig.Repo(), NullLogger<WithdrawalEmailService>.Instance, rig.Clock, off);
    (await service.SendWithdrawalCompleted(await rig.Load(id), [WithArn(null, rig.Clock.Now.UtcDateTime)])).SuccessOrDefault().Should().Be(EmailSendOutcome.Sent);
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Sent", "no Held row: nobody would release it");
  }

  [Fact]
  public void The_hold_starts_at_the_LAST_settle_and_a_hand_paid_leg_is_never_waited_for()
  {
    var now = DateTime.UtcNow;
    var early = CardLeg with { CardArn = null, SettledAt = now.AddHours(-10) };
    var late = CardLeg with { CardArn = null, SettledAt = now.AddHours(-2) };
    WithdrawalEmailArnHold.HoldUntil([early, late], now.AddDays(-1), now).Should().Be(late.SettledAt!.Value.AddHours(24), "24 h after the last settle");
    WithdrawalEmailArnHold.HoldUntil([late, early], now.AddDays(-1), now).Should().Be(late.SettledAt!.Value.AddHours(24));
    // a refund whose settle time is unknown starts at the completion
    WithdrawalEmailArnHold.HoldUntil([CardLeg with { CardArn = null, SettledAt = null }], now.AddHours(-1), now).Should().Be(now.AddHours(23));
    // paid by hand (a new-style leg with a hand receipt): no refund, no ARN, no wait
    var byHand = CardLeg with { CardArn = null, SettledAt = now.AddHours(-1), PaidByHand = true };
    WithdrawalEmailArnHold.HoldUntil([byHand], now.AddHours(-1), now).Should().BeNull();
    // mixed: the hand-paid leg's recent time must not extend the wait of a settled refund
    WithdrawalEmailArnHold.HoldUntil([early, byHand], now.AddDays(-1), now).Should().Be(early.SettledAt!.Value.AddHours(24));
  }

  [LocalPostgresFact]
  public async Task A_hold_never_touches_a_row_that_is_sending_sent_or_uncertain()
  {
    await using var rig = new Rig(pg);
    var until = rig.Clock.Now.UtcDateTime.AddHours(24);
    // Sent
    var sent = await rig.Seed(WithdrawStatus.Completed);
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(sent), [CardLeg])).SuccessOrDefault().Should().Be(EmailSendOutcome.Sent);
    await rig.Repo().Hold(new WithdrawalEmailKey(sent, WithdrawalEmailKind.Completed), until);
    (await rig.Row(sent, WithdrawalEmailKind.Completed))!.State.Should().Be("Sent");
    // Sending (claimed, send running)
    var sending = await rig.Seed(WithdrawStatus.Completed);
    await rig.Repo().Claim(sending, WithdrawalEmailKind.Completed);
    await rig.Repo().Hold(new WithdrawalEmailKey(sending, WithdrawalEmailKind.Completed), until);
    (await rig.Row(sending, WithdrawalEmailKind.Completed))!.State.Should().Be("Sending");
    // Uncertain
    var unsure = await rig.Seed(WithdrawStatus.Completed);
    var claim = await rig.Repo().Claim(unsure, WithdrawalEmailKind.Completed);
    await rig.Repo().Settle(new WithdrawalEmailKey(unsure, WithdrawalEmailKind.Completed), claim, EmailAttemptResult.Uncertain, "IOException");
    await rig.Repo().Hold(new WithdrawalEmailKey(unsure, WithdrawalEmailKind.Completed), until);
    (await rig.Row(unsure, WithdrawalEmailKind.Completed))!.State.Should().Be("Uncertain");
  }

  [LocalPostgresFact]
  public async Task A_hand_paid_remainder_needs_no_arn_and_an_old_completion_is_never_held()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    var manual = CardLeg with { ManualRemainder = true, CardBrand = null, CardLast4 = null };
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [manual])).SuccessOrDefault().Should().Be(EmailSendOutcome.Sent);
    // history: a refund that settled 3 days ago and never got an ARN: the old behaviour (send), no hold row
    var old = await rig.Seed(WithdrawStatus.Completed);
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(old), [WithArn(null, rig.Clock.Now.UtcDateTime.AddDays(-3))])).SuccessOrDefault().Should().Be(EmailSendOutcome.Sent);
    (await rig.Row(old, WithdrawalEmailKind.Completed))!.State.Should().Be("Sent");
  }

  // ------------------------------------------------------------------ the claim is only released when it is OURS

  [LocalPostgresFact]
  public async Task A_claim_that_is_no_longer_ours_is_never_released()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    var repo = rig.Repo();
    var ours = await repo.Claim(id, WithdrawalEmailKind.Completed);
    ours.Should().NotBeNull();
    // somebody else's claim replaces it (a human reset it and another path claimed)
    var theirs = ours!.Value.AddMinutes(7);
    await using (var db = pg.Context())
      await db.Withdrawals.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.PayoutEmailClaimedAt, theirs));
    await repo.Settle(new WithdrawalEmailKey(id, WithdrawalEmailKind.Completed), ours, EmailAttemptResult.DefinitelyFailed, "SmtpException");
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().BeCloseTo(theirs, TimeSpan.FromMilliseconds(1), "only OUR claim value is ever released");
  }

  // ------------------------------------------------------------------ a retry never describes a state the withdrawal left

  [LocalPostgresFact]
  public async Task A_retry_is_dropped_with_a_logged_reason_when_the_withdrawal_is_no_longer_in_the_right_status()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.Mail.Script.Enqueue(Refused());
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).IsFailure().Should().BeTrue();
    // reversed meanwhile
    await using (var db = pg.Context())
      await db.Withdrawals.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, (byte)WithdrawStatus.RequireManualIntervention));
    rig.Clock.Now = rig.Clock.Now.AddMinutes(2);
    await rig.Tick();
    rig.Mail.Sent.Should().BeEmpty();
    var row = (await rig.Row(id, WithdrawalEmailKind.Completed))!;
    (row.State, row.LastError).Should().Be(("Dropped", "status_RequireManualIntervention"));
    rig.Logs.Lines.Should().Contain(l => l.Level == LogLevel.Warning && l.Text.Contains("no longer owed") && l.Text.Contains("status_RequireManualIntervention"));
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task A_retry_whose_email_was_delivered_by_another_path_just_closes()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.Mail.Script.Enqueue(Refused());
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).IsFailure().Should().BeTrue();
    // an old pod / an admin retry sent it meanwhile (its claim is set)
    await using (var db = pg.Context())
      await db.Withdrawals.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.PayoutEmailClaimedAt, DateTime.UtcNow));
    rig.Clock.Now = rig.Clock.Now.AddMinutes(2);
    await rig.Tick();
    rig.Mail.Sent.Should().BeEmpty("never resent");
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Uncertain", "no proof anybody received it: flagged, not Sent");
    (await rig.Audit(id)).Should().ContainSingle().Which.Type.Should().Be(AdminAuditTypes.WithdrawalEmailUncertain);
    await rig.Tick();
    rig.Mail.Sent.Should().BeEmpty();
  }

  // ------------------------------------------------------------------ review of #146: F2 window, F3 opt-out, (c) actor

  [LocalPostgresFact]
  public async Task A_row_that_outlived_its_window_is_given_up_never_sent()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.Mail.Script.Enqueue(Refused());
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).IsFailure().Should().BeTrue();
    var first = (await rig.Row(id, WithdrawalEmailKind.Completed))!.FirstFailedAt!.Value;
    // the job was off for 60 days (a pause, a rollback to 1.107.x): the row is long past its 3-day window
    rig.Clock.Now = new DateTimeOffset(first.AddDays(60), TimeSpan.Zero);
    await rig.Tick();
    rig.Mail.Sent.Should().BeEmpty("a 60 day old retry is never sent");
    var row = (await rig.Row(id, WithdrawalEmailKind.Completed))!;
    (row.State, row.LastError).Should().Be(("GaveUp", "expired"));
    (await rig.Audit(id)).Should().ContainSingle().Which.Type.Should().Be(AdminAuditTypes.WithdrawalEmailGaveUp);
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task An_old_row_whose_claim_was_taken_by_an_old_pod_is_uncertain_not_expired()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.Mail.Script.Enqueue(Refused());
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).IsFailure().Should().BeTrue();
    var first = (await rig.Row(id, WithdrawalEmailKind.Completed))!.FirstFailedAt!.Value;
    // during a rollback an old pod claimed (and may have delivered) it; weeks later the job runs again
    await using (var db = pg.Context())
      await db.Withdrawals.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.PayoutEmailClaimedAt, DateTime.UtcNow));
    rig.Clock.Now = new DateTimeOffset(first.AddDays(60), TimeSpan.Zero);
    await rig.Tick();
    rig.Mail.Sent.Should().BeEmpty();
    var row = (await rig.Row(id, WithdrawalEmailKind.Completed))!;
    (row.State, row.LastError).Should().Be(("Uncertain", "claimed_elsewhere"), "it may have been delivered: not \"expired\"");
  }

  [LocalPostgresFact]
  public async Task A_try_on_the_deadline_itself_still_goes_out()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.Mail.Script.Enqueue(Refused());
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).IsFailure().Should().BeTrue();
    var first = (await rig.Row(id, WithdrawalEmailKind.Completed))!.FirstFailedAt!.Value;
    rig.Clock.Now = new DateTimeOffset(first + WithdrawalEmailRetryPolicy.Window + TimeSpan.FromMinutes(30), TimeSpan.Zero);
    await rig.Tick();
    rig.Mail.Sent.Should().ContainSingle("within the one hour grace after the deadline");
  }

  [LocalPostgresFact]
  public async Task An_opt_out_between_the_failure_and_the_retry_closes_the_row_quietly_no_gave_up_alert()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.Mail.Script.Enqueue(Refused());
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).IsFailure().Should().BeTrue();
    await using (var db = pg.Context())
      await db.Users.Where(x => x.Id == rig.User).ExecuteUpdateAsync(s => s.SetProperty(x => x.EmailNotifications, false));
    rig.Clock.Now = rig.Clock.Now.AddMinutes(2);
    await rig.Tick();
    rig.Clock.Now = rig.Clock.Now.AddDays(4);
    await rig.Tick();
    rig.Mail.Sent.Should().BeEmpty();
    var row = (await rig.Row(id, WithdrawalEmailKind.Completed))!;
    (row.State, row.LastError).Should().Be(("Dropped", "opted_out"));
    (await rig.Audit(id)).Should().BeEmpty("a customer who opted out is not an alert");
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task The_audit_rows_of_the_email_flags_are_always_the_systems_even_inside_an_admins_request()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    var key = new WithdrawalEmailKey(id, WithdrawalEmailKind.Completed);
    await using var db = pg.Context();
    // built exactly as the DI registration builds it
    var repo = WithdrawalEmailClaimRepository.ForSystem(db, AdminAuditKit.Encryption, NullLoggerFactory.Instance, rig.Clock);
    var claim = await repo.Claim(id, WithdrawalEmailKind.Completed);
    await repo.Settle(key, claim, EmailAttemptResult.Uncertain, "IOException");
    var audit = await rig.Audit(id);
    audit.Should().ContainSingle();
    (audit[0].ActorId, audit[0].ActorKind).Should().Be(("system", AdminAuditActorKinds.System));
  }

  [Fact]
  public void The_wiring_registers_the_worker_and_the_system_audit_repository()
  {
    var services = new ServiceCollection();
    App.Modules.DomainServices.AddDomainServices(services);
    services.Should().Contain(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
      && d.ImplementationType == typeof(WithdrawalEmailRetryWorker), "the retry job must run");
    services.Single(d => d.ServiceType == typeof(WithdrawalEmailClaimRepository)).ImplementationFactory
      .Should().NotBeNull("the repository is built with the system audit actor, not the request's");
  }

  private sealed class HangingClient : ISmtpClient
  {
    public string Mailbox => "transactional";
    public async Task<Result<Unit>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
    {
      await Task.Delay(Timeout.Infinite, CancellationToken.None);
      return new Unit();
    }
  }

  [LocalPostgresFact]
  public async Task A_send_that_never_returns_is_cut_off_by_the_deadline_and_flagged_uncertain_never_resent()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    var key = new WithdrawalEmailKey(id, WithdrawalEmailKind.Completed);
    var claim = await rig.Repo().Claim(id, WithdrawalEmailKind.Completed);
    var message = new SmtpEmailMessage { To = "a@example.invalid", Subject = "s", Body = "b" };
    var sent = await WithdrawalEmailSend.SendClaimed(rig.Repo(), key, claim!.Value, new HangingClient(), message, null, TimeSpan.FromMilliseconds(300))
      .WaitAsync(TimeSpan.FromSeconds(20));
    sent.IsFailure().Should().BeTrue();
    sent.FailureOrDefault().Should().BeOfType<TimeoutException>();
    (await rig.Row(id, WithdrawalEmailKind.Completed))!.State.Should().Be("Uncertain");
    (await rig.Audit(id)).Should().ContainSingle().Which.Type.Should().Be(AdminAuditTypes.WithdrawalEmailUncertain);
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().NotBeNull("the claim stays: nothing is resent");
  }

  // ------------------------------------------------------------------ review of #146: F5/F6 through the REAL re-delivery

  private sealed class NoStorage : IWithdrawalStorage
  {
    public Task<Result<string>> Save(Stream stream) => throw new NotSupportedException();
    public Task<Result<string>> SavePayoutReceipt(string transferId, Stream stream) => throw new NotSupportedException();
    public Task<Result<byte[]>> ReadPayoutReceipt(string key) => throw new NotSupportedException();
    public Task<Result<string>> Get(string key) => throw new NotSupportedException();
    public Task<Result<string>> Get(string key, TimeSpan expiry) => throw new NotSupportedException();
  }

  private sealed class BrokenPdf : IPayNowPayoutReceipt
  {
    public byte[] Render(Withdrawal withdrawal, string senderBusinessName, string? requestId = null) => throw new InvalidOperationException("no pdf");
  }

  // the production re-delivery (WithdrawalRedelivery over WithdrawalLegEffects over WithdrawalLegNotifications over the real email
  // service) on a Completed pieces withdrawal that has: a PayNow leg whose PDF cannot be produced, and returned card legs
  private static (WithdrawalRedelivery Redelivery, MainDbContext Db) RealRedelivery(Rig rig)
  {
    var db = rig.Pg.Context();
    var emails = rig.Service(db);
    var effects = new WithdrawalLegEffects(new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance),
      new WithdrawalLegRepository(db, NullLogger<WithdrawalLegRepository>.Instance),
      new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance, db,
        Options.Create(new AppOption { WalletPiecesEnabled = true })),
      new WithdrawalPayoutDeliveryRepository(db), new NoStorage(), new BrokenPdf(),
      new Monitor<WithdrawalOption>(new WithdrawalOption { SenderBusinessName = "Synthetic" }), NullLogger<WithdrawalLegEffects>.Instance,
      new WithdrawalLegNotifications(emails, NullLogger<WithdrawalLegNotifications>.Instance));
    return (new WithdrawalRedelivery(effects, null!, null!), db);
  }

  private async Task<(Rig Rig, Guid Id, Guid Failed, Guid Historical)> PiecesWithTwoReturnedLegsAndAnUnrenderablePayNowLeg()
  {
    var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Completed);
    await using (var db = pg.Context())
    {
      await db.Withdrawals.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Flow, (byte)WithdrawalFlow.Pieces));
      db.WithdrawalLegs.Add(new WithdrawalLegData { Id = Guid.NewGuid(), WithdrawalId = id, LegNo = 1, Rail = (byte)WithdrawalLegRail.PayNow,
        Status = (byte)WithdrawalLegStatus.Completed, Gross = 5, Net = 5, ConfirmationNumber = "T-1", GatewayStatus = "PAID",
        PayNowFullName = "A B", PayNowPhone = "+6500000000", CompletedAt = DateTime.UtcNow });
      await db.SaveChangesAsync();
    }
    var failed = await rig.SeedReturnedLeg(id);
    var historical = await rig.SeedReturnedLeg(id);
    // the failed one: a definite failure of ITS email was recorded by the new code (a Retry row, no claim)
    rig.Mail.Script.Enqueue(Refused());
    var leg = new WithdrawalLeg { Id = failed, WithdrawalId = id, LegNo = 2, Rail = WithdrawalLegRail.Card,
      Status = WithdrawalLegStatus.ReturnedToWallet, Gross = 5, Fee = 0, Net = 5 };
    var loaded = await rig.Load(id);
    loaded = loaded with { Principal = loaded.Principal with { Flow = WithdrawalFlow.Pieces, Legs = [leg] } };
    (await rig.Service().SendCardRefundReturned(loaded, leg)).IsFailure().Should().BeTrue();
    (await rig.Row(id, WithdrawalEmailKind.CardRefundReturned, failed))!.State.Should().Be("Retry");
    return (rig, id, failed, historical);
  }

  [LocalPostgresFact]
  public async Task Through_the_real_redelivery_one_failed_leg_email_is_the_only_send_and_history_stays_unsent()
  {
    var (rig, id, failed, historical) = await this.PiecesWithTwoReturnedLegsAndAnUnrenderablePayNowLeg();
    await using var _ = rig;
    var (redelivery, db) = RealRedelivery(rig);
    await using var __ = db;
    var key = new WithdrawalEmailKey(id, WithdrawalEmailKind.CardRefundReturned, failed);
    (await redelivery.Pieces(id, key)).IsSuccess().Should().BeTrue();
    rig.Mail.Sent.Should().ContainSingle("exactly the failed leg's email: not its returned sibling, not the Completed email");
    (await rig.Row(id, WithdrawalEmailKind.CardRefundReturned, failed))!.State.Should().Be("Sent");
    (await rig.Row(id, WithdrawalEmailKind.CardRefundReturned, historical)).Should().BeNull("the historical leg was never claimed or touched");
    await using var check = pg.Context();
    (await check.WithdrawalLegs.AsNoTracking().SingleAsync(x => x.Id == historical)).ReturnEmailClaimedAt.Should().BeNull();
    (await check.WithdrawalLegs.AsNoTracking().SingleAsync(x => x.Id == failed)).ReturnEmailClaimedAt.Should().NotBeNull();
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().BeNull("the Completed email was not sent either");
  }

  [LocalPostgresFact]
  public async Task The_whole_worker_through_the_real_redelivery_sends_one_email_for_one_failed_leg()
  {
    var (rig, id, failed, historical) = await this.PiecesWithTwoReturnedLegsAndAnUnrenderablePayNowLeg();
    await using var _ = rig;
    var (redelivery, db) = RealRedelivery(rig);
    await using var __ = db;
    var services = new ServiceCollection().AddLogging()
      .AddScoped(_ => rig.Pg.Context())
      .AddScoped(sp => rig.Repo(sp.GetRequiredService<MainDbContext>()))
      .AddScoped<IWithdrawalEmailDeliveryStore>(sp => sp.GetRequiredService<WithdrawalEmailClaimRepository>())
      .AddScoped<IWithdrawalEmailClaimRepository>(sp => sp.GetRequiredService<WithdrawalEmailClaimRepository>())
      .AddScoped<IWithdrawalEmailService>(sp => rig.Service(sp.GetRequiredService<MainDbContext>()))
      .AddScoped<IWithdrawalRepository>(sp => new WithdrawalRepository(sp.GetRequiredService<MainDbContext>(), NullLogger<WithdrawalRepository>.Instance))
      .AddScoped<IWithdrawalRedelivery>(sp => RealRedelivery(rig).Redelivery)
      .AddScoped<IWithdrawalEmailRetrier>(sp => new WithdrawalEmailRetrier(sp.GetRequiredService<IWithdrawalRepository>(),
        sp.GetRequiredService<IWithdrawalEmailDeliveryStore>(), sp.GetRequiredService<IWithdrawalEmailClaimRepository>(),
        sp.GetRequiredService<IWithdrawalEmailService>(), sp.GetRequiredService<IWithdrawalRedelivery>(), NullLogger<WithdrawalEmailRetrier>.Instance, rig.Clock))
      .AddSingleton<App.Modules.Common.IBackgroundJobLock>(rig.Lock);
    var worker = new WithdrawalEmailRetryWorker(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
      BackgroundJobTests.NoDelay(), new Monitor<AppOption>(new AppOption()), NullLogger<WithdrawalEmailRetryWorker>.Instance, rig.Clock);
    rig.Clock.Now = rig.Clock.Now.AddMinutes(2);
    await rig.Tick(worker);
    rig.Mail.Sent.Should().ContainSingle();
    await rig.Tick(worker);
    rig.Mail.Sent.Should().ContainSingle("and only once");
    (await rig.Row(id, WithdrawalEmailKind.CardRefundReturned, historical)).Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task The_remake_finished_marker_is_durable_idempotent_and_never_touched_by_the_retry_job()
  {
    await using var rig = new Rig(pg);
    var id = await rig.Seed(WithdrawStatus.Cancel, note: Domain.Withdrawal.WithdrawalRemakeService.Note);
    var other = await rig.Seed(WithdrawStatus.Cancel, note: Domain.Withdrawal.WithdrawalRemakeService.Note);
    await using var db = pg.Context();
    var unit = new RemakeUnit(db, null!, null!, null!, null!, null!);
    (await unit.NoticeClaimed(id)).Should().BeFalse();
    await unit.MarkRemade(id);
    await unit.MarkRemade(id);
    (await unit.NoticeClaimed(id)).Should().BeTrue("a later run sees it as finished");
    (await unit.NoticeClaimed(other)).Should().BeFalse();
    var row = (await rig.Row(id, WithdrawalEmailKind.Remade))!;
    (row.State, row.LastError).Should().Be(("Dropped", "not_notified"));
    (await rig.Withdrawal(id)).RemadeEmailClaimedAt.Should().BeNull("it is not a notice claim");
    rig.Clock.Now = rig.Clock.Now.AddDays(1);
    await rig.Tick();
    rig.Mail.Sent.Should().BeEmpty();
    (await rig.Row(id, WithdrawalEmailKind.Remade))!.State.Should().Be("Dropped");
  }

  // ------------------------------------------------------------------ owner rule: history is never emailed

  [LocalPostgresFact]
  public async Task The_job_never_touches_history_claims_as_old_code_left_them_send_nothing()
  {
    await using var rig = new Rig(pg);
    // every shape old code leaves behind: claimed (sent, or sent-and-failed), never claimed, parked, cancelled...
    var oldClaim = DateTime.UtcNow.AddDays(-40);
    var history = new List<Guid>
    {
      await rig.Seed(WithdrawStatus.Completed),                                           // claim NULL: its email was never delivered
      await rig.Seed(WithdrawStatus.Cancel, note: WithdrawalUpgradeCancelService.Note),    // cut-over cancellation, never sent
      await rig.Seed(WithdrawStatus.Cancel, note: WithdrawalRemakeService.Note),           // remake, never sent
      await rig.Seed(WithdrawStatus.Rejected, method: WithdrawalMethod.CardRefund),        // card refusal, never sent
      await rig.Seed(WithdrawStatus.RequireManualIntervention, reason: "paynow_details_required"),
      await rig.Seed(WithdrawStatus.Completed, method: WithdrawalMethod.CardRefund, legacyCardMarker: true),
    };
    var withLeg = await rig.Seed(WithdrawStatus.Completed);
    await rig.SeedReturnedLeg(withLeg);
    history.Add(withLeg);
    var claimed = await rig.Seed(WithdrawStatus.Completed);
    await using (var db = pg.Context())
      await db.Withdrawals.Where(x => x.Id == claimed).ExecuteUpdateAsync(s => s.SetProperty(x => x.PayoutEmailClaimedAt, oldClaim));
    history.Add(claimed);

    for (var day = 0; day < 6; day++)
    {
      rig.Clock.Now = rig.Clock.Now.AddDays(1);
      await rig.Tick();
    }
    rig.Mail.Sent.Should().BeEmpty("the job only retries emails whose definite failure the new code recorded");
    await using var check = pg.Context();
    (await check.WithdrawalEmailDeliveries.AsNoTracking().CountAsync(x => history.Contains(x.WithdrawalId))).Should().Be(0);
    (await check.Withdrawals.AsNoTracking().Where(x => history.Contains(x.Id) && x.Id != claimed).CountAsync(x =>
      x.PayoutEmailClaimedAt != null || x.PayNowDetailsEmailClaimedAt != null || x.UpgradeCancelEmailClaimedAt != null
      || x.RemadeEmailClaimedAt != null || x.CardRefusalEmailClaimedAt != null)).Should().Be(0, "no claim was touched either");
    (await check.Withdrawals.AsNoTracking().SingleAsync(x => x.Id == claimed)).PayoutEmailClaimedAt.Should().BeCloseTo(oldClaim, TimeSpan.FromMilliseconds(1));
  }

  [LocalPostgresFact]
  public async Task A_failed_migration_tool_email_is_flagged_for_a_human_and_never_retried_by_the_job()
  {
    await using var rig = new Rig(pg);
    foreach (var (kind, note, send) in new (WithdrawalEmailKind, string, Func<Withdrawal, Task<Result<EmailSendOutcome>>>)[]
    {
      (WithdrawalEmailKind.CancelledUpgrade, WithdrawalUpgradeCancelService.Note, w => rig.Service().SendCancelledUpgrade(w)),
      (WithdrawalEmailKind.Remade, WithdrawalRemakeService.Note, w => rig.Service().SendRemade(w,
        RemadeEmailModel.From(10m, [], 10m, null))),
    })
    {
      var id = await rig.Seed(WithdrawStatus.Cancel, note: note);
      rig.Mail.Script.Enqueue(Refused());
      (await send(await rig.Load(id))).IsFailure().Should().BeTrue();
      var row = (await rig.Row(id, kind))!;
      row.State.Should().Be("GaveUp", "the owner has not approved any automatic send of a migration email");
      (await rig.Audit(id)).Should().ContainSingle().Which.Type.Should().Be(AdminAuditTypes.WithdrawalEmailGaveUp);
      rig.Clock.Now = rig.Clock.Now.AddDays(1);
      await rig.Tick();
      rig.Mail.Sent.Should().BeEmpty();
    }
  }

  [LocalPostgresFact]
  public async Task An_opted_out_customer_is_not_emailed_for_completion_or_refund_refusal_and_nothing_is_claimed()
  {
    await using var rig = new Rig(pg, optIn: false);
    var id = await rig.Seed(WithdrawStatus.Completed);
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [CardLeg])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedOptOut);
    var rejected = await rig.Seed(WithdrawStatus.Rejected, method: WithdrawalMethod.CardRefund);
    (await rig.Service().SendCardRefundRejected(await rig.Load(rejected), 4m, "Visa •••• 4242")).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedOptOut);
    rig.Mail.Sent.Should().BeEmpty();
    (await rig.Withdrawal(id)).PayoutEmailClaimedAt.Should().BeNull();
    (await rig.Withdrawal(rejected)).CardRefusalEmailClaimedAt.Should().BeNull();
    (await rig.Row(id, WithdrawalEmailKind.Completed)).Should().BeNull();
    // the cut-over and remake notices still go to an opted-out customer (owner rulings unchanged)
    var cancelled = await rig.Seed(WithdrawStatus.Cancel, note: WithdrawalUpgradeCancelService.Note);
    (await rig.Service().SendCancelledUpgrade(await rig.Load(cancelled))).SuccessOrDefault().Should().Be(EmailSendOutcome.Sent);
  }

  // Review #152 D1: a Completed email held once, dropped (customer opted out), and owed again days later must
  // retry normally after a refused send: the new claim clears the old HoldUntil, so the retrier does not read
  // the stale hold as expired and give up after ONE refusal.
  [LocalPostgresFact]
  public async Task An_email_owed_again_long_after_an_old_hold_retries_normally_after_a_refusal()
  {
    await using var rig = new Rig(pg) { Arn = null };
    var id = await rig.Seed(WithdrawStatus.Completed);
    rig.SettledAt = rig.Clock.Now.UtcDateTime;
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [WithArn(null, rig.SettledAt)])).SuccessOrDefault()
      .Should().Be(EmailSendOutcome.SkippedHeldForArn);

    await using (var db = pg.Context())
      await db.Users.Where(x => x.Id == rig.User).ExecuteUpdateAsync(s => s.SetProperty(x => x.EmailNotifications, false));
    rig.Clock.Now = new DateTimeOffset(rig.SettledAt.Value + TimeSpan.FromHours(1), TimeSpan.Zero);
    await rig.Tick();
    var dropped = (await rig.Row(id, WithdrawalEmailKind.Completed))!.State;

    await using (var db = pg.Context())
      await db.Users.Where(x => x.Id == rig.User).ExecuteUpdateAsync(s => s.SetProperty(x => x.EmailNotifications, true));
    rig.Clock.Now = new DateTimeOffset(rig.SettledAt.Value + TimeSpan.FromDays(6), TimeSpan.Zero);
    rig.Arn = Arn;
    rig.Mail.Script.Enqueue(Refused());
    (await rig.Service().SendWithdrawalCompleted(await rig.Load(id), [WithArn(Arn, rig.SettledAt)])).IsFailure().Should().BeTrue();
    var afterRefusal = (await rig.Row(id, WithdrawalEmailKind.Completed))!;

    rig.Clock.Now = rig.Clock.Now.AddMinutes(2);
    await rig.Tick();
    var end = (await rig.Row(id, WithdrawalEmailKind.Completed))!;

    (dropped, afterRefusal.State, afterRefusal.HoldUntil, rig.Mail.Sent.Count, end.State)
      .Should().Be(("Dropped", "Retry", (DateTime?)null, 1, "Sent"));
  }
}
