using App.Modules.Bookings;
using System.Reflection;
using System.Text;
using App.Modules.Bookings.API.V1;
using App.Modules.Common;
using App.Modules.Payments;
using App.Modules.Payments.Airwallex;
using App.Modules.Payments.Data;
using App.Modules.Withdrawals;
using App.Modules.Withdrawals.Data;
using App.StartUp.BlockStorage;
using App.StartUp.Database;
using App.StartUp.Migrator;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain;
using Domain.Booking;
using Domain.Payment;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UnitTest.Payments;
using UnitTest.Wallets;
using UnitTest.Withdrawals;
using static UnitTest.Withdrawals.WithdrawalServiceGuardTests;

namespace UnitTest.Telemetry;

// The lines whose texts matter to an alert, written by the code that writes them: nothing here gives a line its value.
public class LogPathsTests
{
  private static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

  private static readonly AirwallexHmacCalculator Hmac = new(Options.Create(new PaymentOption
  {
    Airwallex = new AirwallexOption { WebhookKey = "synthetic-key", ApiKey = "", BaseAddress = "", ClientId = "" },
  }));

  private static AirwallexWebhookService Webhook(ExportedLines lines, IWithdrawalService? service = null, LegWorld? world = null,
    IPaymentService? payments = null, IWithdrawalRefundRepository? refunds = null, IRefundGateway? gateway = null) =>
    new(payments!, service!, new AirwallexEventAdapter(), Hmac, lines.For<AirwallexWebhookService>(), legService: world?.Svc, refundRepo: refunds,
      refundGateway: gateway, fundingLoss: world?.Losses)
    {
      UtcNow = () => Now,
    };

  private static async Task<Result<Unit>> Deliver(AirwallexWebhookService service, string json, string? stamp = null)
  {
    stamp ??= Now.ToUnixTimeMilliseconds().ToString();
    var raw = Encoding.UTF8.GetBytes(json);
    return await service.ProcessRawWebhook(stamp, raw, Hmac.Compute(stamp, raw).SuccessOrDefault());
  }

  // a service that has one answer
  public class One : DispatchProxy
  {
    private object? answer;

    public static T That<T>(object answer) where T : class
    {
      var one = Create<T, One>();
      ((One)(object)one).answer = answer;
      return one;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) => this.answer;
  }

  // ---- webhooks

