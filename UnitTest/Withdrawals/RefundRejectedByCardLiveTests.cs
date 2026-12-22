using System.Text.Json;
using App.Modules.Payments.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Domain.Audit;
using UnitTest.Admin;
using UnitTest.Wallets;
using UnitTest.Withdrawals.Pieces;

namespace UnitTest.Withdrawals;

// "Refund rejected by card" on a throwaway Unix-socket PostgreSQL (opt-in:
// ZINC_TEST_POSTGRES_BIN), LEGACY flow with App:WalletPiecesEnabled OFF and
// PayNowMode.FallbackOnly as on production. Real repositories, transactions,
// advisory lock, refusal table and email claim; only the gateways, renderer and
// SMTP are fakes. Synthetic rows only.
public partial class RefundRejectedByCardLiveTests(WalletPiecesLivePostgres postgres) : IClassFixture<WalletPiecesLivePostgres>
{
  private static readonly TransactionGenerator Generator = new();

  private sealed class Rig(WalletPiecesLivePostgres pg, Guid wallet, string user)
  {
    public Guid Wallet { get; } = wallet;
    public string User { get; } = user;
    public string Admin => $"admin-{Wallet:N}";
    public LegGateway Gateway { get; } = new();
    // gateway-side outcome of a refund id, for BOTH the listing and a fresh GET; absent = in flight
    public Dictionary<string, PayoutOutcome> Outcomes { get; } = [];
    // what a fresh GET of a refund answers, when it must differ from the listing
    public Func<string, Result<RefundStatus>?>? GetOverride { get; set; }
    public WithdrawalSettingsRecord Settings { get; set; } = new() { CardRefundEnabled = true, PayNowMode = PayNowMode.FallbackOnly, SweepEnabled = false };
    public Smtp Mail { get; } = new();
    // false = an older zinc without this feature (no refusals, no auto-return)
    public bool Feature { get; set; } = true;
    // who the audit trail believes is acting (a webhook: the service itself)
    public TestAuditActor Actor { get; } = new() { Id = "system", Kind = AdminAuditActorKinds.System };
    public IAdminAuditLog? AuditOverride { get; set; }

    private static IOptions<AppOption> Off => Options.Create(new AppOption { WalletPiecesEnabled = false });
    public static WalletRepository Wallets(MainDbContext db) => new(db, NullLogger<WalletRepository>.Instance, Off);
    public static TransactionRepository Txs(MainDbContext db) => new(db, NullLogger<TransactionRepository>.Instance);
    public static App.Modules.System.TransactionManager Manager(MainDbContext db) =>
      new(NullLogger<App.Modules.System.TransactionManager>.Instance, db, Off);

