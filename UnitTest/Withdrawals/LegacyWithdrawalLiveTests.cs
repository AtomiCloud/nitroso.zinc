using System.Text.Json;
using App.Modules.Payments.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Withdrawal;
using App.StartUp.Email;
using App.StartUp.Smtp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using UnitTest.Wallets;
using UnitTest.Withdrawals.Pieces;

namespace UnitTest.Withdrawals;

// The LEGACY (whole-withdrawal) service on a throwaway Unix-socket PostgreSQL
// (opt-in: ZINC_TEST_POSTGRES_BIN), with App:WalletPiecesEnabled OFF as on
// production. Real repositories, real transactions and the real per-withdrawal
// advisory lock; only the gateways are fakes. Every call builds its own
// DbContext + service graph, like one request scope. Interleavings are forced
// with gates and observed through pg_stat_activity, never with sleeps.
// Synthetic rows only.
public partial class LegacyWithdrawalLiveTests(WalletPiecesLivePostgres postgres, Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<WalletPiecesLivePostgres>
{
  private static readonly TransactionGenerator Generator = new();

  private sealed class Rig(WalletPiecesLivePostgres pg, Guid wallet, string user)
  {
    public Guid Wallet { get; } = wallet;
    public string User { get; } = user;
    public string Admin => $"admin-{Wallet:N}";
    public LegGateway Gateway { get; } = new();
    // gateway-side outcome of a refund id; absent = in flight
    public Dictionary<string, PayoutOutcome> Outcomes { get; } = [];

    // Completion emails: off unless a test asks, so the PayNow tests keep their old, email-free shape
    public bool Emails { get; set; }
    public MailBox Mail { get; } = new();

    // the withdrawal fee (2.5% unless a test asks for the prod-like 4%)
    public Domain.FeeSpec Fee { get; set; } = PieceFixtures.TwoAndHalf;
    public WithdrawalSettingsRecord Settings { get; set; } = new() { CardRefundEnabled = true, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };
    // who the admin audit trail sees as the caller (every legacy live rig writes the real trail)
    public UnitTest.Admin.TestAuditActor Actor { get; } = new();
    // replaces the real audit log (e.g. one whose writes fail)
    public Domain.Audit.IAdminAuditLog? AuditOverride { get; set; }

    private static IOptions<AppOption> Off => Options.Create(new AppOption { WalletPiecesEnabled = false });
    public static WalletRepository Wallets(MainDbContext db) => new(db, NullLogger<WalletRepository>.Instance, Off);
    public static TransactionRepository Txs(MainDbContext db) => new(db, NullLogger<TransactionRepository>.Instance);
    public static App.Modules.System.TransactionManager Manager(MainDbContext db) =>
      new(NullLogger<App.Modules.System.TransactionManager>.Instance, db, Off);

    public (WithdrawalService Svc, MainDbContext Db) Build()
    {
      var db = pg.Context();
      var svc = new WithdrawalService(
        new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance), Wallets(db), Txs(db), Generator, Gateway,
        Manager(db), new App.Modules.Withdrawals.FeeCalculator(new FakeFees(Fee)), Gateway,
        new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance), Gateway, new LegSettings(Settings),
        new PayNowRoomReader(db, NullLogger<WithdrawalRepository>.Instance, NullLogger<WithdrawalRefundRepository>.Instance),
        settlementEffects: Emails ? new WithdrawalSettlementEffects(new WithdrawalPayoutDeliveryRepository(db), Gateway,
          new PayNowPayoutReceipt(), new WithdrawalCompletedEmail(Mail, Mail, new MailMonitor<DomainOptions>(new())),
          new MailMonitor<WithdrawalOption>(new()), NullLogger<WithdrawalSettlementEffects>.Instance,
          new WithdrawalEmailService(Mail, Mail, new MailMonitor<DomainOptions>(new()), new WithdrawalEmailClaimRepository(db))) : null,
        payoutLock: new WithdrawalPayoutDeliveryRepository(db), audit: AuditOverride ?? UnitTest.Admin.AdminAuditKit.Log(db, Actor));
      return (svc, db);
    }

    public async Task<Result<T>> RunAny<T>(Func<WithdrawalService, Task<Result<T>>> call)
    {
      var (svc, db) = Build();
      await using var _ = db;
      return await call(svc);
    }

    public async Task<Result<WithdrawalPrincipal>> Run(Func<WithdrawalService, Task<Result<WithdrawalPrincipal>>> call)
    {
      var (svc, db) = Build();
      await using var _ = db;
      return await call(svc);
    }

    // what the gateway lists for an intent: every refund it holds, with its outcome
    public List<GatewayRefund> Listing(string intent) => Gateway.Refunds.Where(r => r.Value.PaymentIntentId == intent)
      .Select(r => new GatewayRefund
      {
        Id = r.Key, PaymentIntentId = intent, Amount = r.Value.Amount,
        Outcome = Outcomes.TryGetValue(r.Key, out var o) ? o : PayoutOutcome.InFlight,
        AcquirerReferenceNumber = "74000000000000000000001", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, RequestId = r.Value.RequestId,
      }).ToList();

    public void UseListing() => Gateway.ListRefundsAnswer = intent => Task.FromResult<Result<List<GatewayRefund>>>(Listing(intent));

    private async Task Credit(decimal amount, TransactionRecord ledger, Guid? payment)
    {
      await using var db = pg.Context();
      var done = await Manager(db).Start<TransactionPrincipal>(async () =>
      {
        var moved = await Wallets(db).Deposit(Wallet, amount, new WalletMutation(ledger));
        if (moved.IsFailure()) return moved.FailureOrDefault()!;
        return await Txs(db).Create(Wallet, ledger, payment);
      });
      done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
      await Task.Delay(5); // distinct CreatedAt per payment: the planner drains oldest first
    }

    private async Task<(Guid Payment, string Intent)> Payment(decimal amount, string method)
    {
      var payment = Guid.NewGuid();
      var intent = $"int_{payment:N}";
      await using var seed = pg.Context();
      seed.Payments.Add(new PaymentData
      {
        Id = payment, WalletId = Wallet, CreatedAt = DateTime.UtcNow, LastUpdated = DateTime.UtcNow,
        ExternalReference = intent, Gateway = "Airwallex", Currency = "SGD", Status = "SUCCEEDED", CapturedAmount = amount,
        Method = method, CardBrand = method == "card" ? "visa" : null, CardLast4 = method == "card" ? "4242" : null,
        AdditionalData = JsonDocument.Parse("{}"), Statuses = new() { Statuses = [] },
      });
      await seed.SaveChangesAsync();
      return (payment, intent);
    }

    private static TransactionRecord DepositLedger(decimal amount) => new()
    {
      Name = "Synthetic deposit", Description = "Synthetic legacy live test", Type = TransactionType.Deposit,
      Amount = amount, From = Accounts.BunnyBooker.DisplayName, To = Accounts.Usable.DisplayName,
    };

    public async Task<string> Card(decimal amount)
    {
      var (payment, intent) = await Payment(amount, "card");
      await Credit(amount, DepositLedger(amount), payment);
      return intent;
    }

    // a funded top-up of any stored method (null = no method recorded), for the card-only pool tests
    // the top-up behind `intent` happened `days` ago: the payment row AND its ledger credit (the lot is born at the credit)
    public async Task Backdate(string intent, int days)
    {
      var at = DateTime.UtcNow.AddDays(-days);
      await Execute($"UPDATE \"Transactions\" SET \"CreatedAt\" = {at} WHERE \"PaymentId\" IN (SELECT \"Id\" FROM \"Payments\" WHERE \"ExternalReference\" = {intent})");
      await Execute($"UPDATE \"Payments\" SET \"CreatedAt\" = {at} WHERE \"ExternalReference\" = {intent}");
    }

    public async Task<string> Topup(decimal amount, string? method)
    {
      var (payment, intent) = await Payment(amount, method!);
      await Credit(amount, DepositLedger(amount), payment);
      return intent;
    }

    public async Task PayNowDeposit(decimal amount)
    {
      var (payment, _) = await Payment(amount, "pay_now");
      await Credit(amount, DepositLedger(amount), payment);
    }

    public Task Promo(decimal amount) => Credit(amount, Generator.Promotional(amount, "Synthetic promotional credit"), null);

    // a booking refund the replay cannot match to any booking: credited as an
    // Unknown-origin piece (its promo lineage, if any, is lost)
    public Task UnmatchedBookingRefund(decimal amount) => Credit(amount, new TransactionRecord
    {
      Name = "Booking refund", Description = "Synthetic refund for a booking with no recorded lineage", Type = TransactionType.BookingRefund,
      Amount = amount, From = Accounts.BookingReserve.DisplayName, To = Accounts.Usable.DisplayName,
    }, null);

    // an admin outflow: the replay collects it from the OLDEST pieces first
    public async Task Outflow(decimal amount)
    {
      var ledger = Generator.AdminOutflow(amount, "Synthetic outflow");
      await using var db = pg.Context();
      var done = await Manager(db).Start<TransactionPrincipal>(async () =>
      {
        var moved = await Wallets(db).Collect(Wallet, amount, new WalletMutation(ledger));
        if (moved.IsFailure()) return moved.FailureOrDefault()!;
        return await Txs(db).Create(Wallet, ledger);
      });
      done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
      await Task.Delay(5);
    }

    public async Task<WithdrawalPrincipal> CreateCard(decimal amount) => Ok(await Run(s => s.Create(User,
      new WithdrawalRecord { Amount = amount, Method = WithdrawalMethod.CardRefund, PayNowNumber = null })));

    public Task<Result<WithdrawalPrincipal>> CreatePayNow(decimal amount) => Run(s => s.Create(User,
      new WithdrawalRecord { Amount = amount, Method = WithdrawalMethod.PayNow, PayNowNumber = "+65-91234567", PayeeName = "Jane Tan" }));

    // A Pending legacy withdrawal exactly as an older zinc would have stored it
    // (no guard of today's create runs): reserve, ledger, row.
    public async Task<Guid> Seed(decimal amount, WithdrawalMethod method)
    {
      var record = new WithdrawalRecord
      {
        Amount = amount, Method = method,
        PayNowNumber = method == WithdrawalMethod.PayNow ? "+65-91234567" : null,
        PayeeName = method == WithdrawalMethod.PayNow ? "Jane Tan" : null,
      };
      var id = Guid.NewGuid();
      await using var db = pg.Context();
      var done = await Manager(db).Start<WithdrawalPrincipal>(async () =>
      {
        var ledger = Generator.CreateWithdrawalRequest(record) with { WithdrawalId = id };
        var reserved = await Wallets(db).PrepareWithdraw(Wallet, amount, new WalletMutation(ledger));
        if (reserved.IsFailure()) return reserved.FailureOrDefault()!;
        var tx = await Txs(db).Create(Wallet, ledger);
        if (tx.IsFailure()) return tx.FailureOrDefault()!;
        return await new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance).Create(Wallet, record, id);
      });
      done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
      return id;
    }

    public async Task<WithdrawalPrincipal> Read(Guid id)
    {
      await using var db = pg.Context();
      return (await new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance).Get(id, null)).Get()!.Principal;
    }

    public async Task<(decimal Usable, decimal WithdrawReserve)> Books()
    {
      await using var db = pg.Context();
      var w = await db.Wallets.AsNoTracking().SingleAsync(x => x.Id == Wallet);
      return (w.Usable, w.WithdrawReserve);
    }

    public async Task<List<WithdrawalRefundData>> Fragments(Guid id)
    {
      await using var db = pg.Context();
      return await db.Set<WithdrawalRefundData>().AsNoTracking().Where(f => f.WithdrawalId == id).OrderBy(f => f.RequestId).ToListAsync();
    }

    public async Task Execute(FormattableString sql)
    {
      await using var db = pg.Context();
      await db.Database.ExecuteSqlInterpolatedAsync(sql);
    }

    // a refund fragment already planned on the payment behind `intent` (what an older zinc left on a claimed withdrawal)
    public async Task PlanFragment(Guid withdrawalId, string intent, decimal amount, string requestId)
    {
      await using var db = pg.Context();
      var payment = await db.Payments.AsNoTracking().SingleAsync(p => p.ExternalReference == intent);
      db.WithdrawalRefunds.Add(new WithdrawalRefundData
      {
        Id = Guid.NewGuid(), WithdrawalId = withdrawalId, PaymentId = payment.Id, PaymentIntentId = intent,
        RequestId = requestId, Amount = amount, Status = 0, CreatedAt = DateTime.UtcNow,
      });
      await db.SaveChangesAsync();
    }

    public static WithdrawalPrincipal Ok(Result<WithdrawalPrincipal> r)
    {
      r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
      return r.Get();
    }
  }

  // one mailbox standing in for the renderer and the SMTP client of every scope of a rig
  private sealed class MailBox : IEmailRenderer, ISmtpClientFactory, ISmtpClient
  {
    public bool FailRender, FailSend;
    public List<string> Rendered { get; } = [];
    public List<SmtpEmailMessage> Messages { get; } = [];
    public string Mailbox => "transactional";
    public ISmtpClient Get(string mailbox) => this;
    public Task<Result<string>> RenderEmail(string id, object variables)
    {
      if (FailRender) return Task.FromResult<Result<string>>(new IOException("template render failed"));
      lock (Rendered) Rendered.Add(JsonSerializer.Serialize(variables, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
      return Task.FromResult<Result<string>>("<p>Refunded</p>");
    }
    public Task<Result<Unit>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
    {
      if (FailSend) return Task.FromResult<Result<Unit>>(new IOException("smtp down"));
      lock (Messages) Messages.Add(email);
      return Task.FromResult<Result<Unit>>(new Unit());
    }
  }

  private sealed class MailMonitor<T>(T value) : IOptionsMonitor<T>
  {
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
  }

  private async Task<Rig> NewRig(bool optIn = true, bool hasEmail = true)
  {
    await using var db = postgres.Context();
    var wallet = Guid.NewGuid();
    var user = $"legacy-{wallet:N}";
    db.Users.Add(new UserData { Id = user, Username = user, Email = hasEmail ? $"{user}@example.com" : null, EmailNotifications = optIn });
    db.Users.Add(new UserData { Id = $"admin-{wallet:N}", Username = $"admin-{wallet:N}" });
    db.Wallets.Add(new WalletData { Id = wallet, UserId = user });
    await db.SaveChangesAsync();
    return new Rig(postgres, wallet, user);
  }

  // True once `contender` is observed waiting on a PostgreSQL advisory lock;
  // false if it finished first (it never contended).
  private async Task<bool> BlockedOnAdvisoryLock(Task contender)
  {
    await using var db = postgres.Context();
    await using var monitor = new NpgsqlConnection(db.Database.GetConnectionString());
    await monitor.OpenAsync();
    for (var i = 0; i < 200; i++)
    {
      if (contender.IsCompleted) return false;
      await using var cmd = new NpgsqlCommand("SELECT count(*)::int FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND wait_event_type='Lock' AND query LIKE '%pg_advisory_lock%'", monitor);
      if ((int)(await cmd.ExecuteScalarAsync())! > 0) return true;
      await Task.Delay(50);
    }
    return false;
  }

  private static Result<T> Down<T>() => new HttpRequestException("synthetic gateway outage");

  private static string RefundId(Guid id, int attempt, int index) => LegGateway.RefundId($"{id}-{attempt}-{index}");

  // The send lock opens the scope's connection before any money transaction
  // starts; a failed transaction under it must still roll back every write.
  [LocalPostgresFact]
  public async Task A_failed_money_transaction_under_the_send_lock_still_rolls_back()
  {
    var rig = await NewRig();
    await using var db = postgres.Context();
    var ghost = $"ghost-{Guid.NewGuid():N}";
    await using (await new WithdrawalPayoutDeliveryRepository(db).Lock(Guid.NewGuid()))
    {
      var failed = await Rig.Manager(db).Start<int>(async () =>
      {
        db.Users.Add(new UserData { Id = ghost, Username = ghost });
        await db.SaveChangesAsync();
        return new InvalidOperationException("synthetic failure after a write");
      });
      failed.IsFailure().Should().BeTrue();
    }
    await using var verify = postgres.Context();
    (await verify.Users.AnyAsync(u => u.Id == ghost)).Should().BeFalse("the write must roll back with its transaction");
    _ = rig;
  }

  // ------------------------------------------------------------ #5 serialization

  [LocalPostgresFact]
  public async Task Two_concurrent_legacy_card_approves_send_each_refund_once()
  {
    var rig = await NewRig();
    await rig.Card(20);
    await rig.Card(30);
    var w = await rig.CreateCard(40); // net 39 -> fragments 20 + 19
    rig.UseListing();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var calls = 0;
    rig.Gateway.AsyncRefundBehavior = async request =>
    {
      if (Interlocked.Increment(ref calls) == 1) { entered.SetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
      rig.Gateway.Refunds[LegGateway.RefundId(request.RequestId)] = request;
      return new RefundConfirmation { Id = LegGateway.RefundId(request.RequestId) };
    };

    var a = Task.Run(() => rig.Run(s => s.Approve(w.Id)));
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
    var b = Task.Run(() => rig.Run(s => s.Approve(w.Id)));
    bool blocked;
    try { blocked = await BlockedOnAdvisoryLock(b); }
    finally { release.TrySetResult(); }
    await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(30));

    a.Result.IsSuccess().Should().BeTrue(a.Result.FailureOrDefault()?.ToString());
    rig.Gateway.RefundCalls.Select(r => r.RequestId).Should().OnlyHaveUniqueItems("a second approve must never re-send a refund that is already in flight");
    rig.Gateway.RefundCalls.Should().HaveCount(2);
    blocked.Should().BeTrue("the second approve must wait for the per-withdrawal send lock");
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Processing);
  }

  [LocalPostgresFact]
  public async Task Failed_planner_cannot_restore_pending_after_a_concurrent_approve_sent_refunds()
  {
    var rig = await NewRig();
    await rig.Card(50);
    var w = await rig.CreateCard(40);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var lists = 0;
    // approve A's pool read hangs, then fails; every later read succeeds
    rig.Gateway.ListRefundsAnswer = async intent =>
    {
      if (Interlocked.Increment(ref lists) == 1)
      {
        entered.SetResult();
        await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
        return Down<List<GatewayRefund>>();
      }
      return rig.Listing(intent);
    };

    var a = Task.Run(() => rig.Run(s => s.Approve(w.Id)));
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
    var b = Task.Run(() => rig.Run(s => s.Approve(w.Id)));
    bool blocked;
    try { blocked = await BlockedOnAdvisoryLock(b); }
    finally { release.TrySetResult(); }
    await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(30));
    a.Result.IsFailure().Should().BeTrue("A's pool could not be read");

    var cancel = await rig.Run(s => s.Cancel(w.Id, rig.User, "changed my mind"));
    var current = await rig.Read(w.Id);
    rig.Gateway.Refunds.Should().NotBeEmpty("approve B sent the refund");
    cancel.IsFailure().Should().BeTrue("a customer cancel must never restore a reserve whose refund is moving");
    current.Status.Status.Should().Be(WithdrawStatus.Processing);
    (await rig.Books()).Should().Be((10m, 40m));
    blocked.Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task Cancel_during_a_legacy_approve_is_refused_and_the_refund_is_sent_once()
  {
    var rig = await NewRig();
    await rig.Card(50);
    var w = await rig.CreateCard(40);
    rig.UseListing();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    rig.Gateway.AsyncRefundBehavior = async request =>
    {
      entered.TrySetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
      rig.Gateway.Refunds[LegGateway.RefundId(request.RequestId)] = request;
      return new RefundConfirmation { Id = LegGateway.RefundId(request.RequestId) };
    };
    var a = Task.Run(() => rig.Run(s => s.Approve(w.Id)));
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
    var cancel = Task.Run(() => rig.Run(s => s.Cancel(w.Id, rig.User, "changed my mind")));
    bool blocked;
    try { blocked = await BlockedOnAdvisoryLock(cancel); }
    finally { release.TrySetResult(); }
    await Task.WhenAll(a, cancel).WaitAsync(TimeSpan.FromSeconds(30));

    blocked.Should().BeTrue("the cancel must wait for the in-flight send");
    cancel.Result.IsFailure().Should().BeTrue();
    rig.Gateway.RefundCalls.Should().ContainSingle();
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Processing);
    (await rig.Books()).Should().Be((10m, 40m));
  }

  // ------------------------------------------------------------ #4 + #5 late response

  [LocalPostgresFact]
  public async Task Reject_waits_for_an_in_flight_refund_and_the_parked_approve_sends_nothing_more()
  {
    var rig = await NewRig();
    await rig.Card(10);
    await rig.Card(10);
    await rig.Card(30);
    var w = await rig.CreateCard(40); // net 39 -> 10 + 10 + 19
    rig.UseListing();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var calls = 0;
    rig.Gateway.AsyncRefundBehavior = async request =>
    {
      if (Interlocked.Increment(ref calls) == 2) { entered.SetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
      rig.Gateway.Refunds[LegGateway.RefundId(request.RequestId)] = request;
      return new RefundConfirmation { Id = LegGateway.RefundId(request.RequestId) };
    };
    var approve = Task.Run(() => rig.Run(s => s.Approve(w.Id)));
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)); // fragment 1's POST is in flight

    // the first refund fails at the gateway: its webhook parks the withdrawal
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Run(s => s.FailRefundFragment(w.Id, $"{w.Id}-1-0", RefundId(w.Id, 1, 0), "declined", 1)))
      .Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);

    var reject = Task.Run(() => rig.Run(s => s.Reject(w.Id, rig.Admin, "refund failed")));
    bool blocked;
    try { blocked = await BlockedOnAdvisoryLock(reject); }
    finally { release.TrySetResult(); }
    await Task.WhenAll(approve, reject).WaitAsync(TimeSpan.FromSeconds(30));

    reject.Result.IsFailure().Should().BeTrue("fragment 1's refund is live at the gateway");
    reject.Result.FailureOrDefault().Should().BeOfType<Domain.Exceptions.InvalidWithdrawalOperationException>();
    (await rig.Books()).Should().Be((10m, 40m), "the reserve stays held while a refund may still pay");
    rig.Gateway.RefundCalls.Select(r => r.RequestId).Should().NotContain($"{w.Id}-1-2",
      "a parked withdrawal must not send its remaining refunds");
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    blocked.Should().BeTrue();
  }

  // ------------------------------------------------------------ #4 reject proof

  [LocalPostgresFact]
  public async Task Reject_of_a_parked_card_withdrawal_with_a_settled_refund_is_refused()
  {
    var rig = await NewRig();
    await rig.Card(60);
    await rig.Card(40);
    var w = await rig.CreateCard(100); // net 97.50 -> 60 + 37.50
    rig.UseListing();
    Rig.Ok(await rig.Run(s => s.Approve(w.Id)));
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Settled;
    rig.Outcomes[RefundId(w.Id, 1, 1)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-0", RefundId(w.Id, 1, 0), 1, "74000000000000000000001")));
    Rig.Ok(await rig.Run(s => s.FailRefundFragment(w.Id, $"{w.Id}-1-1", RefundId(w.Id, 1, 1), "declined", 1)))
      .Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);

    var rejected = await rig.Run(s => s.Reject(w.Id, rig.Admin, "refund failed"));

    rejected.IsFailure().Should().BeTrue("SGD 60 already reached the card; releasing the whole reserve would pay twice");
    rejected.FailureOrDefault().Should().BeOfType<Domain.Exceptions.InvalidWithdrawalOperationException>();
    (await rig.Books()).Should().Be((0m, 100m));
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
  }

  [LocalPostgresFact]
  public async Task Reject_releases_a_parked_card_withdrawal_only_when_every_refund_is_proven_failed()
  {
    var rig = await NewRig();
    await rig.Card(60);
    await rig.Card(40);
    var w = await rig.CreateCard(100);
    rig.UseListing();
    Rig.Ok(await rig.Run(s => s.Approve(w.Id)));
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Run(s => s.FailRefundFragment(w.Id, $"{w.Id}-1-0", RefundId(w.Id, 1, 0), "declined", 1)));

    // fragment 1 is still live at the gateway: refused, nothing written
    (await rig.Run(s => s.Reject(w.Id, rig.Admin, "refund failed"))).IsFailure().Should().BeTrue();
    (await rig.Books()).Should().Be((0m, 100m));

    // gateway unavailable: refused
    rig.Outcomes[RefundId(w.Id, 1, 1)] = PayoutOutcome.Failed;
    rig.Gateway.ListRefundsAnswer = _ => Task.FromResult(Down<List<GatewayRefund>>());
    (await rig.Run(s => s.Reject(w.Id, rig.Admin, "refund failed"))).IsFailure().Should().BeTrue();
    (await rig.Books()).Should().Be((0m, 100m));

    // every refund proven failed: the exact reserve is released
    rig.UseListing();
    Rig.Ok(await rig.Run(s => s.Reject(w.Id, rig.Admin, "refund failed"))).Status.Status.Should().Be(WithdrawStatus.Rejected);
    (await rig.Books()).Should().Be((100m, 0m));
    (await rig.Fragments(w.Id)).Should().OnlyContain(f => f.Status == (byte)RefundFragmentStatus.Failed);
  }

  // ------------------------------------------------------------ #7 age + lost id

  private static Func<RefundRequest, Result<RefundConfirmation>> LostResponse(Rig rig) => request =>
  {
    // the gateway created the refund, but its response never arrived
    rig.Gateway.Refunds[LegGateway.RefundId(request.RequestId)] = request;
    return new HttpRequestException("synthetic timeout after create");
  };

  [LocalPostgresFact]
  public async Task Legacy_card_redrive_past_six_days_never_resends()
  {
    var rig = await NewRig();
    await rig.Card(50);
    var w = await rig.CreateCard(40);
    rig.UseListing();
    rig.Gateway.RefundBehavior = _ => new HttpRequestException("synthetic timeout");
    (await rig.Run(s => s.Approve(w.Id))).IsFailure().Should().BeTrue();
    rig.Gateway.RefundCalls.Should().ContainSingle();
    var old = DateTime.UtcNow.AddDays(-7);
    await rig.Execute($"UPDATE \"Withdrawals\" SET \"PayoutRequestedAt\" = {old} WHERE \"Id\" = {w.Id}");
    rig.Gateway.RefundBehavior = null;

    var redrive = await rig.Run(s => s.Approve(w.Id));

    redrive.IsFailure().Should().BeTrue();
    rig.Gateway.RefundCalls.Should().ContainSingle("past the idempotency window only reconciliation may act");
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Processing);
  }

  [LocalPostgresFact]
  public async Task Legacy_card_redrive_recovers_a_lost_refund_id_by_exact_listing_instead_of_resending()
  {
    var rig = await NewRig();
    await rig.Card(50);
    var w = await rig.CreateCard(40);
    rig.UseListing();
    rig.Gateway.RefundBehavior = LostResponse(rig);
    (await rig.Run(s => s.Approve(w.Id))).IsFailure().Should().BeTrue();
    rig.Gateway.RefundBehavior = null;

    var redrive = await rig.Run(s => s.Approve(w.Id));

    redrive.IsSuccess().Should().BeTrue(redrive.FailureOrDefault()?.ToString());
    rig.Gateway.RefundCalls.Should().ContainSingle("the lost refund is bound from the gateway's own list, never created again");
    (await rig.Fragments(w.Id)).Single().AirwallexRefundId.Should().Be(RefundId(w.Id, 1, 0));
    (await rig.Read(w.Id)).Payout!.ConfirmationNumber.Should().Be(RefundId(w.Id, 1, 0));
  }

  [LocalPostgresFact]
  public async Task Legacy_card_redrive_refuses_to_send_on_mismatched_or_unreadable_gateway_evidence()
  {
    var rig = await NewRig();
    var intent = await rig.Card(50);
    var w = await rig.CreateCard(40);
    rig.UseListing();
    rig.Gateway.RefundBehavior = _ => new HttpRequestException("synthetic timeout");
    (await rig.Run(s => s.Approve(w.Id))).IsFailure().Should().BeTrue();
    rig.Gateway.RefundBehavior = null;

    // the listing cannot be read: never resend blind
    rig.Gateway.ListRefundsAnswer = _ => Task.FromResult(Down<List<GatewayRefund>>());
    (await rig.Run(s => s.Approve(w.Id))).IsFailure().Should().BeTrue();
    rig.Gateway.RefundCalls.Should().ContainSingle();

    // the same request key exists with a different amount: ambiguous, never resend
    rig.Gateway.Refunds["rfd_odd"] = new RefundRequest { RequestId = $"{w.Id}-1-0", PaymentIntentId = intent, Amount = 1m };
    rig.UseListing();
    (await rig.Run(s => s.Approve(w.Id))).IsFailure().Should().BeTrue();
    rig.Gateway.RefundCalls.Should().ContainSingle();
    (await rig.Fragments(w.Id)).Single().AirwallexRefundId.Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task Reconcile_and_poke_recover_a_lost_legacy_refund_id_and_settle_it()
  {
    var rig = await NewRig();
    await rig.Card(50);
    var w = await rig.CreateCard(40);
    rig.UseListing();
    rig.Gateway.RefundBehavior = LostResponse(rig);
    (await rig.Run(s => s.Approve(w.Id))).IsFailure().Should().BeTrue();
    rig.Gateway.RefundBehavior = null;
    var old = DateTime.UtcNow.AddDays(-8);
    await rig.Execute($"UPDATE \"Withdrawals\" SET \"PayoutRequestedAt\" = {old} WHERE \"Id\" = {w.Id}");

    // in flight: the webhook poke binds the id without counting a strike
    // a single payout event naming a card withdrawal is still ignored
    (await rig.Run(s => s.Reconcile(w.Id, countInconclusive: false))).IsFailure().Should().BeTrue();
    Rig.Ok(await rig.Run(s => s.Reconcile(w.Id, countInconclusive: false, openPayoutSweep: true)));
    (await rig.Fragments(w.Id)).Single().AirwallexRefundId.Should().Be(RefundId(w.Id, 1, 0));
    (await rig.Read(w.Id)).Payout!.ReconcileAttempts.Should().Be(0);

    // settled: the sweep completes the withdrawal and collects the reserve once
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Settled;
    rig.Gateway.RefundStatuses[RefundId(w.Id, 1, 0)] = new RefundStatus
    {
      Outcome = PayoutOutcome.Settled, ConfirmationNumber = RefundId(w.Id, 1, 0), AcquirerReferenceNumber = "74000000000000000000001", GatewayStatus = "SETTLED",
    };
    Rig.Ok(await rig.Run(s => s.Reconcile(w.Id))).Status.Status.Should().Be(WithdrawStatus.Completed);
    (await rig.Books()).Should().Be((10m, 0m));
    rig.Gateway.RefundCalls.Should().ContainSingle();
  }

  // ------------------------------------------------------------ completion email (card refund)

  private const string AirwallexNote = "shows on your statement as AIRWALLEX";

  // a two-card withdrawal, approved, with every refund settled at the gateway; nothing delivered yet
  private async Task<(Rig Rig, WithdrawalPrincipal W)> ApprovedTwoCard(bool optIn = true, bool hasEmail = true)
  {
    var rig = await NewRig(optIn, hasEmail);
    rig.Emails = true;
    await rig.Card(60);
    await rig.Card(40);
    var w = await rig.CreateCard(100); // net 97.50 -> 60 + 37.50
    rig.UseListing();
    Rig.Ok(await rig.Run(s => s.Approve(w.Id)));
    foreach (var i in new[] { 0, 1 })
    {
      rig.Outcomes[RefundId(w.Id, 1, i)] = PayoutOutcome.Settled;
      rig.Gateway.RefundStatuses[RefundId(w.Id, 1, i)] = new RefundStatus
      {
        Outcome = PayoutOutcome.Settled, ConfirmationNumber = RefundId(w.Id, 1, i), AcquirerReferenceNumber = "74000000000000000000001", GatewayStatus = "SETTLED",
      };
    }
    return (rig, w);
  }

  [LocalPostgresFact]
  public async Task Webhook_settle_of_the_last_card_refund_emails_the_customer_once()
  {
    var (rig, w) = await ApprovedTwoCard();

    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-0", RefundId(w.Id, 1, 0), 1, "74000000000000000000001")));
    rig.Mail.Messages.Should().BeEmpty("a partial settlement completes nothing");
    var done = Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-1", RefundId(w.Id, 1, 1), 1, "74000000000000000000001")));
    done.Status.Status.Should().Be(WithdrawStatus.Completed);

    var mail = rig.Mail.Messages.Should().ContainSingle().Subject;
    mail.To.Should().Be($"{rig.User}@example.com");
    var vars = rig.Mail.Rendered.Should().ContainSingle().Subject;
    vars.Should().Contain("Visa •••• 4242").And.Contain("\"60.00\"").And.Contain("\"37.50\"").And.Contain(AirwallexNote)
      .And.Contain("\"fee\":\"2.50\"").And.Contain("\"total\":\"97.50\"").And.Contain("\"gross\":\"100.00\"");
    var row = await rig.Read(w.Id);
    row.PayoutEmailClaimedAt.Should().NotBeNull();
    row.CardRefundEmailDueAt.Should().NotBeNull();
    (await rig.Books()).Should().Be((0m, 0m));

    // the real select behind the old-style email carries each refund's ARN and settle time (the ARN hold starts at the last settle)
    var (_, check) = rig.Build();
    await using (check)
    {
      var settled = await new WithdrawalPayoutDeliveryRepository(check).SettledCardRefunds(w.Id, 1);
      settled.Should().HaveCount(2);
      settled.Should().OnlyContain(r => r.Arn == "74000000000000000000001" && r.SettledAt != null && r.SettledAt > DateTime.UtcNow.AddMinutes(-5));
    }

    // duplicate deliveries of either settled event, and a second reconcile, send nothing more
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-1", RefundId(w.Id, 1, 1), 1, "74000000000000000000001")));
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-0", RefundId(w.Id, 1, 0), 1, "74000000000000000000001")));
    (await rig.Run(s => s.Reconcile(w.Id))).IsFailure().Should().BeTrue("a Completed card withdrawal is not reconciled");
    rig.Mail.Messages.Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task Reconcile_that_settles_the_card_refunds_emails_the_customer_once()
  {
    var (rig, w) = await ApprovedTwoCard();

    Rig.Ok(await rig.Run(s => s.Reconcile(w.Id))).Status.Status.Should().Be(WithdrawStatus.Completed);

    rig.Mail.Messages.Should().ContainSingle();
    rig.Mail.Rendered.Single().Should().Contain(AirwallexNote).And.Contain("\"total\":\"97.50\"");
    // the webhooks that arrive after the sweep are duplicates
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-0", RefundId(w.Id, 1, 0), 1, "74000000000000000000001")));
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-1", RefundId(w.Id, 1, 1), 1, "74000000000000000000001")));
    rig.Mail.Messages.Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task Concurrent_duplicate_settles_send_one_email()
  {
    var (rig, w) = await ApprovedTwoCard();
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-0", RefundId(w.Id, 1, 0), 1, "74000000000000000000001")));

    // racing deliveries: the RepeatableRead write aborts the losers (the gateway redelivers them)
    await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
    {
      try { await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-1", RefundId(w.Id, 1, 1), 1, "74000000000000000000001")); }
      catch (InvalidOperationException) { /* serialization failure: this delivery lost the race */ }
    })));
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-1", RefundId(w.Id, 1, 1), 1, "74000000000000000000001")));

    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    rig.Mail.Messages.Should().ContainSingle();
    (await rig.Books()).Should().Be((0m, 0m));
  }

  [LocalPostgresFact]
  public async Task An_opted_out_or_addressless_customer_completes_without_an_email()
  {
    foreach (var (optIn, hasEmail) in new[] { (false, true), (true, false) })
    {
      var (rig, w) = await ApprovedTwoCard(optIn, hasEmail);
      Rig.Ok(await rig.Run(s => s.Reconcile(w.Id))).Status.Status.Should().Be(WithdrawStatus.Completed);
      rig.Mail.Messages.Should().BeEmpty();
      (await rig.Read(w.Id)).PayoutEmailClaimedAt.Should().BeNull();
      (await rig.Books()).Should().Be((0m, 0m));
    }
  }

  [LocalPostgresFact]
  public async Task An_email_failure_never_rolls_back_the_completion()
  {
    var (rig, w) = await ApprovedTwoCard();
    rig.Mail.FailSend = true;

    var done = Rig.Ok(await rig.Run(s => s.Reconcile(w.Id)));

    done.Status.Status.Should().Be(WithdrawStatus.Completed);
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    (await rig.Books()).Should().Be((0m, 0m), "the reserve is collected whatever the mail server does");
    (await rig.Fragments(w.Id)).Should().OnlyContain(f => f.Status == (byte)RefundFragmentStatus.Settled);
    rig.Mail.Messages.Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task A_template_failure_leaves_the_claim_free_and_a_redelivered_settle_retries_once()
  {
    var (rig, w) = await ApprovedTwoCard();
    rig.Mail.FailRender = true;
    Rig.Ok(await rig.Run(s => s.Reconcile(w.Id))).Status.Status.Should().Be(WithdrawStatus.Completed);
    rig.Mail.Messages.Should().BeEmpty();
    (await rig.Read(w.Id)).PayoutEmailClaimedAt.Should().BeNull();

    rig.Mail.FailRender = false;
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-1", RefundId(w.Id, 1, 1), 1, "74000000000000000000001")));
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-1", RefundId(w.Id, 1, 1), 1, "74000000000000000000001")));

    rig.Mail.Messages.Should().ContainSingle();
    (await rig.Books()).Should().Be((0m, 0m));
  }

  [LocalPostgresFact]
  public async Task A_card_withdrawal_completed_before_the_deploy_is_never_emailed_by_anything()
  {
    var (rig, w) = await ApprovedTwoCard();
    rig.Emails = false; // complete it as the previous release did: no email, no marker owed
    Rig.Ok(await rig.Run(s => s.Reconcile(w.Id))).Status.Status.Should().Be(WithdrawStatus.Completed);
    await rig.Execute($"UPDATE \"Withdrawals\" SET \"CardRefundEmailDueAt\" = NULL WHERE \"Id\" = {w.Id}");
    rig.Emails = true;
    rig.Mail.Messages.Clear();

    // duplicate settled webhooks, a reconcile, the admin regenerate endpoint, a direct delivery and a raw claim
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-1", RefundId(w.Id, 1, 1), 1, "74000000000000000000001")));
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-0", RefundId(w.Id, 1, 0), 1, "74000000000000000000001")));
    (await rig.Run(s => s.Reconcile(w.Id))).IsFailure().Should().BeTrue();
    var (svc, db) = rig.Build();
    await using (db)
    {
      var effects = new WithdrawalSettlementEffects(new WithdrawalPayoutDeliveryRepository(db), rig.Gateway, new PayNowPayoutReceipt(),
        new WithdrawalCompletedEmail(rig.Mail, rig.Mail, new MailMonitor<DomainOptions>(new())), new MailMonitor<WithdrawalOption>(new()),
        NullLogger<WithdrawalSettlementEffects>.Instance,
        new WithdrawalEmailService(rig.Mail, rig.Mail, new MailMonitor<DomainOptions>(new()), new WithdrawalEmailClaimRepository(db)));
      (await effects.Regenerate(w.Id)).IsFailure().Should().BeTrue();
      await effects.TryDeliver(w.Id);
      (await new WithdrawalEmailClaimRepository(db).Claim(w.Id, WithdrawalEmailKind.Completed) != null).Should().BeFalse();
    }

    rig.Mail.Messages.Should().BeEmpty();
    rig.Mail.Rendered.Should().BeEmpty();
    var row = await rig.Read(w.Id);
    row.PayoutEmailClaimedAt.Should().BeNull();
    row.CardRefundEmailDueAt.Should().BeNull();
    (await rig.Books()).Should().Be((0m, 0m), "and none of it moved money again");
  }

  [LocalPostgresFact]
  public async Task PayNow_completion_never_stamps_the_card_marker()
  {
    var rig = await NewRig();
    await rig.PayNowDeposit(50);
    var w = Rig.Ok(await rig.CreatePayNow(50));
    Rig.Ok(await rig.Run(s => s.Approve(w.Id)));
    Rig.Ok(await rig.Run(s => s.CompletePayout(w.Id, LegGateway.TransferId($"{w.Id}-1"), 1)));

    (await rig.Read(w.Id)).CardRefundEmailDueAt.Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task Reconcile_recovers_a_lost_refund_id_whose_response_never_arrived()
  {
    var rig = await NewRig();
    await rig.Card(50);
    var w = await rig.CreateCard(40);
    rig.UseListing();
    rig.Gateway.RefundBehavior = LostResponse(rig);
    (await rig.Run(s => s.Approve(w.Id))).IsFailure().Should().BeTrue();
    rig.Gateway.RefundBehavior = null;
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;

    // the gateway lists the lost refund as failed: it is bound and parked for a human
    Rig.Ok(await rig.Run(s => s.Reconcile(w.Id))).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    var fragment = (await rig.Fragments(w.Id)).Single();
    fragment.AirwallexRefundId.Should().Be(RefundId(w.Id, 1, 0));
    fragment.Status.Should().Be((byte)RefundFragmentStatus.Failed);
  }

  // ------------------------------------------------------------ #8 promotional money

  [LocalPostgresFact]
  public async Task Legacy_paynow_create_refuses_promotional_money_with_pieces_off()
  {
    var rig = await NewRig();
    await rig.PayNowDeposit(50);
    await rig.Promo(10);
    (await rig.Books()).Should().Be((60m, 0m));

    (await rig.CreatePayNow(60)).IsFailure().Should().BeTrue("SGD 10 of the balance is promotional credit");
    (await rig.Books()).Should().Be((60m, 0m));
    (await rig.CreatePayNow(50.01m)).IsFailure().Should().BeTrue();
    Rig.Ok(await rig.CreatePayNow(50));
    (await rig.Books()).Should().Be((10m, 50m));
    (await rig.CreatePayNow(1)).IsFailure().Should().BeTrue("the remaining SGD 10 is the promotional credit");
  }

  [LocalPostgresFact]
  public async Task Legacy_approve_never_pays_a_promo_backed_reserve_created_before_the_guard()
  {
    var rig = await NewRig();
    await rig.PayNowDeposit(50);
    await rig.Promo(10);
    var id = await rig.Seed(60, WithdrawalMethod.PayNow);

    var approved = await rig.Run(s => s.Approve(id));

    approved.IsFailure().Should().BeTrue();
    rig.Gateway.PayoutCalls.Should().BeEmpty("promotional credit must never leave as money");
    (await rig.Read(id)).Status.Status.Should().Be(WithdrawStatus.Pending);
    (await rig.Books()).Should().Be((0m, 60m));

    // a reserve the non-promotional money covers is approved normally
    var rig2 = await NewRig();
    await rig2.PayNowDeposit(50);
    await rig2.Promo(10);
    var ok = await rig2.Seed(50, WithdrawalMethod.PayNow);
    Rig.Ok(await rig2.Run(s => s.Approve(ok)));
    rig2.Gateway.PayoutCalls.Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task Legacy_funding_reads_promotional_provenance_of_a_recorded_reserve()
  {
    var rig = await NewRig();
    await rig.PayNowDeposit(50);
    await rig.Promo(10);
    var id = await rig.Seed(20, WithdrawalMethod.PayNow);
    await using var db = postgres.Context();
    var repo = new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance);

    // pieces off: a clean ledger replay says SGD 10 promo is still held; no per-reserve provenance
    var replayed = (await repo.LegacyFunding(rig.Wallet, id)).Get();
    replayed.Should().Be(new LegacyFunding(10m, 40m, 20m, null, true));
    LegacyPromoRule.CanApprove(replayed).Should().BeTrue();

    // pieces recorded this reserve's lots: SGD 5 came from a promotional lot
    var promoLot = Guid.NewGuid();
    var cashLot = Guid.NewGuid();
    var request = await db.Transactions.AsNoTracking().SingleAsync(t => t.WithdrawalId == id);
    db.WalletLots.AddRange(
      new App.Modules.Wallets.Data.Lots.WalletLotData { Id = promoLot, WalletId = rig.Wallet, Source = (short)Domain.Wallet.Lots.LotSource.Promo, CreatedAt = DateTime.UtcNow, Original = 10, Usable = 5, WithdrawReserve = 5 },
      new App.Modules.Wallets.Data.Lots.WalletLotData { Id = cashLot, WalletId = rig.Wallet, Source = (short)Domain.Wallet.Lots.LotSource.PayNow, CreatedAt = DateTime.UtcNow, Original = 50, Usable = 35, WithdrawReserve = 15 });
    db.LotMovements.AddRange(
      new App.Modules.Wallets.Data.Lots.LotMovementData { Id = Guid.NewGuid(), LotId = promoLot, TransactionId = request.Id, FromContainer = 0, ToContainer = (short)Domain.Wallet.Lots.LotContainer.WithdrawReserve, Amount = 5 },
      new App.Modules.Wallets.Data.Lots.LotMovementData { Id = Guid.NewGuid(), LotId = cashLot, TransactionId = request.Id, FromContainer = 0, ToContainer = (short)Domain.Wallet.Lots.LotContainer.WithdrawReserve, Amount = 15 });
    await db.SaveChangesAsync();

    var known = (await repo.LegacyFunding(rig.Wallet, id)).Get();
    known.ReservedFromPromo.Should().Be(5m);
    LegacyPromoRule.CanApprove(known).Should().BeFalse();
  }

  [LocalPostgresFact]
  public async Task Legacy_create_allows_cash_once_the_replay_shows_the_promo_was_spent()
  {
    var rig = await NewRig();
    await rig.Promo(10);           // oldest piece
    await rig.PayNowDeposit(50);
    await rig.Outflow(10);         // collected oldest-first: the promo is gone
    (await rig.Books()).Should().Be((50m, 0m));

    Rig.Ok(await rig.CreatePayNow(50));
    (await rig.Books()).Should().Be((0m, 50m));
  }

  // a signup promo OLDER than the cash must not block withdrawing the cash
  [LocalPostgresFact]
  public async Task Legacy_withdrawal_of_cash_beside_an_older_unspent_promo_is_created_and_approved()
  {
    var rig = await NewRig();
    await rig.Promo(10);
    await rig.PayNowDeposit(50);

    (await rig.CreatePayNow(50.01m)).IsFailure().Should().BeTrue();
    var w = Rig.Ok(await rig.CreatePayNow(50));
    (await rig.CreatePayNow(1)).IsFailure().Should().BeTrue("the SGD 10 left is the promotional credit");
    Rig.Ok(await rig.Run(s => s.Approve(w.Id)));
    rig.Gateway.PayoutCalls.Should().ContainSingle();
    (await rig.Books()).Should().Be((10m, 50m));
  }

  // the replay attributes a historical payout oldest-first, promo included:
  // that promo is gone as money, so it must keep counting — never withdrawn
  // a second time as the cash it displaced
  [LocalPostgresFact]
  public async Task Promo_a_past_withdrawal_carried_out_still_blocks_the_cash_it_displaced()
  {
    var rig = await NewRig();
    await rig.Promo(10);
    await rig.PayNowDeposit(50);
    var w = Rig.Ok(await rig.CreatePayNow(50));
    Rig.Ok(await rig.Run(s => s.Approve(w.Id)));
    Rig.Ok(await rig.Run(s => s.CompletePayout(w.Id, LegGateway.TransferId($"{w.Id}-1"), 1)));
    (await rig.Books()).Should().Be((10m, 0m));

    (await rig.CreatePayNow(10)).IsFailure().Should().BeTrue("SGD 50 of cash was already paid out; the SGD 10 left is promo");
    (await rig.CreatePayNow(0.01m)).IsFailure().Should().BeTrue();
  }

  // a replay that had to guess (an unmatched reversal became an Unknown piece)
  // never reduces the promo still owed: the lifetime total applies
  [LocalPostgresFact]
  public async Task Legacy_create_ignores_a_replay_with_an_unmatched_reversal()
  {
    var rig = await NewRig();
    await rig.Promo(10);
    await rig.PayNowDeposit(50);
    await rig.Outflow(10);               // a clean replay would say the promo is spent
    await rig.UnmatchedBookingRefund(10); // ...but this credit's lineage is unknown
    (await rig.Books()).Should().Be((60m, 0m));

    (await rig.CreatePayNow(50.01m)).IsFailure().Should().BeTrue("lifetime promo SGD 10 still counts: 60 - 10");
    Rig.Ok(await rig.CreatePayNow(50));
  }

  [LocalPostgresFact]
  public async Task Legacy_create_falls_back_to_the_conservative_rule_when_the_replay_does_not_match()
  {
    var rig = await NewRig();
    await rig.Promo(10);
    await rig.PayNowDeposit(50);
    await rig.Outflow(10);
    // drift: the wallet no longer equals its ledger, so provenance is unknown
    await rig.Execute($"UPDATE \"Wallets\" SET \"Usable\" = 51 WHERE \"Id\" = {rig.Wallet}");

    (await rig.CreatePayNow(41.01m)).IsFailure().Should().BeTrue("promo assumed still held: 51 - 10");
    Rig.Ok(await rig.CreatePayNow(41));
  }

  [LocalPostgresFact]
  public async Task A_webhook_poke_never_waits_for_an_in_flight_send()
  {
    var rig = await NewRig();
    await rig.Card(50);
    var w = await rig.CreateCard(40);
    rig.UseListing();
    rig.Gateway.RefundBehavior = LostResponse(rig);
    (await rig.Run(s => s.Approve(w.Id))).IsFailure().Should().BeTrue();
    rig.Gateway.RefundBehavior = null;

    // another request holds the send lock: the poke skips instead of blocking
    await using (var db = postgres.Context())
    await using (await new WithdrawalPayoutDeliveryRepository(db).Lock(w.Id))
    {
      var poke = rig.Run(s => s.Reconcile(w.Id, countInconclusive: false, openPayoutSweep: true));
      (await poke.WaitAsync(TimeSpan.FromSeconds(10))).IsSuccess().Should().BeTrue();
      (await rig.Fragments(w.Id)).Single().AirwallexRefundId.Should().BeNull("nothing is bound without the lock");
    }

    Rig.Ok(await rig.Run(s => s.Reconcile(w.Id, countInconclusive: false, openPayoutSweep: true)));
    (await rig.Fragments(w.Id)).Single().AirwallexRefundId.Should().Be(RefundId(w.Id, 1, 0));
    (await rig.Read(w.Id)).Payout!.GatewayCheckedAt.Should().NotBeNull("the sweep rotates by the last look");
  }
}