  [Theory]
  [InlineData("1734500000000", "x-timestamp is too old", true)]
  [InlineData("1766145600000", "x-timestamp is too old", true)]
  [InlineData("1797634800000", "x-timestamp is in the future", true)]
  [InlineData("253402300799000", "x-timestamp is in the future", true)]
  [InlineData("999999999999999999", "x-timestamp is out of range", false)]
  [InlineData("field-stamp", "x-timestamp is not Unix milliseconds", false)]
  public async Task A_refused_webhook_says_why_and_how_old_it_is(string stamp, string reason, bool hasAge)
  {
    using var lines = new ExportedLines();
    (await Deliver(Webhook(lines), "{}", stamp)).IsFailure().Should().BeTrue();

    var line = lines.One("Rejecting signed Airwallex webhook");
    line["Reason"].Should().Be(reason);
    if (!hasAge)
      line["Age"].Should().BeNull();
    else
    {
      var most = TimeSpan.FromDays(3650);
      var age = Now - DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(stamp));
      line["Age"].Should().Be($"{(age < -most ? -most : age)}");
    }
  }

  [Theory]
  [InlineData("payout.transfer.paid", "payout.transfer.paid")]
  [InlineData("payout.transfer.funding.failed", "payout.transfer.funding.failed")]
  [InlineData("payout.transfer.field-name", "payout.transfer.other")]
  [InlineData("transfer.failed", "transfer.failed")]
  [InlineData("transfer.funding.funded", "transfer.funding.funded")]
  [InlineData("transfer.funding.field-name", "transfer.funding.other")]
  public async Task A_payout_event_is_named(string name, string sent)
  {
    using var lines = new ExportedLines();
    var (service, _, _, _, _) = Make(WithdrawalWith(WithdrawStatus.Processing, new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = 4m, Attempt = 1 }));
    await Deliver(Webhook(lines, service), $$"""{"id":"evt-1","name":"{{name}}","data":{"id":"transfer-0","request_id":"{{Guid.NewGuid()}}-1","status":"PAID"} }""");

    var names = lines.All.Where(x => x.Values.ContainsKey("Name")).Select(x => x["Name"]).Distinct();
    names.Should().Equal(sent);
    lines.All.SelectMany(x => x.Values).Should().NotContain(x => $"{x.Value}".Contains("field-name"));
  }

  // knows no other withdrawal, and cannot check this one
  public class NoCheck : DispatchProxy
  {
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name == nameof(IWithdrawalService.Reconcile)
      ? throw new TimeoutException("field-note")
      : Task.FromResult((Result<Guid?>)(Guid?)null);
  }

  [Fact]
  public async Task A_payout_that_cannot_be_checked_says_which_event_and_which_error()
  {
    using var lines = new ExportedLines();
    var id = Guid.NewGuid();
    (await Deliver(Webhook(lines, DispatchProxy.Create<IWithdrawalService, NoCheck>()), $$"""{"id":"evt-1","name":"payout.transfer.failed","data":{"id":"transfer-9","request_id":"{{id}}-1","status":"FAILED"} }""")).IsFailure().Should().BeTrue();

    var line = lines.One("Failed re-checking Withdrawal");
    (line["WithdrawalId"], line["Name"], line["Failure"]).Should().Be(($"{id}", "payout.transfer.failed", "TimeoutException"));
  }

  [Theory]
  [InlineData("payment_dispute.requires_response", "REQUIRES_RESPONSE", "REQUIRES_RESPONSE")]
  [InlineData("payment_dispute.pending_decision", "", "PENDING_DECISION")]
  [InlineData("dispute.lost", "LOST", "LOST")]
  [InlineData("payment_dispute.lost", "field-status", null)]
  public async Task A_loss_says_its_kind_and_its_status(string name, string status, string? sent)
  {
    using var lines = new ExportedLines();
    await Deliver(Webhook(lines, world: new LegWorld(x => x.Card(1, 100m))),
      $$"""{"id":"evt-1","name":"{{name}}","data":{"object":{"id":"dsp_1","payment_intent_id":"int_1","status":"{{status}}","amount":100,"currency":"SGD"} } }""");

    var line = lines.One("Funding loss recorded");
    (line.Level, line["Kind"], line["Status"], line["Frozen"]).Should().Be((LogLevel.Error, "Dispute", sent, "True"));
  }

  [Theory]
  [InlineData("payment_dispute.won")]
  [InlineData("refund.settled")]
  public async Task A_loss_without_an_owner_says_which_event_it_was(string name)
  {
    using var lines = new ExportedLines();
    await Deliver(Webhook(lines, world: new LegWorld(x => x.Card(1, 100m))),
      $$"""{"id":"evt-1","name":"{{name}}","data":{"object":{"id":"","payment_intent_id":"","request_id":"dashboard-1","status":"WON","amount":100,"currency":"SGD"} } }""");

    var line = lines.One("Airwallex {Kind} event");
    line["Name"].Should().Be(name);
    line["Kind"].Should().Be(name.StartsWith("refund") ? "Refund" : "Dispute");
  }

  [Theory]
  [InlineData("request id", "{0}-1", "transfer-0")]
  [InlineData("transfer id", "field-request", "transfer-9")]
  [InlineData("open payout sweep", "", "")]
  public async Task A_payout_that_is_checked_says_how_it_was_found(string hint, string request, string transfer)
  {
    using var lines = new ExportedLines();
    var withdrawal = WithdrawalWith(WithdrawStatus.Processing, new WithdrawalPayout { ConfirmationNumber = "transfer-9", Fee = 4m, Attempt = 1 });
    var (service, _, _, _, gateway) = Make(withdrawal);
    gateway.LookupResult = new() { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = "transfer-9", GatewayStatus = "PROCESSING" };
    var id = withdrawal.Principal.Id;
    (await Deliver(Webhook(lines, service), $$"""{"id":"evt-1","name":"payout.transfer.paid","data":{"id":"{{transfer}}","request_id":"{{string.Format(request, id)}}","status":"PAID"} }""")).IsSuccess().Should().BeTrue();

    var line = lines.One("Airwallex payout event '{Name}' (event '{EventId}', matched by {Hint}) re-checked");
    (line["Hint"], line["Name"], line["WithdrawalId"], line["Status"]).Should().Be((hint, "payout.transfer.paid", $"{id}", "Processing"));
  }

  [Theory]
  // the event has all of it, and it is not what was sent
  [InlineData("refund.settled", "int_other", "SGD", "request, intent, amount or currency differ from the fragment")]
  [InlineData("refund.failed", "int_other", "SGD", "request, intent, amount or currency differ from the fragment")]
  // the event lacks a value, so the gateway is asked
  [InlineData("refund.settled", "int_other", "", "event and gateway disagree")]
  public async Task A_refund_that_fails_its_check_says_which_event_and_why(string name, string intent, string currency, string why)
  {
    using var lines = new ExportedLines();
    var (id, request) = (Guid.NewGuid(), $"{Guid.NewGuid()}-1-0");
    var fragment = new WithdrawalRefundFragment
    {
      Id = Guid.NewGuid(), WithdrawalId = id, PaymentId = Guid.NewGuid(), PaymentIntentId = "int_1", AirwallexRefundId = null, RequestId = request, Amount = 10m,
      Status = RefundFragmentStatus.Created, CreatedAt = Now.UtcDateTime, SettledAt = null,
    };
    var status = new RefundStatus
    {
      Outcome = PayoutOutcome.Settled, ConfirmationNumber = "rfd_1", AcquirerReferenceNumber = null, GatewayStatus = "SETTLED", RequestId = request, PaymentIntentId = "int_1",
      Amount = 10m, Currency = "SGD",
    };
    var service = Webhook(lines, world: new LegWorld(x => x.Card(1, 100m)), payments: One.That<IPaymentService>(Task.FromResult((Result<Payment?>)(Payment?)null)),
      refunds: One.That<IWithdrawalRefundRepository>(Task.FromResult((Result<WithdrawalRefundFragment?>)fragment)), gateway: One.That<IRefundGateway>(Task.FromResult((Result<RefundStatus>)status)));
    (await Deliver(service, $$"""{"id":"evt-1","name":"{{name}}","data":{"object":{"id":"rfd_1","request_id":"{{request}}","payment_intent_id":"{{intent}}","status":"SETTLED","amount":10,"currency":"{{currency}}"} } }"""))
      .IsSuccess().Should().BeTrue();

    var line = lines.One("Ignoring Airwallex refund event '{Event}' ('{EventId}') for request");
    (line.Level, line["Event"], line["Why"]).Should().Be((LogLevel.Error, name, why));
  }

  // ---- bookings

  [Theory]
  [InlineData("MAIN")]
  [InlineData("field-key")]
  public async Task The_key_of_a_ticket_stays_in_the_console(string key)
  {
    using var lines = new ExportedLines();
    // only the link is read
    var booking = (BookingPrincipalRes)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(BookingPrincipalRes)) with { TicketLink = key };
    var enricher = new BookingImageEnricher(One.That<IBookingStorage>(Task.FromResult((Result<string>)new TimeoutException("field-note"))), lines.For<BookingImageEnricher>());
    (await enricher.Enrich(booking)).IsSuccess().Should().BeTrue();

    var line = lines.One("Failed to resolve ticket link for key {Key}");
    line.Values.Should().NotContainKey("Key");
    line["exception.type"].Should().Be("TimeoutException");
    line.Values.Values.Should().NotContain(x => $"{x}".Contains(key));
  }

  // ---- jobs

  [Fact]
  public async Task A_job_that_crashes_is_named()
  {
    using var lines = new ExportedLines();
    // a scope without the services of the jobs
    var scopes = new ServiceCollection().AddSingleton<IBackgroundJobLock>(new BackgroundJobTests.FakeLock()).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    var app = new AutoReconcileKit.Monitor<AppOption>(new AppOption());
    var options = BackgroundJobTests.NoDelay();
    BackgroundService[] jobs =
    [
      new ReconcileWorker(scopes, options, app, lines.For<ReconcileWorker>()),
      new GatewayFeeSyncWorker(scopes, options, lines.For<GatewayFeeSyncWorker>()),
      new LateSettlementWatchWorker(scopes, options, lines.For<LateSettlementWatchWorker>()),
      new RefundArnBackfillWorker(scopes, options, lines.For<RefundArnBackfillWorker>()),
      new WithdrawalEmailRetryWorker(scopes, options, app, lines.For<WithdrawalEmailRetryWorker>()),
      // switched off it does nothing, so it could not crash
      new NotRunningRefundWorker(scopes, options, new AutoReconcileKit.Monitor<AppOption>(
        new AppOption { NotRunning = new NotRunningOption { AutoCancel = true, Email = true } }), lines.For<NotRunningRefundWorker>()),
    ];
    // every job there is
    jobs.Select(x => x.GetType()).Should().BeEquivalentTo(typeof(SingleRunnerJob).Assembly.GetTypes().Where(x => !x.IsAbstract && x.IsSubclassOf(typeof(SingleRunnerJob))));

    foreach (var job in jobs) await job.StartAsync(default);
    const string crash = "Background job '{Job}' tick crashed";
    for (var i = 0; i < 200 && lines.All.Count(x => x.Body!.StartsWith(crash)) < jobs.Length; i++) await Task.Delay(50);
    foreach (var job in jobs) await job.StopAsync(default);

    lines.All.Where(x => x.Body!.StartsWith(crash)).Select(x => x["Job"]).Should().BeEquivalentTo(
      ReconcileWorker.LockKey, GatewayFeeSyncWorker.LockKey, LateSettlementWatchWorker.LockKey, RefundArnBackfillWorker.LockKey, WithdrawalEmailRetryWorker.LockKey, NotRunningRefundWorker.LockKey);
  }

  private sealed class Store(Guid id, string kind, bool works = true) : IAutoReconcileStore
  {
    private Task<Result<T>> Answer<T>(T value) => Task.FromResult<Result<T>>(works ? value : new TimeoutException("field-note"));
    private Task<Result<IReadOnlyList<Guid>>> Ids(string of) => this.Answer<IReadOnlyList<Guid>>(of == kind ? [id] : []);

    public Task<Result<IReadOnlyList<Guid>>> Due(DateTime sentBefore, DateTime now, int limit, CancellationToken ct = default) => this.Ids(AutoReconcileKinds.Withdrawal);
    public Task<Result<IReadOnlyList<Guid>>> DuePayments(DateTime createdAfter, DateTime createdBefore, DateTime now, int limit, CancellationToken ct = default) => this.Ids(AutoReconcileKinds.Payment);
    public Task<Result<AutoReconcileBackoff?>> Get(string of, Guid subjectId, CancellationToken ct = default) =>
      this.Answer<AutoReconcileBackoff?>(new(of, subjectId, 7, DateTime.UtcNow, "error", DateTime.UtcNow, DateTime.UtcNow.AddDays(-30)));
    public Task<Result<Unit>> Save(AutoReconcileBackoff backoff, CancellationToken ct = default) => this.Answer(new Unit());
    public Task<Result<Unit>> Clear(string of, Guid subjectId, CancellationToken ct = default) => this.Answer(new Unit());
    public Task<Result<int>> Prune(DateTime paymentsCreatedAfter, CancellationToken ct = default) => this.Answer(0);
    public Task<Result<Unit>> GiveUp(string of, Guid subjectId, DateTime at, CancellationToken ct = default) => this.Answer(new Unit());
    public Task<Result<IReadOnlyList<AutoReconcileBackoff>>> GivenUp(string of, int limit, CancellationToken ct = default) => this.Answer<IReadOnlyList<AutoReconcileBackoff>>([]);
  }

  private sealed class Payments(Func<Task>? call = null) : IPaymentReconcileService
  {
    public async Task<Result<PaymentSyncResult>> SyncOne(Guid paymentId, bool audited, CancellationToken ct = default)
    {
      if (call != null) await call();
      return new HttpRequestException("field-note");
    }
  }

  private sealed class NoTransaction : ITransactionManager
  {
    public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) => func();
  }

  private static async Task<ExportedLines> Reconcile(IAutoReconcileStore store, IPaymentReconcileService payments, AutoReconcileKit.Budget? budget = null)
  {
    var lines = new ExportedLines();
    var (withdrawals, _, _, _, _) = Make(null!);
    var jobLock = new BackgroundJobTests.FakeLock();
    var scopes = new ServiceCollection().AddSingleton<IBackgroundJobLock>(jobLock)
      .AddSingleton(store).AddSingleton(payments).AddSingleton<IWithdrawalService>(withdrawals).AddSingleton<ITransactionManager>(new NoTransaction())
      .AddSingleton<IGatewayCallBudget>(budget ?? new AutoReconcileKit.Budget()).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    var worker = new ReconcileWorker(scopes, BackgroundJobTests.NoDelay(), new AutoReconcileKit.Monitor<AppOption>(new AppOption { AutoReconcile = AutoReconcileKit.Fast() }),
      lines.For<ReconcileWorker>(), delay: (_, _) => Task.CompletedTask);
    await worker.StartAsync(default);
    for (var i = 0; i < 200 && jobLock.Released.Count == 0; i++) await Task.Delay(50);
    await worker.StopAsync(default);
    return lines;
  }

  [Theory]
  [InlineData(AutoReconcileKinds.Payment)]
  [InlineData(AutoReconcileKinds.Withdrawal)]
  public async Task A_reconcile_that_gives_up_says_on_what(string kind)
  {
    var id = Guid.NewGuid();
    using var lines = await Reconcile(new Store(id, kind), new Payments());

    var line = lines.One("Automatic reconcile GAVE UP");
    (line["Kind"], line["SubjectId"], line["Misses"]).Should().Be((kind, $"{id}", "8"));
    line.Values.Should().ContainKey("FirstMiss");
  }

  [Fact]
  public async Task A_reconcile_that_cannot_read_its_work_says_which_error()
  {
    using var lines = await Reconcile(new Store(Guid.NewGuid(), AutoReconcileKinds.Payment, works: false), new Payments());

    lines.One("Automatic reconcile could not list open deposits")["Failure"].Should().Be("TimeoutException");
    lines.One("Automatic reconcile could not list in-flight withdrawals")["Failure"].Should().Be("TimeoutException");
  }

  [Theory]
  [InlineData(true, "Airwallex answered 429 (worker paused)")]
  [InlineData(false, "the per-minute Airwallex call budget is spent")]
  public async Task A_reconcile_that_stops_early_says_why(bool limited, string why)
  {
    // what the client does for each call to the gateway
    using var lines = await Reconcile(new Store(Guid.NewGuid(), AutoReconcileKinds.Payment),
      new Payments(() => limited ? GatewayCallMeter.Current!.RateLimitedFor(null) : GatewayCallMeter.Current!.TryCall()),
      new AutoReconcileKit.Budget { Left = limited ? 9 : 0 });

    var line = lines.One("Automatic reconcile stopped after");
    (line["Why"], line["Done"], line["Total"]).Should().Be((why, "1", "1"));
  }

  // ---- start-up

  [Fact]
  public async Task A_migration_that_cannot_reach_its_database_says_which()
  {
    using var lines = new ExportedLines();
    // nothing listens on the port
    var options = new AutoReconcileKit.Monitor<Dictionary<string, DatabaseOption>>(Databases.List.Keys.ToDictionary(x => x,
      _ => new DatabaseOption { Host = "127.0.0.1", Port = 1, Database = "none", User = "none", Password = "none", AutoMigrate = true, Timeout = 1 }));
    await using var services = new ServiceCollection().AddSingleton<IOptionsMonitor<Dictionary<string, DatabaseOption>>>(options)
      .AddLogging().AddDbContext<MainDbContext>().BuildServiceProvider();
    (await new DatabaseMigrator(services, options, lines.For<DatabaseMigrator>()).Migrate()).IsFailure().Should().BeTrue();

    lines.One("Failed to contact DB")["Database"].Should().Be("MAIN");
    lines.All.First(x => x.Body!.StartsWith("Preparing Database migration"))["DatabaseName"].Should().Be("MAIN");
    lines.All.First(x => x.Body!.StartsWith("Cannot Connect"))["Database"].Should().Be("MAIN");
  }

  [Fact]
  public async Task A_store_that_is_checked_is_named()
  {
    using var lines = new ExportedLines();
    var nowhere = new BlockStorageEndpoint { Host = "127.0.0.1", Port = 1, Scheme = "http" };
    var options = new Dictionary<string, BlockStorageOption>
    {
      [BlockStorages.Main] = new() { AccessKey = "none", SecretKey = "none-none", Bucket = "none", Read = nowhere, Write = nowhere, Policy = "Private", UseSSL = false, EnsureBucketCreation = true },
    };
    await using var services = new ServiceCollection().AddLogging().AddBlockStorage(options).BuildServiceProvider();
    await new BlockStorageMigrator(lines.For<BlockStorageMigrator>(), services.GetRequiredService<IBlockStorageFactory>(),
      new AutoReconcileKit.Monitor<Dictionary<string, BlockStorageOption>>(options)).Migrate();

    lines.One("Checking bucket")["BlockStorageName"].Should().Be("MAIN");
    // the library answers yes when nothing listens on the port
    lines.One("Bucket {BucketName} Exist")["BucketName"].Should().Be("MAIN");
  }

  // ---- mails and withdrawals

  [Fact]
  public async Task A_mail_that_fails_says_which_mailbox()
  {
    using var lines = new ExportedLines();
    await using var services = new ServiceCollection().AddSingleton(lines.Factory).AddLogging().BuildServiceProvider();
    var factory = new SmtpClientFactory(services, new()
    {
      [SmtpProviders.Transactional] = new() { Host = "127.0.0.1", Port = 1, Username = "none", Password = "none", FromEmail = "none@example.invalid", FromName = "none", EnableSsl = false },
    });
    var send = () => factory.Get(SmtpProviders.Transactional).SendAsync(new() { To = "field-mail@example.invalid", Subject = "field-title", Body = "field-note" });
    await send.Should().ThrowAsync<System.Net.Mail.SmtpException>();

    lines.One("Failed to send email")["Mailbox"].Should().Be("TRANSACTIONAL");
  }

  [Fact]
  public async Task A_withdrawal_update_says_what_the_gateway_said()
  {
    using var lines = new ExportedLines();
    // nothing listens on the port: the line comes first
    await using var db = new MainDbContext(new RecordLogLinesTests.Closed(), lines.Factory);
    var id = Guid.NewGuid();
    await new WithdrawalRepository(db, lines.For<WithdrawalRepository>()).Update(null, id, null, new() { Status = WithdrawStatus.Processing }, null,
      new() { ConfirmationNumber = "transfer-1", Fee = 0, Attempt = 1, GatewayStatus = "SENT" });

    var line = lines.One("Updating Withdrawal");
    (line["Id"], line["Status"], line["GatewayStatus"]).Should().Be(($"{id}", "Processing", "SENT"));
  }
}