    public WithdrawalService Build(MainDbContext db)
    {
      var withdrawals = new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance);
      var refusals = new CardRefundRefusalRepository(db, NullLogger<CardRefundRefusalRepository>.Instance);
      var emails = new WithdrawalEmailService(Mail, new Renderer(), new Monitor<DomainOptions>(new()), new WithdrawalEmailClaimRepository(db));
      var notifier = new CardRefusalNotifier(withdrawals, refusals, emails, db, NullLogger<CardRefusalNotifier>.Instance);
      return new WithdrawalService(
        withdrawals, Wallets(db), Txs(db), Generator, Gateway,
        Manager(db), new App.Modules.Withdrawals.FeeCalculator(new FakeFees(PieceFixtures.TwoAndHalf)), Gateway,
        new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance), Gateway, new LegSettings(() => Settings),
        new PayNowRoomReader(db, NullLogger<WithdrawalRepository>.Instance, NullLogger<WithdrawalRefundRepository>.Instance),
        payoutLock: new WithdrawalPayoutDeliveryRepository(db),
        refusals: Feature ? refusals : null,
        refusalNotifier: Feature ? notifier : null,
        audit: AuditOverride ?? AdminAuditKit.Log(db, Actor));
    }

    public async Task<Result<T>> Run<T>(Func<WithdrawalService, Task<Result<T>>> call)
    {
      await using var db = pg.Context();
      return await call(Build(db));
    }

    public List<GatewayRefund> Listing(string intent) => Gateway.Refunds.Where(r => r.Value.PaymentIntentId == intent)
      .Select(r => new GatewayRefund
      {
        Id = r.Key, PaymentIntentId = intent, Amount = r.Value.Amount,
        Outcome = Outcomes.TryGetValue(r.Key, out var o) ? o : PayoutOutcome.InFlight,
        AcquirerReferenceNumber = null, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, RequestId = r.Value.RequestId,
      }).ToList();

    public void UseGateway()
    {
      Gateway.ListRefundsAnswer = intent => Task.FromResult<Result<List<GatewayRefund>>>(Listing(intent));
      Gateway.RefundStatusAnswer = id =>
      {
        if (GetOverride?.Invoke(id) is { } forced) return Task.FromResult(forced);
        var outcome = Outcomes.TryGetValue(id, out var o) ? o : PayoutOutcome.InFlight;
        var request = Gateway.Refunds.TryGetValue(id, out var r) ? r : null;
        return Task.FromResult<Result<RefundStatus>>(new RefundStatus
        {
          Outcome = outcome, ConfirmationNumber = id, AcquirerReferenceNumber = null,
          GatewayStatus = outcome switch { PayoutOutcome.Failed => "FAILED", PayoutOutcome.Settled => "SETTLED", _ => "ACCEPTED" },
          RequestId = request?.RequestId, PaymentIntentId = request?.PaymentIntentId, Amount = request?.Amount,
        });
      };
    }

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

    public async Task<string> Card(decimal amount)
    {
      var payment = Guid.NewGuid();
      var intent = $"int_{payment:N}";
      await using (var seed = pg.Context())
      {
        seed.Payments.Add(new PaymentData
        {
          Id = payment, WalletId = Wallet, CreatedAt = DateTime.UtcNow, LastUpdated = DateTime.UtcNow,
          ExternalReference = intent, Gateway = "Airwallex", Currency = "SGD", Status = "SUCCEEDED", CapturedAmount = amount,
          Method = "card", CardBrand = "visa", CardLast4 = "4242",
          AdditionalData = JsonDocument.Parse("{}"), Statuses = new() { Statuses = [] },
        });
        await seed.SaveChangesAsync();
      }
      await Credit(amount, new TransactionRecord
      {
        Name = "Synthetic deposit", Description = "Synthetic refund-rejected live test", Type = TransactionType.Deposit,
        Amount = amount, From = Accounts.BunnyBooker.DisplayName, To = Accounts.Usable.DisplayName,
      }, payment);
      return intent;
    }

    // money leaving Usable for good (an admin outflow, like a spend)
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

    public Task<Result<WithdrawalPrincipal>> Fail(Guid id, int index, int attempt = 1) => Run(s =>
      s.FailRefundFragment(id, $"{id}-{attempt}-{index}", RefundId(id, attempt, index), "declined", attempt));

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

    public async Task<List<TransactionData>> Ledger(TransactionType type)
    {
      await using var db = pg.Context();
      return await db.Transactions.AsNoTracking().Where(t => t.WalletId == Wallet && t.TransactionType == (short)type).ToListAsync();
    }

    public async Task<List<CardRefundRefusalData>> Refusals()
    {
      await using var db = pg.Context();
      return await db.CardRefundRefusals.AsNoTracking().Where(r => r.WalletId == Wallet).OrderBy(r => r.ProvenAt).ToListAsync();
    }

    public async Task<List<WithdrawalRefundData>> Fragments(Guid id)
    {
      await using var db = pg.Context();
      return await db.WithdrawalRefunds.AsNoTracking().Where(f => f.WithdrawalId == id).OrderBy(f => f.RequestId).ToListAsync();
    }

    public async Task<List<App.Modules.Admin.Data.AdminAuditEventData>> Audit(Guid withdrawalId)
    {
      await using var db = pg.Context();
      return await AdminAuditKit.Rows(db, q => q.Where(x => x.WithdrawalId == withdrawalId));
    }

    public async Task<decimal> Pool() => (await Run(s => s.RefundablePool(User))).Get();
    public async Task<decimal> PayNowable() => (await Run(s => s.RefundRejectedByCard(User))).Get();

    // a redelivered failure event for a withdrawal that is already decided: the
    // webhook ingress logs and acknowledges a stale event, nothing moves
    public static void Redelivered(Result<WithdrawalPrincipal> r) =>
      (r.IsSuccess() || r.FailureOrDefault() is Domain.Exceptions.StalePayoutEventException)
        .Should().BeTrue(r.FailureOrDefault()?.ToString());

    public static T Ok<T>(Result<T> r)
    {
      r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
      return r.Get();
    }
  }

  private async Task<Rig> NewRig(bool emailNotifications = true)
  {
    await using var db = postgres.Context();
    var wallet = Guid.NewGuid();
    var user = $"refused-{wallet:N}";
    db.Users.Add(new UserData { Id = user, Username = user, Email = $"{user}@example.invalid", EmailNotifications = emailNotifications });
    db.Users.Add(new UserData { Id = $"admin-{wallet:N}", Username = $"admin-{wallet:N}" });
    db.Wallets.Add(new WalletData { Id = wallet, UserId = user });
    await db.SaveChangesAsync();
    var rig = new Rig(postgres, wallet, user);
    rig.UseGateway();
    return rig;
  }

  private static string RefundId(Guid id, int attempt, int index) => LegGateway.RefundId($"{id}-{attempt}-{index}");

  // A sent, approved card withdrawal: its refunds are live at the gateway
  private static async Task<WithdrawalPrincipal> Sent(Rig rig, decimal amount)
  {
    var w = await rig.CreateCard(amount);
    Rig.Ok(await rig.Run(s => s.Approve(w.Id)));
    return w;
  }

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

  // ------------------------------------------------------------ auto-return

  [LocalPostgresFact]
  public async Task A_refused_card_refund_returns_the_whole_reserve_once_with_a_named_ledger_and_a_customer_note()
  {
    var rig = await NewRig();
    var a = await rig.Card(10);
    var w = await Sent(rig, 4);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;

    var done = Rig.Ok(await rig.Fail(w.Id, 0));

    done.Status.Status.Should().Be(WithdrawStatus.Rejected);
    done.Complete!.Note.Should().Contain("refund to your card could not be completed").And.Contain("SGD 4.00").And.Contain("PayNow");
    done.Complete.CompleterId.Should().BeNull("zinc decided it, not an admin");
    (await rig.Books()).Should().Be((10m, 0m));
    var rejected = (await rig.Ledger(TransactionType.WithdrawRejected)).Should().ContainSingle().Subject;
    rejected.Name.Should().Be("Refund rejected by card");
    rejected.Amount.Should().Be(4m);
    rejected.WithdrawalId.Should().Be(w.Id);
    var fragment = (await rig.Fragments(w.Id)).Single();
    fragment.Status.Should().Be((byte)RefundFragmentStatus.Failed);
    var audit = await rig.Audit(w.Id);
    var returnedRow = audit.Should().ContainSingle(a => a.Type == AdminAuditTypes.WithdrawalRefundRejectedByCard).Subject;
    (returnedRow.ActorKind, returnedRow.Direction, returnedRow.Amount, returnedRow.LedgerTransactionId)
      .Should().Be((AdminAuditActorKinds.System, AdminAuditDirections.Credit, 4m, rejected.Id));
    audit.Should().ContainSingle(a => a.Type == AdminAuditTypes.WithdrawalCardRefundRefusal);
    var refusal = (await rig.Refusals()).Should().ContainSingle().Subject;
    (refusal.PaymentIntentId, refusal.GatewayRefundId, refusal.Amount, refusal.ReturnedAmount, refusal.Source, refusal.WithdrawalId, refusal.FragmentId)
      .Should().Be((a, RefundId(w.Id, 1, 0), fragment.Amount, 4m, CardRefundRefusalSource.Auto, w.Id, fragment.Id));

    // redelivery of the same webhook: nothing more moves
    Rig.Redelivered(await rig.Fail(w.Id, 0));
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Rejected);
    (await rig.Books()).Should().Be((10m, 0m));
    (await rig.Ledger(TransactionType.WithdrawRejected)).Should().ContainSingle();
    (await rig.Refusals()).Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task The_reconcile_sweep_that_finds_the_refusal_returns_the_money()
  {
    var rig = await NewRig();
    await rig.Card(10);
    var w = await Sent(rig, 4);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;

    Rig.Ok(await rig.Run(s => s.Reconcile(w.Id))).Status.Status.Should().Be(WithdrawStatus.Rejected);

    (await rig.Books()).Should().Be((10m, 0m));
    (await rig.Refusals()).Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task Webhook_reconcile_and_admin_reject_racing_release_the_reserve_exactly_once()
  {
    var rig = await NewRig();
    await rig.Card(30);
    var w = await Sent(rig, 20);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    // parked by the refund failure, but the proof could not be read yet, so
    // the admin reject is a legal contender
    rig.GetOverride = _ => new HttpRequestException("synthetic gateway outage");
    Rig.Ok(await rig.Fail(w.Id, 0)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    rig.GetOverride = null;

    var racers = new[]
    {
      Task.Run(() => rig.Fail(w.Id, 0)),
      Task.Run(() => rig.Run(s => s.Reconcile(w.Id))),
      Task.Run(() => rig.Run(s => s.Reject(w.Id, rig.Admin, "refund failed"))),
      Task.Run(() => rig.Run(s => s.Reconcile(w.Id))),
    };
    await Task.WhenAll(racers).WaitAsync(TimeSpan.FromSeconds(60));

    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Rejected);
    (await rig.Books()).Should().Be((30m, 0m), "the reserve goes back to the wallet exactly once");
    (await rig.Ledger(TransactionType.WithdrawRejected)).Should().ContainSingle();
    (await rig.Refusals()).Count.Should().BeLessThanOrEqualTo(1);
  }

  [LocalPostgresFact]
  public async Task An_unproven_refusal_keeps_the_withdrawal_parked_until_a_reconcile_proves_it()
  {
    var rig = await NewRig();
    await rig.Card(10);
    var w = await Sent(rig, 4);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    // the webhook says failed, but the fresh GET cannot be read
    rig.GetOverride = _ => new HttpRequestException("synthetic gateway outage");

    Rig.Ok(await rig.Fail(w.Id, 0)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    (await rig.Books()).Should().Be((6m, 4m));
    (await rig.Refusals()).Should().BeEmpty();
    rig.Mail.Messages.Should().BeEmpty();

    // the GET answers, but not FAILED: still parked, the reason is surfaced
    rig.GetOverride = id => new RefundStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = id, AcquirerReferenceNumber = null, GatewayStatus = "ACCEPTED" };
    var stillParked = await rig.Run(s => s.Reconcile(w.Id));
    stillParked.IsFailure().Should().BeTrue();
    stillParked.FailureOrDefault()!.Message.Should().Contain("not proven refused");
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    (await rig.Books()).Should().Be((6m, 4m));

    // the gateway answers FAILED: the admin / sweep reconcile returns it
    rig.GetOverride = null;
    Rig.Ok(await rig.Run(s => s.Reconcile(w.Id))).Status.Status.Should().Be(WithdrawStatus.Rejected);
    (await rig.Books()).Should().Be((10m, 0m));
  }

  [LocalPostgresFact]
  public async Task An_audit_trail_that_cannot_be_written_rolls_the_auto_return_back()
  {
    var rig = await NewRig();
    await rig.Card(10);
    var w = await Sent(rig, 4);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    rig.AuditOverride = new FailingAuditLog();

    Rig.Ok(await rig.Fail(w.Id, 0)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    (await rig.Books()).Should().Be((6m, 4m));
    (await rig.Refusals()).Should().BeEmpty();
    (await rig.Ledger(TransactionType.WithdrawRejected)).Should().BeEmpty();

    rig.AuditOverride = null;
    Rig.Ok(await rig.Run(s => s.Reconcile(w.Id))).Status.Status.Should().Be(WithdrawStatus.Rejected);
    (await rig.Books()).Should().Be((10m, 0m));
  }

  [LocalPostgresFact]
  public async Task A_row_parked_before_this_feature_is_never_auto_returned()
  {
    var rig = await NewRig();
    await rig.Card(10);
    rig.Feature = false;
    var w = await Sent(rig, 4);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Fail(w.Id, 0)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    rig.Feature = true;

    // a redelivered failure webhook and an admin reconcile leave it to the human
    // (who may already be paying it out by hand)
    Rig.Ok(await rig.Fail(w.Id, 0)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    var reconcile = await rig.Run(s => s.Reconcile(w.Id));
    reconcile.IsFailure().Should().BeTrue();
    reconcile.FailureOrDefault()!.Message.Should().Contain("not parked by a refund failure");
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    (await rig.Books()).Should().Be((6m, 4m));
    (await rig.Refusals()).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task A_partly_settled_card_withdrawal_stays_parked_for_a_human()
  {
    var rig = await NewRig();
    await rig.Card(60);
    await rig.Card(40);
    var w = await Sent(rig, 100); // net 97.50 -> 60 + 37.50
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Settled;
    rig.Outcomes[RefundId(w.Id, 1, 1)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-0", RefundId(w.Id, 1, 0), 1)));

    Rig.Ok(await rig.Fail(w.Id, 1)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);

    (await rig.Books()).Should().Be((0m, 100m));
    (await rig.Refusals()).Should().BeEmpty();
    (await rig.Ledger(TransactionType.WithdrawRejected)).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task A_sibling_refund_still_in_flight_keeps_it_parked_and_its_later_refusal_returns_it_once()
  {
    var rig = await NewRig();
    await rig.Card(60);
    await rig.Card(40);
    var w = await Sent(rig, 100);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;

    Rig.Ok(await rig.Fail(w.Id, 0)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    (await rig.Books()).Should().Be((0m, 100m), "fragment 1 is still live at the gateway");

    rig.Outcomes[RefundId(w.Id, 1, 1)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Fail(w.Id, 1)).Status.Status.Should().Be(WithdrawStatus.Rejected);
    (await rig.Books()).Should().Be((100m, 0m));
    var refusals = await rig.Refusals();
    refusals.Should().HaveCount(2);
    refusals.Sum(r => r.Amount).Should().Be(97.50m);
    refusals.Sum(r => r.ReturnedAmount).Should().Be(100m, "the shares add up to exactly what went back to the wallet");
  }

  [LocalPostgresFact]
  public async Task A_failure_webhook_during_an_approve_redrive_never_waits_and_the_money_returns_once()
  {
    var rig = await NewRig();
    await rig.Card(60);
    await rig.Card(40);
    var w = await rig.CreateCard(100); // two fragments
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
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(30)); // fragment 1's POST is in flight, the send lock is held

    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    var webhook = rig.Fail(w.Id, 0);
    var finished = await Task.WhenAny(webhook, Task.Delay(TimeSpan.FromSeconds(20)));
    finished.Should().BeSameAs(webhook, "a webhook never waits on an in-flight send");
    Rig.Ok(await webhook).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    release.SetResult();
    await approve.WaitAsync(TimeSpan.FromSeconds(30));

    (await rig.Books()).Should().Be((0m, 100m));
    rig.Outcomes[RefundId(w.Id, 1, 1)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Fail(w.Id, 1)).Status.Status.Should().Be(WithdrawStatus.Rejected);
    Rig.Redelivered(await rig.Fail(w.Id, 0));
    (await rig.Books()).Should().Be((100m, 0m));
    (await rig.Ledger(TransactionType.WithdrawRejected)).Should().ContainSingle();
    rig.Gateway.RefundCalls.Select(r => r.RequestId).Should().OnlyHaveUniqueItems();
  }

  // ------------------------------------------------------------ pool + PayNow

  [LocalPostgresFact]
  public async Task FallbackOnly_allows_PayNow_for_the_refused_amount_only_and_never_twice()
  {
    var rig = await NewRig();
    await rig.Card(10); // intent A (oldest): the card that refuses
    await rig.Card(10); // intent B: still card-only
    (await rig.Pool()).Should().Be(20m);
    (await rig.CreatePayNow(4)).IsFailure().Should().BeTrue("before any refusal, PayNow is only a fallback");

    var w = await Sent(rig, 4);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Fail(w.Id, 0)).Status.Status.Should().Be(WithdrawStatus.Rejected);

    (await rig.Books()).Should().Be((20m, 0m));
    (await rig.Pool()).Should().Be(16m, "the refused money is no longer offered to the same card; intent B is untouched");
    (await rig.PayNowable()).Should().Be(4m);

    var tooMuch = await rig.CreatePayNow(4.01m);
    tooMuch.IsFailure().Should().BeTrue("only the refused amount is unlocked; the rest is card money");
    tooMuch.FailureOrDefault()!.Message.Should().Contain("SGD 4.00");

    var payNow = Rig.Ok(await rig.CreatePayNow(4));
    (await rig.PayNowable()).Should().Be(0m);
    (await rig.CreatePayNow(1)).IsFailure().Should().BeTrue("the refused money is already on its way by PayNow: no double unlock");
    (await rig.Pool()).Should().Be(16m);

    // a cancelled PayNow gives its share back
    Rig.Ok(await rig.Run(s => s.Cancel(payNow.Id, rig.User, "changed my mind")));
    (await rig.PayNowable()).Should().Be(4m);

    // spent elsewhere: never more than the wallet holds
    Rig.Ok(await rig.CreatePayNow(2));
    (await rig.PayNowable()).Should().Be(2m);
  }

  [LocalPostgresFact]
  public async Task Refused_money_that_was_spent_is_not_revived_by_a_new_card_deposit()
  {
    var rig = await NewRig();
    await rig.Card(10);
    var w = await Sent(rig, 4);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Fail(w.Id, 0));
    (await rig.PayNowable()).Should().Be(4m);

    await rig.Outflow(10);
    (await rig.PayNowable()).Should().Be(0m);
    await rig.Card(10);
    (await rig.PayNowable()).Should().Be(0m, "fresh card money never becomes PayNow-able through an old refusal");
    (await rig.CreatePayNow(4)).IsFailure().Should().BeTrue();
  }

  // review H1 of #145: card A 100, card B 100, 100 spent. The card refund of 100 goes to A and A refuses it. A's 100 is out
  // of the pool but B's 100 still counts, though that much was already spent: Create passes by the stamped allowance, and
  // Approve must pass by it too (it used to apply the room rule alone and refuse money a card already refused)
  [LocalPostgresFact]
  public async Task Approve_of_a_paynow_carried_by_the_refusal_allowance_passes_like_create()
  {
    var rig = await NewRig();
    await rig.Card(100); // A
    await rig.Card(100); // B
    await rig.Outflow(100); // spent
    var w = await Sent(rig, 100);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Fail(w.Id, 0)).Status.Status.Should().Be(WithdrawStatus.Rejected);
    (await rig.PayNowable()).Should().Be(100m);

    var payNow = Rig.Ok(await rig.CreatePayNow(100));

    Rig.Ok(await rig.Run(s => s.Approve(payNow.Id)));
    rig.Gateway.PayoutCalls.Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task Taking_the_refused_money_out_of_the_pool_unlocks_no_other_card_money()
  {
    var rig = await NewRig();
    await rig.Card(100);
    var w = await Sent(rig, 100);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Fail(w.Id, 0)).Status.Status.Should().Be(WithdrawStatus.Rejected);
    await rig.Card(50); // intent B: card money the card rail can still cover
    (await rig.Pool()).Should().Be(50m);
    (await rig.PayNowable()).Should().Be(100m);

    (await rig.CreatePayNow(150)).IsFailure().Should().BeTrue("B's 50 can still go back to its card");
    Rig.Ok(await rig.CreatePayNow(100));
  }

  [LocalPostgresFact]
  public async Task Two_concurrent_PayNow_requests_never_both_use_the_same_refused_money()
  {
    var rig = await NewRig();
    await rig.Card(10);
    await rig.Card(10);
    var w = await Sent(rig, 4);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Fail(w.Id, 0));

    // a serialization conflict surfaces as an exception (the request fails, nothing is written)
    var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
    {
      try { return await rig.CreatePayNow(4); }
      catch (Exception e) { return (Result<WithdrawalPrincipal>)e; }
    })));

    results.Count(r => r.IsSuccess()).Should().BeLessThanOrEqualTo(1);
    (await rig.PayNowable()).Should().BeGreaterThanOrEqualTo(0m);
    await using var db = postgres.Context();
    (await db.Withdrawals.AsNoTracking().Where(x => x.WalletId == rig.Wallet && x.Method == (byte)WithdrawalMethod.PayNow).SumAsync(x => x.Amount))
      .Should().BeLessThanOrEqualTo(4m);
  }

  // ------------------------------------------------------------ email

  [LocalPostgresFact]
  public async Task The_customer_is_emailed_once_but_an_opted_out_customer_is_not_emailed_and_still_sees_the_return()
  {
    var rig = await NewRig();
    await rig.Card(10);
    var w = await Sent(rig, 4);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Fail(w.Id, 0));
    Rig.Redelivered(await rig.Fail(w.Id, 0));
    Rig.Ok(await rig.Run(s => s.RecordCardRefundRefusals(w.Id, rig.Admin, true)));
    rig.Mail.Messages.Should().ContainSingle().Which.Subject.Should().Contain("card refund could not be completed");

    var quiet = await NewRig(emailNotifications: false);
    await quiet.Card(10);
    var q = await Sent(quiet, 4);
    quiet.Outcomes[RefundId(q.Id, 1, 0)] = PayoutOutcome.Failed;
    Rig.Ok(await quiet.Fail(q.Id, 0)).Status.Status.Should().Be(WithdrawStatus.Rejected);
    // owner ruling !A340 (2026-12-22): the card-refusal email follows the opt-out. No email, and no claim burned
    quiet.Mail.Messages.Should().BeEmpty();
    await using var db = postgres.Context();
    (await db.Withdrawals.AsNoTracking().SingleAsync(x => x.Id == q.Id)).CardRefusalEmailClaimedAt.Should().BeNull();
    (await db.WithdrawalEmailDeliveries.AsNoTracking().AnyAsync(x => x.WithdrawalId == q.Id)).Should().BeFalse();
    // the in-app return is untouched: the withdrawal is Rejected and the money is back in the wallet (nothing reserved)
    (await quiet.Books()).WithdrawReserve.Should().Be(0m);
  }

  // ------------------------------------------------------------ admin endpoint

  // production withdrawal 019e0ece: the refund failed and an admin rejected it
  // (S$4 back in the wallet) before this feature existed
  private static async Task<WithdrawalPrincipal> RejectedByHand(Rig rig)
  {
    rig.Feature = false;
    var w = await Sent(rig, 4);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Fail(w.Id, 0)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    Rig.Ok(await rig.Run(s => s.Reject(w.Id, rig.Admin, "refund failed"))).Status.Status.Should().Be(WithdrawStatus.Rejected);
    rig.Feature = true;
    return w;
  }

  [LocalPostgresFact]
  public async Task Admin_recording_of_an_already_rejected_withdrawal_is_proven_idempotent_and_moves_no_money()
  {
    var rig = await NewRig();
    await rig.Card(10);
    await rig.Card(10);
    var w = await RejectedByHand(rig);
    (await rig.Books()).Should().Be((20m, 0m));
    (await rig.Pool()).Should().Be(20m, "before the refusal is recorded the card is offered again");
    (await rig.PayNowable()).Should().Be(0m);

    rig.Actor.Id = rig.Admin;
    rig.Actor.Kind = AdminAuditActorKinds.Admin;
    // the gateway does not say FAILED: refused, nothing written
    rig.GetOverride = id => new RefundStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = id, AcquirerReferenceNumber = null, GatewayStatus = "SETTLED" };
    (await rig.Run(s => s.RecordCardRefundRefusals(w.Id, rig.Admin, true))).IsFailure().Should().BeTrue();
    rig.GetOverride = _ => new HttpRequestException("synthetic gateway outage");
    (await rig.Run(s => s.RecordCardRefundRefusals(w.Id, rig.Admin, true))).IsFailure().Should().BeTrue();
    (await rig.Refusals()).Should().BeEmpty();
    rig.Mail.Messages.Should().BeEmpty();
    rig.GetOverride = null;

    var first = Rig.Ok(await rig.Run(s => s.RecordCardRefundRefusals(w.Id, rig.Admin, true)));
    first.Recorded.Should().Be(1);
    first.Refusals.Should().ContainSingle().Which.Source.Should().Be(CardRefundRefusalSource.Admin);
    first.Refusals.Single().ReturnedAmount.Should().Be(4m);
    (await rig.Audit(w.Id)).Where(a => a.Type == AdminAuditTypes.WithdrawalCardRefundRefusal)
      .Should().ContainSingle().Which.ActorKind.Should().Be(AdminAuditActorKinds.Admin);
    var again = Rig.Ok(await rig.Run(s => s.RecordCardRefundRefusals(w.Id, rig.Admin, true)));
    (await rig.Audit(w.Id)).Count(a => a.Type == AdminAuditTypes.WithdrawalCardRefundRefusal).Should().Be(1, "a repeat records nothing new");
    again.Recorded.Should().Be(0);
    again.Refusals.Should().ContainSingle();

    (await rig.Books()).Should().Be((20m, 0m), "no money moves");
    (await rig.Ledger(TransactionType.WithdrawRejected)).Should().ContainSingle();
    (await rig.Pool()).Should().Be(16m);
    (await rig.PayNowable()).Should().Be(4m);
    rig.Mail.Messages.Should().ContainSingle("the PayNow-available email goes out once");
    Rig.Ok(await rig.CreatePayNow(4));
  }

  [LocalPostgresFact]
  public async Task Admin_recording_refuses_when_a_refund_of_the_last_attempt_never_reached_Airwallex()
  {
    var rig = await NewRig();
    await rig.Card(60);
    await rig.Card(40);
    rig.Feature = false;
    var w = await rig.CreateCard(100); // two fragments
    var calls = 0;
    // the second refund POST is refused by Airwallex: no refund id, it never reached a card
    rig.Gateway.RefundBehavior = request => Interlocked.Increment(ref calls) == 2
      ? new HttpRequestException("synthetic refusal to create")
      : null;
    (await rig.Run(s => s.Approve(w.Id))).IsFailure().Should().BeTrue();
    rig.Gateway.RefundBehavior = null;
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Fail(w.Id, 0)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    Rig.Ok(await rig.Run(s => s.Reject(w.Id, rig.Admin, "refund failed"))).Status.Status.Should().Be(WithdrawStatus.Rejected);
    rig.Feature = true;

    var recorded = await rig.Run(s => s.RecordCardRefundRefusals(w.Id, rig.Admin, false));

    recorded.IsFailure().Should().BeTrue("only 60 was refused; spreading the whole 100 over it would unlock money no card refused");
    (await rig.Refusals()).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task Admin_recording_refuses_a_withdrawal_whose_money_is_not_back()
  {
    var rig = await NewRig();
    await rig.Card(10);
    rig.Feature = false;
    var w = await Sent(rig, 4);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Fail(w.Id, 0)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    rig.Feature = true;

    (await rig.Run(s => s.RecordCardRefundRefusals(w.Id, rig.Admin, false))).IsFailure().Should().BeTrue("the reserve is still held");
    (await rig.Refusals()).Should().BeEmpty();
    (await rig.Books()).Should().Be((6m, 4m));
  }

  // ------------------------------------------------------------ fakes

  private sealed class Renderer : IEmailRenderer
  {
    public Task<Result<string>> RenderEmail(string id, object variables) => Task.FromResult<Result<string>>("<p>ok</p>");
  }

  private sealed class Smtp : ISmtpClientFactory, ISmtpClient
  {
    public List<SmtpEmailMessage> Messages { get; } = [];
    public string Mailbox => "transactional";
    public ISmtpClient Get(string mailbox) => this;
    public Task<Result<Unit>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
    {
      lock (Messages) Messages.Add(email);
      return Task.FromResult<Result<Unit>>(new Unit());
    }
  }

  private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
  {
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
  }
}
