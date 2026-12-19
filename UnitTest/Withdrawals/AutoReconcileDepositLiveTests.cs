using System.Text.Json;
using App.Modules.Payments.Data;
using App.Modules.System;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Audit;
using Domain.Payment;
using Domain.Transaction;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Admin;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// DEPOSITS whose payment_intent webhook never arrived (staging: never), on real Postgres with the real
// PaymentService credit path: the worker's intent GET credits a SUCCEEDED-but-uncredited payment exactly
// once (racing the webhook too), never touches a credited one, changes nothing on a failed GET (and backs
// off), writes a cancelled intent through the webhook's status path, ignores intents past the deposit
// window, and the admin sync does the same one payment now, audited as payment.sync with the admin.
public class AutoReconcileDepositLiveTests(WalletPiecesLivePostgres postgres) : IClassFixture<WalletPiecesLivePostgres>
{
  private sealed class Gateway : IPaymentIntentReader
  {
    public Dictionary<string, Result<GatewayIntentState?>> Answers { get; } = [];
    public Func<string, Task>? Before { get; set; }
    public int Calls;

    public async Task<Result<GatewayIntentState?>> Read(string intentId, CancellationToken ct = default)
    {
      Interlocked.Increment(ref this.Calls);
      if (this.Before != null) await this.Before(intentId);
      return this.Answers.TryGetValue(intentId, out var a) ? a
        : new GatewayIntentState { IntentId = intentId, Status = "REQUIRES_PAYMENT_METHOD", CapturedAmount = 0 };
    }
  }

  private sealed class UnusedGateway : IPaymentGateway
  {
    public Task<Result<(PaymentReference, PaymentRecord, PaymentSecret)>> Create(Guid id, decimal amount, string currency) =>
      throw new InvalidOperationException("never creates an intent");
  }

  private sealed record Rig(Guid Wallet, string User, Guid Payment, string Intent, Gateway Gateway, TestAuditActor Actor);

  private static readonly IOptions<AppOption> Off = Options.Create(new AppOption { WalletPiecesEnabled = false });

  private PaymentService Payments(MainDbContext db) => new(
    new PaymentRepository(db, NullLogger<PaymentRepository>.Instance), new UnusedGateway(),
    new WalletRepository(db, NullLogger<WalletRepository>.Instance, Off),
    new TransactionRepository(db, NullLogger<TransactionRepository>.Instance), new TransactionGenerator(),
    new TransactionManager(NullLogger<TransactionManager>.Instance, db, Off),
    new App.Modules.Withdrawals.FeeCalculator(new FeeRepository(db, NullLogger<FeeRepository>.Instance)));

  private (IPaymentReconcileService Svc, IAsyncDisposable Db) Scope(Rig rig, IAdminAuditLog? audit = null)
  {
    var db = postgres.Context();
    var svc = new PaymentReconcileService(new PaymentRepository(db, NullLogger<PaymentRepository>.Instance), this.Payments(db),
      rig.Gateway, new TransactionManager(NullLogger<TransactionManager>.Instance, db, Off), audit ?? AdminAuditKit.Log(db, rig.Actor));
    return (svc, db);
  }

  private AutoReconcileKit.Built Worker(Rig rig, AutoReconcileOption? options = null) =>
    AutoReconcileKit.Worker(postgres.Context, () => throw new InvalidOperationException("no withdrawal in these tests"),
      [rig.Payment], options ?? AutoReconcileKit.Fast(minAgeSeconds: 30), payments: () => this.Scope(rig));

  // a S$5 card top-up the customer paid, still REQUIRES_PAYMENT_METHOD in zinc, created `age` ago
  private async Task<Rig> NewRig(TimeSpan? age = null)
  {
    await using var db = postgres.Context();
    var wallet = Guid.NewGuid();
    var user = $"deposit-{wallet:N}";
    db.Users.Add(new UserData { Id = user, Username = user });
    db.Wallets.Add(new WalletData { Id = wallet, UserId = user });
    var payment = Guid.NewGuid();
    var intent = $"int_{payment:N}";
    var at = DateTime.UtcNow - (age ?? TimeSpan.FromMinutes(5));
    db.Payments.Add(new PaymentData
    {
      Id = payment, WalletId = wallet, CreatedAt = at, LastUpdated = at, ExternalReference = intent, Gateway = "Airwallex",
      Currency = "SGD", Status = "REQUIRES_PAYMENT_METHOD", Amount = 5, CapturedAmount = 0,
      AdditionalData = JsonDocument.Parse("{}"), Statuses = new() { Statuses = [] },
    });
    await db.SaveChangesAsync();
    return new Rig(wallet, user, payment, intent, new Gateway(), new TestAuditActor { Id = "system", Kind = AdminAuditActorKinds.System });
  }

  private static void Paid(Rig rig) => rig.Gateway.Answers[rig.Intent] = new GatewayIntentState
  {
    IntentId = rig.Intent, Status = "SUCCEEDED", CapturedAmount = 5, Amount = 5, Currency = "SGD",
    Method = new CapturedMethod("card", "visa", "4242", "fp_live"),
  };