// The same on a real database (opt-in: ZINC_TEST_POSTGRES_BIN).
public class LogPathsPostgresTests(WalletPiecesLivePostgres pg) : IClassFixture<WalletPiecesLivePostgres>
{
  private sealed class Broken(Exception error) : ISmtpClient
  {
    public string Mailbox => SmtpProviders.Transactional;
    public Task<Result<Unit>> SendAsync(SmtpEmailMessage message, CancellationToken cancellationToken = default) => Task.FromResult((Result<Unit>)error);
  }

  private async Task<(Guid Wallet, Guid Withdrawal)> Seed()
  {
    var (user, wallet, withdrawal) = ($"u{Guid.NewGuid():N}", Guid.NewGuid(), Guid.NewGuid());
    await using var db = pg.Context();
    db.Users.Add(new() { Id = user, Username = user });
    db.Wallets.Add(new() { Id = wallet, UserId = user });
    db.Withdrawals.Add(new() { Id = withdrawal, CreatedAt = DateTime.UtcNow, Status = (byte)WithdrawStatus.Completed, Amount = 10, WalletId = wallet, Method = (byte)WithdrawalMethod.PayNow, CompletedAt = DateTime.UtcNow });
    await db.SaveChangesAsync();
    return (wallet, withdrawal);
  }

