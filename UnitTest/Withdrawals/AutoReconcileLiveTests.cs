using App.Modules.Withdrawals;
using CSharp_Result;
using Domain.Audit;
using Domain.Transaction;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// The automatic reconcile worker (ReconcileWorker) on real Postgres, over the LEGACY flow: it settles a
// payout the gateway reports paid exactly once (the same guarded path as the webhook and the admin
// Refresh, racing them safely), never moves anything on a gateway error and backs off instead, runs on one
// pod per cycle, is inert when disabled, and leaves payouts younger than MinAge to the webhook.
public partial class LegacyWithdrawalLiveTests
{
  private static string AttemptOf(Guid id, int attempt) => $"{id}-{attempt}";

  private AutoReconcileKit.Built AutoWorker(Rig rig, Guid id, App.StartUp.Options.AutoReconcileOption? options = null, bool realLock = false) =>
    AutoReconcileKit.Worker(postgres.Context, () => { var (svc, db) = rig.Build(); return (svc, db); }, [id], options, realLock);

  private async Task<int> WithdrawCompletes(Rig rig)
  {
    await using var db = postgres.Context();
    return await db.Transactions.AsNoTracking()
      .CountAsync(t => t.WalletId == rig.Wallet && t.TransactionType == (short)TransactionType.WithdrawComplete);
  }

  // an approved legacy PayNow withdrawal of 30 out of 50: its transfer is live at the gateway
  private async Task<(Rig Rig, WithdrawalPrincipal W, string Transfer)> SentPayNow()
  {
    var rig = await NewRig();
    await rig.PayNowDeposit(50);
    rig.Actor.Id = rig.User;
    var w = Rig.Ok(await rig.CreatePayNow(30));
    rig.Actor.Id = rig.Admin;
    Rig.Ok(await rig.Run(s => s.Approve(w.Id)));
    // the worker, like a webhook, runs with no request: the audit trail sees the service itself
    rig.Actor.Id = "system";
    rig.Actor.Kind = AdminAuditActorKinds.System;
    var transfer = (await rig.Read(w.Id)).Payout!.ConfirmationNumber!;
    return (rig, w, transfer);
  }