  private async Task<(int Deposits, int Markers, decimal Usable, PaymentData Row)> Books(Rig rig)
  {
    await using var db = postgres.Context();
    var deposits = await db.Transactions.AsNoTracking()
      .CountAsync(t => t.PaymentId == rig.Payment && t.TransactionType == (short)TransactionType.Deposit);
    var markers = await db.PaymentCredits.AsNoTracking().CountAsync(c => c.PaymentId == rig.Payment);
    var usable = await db.Wallets.AsNoTracking().Where(w => w.Id == rig.Wallet).Select(w => w.Usable).SingleAsync();
    var row = await db.Payments.AsNoTracking().SingleAsync(p => p.Id == rig.Payment);
    return (deposits, markers, usable, row);
  }

  // what the payment_intent.succeeded webhook does with its event
  private async Task<Result<Payment>> Webhook(Rig rig)
  {
    await using var db = postgres.Context();
    return await this.Payments(db).CompleteById(rig.Payment, new PaymentRecord
    {
      Amount = 5, CapturedAmount = 5, Currency = "SGD", Status = "SUCCEEDED", LastUpdated = DateTime.UtcNow,
      AdditionalData = JsonDocument.Parse("{}"),
    }.WithMethod(new CapturedMethod("card", "visa", "4242", "fp_live")));
  }

  [LocalPostgresFact]
  public async Task A_card_top_up_paid_at_the_gateway_but_never_credited_is_credited_exactly_once()
  {
    var rig = await NewRig();
    Paid(rig);
    var auto = this.Worker(rig);

    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();

    var (deposits, markers, usable, row) = await Books(rig);
    (deposits, markers, usable).Should().Be((1, 1, 5m), "one Deposit ledger row, one credit marker, the wallet credited once");
    (row.Status, row.CapturedAmount, row.Method, row.CardBrand, row.CardLast4).Should().Be(("SUCCEEDED", 5m, "card", "visa", "4242"));
    rig.Gateway.Calls.Should().Be(1);
    await using (var db = postgres.Context())
    {
      (await AutoReconcileKit.Backoff(db, rig.Payment, AutoReconcileKinds.Payment)).Should().BeNull();
      (await AdminAuditKit.Rows(db, q => q.Where(x => x.SubjectId == rig.Payment))).Should().BeEmpty("the worker is audited like the webhook: not at all");
    }

    // credited: the next cycle does not even ask, and the late webhook is a duplicate
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    rig.Gateway.Calls.Should().Be(1);
    (await Webhook(rig)).IsSuccess().Should().BeTrue();
    (await Books(rig)).Should().Match<(int, int, decimal, PaymentData)>(b => b.Item1 == 1 && b.Item2 == 1 && b.Item3 == 5m);
  }

  [LocalPostgresFact]
  public async Task The_worker_racing_the_webhook_credits_once()
  {
    for (var round = 0; round < 3; round++)
    {
      var rig = await NewRig();
      Paid(rig);
      var auto = this.Worker(rig);
      // the worker holds the SUCCEEDED answer when the webhook fires: both reach the credit together
      var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      rig.Gateway.Before = async _ => { read.TrySetResult(); await go.Task.WaitAsync(TimeSpan.FromSeconds(20)); };

      var worker = Task.Run(() => auto.Worker.TickOnce(CancellationToken.None));
      await read.Task.WaitAsync(TimeSpan.FromSeconds(20));
      var webhook = Task.Run(async () =>
      {
        try { return (await Webhook(rig)).IsSuccess(); }
        // a RepeatableRead loser aborts (the controller answers 5xx and the gateway redelivers)
        catch (Exception e) when (e is InvalidOperationException or Npgsql.PostgresException { SqlState: "40001" }) { return false; }
      });
      go.SetResult();
      await Task.WhenAll(worker, webhook).WaitAsync(TimeSpan.FromSeconds(60));

      // whoever lost retries (redelivery / next cycle); still one credit
      rig.Gateway.Before = null;
      (await Webhook(rig)).IsSuccess().Should().BeTrue();
      var (deposits, markers, usable, row) = await Books(rig);
      (deposits, markers, usable, row.Status).Should().Be((1, 1, 5m, "SUCCEEDED"), $"round {round}");
    }
  }

  [LocalPostgresFact]
  public async Task A_payment_the_webhook_already_credited_is_never_touched()
  {
    var rig = await NewRig();
    (await Webhook(rig)).IsSuccess().Should().BeTrue();
    Paid(rig);
    var auto = this.Worker(rig);

    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    rig.Gateway.Calls.Should().Be(0, "credited payments are not listed");

    // even an admin sync of it moves nothing
    var (svc, db) = this.Scope(rig);
    await using (db)
      (await svc.SyncOne(rig.Payment, audited: false)).Get().Outcome.Should().Be(PaymentSyncOutcome.AlreadyCredited);
    var (deposits, markers, usable, _) = await Books(rig);
    (deposits, markers, usable).Should().Be((1, 1, 5m));
  }