  [LocalPostgresFact]
  public async Task A_money_mail_that_fails_says_which_one_and_which_error()
  {
    var key = new WithdrawalEmailKey((await this.Seed()).Withdrawal, WithdrawalEmailKind.Completed);
    foreach (var (error, start, name) in new (Exception, string, string)[]
    {
      (new FormatException("field-note"), "Withdrawal money email {Kind} for {WithdrawalId} leg {LegId} failed", "FormatException"),
      (new TimeoutException("field-note"), "Withdrawal money email {Kind} for {WithdrawalId} leg {LegId}: the send's outcome is UNKNOWN", "TimeoutException"),
    })
    {
      using var lines = new ExportedLines();
      await using var db = pg.Context();
      var claims = new WithdrawalEmailClaimRepository(db, logger: lines.For<WithdrawalEmailClaimRepository>());
      var claimed = await claims.Claim(key.WithdrawalId, key.Kind);
      claimed.Should().NotBeNull();
      await WithdrawalEmailSend.SendClaimed(claims, key, claimed!.Value, new Broken(error), new() { To = "x@example.invalid", Subject = "s", Body = "b" }, null);

      var line = lines.One(start);
      (line["Kind"], line["WithdrawalId"], line["Error"]).Should().Be(("Completed", $"{key.WithdrawalId}", name));
    }
  }

