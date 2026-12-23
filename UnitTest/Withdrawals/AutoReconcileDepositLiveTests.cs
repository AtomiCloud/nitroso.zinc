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

    public TimeSpan? Answer429 { get; set; }
    // Airwallex HTTP calls one read makes (e.g. a token fetch + the GET)
    public int CallsPerRead { get; set; } = 1;

    public async Task<Result<GatewayIntentState?>> Read(string intentId, CancellationToken ct = default)
    {
      // what the Airwallex HttpClient handler does around every call
      for (var i = 0; i < this.CallsPerRead; i++)
        if (!await AutoReconcileKit.Metered()) return new App.Modules.Common.GatewayBudgetExhaustedException("budget");
      Interlocked.Increment(ref this.Calls);
      if (this.Answer429 is { } wait)
      {
        await App.Modules.Common.GatewayCallMeter.Current!.RateLimitedFor(wait);
        return new GatewayRateLimitedException("429", wait);
      }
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

  private AutoReconcileKit.Built Worker(Rig rig, AutoReconcileOption? options = null, IGatewayCallBudget? budget = null, Guid[]? only = null) =>
    AutoReconcileKit.Worker(postgres.Context, () => throw new InvalidOperationException("no withdrawal in these tests"),
      only ?? [rig.Payment], options ?? AutoReconcileKit.Fast(minAgeSeconds: 30), payments: () => this.Scope(rig), budget: budget);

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
    (await Books(old)).Deposits.Should().Be(0);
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
    (await Books(rig)).Deposits.Should().Be(1);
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

  [LocalPostgresFact]
  public async Task An_abandoned_checkout_is_dropped_quietly_after_a_day()
  {
    var rig = await NewRig();
    var auto = this.Worker(rig);
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    await using (var db = postgres.Context())
    {
      (await AutoReconcileKit.Backoff(db, rig.Payment, AutoReconcileKinds.Payment))!.LastOutcome.Should().Be(AutoReconcileOutcomes.Unpaid);
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"UPDATE \"AutoReconcileBackoffs\" SET \"FirstMissAt\" = {DateTime.UtcNow.AddHours(-23)}, \"NextAttemptAt\" = {DateTime.UtcNow.AddMinutes(-1)} WHERE \"SubjectId\" = {rig.Payment}");
    }
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    await using (var db = postgres.Context())
    {
      (await AutoReconcileKit.Backoff(db, rig.Payment, AutoReconcileKinds.Payment))!.GaveUpAt.Should().BeNull("not a day yet");
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"UPDATE \"AutoReconcileBackoffs\" SET \"FirstMissAt\" = {DateTime.UtcNow.AddHours(-25)}, \"NextAttemptAt\" = {DateTime.UtcNow.AddMinutes(-1)} WHERE \"SubjectId\" = {rig.Payment}");
    }
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    rig.Gateway.Calls.Should().Be(3);
    await using (var db = postgres.Context())
    {
      (await AutoReconcileKit.Backoff(db, rig.Payment, AutoReconcileKinds.Payment))!.GaveUpAt.Should().NotBeNull();
      (await AdminAuditKit.Rows(db, q => q.Where(x => x.SubjectId == rig.Payment))).Should().BeEmpty("an unpaid checkout is not worth a human");
    }
    (await Books(rig)).Deposits.Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task A_paid_deposit_the_worker_keeps_failing_to_read_is_flagged_for_a_human()
  {
    var rig = await NewRig();
    rig.Gateway.Answers[rig.Intent] = new HttpRequestException("synthetic outage");
    var auto = this.Worker(rig);
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    await using (var db = postgres.Context())
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"UPDATE \"AutoReconcileBackoffs\" SET \"FirstMissAt\" = {DateTime.UtcNow.AddHours(-73)}, \"NextAttemptAt\" = {DateTime.UtcNow.AddMinutes(-1)} WHERE \"SubjectId\" = {rig.Payment}");
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    await using (var db = postgres.Context())
    {
      var row = (await AdminAuditKit.Rows(db, q => q.Where(x => x.SubjectId == rig.Payment))).Should().ContainSingle().Subject;
      (row.Type, row.ActorKind, row.Amount).Should().Be((AdminAuditTypes.ReconcileGaveUp, AdminAuditActorKinds.System, (decimal?)null));
    }
    (await Books(rig)).Should().Match<(int, int, decimal, PaymentData)>(b => b.Item1 == 0 && b.Item4.Status == "REQUIRES_PAYMENT_METHOD");
  }

  [LocalPostgresFact]
  public async Task The_call_budget_stops_the_cycle_and_what_it_skipped_is_not_a_miss()
  {
    var a = await NewRig();
    var b = await NewRig();
    b = b with { Gateway = a.Gateway };
    Paid(a);
    Paid(b);
    var budget = new AutoReconcileKit.Budget { Left = 1 };
    var auto = this.Worker(a, budget: budget, only: [a.Payment, b.Payment]);

    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();

    a.Gateway.Calls.Should().Be(1, "one token, one Airwallex call");
    var credited = new[] { (await Books(a)).Deposits, (await Books(b)).Deposits };
    credited.Sum().Should().Be(1);
    await using (var db = postgres.Context())
    {
      (await AutoReconcileKit.Backoff(db, a.Payment, AutoReconcileKinds.Payment)).Should().BeNull();
      (await AutoReconcileKit.Backoff(db, b.Payment, AutoReconcileKinds.Payment)).Should().BeNull("skipped for budget: still due next cycle, no backoff");
    }

    budget.Left = 10;
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    ((await Books(a)).Deposits + (await Books(b)).Deposits).Should().Be(2);
  }

  [LocalPostgresFact]
  public async Task A_429_pauses_the_whole_worker_for_retry_after_and_changes_nothing()
  {
    var rig = await NewRig();
    Paid(rig);
    rig.Gateway.Answer429 = TimeSpan.FromSeconds(120);
    var budget = new AutoReconcileKit.Budget();
    var auto = this.Worker(rig, budget: budget);

    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    budget.Pauses.Should().Equal(TimeSpan.FromSeconds(120));
    (await Books(rig)).Deposits.Should().Be(0);
    await using (var db = postgres.Context())
      (await AutoReconcileKit.Backoff(db, rig.Payment, AutoReconcileKinds.Payment)).Should().BeNull("a 429 says nothing about the deposit");

    // paused: the next cycle lists nothing and calls nothing
    var lists = auto.Tally.Lists;
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    (auto.Tally.Lists, rig.Gateway.Calls).Should().Be((lists, 1));

    // the pause is over: credited
    budget.Until = null;
    rig.Gateway.Answer429 = null;
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    (await Books(rig)).Deposits.Should().Be(1);
  }

  [LocalPostgresFact]
  public async Task A_retry_after_longer_than_the_cap_pauses_only_for_the_cap()
  {
    var rig = await NewRig();
    rig.Gateway.Answer429 = TimeSpan.FromDays(2);
    var budget = new AutoReconcileKit.Budget();
    var auto = this.Worker(rig, budget: budget);
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    budget.Pauses.Should().Equal(TimeSpan.FromSeconds(900));
  }

  [LocalPostgresFact]
  public async Task The_shared_budget_allows_the_per_minute_cap_across_all_pods_and_honours_a_pause()
  {
    await using (var db = postgres.Context())
      await db.Database.ExecuteSqlRawAsync("DELETE FROM \"AutoReconcileBudgets\"");
    // ten "pods" (own DbContexts / connections) race for a 4-a-minute bucket
    var takes = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
    {
      await using var db = postgres.Context();
      return await new PostgresGatewayCallBudget(db).TryTake(4);
    }));
    takes.Count(t => t).Should().Be(4);

    await using (var db = postgres.Context())
    {
      var budget = new PostgresGatewayCallBudget(db);
      // refills at 4 a minute: 30 s later two more
      await db.Database.ExecuteSqlRawAsync("UPDATE \"AutoReconcileBudgets\" SET \"UpdatedAt\" = \"UpdatedAt\" - interval '30 seconds'");
      (await budget.TryTake(4)).Should().BeTrue();
      (await budget.TryTake(4)).Should().BeTrue();
      (await budget.TryTake(4)).Should().BeFalse();

      (await budget.PausedUntil()).Should().BeNull();
      await budget.Pause(TimeSpan.FromMinutes(2));
      (await budget.PausedUntil()).Should().BeCloseTo(DateTime.UtcNow.AddMinutes(2), TimeSpan.FromSeconds(30));
      await db.Database.ExecuteSqlRawAsync("UPDATE \"AutoReconcileBudgets\" SET \"UpdatedAt\" = \"UpdatedAt\" - interval '10 minutes'");
      (await budget.TryTake(4)).Should().BeFalse("paused, even with tokens");
      await db.Database.ExecuteSqlRawAsync("UPDATE \"AutoReconcileBudgets\" SET \"PausedUntil\" = now() - interval '1 second'");
      (await budget.TryTake(4)).Should().BeTrue();
    }
  }

  [LocalPostgresFact]
  public async Task A_budget_take_stands_even_when_the_transaction_around_it_rolls_back()
  {
    await using var db = postgres.Context();
    await db.Database.ExecuteSqlRawAsync("DELETE FROM \"AutoReconcileBudgets\"");
    using (new global::System.Transactions.TransactionScope(global::System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
    {
      (await new PostgresGatewayCallBudget(db).TryTake(1)).Should().BeTrue();
      // scope disposed without Complete: rolled back
    }
    (await new PostgresGatewayCallBudget(db).TryTake(1)).Should().BeFalse("the token was spent for real");
  }

  [LocalPostgresFact]
  public async Task Funding_loss_ownership_knows_only_our_intents()
  {
    var rig = await NewRig();
    await using var db = postgres.Context();
    var repo = new FundingLossRepository(db, NullLogger<FundingLossRepository>.Instance);
    (await repo.KnowsIntent(rig.Intent)).Get().Should().BeTrue();
    (await repo.KnowsIntent("int_the_other_environment")).Get().Should().BeFalse();
  }

  [LocalPostgresFact]
  public async Task A_look_that_needs_more_calls_than_the_budget_holds_counts_as_a_miss_and_backs_off()
  {
    var rig = await NewRig();
    Paid(rig);
    rig.Gateway.CallsPerRead = 3;
    var budget = new AutoReconcileKit.Budget { Left = 2 };
    var auto = this.Worker(rig, budget: budget);

    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();

    (await Books(rig)).Deposits.Should().Be(0);
    await using (var db = postgres.Context())
    {
      var b = (await AutoReconcileKit.Backoff(db, rig.Payment, AutoReconcileKinds.Payment))!;
      (b.Misses, b.LastOutcome).Should().Be((1, AutoReconcileOutcomes.Budget), "too expensive: it backs off instead of eating every cycle");
      b.NextAttemptAt.Should().BeAfter(DateTime.UtcNow.AddMinutes(4));
    }
    // the next cycle does not spend on it again
    budget.Left = 100;
    var takes = budget.Takes;
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    budget.Takes.Should().Be(takes);
  }

  [LocalPostgresFact]
  public async Task A_pause_drains_the_bucket_so_no_burst_follows_a_429()
  {
    await using var db = postgres.Context();
    await db.Database.ExecuteSqlRawAsync("DELETE FROM \"AutoReconcileBudgets\"");
    var budget = new PostgresGatewayCallBudget(db);
    (await budget.TryTake(20)).Should().BeTrue();
    await budget.Pause(TimeSpan.FromSeconds(30));
    // the pause ends: the bucket refills from that moment, not from before the 429
    await db.Database.ExecuteSqlRawAsync("UPDATE \"AutoReconcileBudgets\" SET \"PausedUntil\" = now() - interval '1 second', \"UpdatedAt\" = now() - interval '1 second'");
    (await budget.TryTake(20)).Should().BeFalse("about a third of a token, not a full bucket");
    await db.Database.ExecuteSqlRawAsync("UPDATE \"AutoReconcileBudgets\" SET \"UpdatedAt\" = now() - interval '6 seconds'");
    (await budget.TryTake(20)).Should().BeTrue("20 a minute = one every 3 s");
  }

  private sealed class SpendingSync : IPaymentReconcileService
  {
    public async Task<Result<PaymentSyncResult>> SyncOne(Guid paymentId, bool audited, CancellationToken ct = default) =>
      await AutoReconcileKit.Metered() ? new PaymentSyncResult(PaymentSyncOutcome.Unchanged, "REQUIRES_PAYMENT_METHOD", "REQUIRES_PAYMENT_METHOD")
        : new App.Modules.Common.GatewayBudgetExhaustedException("budget");
  }

  [Fact]
  public async Task The_admin_payment_sync_answers_429_when_the_shared_budget_is_spent()
  {
    var app = new AutoReconcileKit.Monitor<AppOption>(new AppOption { AutoReconcile = AutoReconcileKit.Fast() });
    var spent = new App.Modules.Payments.API.V1.PaymentSyncController(new SpendingSync(), new AutoReconcileKit.Budget { Left = 0 }, app, null!);
    var refused = await spent.Sync(Guid.NewGuid(), CancellationToken.None);
    (refused.Result as Microsoft.AspNetCore.Mvc.ObjectResult)!.StatusCode.Should().Be(429);

    var open = new App.Modules.Payments.API.V1.PaymentSyncController(new SpendingSync(), new AutoReconcileKit.Budget { Left = 1 }, app, null!);
    var ok = await open.Sync(Guid.NewGuid(), CancellationToken.None);
    (ok.Result as Microsoft.AspNetCore.Mvc.ObjectResult)?.StatusCode.Should().NotBe(429);
  }
}