  private static void Paid(Rig rig, Guid id, string transfer) =>
    rig.Gateway.PayoutStatuses[AttemptOf(id, 1)] = new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = transfer, GatewayStatus = "PAID" };

  private static Func<int> CountLookups(Rig rig)
  {
    var calls = 0;
    var inner = rig.Gateway.PayoutStatusAnswer;
    rig.Gateway.PayoutStatusAnswer = (request, transfer) =>
    {
      Interlocked.Increment(ref calls);
      return inner?.Invoke(request, transfer) ?? Task.FromResult<Result<PayoutStatus>>(
        rig.Gateway.PayoutStatuses.TryGetValue(request, out var s) ? s : new PayoutStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = transfer });
    };
    return () => Volatile.Read(ref calls);
  }

  [LocalPostgresFact]
  public async Task Auto_reconcile_completes_a_paynow_payout_paid_at_the_gateway_exactly_once()
  {
    var (rig, w, transfer) = await SentPayNow();
    Paid(rig, w.Id, transfer);
    var lookups = CountLookups(rig);
    var auto = AutoWorker(rig, w.Id);

    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();

    var done = await rig.Read(w.Id);
    done.Status.Status.Should().Be(WithdrawStatus.Completed);
    (await rig.Books()).Should().Be((20m, 0m), "the reserve is collected once");
    (await WithdrawCompletes(rig)).Should().Be(1);
    (await Audit(w.Id)).Select(r => r.Type).Should().Equal([AdminAuditTypes.WithdrawalApprove],
      "a settlement the worker finds is audited like a webhook settlement: not at all");
    lookups().Should().Be(1);
    await using (var db = postgres.Context())
      (await AutoReconcileKit.Backoff(db, w.Id)).Should().BeNull("nothing left to back off");

    // the next cycle has nothing to do: no second look, no second collection
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    lookups().Should().Be(1);
    (await WithdrawCompletes(rig)).Should().Be(1);
    // the late webhook is a duplicate
    Rig.Ok(await rig.Run(s => s.CompletePayout(w.Id, transfer, 1)));
    (await rig.Books()).Should().Be((20m, 0m));
    (await WithdrawCompletes(rig)).Should().Be(1);
  }

  [LocalPostgresFact]
  public async Task Auto_reconcile_racing_the_webhook_and_an_admin_refresh_completes_once_and_collects_once()
  {
    for (var round = 0; round < 3; round++)
    {
      var (rig, w, transfer) = await SentPayNow();
      Paid(rig, w.Id, transfer);
      var auto = AutoWorker(rig, w.Id);
      var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      // the worker and the admin refresh both read PAID before either writes, and the webhook fires at that
      // same instant: three writers race for the one completion
      var bothRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var reads = 0;
      rig.Gateway.PayoutStatusAnswer = async (request, _) =>
      {
        if (Interlocked.Increment(ref reads) >= 2) bothRead.TrySetResult();
        await bothRead.Task.WaitAsync(TimeSpan.FromSeconds(20));
        return rig.Gateway.PayoutStatuses[request];
      };

      async Task Quietly(Func<Task> call)
      {
        await go.Task;
        // a RepeatableRead loser aborts (the gateway redelivers / the next cycle looks again)
        try { await call(); } catch (InvalidOperationException) { }
      }

      var racers = new[]
      {
        Task.Run(() => Quietly(() => auto.Worker.TickOnce(CancellationToken.None))),
        Task.Run(async () => { await bothRead.Task.WaitAsync(TimeSpan.FromSeconds(20)); await Quietly(() => rig.Run(s => s.CompletePayout(w.Id, transfer, 1))); }),
        Task.Run(() => Quietly(() => rig.Run(s => s.Reconcile(w.Id)))),
      };
      go.SetResult();
      await Task.WhenAll(racers).WaitAsync(TimeSpan.FromSeconds(60));
      bothRead.Task.IsCompletedSuccessfully.Should().BeTrue($"round {round}: the worker and the refresh both held a PAID answer at once");
      rig.Gateway.PayoutStatusAnswer = null;

      // whoever lost, one more look settles anything left; nothing is collected twice
      auto.NextCycle();
      await auto.Worker.TickOnce(CancellationToken.None);
      (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
      (await rig.Books()).Should().Be((20m, 0m));
      (await WithdrawCompletes(rig)).Should().Be(1, $"round {round}: one completion ledger");
    }
  }

  [LocalPostgresFact]
  public async Task A_gateway_error_changes_nothing_and_backs_the_payout_off()
  {
    var (rig, w, transfer) = await SentPayNow();
    rig.Gateway.PayoutStatusAnswer = (_, _) => Task.FromResult<Result<PayoutStatus>>(Down<PayoutStatus>());
    var lookups = CountLookups(rig);
    var auto = AutoWorker(rig, w.Id);
    var before = await rig.Read(w.Id);
    var books = await rig.Books();

    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();

    lookups().Should().Be(1);
    (await rig.Read(w.Id)).Should().BeEquivalentTo(before, "a failed lookup writes nothing: no strike, no parking, no money");
    (await rig.Books()).Should().Be(books);
    await using (var db = postgres.Context())
    {
      var backoff = (await AutoReconcileKit.Backoff(db, w.Id))!;
      backoff.Misses.Should().Be(1);
      backoff.NextAttemptAt.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(5), TimeSpan.FromMinutes(1), "first miss: 5 minutes");
    }

    // the next cycle comes round inside the backoff: the gateway is not asked again
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    lookups().Should().Be(1);

    // once due again and the gateway answers PAID, it settles and the backoff is gone
    await rig.Execute($"UPDATE \"AutoReconcileBackoffs\" SET \"NextAttemptAt\" = {DateTime.UtcNow.AddMinutes(-1)} WHERE \"SubjectId\" = {w.Id}");
    Paid(rig, w.Id, transfer);
    rig.Gateway.PayoutStatusAnswer = null;
    lookups = CountLookups(rig);
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    lookups().Should().Be(1);
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    (await rig.Books()).Should().Be((20m, 0m));
    await using (var db = postgres.Context())
      (await AutoReconcileKit.Backoff(db, w.Id)).Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task Three_days_after_its_first_miss_the_worker_gives_up_flags_it_and_moves_nothing()
  {
    var (rig, w, _) = await SentPayNow();
    var auto = AutoWorker(rig, w.Id);
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    var before = await rig.Read(w.Id);
    var books = await rig.Books();
    // the payout has answered "still in flight" for three days
    await rig.Execute($"UPDATE \"AutoReconcileBackoffs\" SET \"FirstMissAt\" = {DateTime.UtcNow.AddHours(-72.5)}, \"NextAttemptAt\" = {DateTime.UtcNow.AddMinutes(-1)} WHERE \"SubjectId\" = {w.Id}");
    var lookups = CountLookups(rig);
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    lookups().Should().Be(1, "one last look");

    (await rig.Read(w.Id)).Should().BeEquivalentTo(before, o => o.Excluding(x => x.Payout!.GatewayCheckedAt), "giving up moves nothing");
    (await rig.Books()).Should().Be(books);
    await using (var db = postgres.Context())
    {
      (await AutoReconcileKit.Backoff(db, w.Id))!.GaveUpAt.Should().NotBeNull();
      var row = (await UnitTest.Admin.AdminAuditKit.Rows(db, q => q.Where(x => x.WithdrawalId == w.Id && x.Type == Domain.Audit.AdminAuditTypes.ReconcileGaveUp)))
        .Should().ContainSingle().Subject;
      (row.Outcome, row.ActorKind).Should().Be(("gave_up", Domain.Audit.AdminAuditActorKinds.System));
    }

    // never looked at again, even once "due"
    await rig.Execute($"UPDATE \"AutoReconcileBackoffs\" SET \"NextAttemptAt\" = {DateTime.UtcNow.AddMinutes(-1)} WHERE \"SubjectId\" = {w.Id}");
    lookups = CountLookups(rig);
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    lookups().Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task A_given_up_payout_still_settles_by_admin_Refresh_and_any_movement_puts_it_back_on_the_schedule()
  {
    var (rig, w, transfer) = await SentPayNow();
    var auto = AutoWorker(rig, w.Id);
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    await rig.Execute($"UPDATE \"AutoReconcileBackoffs\" SET \"FirstMissAt\" = {DateTime.UtcNow.AddHours(-73)}, \"NextAttemptAt\" = {DateTime.UtcNow.AddMinutes(-1)} WHERE \"SubjectId\" = {w.Id}");
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    await using (var db = postgres.Context())
      (await AutoReconcileKit.Backoff(db, w.Id))!.GaveUpAt.Should().NotBeNull();
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Processing, "given up, the withdrawal itself is untouched");

    // movement by another route (simulated: the payout no longer matches what the worker last saw) puts it back
    await rig.Execute($"UPDATE \"AutoReconcileBackoffs\" SET \"Fingerprint\" = 'something it was before' WHERE \"SubjectId\" = {w.Id}");
    var lookups = CountLookups(rig);
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    lookups().Should().Be(1, "back on the schedule: looked at again in the same cycle");
    await using (var db = postgres.Context())
    {
      var b = (await AutoReconcileKit.Backoff(db, w.Id))!;
      (b.GaveUpAt, b.Misses).Should().Be((null, 1), "a fresh start: the give-up clock restarts");
    }

    // given up again, then the admin's manual Refresh settles it exactly as always; the flag goes with it
    await rig.Execute($"UPDATE \"AutoReconcileBackoffs\" SET \"GaveUpAt\" = {DateTime.UtcNow} WHERE \"SubjectId\" = {w.Id}");
    Paid(rig, w.Id, transfer);
    var (svc, db2) = rig.Build();
    await using (db2)
      (await svc.Reconcile(w.Id)).IsSuccess().Should().BeTrue();
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    await using (var db = postgres.Context())
      (await AutoReconcileKit.Backoff(db, w.Id)).Should().BeNull("settled: the flag is gone");
  }

  [LocalPostgresFact]
  public async Task A_backoff_row_from_before_the_give_up_clock_never_gives_up_at_once()
  {
    var (rig, w, _) = await SentPayNow();
    var auto = AutoWorker(rig, w.Id);
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    await rig.Execute($"UPDATE \"AutoReconcileBackoffs\" SET \"FirstMissAt\" = {new DateTime(1, 1, 1, 0, 0, 0, DateTimeKind.Utc)}, \"NextAttemptAt\" = {DateTime.UtcNow.AddMinutes(-1)} WHERE \"SubjectId\" = {w.Id}");
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    await using var db = postgres.Context();
    var b = (await AutoReconcileKit.Backoff(db, w.Id))!;
    (b.GaveUpAt, b.Misses).Should().Be((null, 2));
    b.FirstMissAt.Should().BeAfter(DateTime.UtcNow.AddMinutes(-5), "its clock starts now");
  }

  [LocalPostgresFact]
  public async Task A_payout_still_in_flight_is_looked_at_less_and_less_often()
  {
    var (rig, w, _) = await SentPayNow();
    var auto = AutoWorker(rig, w.Id, AutoReconcileKit.Fast());

    var waits = new List<TimeSpan>();
    for (var i = 0; i < 6; i++)
    {
      await rig.Execute($"UPDATE \"AutoReconcileBackoffs\" SET \"NextAttemptAt\" = {DateTime.UtcNow.AddMinutes(-1)} WHERE \"SubjectId\" = {w.Id}");
      auto.NextCycle();
      var at = DateTime.UtcNow;
      (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
      await using var db = postgres.Context();
      var b = (await AutoReconcileKit.Backoff(db, w.Id))!;
      b.Misses.Should().Be(i + 1);
      b.LastOutcome.Should().Be(AutoReconcileOutcomes.InFlight);
      waits.Add(b.NextAttemptAt - at);
    }
    // a safety net, not a poller: 5 min, 15 min, 1 h, then every 6 h
    waits.Select(x => Math.Round(x.TotalMinutes)).Should().Equal(5, 15, 60, 360, 360, 360);
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Processing);
    (await rig.Read(w.Id)).Payout!.ReconcileAttempts.Should().Be(0, "the worker never counts strikes");
  }

  [LocalPostgresFact]
  public async Task Two_pods_run_one_cycle_and_the_payout_is_looked_at_once()
  {
    var (rig, w, transfer) = await SentPayNow();
    Paid(rig, w.Id, transfer);
    await rig.Execute($"DELETE FROM \"BackgroundJobRuns\" WHERE \"JobKey\" = {ReconcileWorker.LockKey}");
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var lookups = 0;
    rig.Gateway.PayoutStatusAnswer = async (request, _) =>
    {
      Interlocked.Increment(ref lookups);
      entered.TrySetResult();
      await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
      return rig.Gateway.PayoutStatuses[request];
    };
    var podA = AutoWorker(rig, w.Id, realLock: true);
    var podB = AutoWorker(rig, w.Id, realLock: true);

    var a = podA.Worker.TickOnce(CancellationToken.None);
    await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
    (await podB.Worker.TickOnce(CancellationToken.None)).Should().BeFalse("pod A holds the job's advisory lock");
    release.SetResult();
    (await a).Should().BeTrue();
    (await podB.Worker.TickOnce(CancellationToken.None)).Should().BeFalse("the job ran less than a cycle ago");

    lookups.Should().Be(1);
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    (await WithdrawCompletes(rig)).Should().Be(1);
  }

  [LocalPostgresFact]
  public async Task With_auto_reconcile_disabled_a_tick_does_nothing_at_all()
  {
    var (rig, w, transfer) = await SentPayNow();
    Paid(rig, w.Id, transfer);
    var lookups = CountLookups(rig);
    var auto = AutoWorker(rig, w.Id, AutoReconcileKit.Fast());
    auto.App.CurrentValue.AutoReconcile.Enabled = false;
    var before = await rig.Read(w.Id);

    await auto.Worker.TickOnce(CancellationToken.None);

    auto.Tally.Lists.Should().Be(0, "nothing is even listed");
    lookups().Should().Be(0, "no Airwallex call");
    (await rig.Read(w.Id)).Should().BeEquivalentTo(before);
    await using var db = postgres.Context();
    (await AutoReconcileKit.Backoff(db, w.Id)).Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task A_payout_younger_than_min_age_is_left_to_the_webhook()
  {
    var (rig, w, transfer) = await SentPayNow();
    Paid(rig, w.Id, transfer);
    var lookups = CountLookups(rig);
    var auto = AutoWorker(rig, w.Id, AutoReconcileKit.Fast(minAgeSeconds: 30));

    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    lookups().Should().Be(0, "sent seconds ago: not looked at yet");
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Processing);

    await rig.Execute($"UPDATE \"Withdrawals\" SET \"PayoutRequestedAt\" = {DateTime.UtcNow.AddMinutes(-1)} WHERE \"Id\" = {w.Id}");
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    lookups().Should().Be(1);
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
  }

  [LocalPostgresFact]
  public async Task Auto_reconcile_that_finds_the_card_refunds_settled_completes_and_emails_once()
  {
    var (rig, w) = await ApprovedTwoCard();
    var auto = AutoWorker(rig, w.Id);

    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();

    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    (await rig.Books()).Should().Be((0m, 0m));
    rig.Mail.Messages.Should().ContainSingle("the #111 completion email, once");
    rig.Mail.Rendered.Single().Should().Contain(AirwallexNote).And.Contain("\"total\":\"97.50\"");

    // the next cycle and the late webhooks are duplicates
    auto.NextCycle();
    await auto.Worker.TickOnce(CancellationToken.None);
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-0", RefundId(w.Id, 1, 0), 1)));
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-1", RefundId(w.Id, 1, 1), 1)));
    rig.Mail.Messages.Should().ContainSingle();
    (await rig.Books()).Should().Be((0m, 0m));
  }

  [LocalPostgresFact]
  public async Task Auto_reconcile_never_waits_for_an_approve_that_holds_the_send_lock()
  {
    var (rig, w) = await ApprovedTwoCard();
    var auto = AutoWorker(rig, w.Id);

    await using (var db = postgres.Context())
    await using (await new App.Modules.Withdrawals.Data.WithdrawalPayoutDeliveryRepository(db).Lock(w.Id))
    {
      (await auto.Worker.TickOnce(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20))).Should().BeTrue();
      (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Processing, "the card path only TRIES the send lock");
    }

    await rig.Execute($"UPDATE \"AutoReconcileBackoffs\" SET \"NextAttemptAt\" = {DateTime.UtcNow.AddMinutes(-1)} WHERE \"SubjectId\" = {w.Id}");
    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    rig.Mail.Messages.Should().ContainSingle();
  }
}