  [LocalPostgresFact]
  public async Task A_payment_with_two_methods_says_both()
  {
    using var lines = new ExportedLines();
    var id = Guid.NewGuid();
    await using (var db = pg.Context())
    {
      db.Payments.Add(new()
      {
        Id = id, WalletId = (await this.Seed()).Wallet, CreatedAt = DateTime.UtcNow, ExternalReference = $"int_{id:N}", Gateway = "Airwallex", Currency = "SGD", Amount = 40m,
        Status = "REQUIRES_CAPTURE", LastUpdated = DateTime.UtcNow, AdditionalData = System.Text.Json.JsonDocument.Parse("{}"), Statuses = new() { Statuses = [] },
      });
      await db.SaveChangesAsync();
    }

    foreach (var type in new[] { "card", "paynow" })
    {
      await using var db = pg.Context();
      var method = PaymentMethods.From(type, null, null, null)!;
      (await new PaymentRepository(db, lines.For<PaymentRepository>()).UpdateById(id, new()
      {
        Amount = 40m, CapturedAmount = 40m, Currency = "SGD", LastUpdated = DateTime.UtcNow, Status = "SUCCEEDED", AdditionalData = System.Text.Json.JsonDocument.Parse("{}"),
        Method = method.Method,
      })).IsSuccess().Should().BeTrue();
    }

    var line = lines.One("Payment '{Id}' already has method");
    (line["Id"], line["Method"], line["IncomingMethod"]).Should().Be(($"{id}", PaymentMethods.Card, PaymentMethods.PayNow));
  }

  [LocalPostgresFact]
  public async Task A_watch_group_over_its_cap_is_named()
  {
    using var lines = new ExportedLines();
    await using var db = pg.Context();
    (await new LateSettlementWatchRepository(db, lines.For<LateSettlementWatchRepository>()) { GroupLimit = 0 }.RecentlyReturnedWithdrawalIds(DateTime.UtcNow.AddDays(-14), 10))
      .IsSuccess().Should().BeTrue();

    // how many groups say it is not the point here
    var named = lines.All.Where(x => x.Body!.StartsWith("Late-settlement watch group")).ToArray();
    named.Select(x => x["Group"]).Should().Contain("retained-live-open").And.NotContainNulls().And.BeSubsetOf(App.StartUp.ExportPolicy.WatchGroups);
    named.Should().OnlyContain(x => x["Cap"] == "0");
  }
}