  [LocalPostgresFact]
  public async Task A_failed_gateway_read_changes_nothing_and_backs_off()
  {
    var rig = await NewRig();
    rig.Gateway.Answers[rig.Intent] = new HttpRequestException("synthetic gateway outage");
    var auto = this.Worker(rig);
    var before = (await Books(rig)).Row;

    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();

    var (deposits, markers, usable, row) = await Books(rig);
    (deposits, markers, usable).Should().Be((0, 0, 0m));
    (row.Status, row.CapturedAmount, row.LastUpdated).Should().Be((before.Status, before.CapturedAmount, before.LastUpdated));
    await using (var db = postgres.Context())
    {
      var b = (await AutoReconcileKit.Backoff(db, rig.Payment, AutoReconcileKinds.Payment))!;
      (b.Misses, b.LastOutcome).Should().Be((1, AutoReconcileOutcomes.Error));
      b.NextAttemptAt.Should().BeAfter(DateTime.UtcNow.AddMinutes(1));
    }
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    rig.Gateway.Calls.Should().Be(1, "backed off");
  }

  [LocalPostgresFact]
  public async Task A_cancelled_intent_goes_through_the_webhooks_status_path_and_credits_nothing()
  {
    var rig = await NewRig();
    rig.Gateway.Answers[rig.Intent] = new GatewayIntentState { IntentId = rig.Intent, Status = "CANCELLED", CapturedAmount = 0, Amount = 5, Currency = "SGD" };
    var auto = this.Worker(rig);

    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();

    var (deposits, markers, usable, row) = await Books(rig);
    (deposits, markers, usable, row.Status).Should().Be((0, 0, 0m, "CANCELLED"));
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    rig.Gateway.Calls.Should().Be(1, "a cancelled intent is not open any more");
  }

  [LocalPostgresFact]
  public async Task Deposits_too_young_or_past_the_window_are_not_looked_at()
  {
    var young = await NewRig(TimeSpan.FromSeconds(1));
    Paid(young);
    var auto = this.Worker(young);
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    young.Gateway.Calls.Should().Be(0, "created a second ago: the webhook gets the first go");

    var old = await NewRig(TimeSpan.FromHours(73));
    Paid(old);
    var oldAuto = this.Worker(old);
    (await oldAuto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    old.Gateway.Calls.Should().Be(0, "past DepositMaxAgeHours (72): the intent has expired");
    (await Books(old)).Item1.Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task The_admin_sync_credits_one_payment_now_and_records_payment_sync_with_the_admin()
  {
    var rig = await NewRig(TimeSpan.FromDays(10)); // no age limit for an admin
    Paid(rig);
    rig.Actor.Id = $"admin-{rig.Wallet:N}";
    rig.Actor.Kind = AdminAuditActorKinds.Admin;

    var (svc, db) = this.Scope(rig);
    await using (db)
    {
      var r = await svc.SyncOne(rig.Payment, audited: true);
      r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
      (r.Get().Outcome, r.Get().CreditedAmount).Should().Be((PaymentSyncOutcome.Credited, 5m));
    }
    (await Books(rig)).Should().Match<(int, int, decimal, PaymentData)>(b => b.Item1 == 1 && b.Item3 == 5m);
    await using (var check = postgres.Context())
    {
      var row = (await AdminAuditKit.Rows(check, q => q.Where(x => x.SubjectId == rig.Payment))).Should().ContainSingle().Subject;
      (row.Type, row.Outcome, row.ActorId, row.ActorKind, row.Amount, row.Direction, row.WalletId)
        .Should().Be((AdminAuditTypes.PaymentSync, "credited", rig.Actor.Id, AdminAuditActorKinds.Admin, 5m, AdminAuditDirections.Credit, rig.Wallet));
    }

    // a second sync: already credited, nothing moves, still recorded
    var (svc2, db2) = this.Scope(rig);
    await using (db2)
      (await svc2.SyncOne(rig.Payment, audited: true)).Get().Outcome.Should().Be(PaymentSyncOutcome.AlreadyCredited);
    (await Books(rig)).Item1.Should().Be(1);
  }

  [LocalPostgresFact]
  public async Task An_admin_sync_whose_audit_row_cannot_be_written_credits_nothing()
  {
    var rig = await NewRig();
    Paid(rig);
    var (svc, db) = this.Scope(rig, new FailingAuditLog());
    await using (db)
      (await svc.SyncOne(rig.Payment, audited: true)).IsFailure().Should().BeTrue();
    var (deposits, markers, usable, row) = await Books(rig);
    (deposits, markers, usable, row.Status).Should().Be((0, 0, 0m, "REQUIRES_PAYMENT_METHOD"), "the credit rolls back with its audit row");
  }
}