public partial class RefundRejectedByCardLiveTests
{
  [LocalPostgresFact]
  public async Task Auto_reconcile_that_finds_the_refusal_returns_the_money_once_as_the_system()
  {
    var rig = await NewRig();
    await rig.Card(10);
    var w = await Sent(rig, 4);
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Failed;
    var auto = AutoReconcileKit.Worker(postgres.Context, () => { var db = postgres.Context(); return (rig.Build(db), db); }, [w.Id]);

    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();

    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Rejected);
    (await rig.Books()).Should().Be((10m, 0m), "the #113 auto-return: the whole reserve back in the wallet");
    (await rig.Ledger(TransactionType.WithdrawRejected)).Should().ContainSingle();
    (await rig.Refusals()).Should().ContainSingle();
    var returned = (await rig.Audit(w.Id)).Should().ContainSingle(a => a.Type == AdminAuditTypes.WithdrawalRefundRejectedByCard).Subject;
    returned.ActorKind.Should().Be(AdminAuditActorKinds.System);

    auto.NextCycle();
    (await auto.Worker.TickOnce(CancellationToken.None)).Should().BeTrue();
    (await rig.Books()).Should().Be((10m, 0m));
    (await rig.Ledger(TransactionType.WithdrawRejected)).Should().ContainSingle();
  }
}
