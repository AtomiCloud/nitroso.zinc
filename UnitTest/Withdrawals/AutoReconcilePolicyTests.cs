using App.Modules.Withdrawals;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Payment;
using Domain.Withdrawal;

namespace UnitTest.Withdrawals;

// The automatic reconcile worker's pure rules (backoff, in-flight set, movement, caps) and, on the pieces
// harness, the all-rails reconcile it calls: the poke's non-counting reconcile that also looks at card legs.
public class AutoReconcilePolicyTests
{
  private static string RefundOf(WithdrawalLeg leg) => LegGateway.RefundId(leg.GetRequestId());

  [Fact]
  public void Backoff_keeps_the_cadence_for_the_free_misses_then_doubles_up_to_the_cap()
  {
    var m = TimeSpan.FromMinutes(1);
    var waits = Enumerable.Range(1, 10).Select(n => AutoReconcilePolicy.Delay(n, m, 3, TimeSpan.FromMinutes(30)).TotalMinutes);
    waits.Should().Equal(1, 1, 1, 2, 4, 8, 16, 30, 30, 30);
    AutoReconcilePolicy.Delay(int.MaxValue, m, 0, TimeSpan.FromMinutes(30)).Should().Be(TimeSpan.FromMinutes(30), "never overflows");
    AutoReconcilePolicy.Delay(0, m, 0, TimeSpan.FromMinutes(30)).Should().Be(m);
  }

  [Fact]
  public void The_cycle_cap_honours_both_the_per_run_and_the_per_minute_limit()
  {
    ReconcileWorker.CycleCap(new AutoReconcileOption { MaxPerRun = 50, MaxPerMinute = 60, IntervalSeconds = 60 }).Should().Be(50);
    ReconcileWorker.CycleCap(new AutoReconcileOption { MaxPerRun = 50, MaxPerMinute = 20, IntervalSeconds = 60 }).Should().Be(20);
    ReconcileWorker.CycleCap(new AutoReconcileOption { MaxPerRun = 50, MaxPerMinute = 60, IntervalSeconds = 15 }).Should().Be(15);
    ReconcileWorker.CycleCap(new AutoReconcileOption { MaxPerRun = 50, MaxPerMinute = 1, IntervalSeconds = 10 }).Should().Be(1, "always at least one");
  }

  [Fact]
  public void Out_of_range_settings_are_clamped_and_the_defaults_are_the_documented_ones()
  {
    var d = ReconcileWorker.Settings(null);
    (d.Enabled, d.IntervalSeconds, d.MinAgeSeconds, d.MaxPerRun, d.MaxPerMinute, d.ItemSpacingMs, d.FreeMisses, d.MaxBackoffMinutes)
      .Should().Be((true, 60, 30, 50, 60, 250, 3, 30));
    var c = ReconcileWorker.Settings(new AutoReconcileOption { IntervalSeconds = 0, MaxPerRun = 0, MaxPerMinute = 100000, MinAgeSeconds = -5, MaxBackoffMinutes = 0 });
    (c.IntervalSeconds, c.MaxPerRun, c.MaxPerMinute, c.MinAgeSeconds, c.MaxBackoffMinutes).Should().Be((10, 1, 600, 0, 1));
  }

  private static WithdrawalPrincipal Legacy(WithdrawStatus status, WithdrawalMethod method, bool payout = true) => new()
  {
    Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow, Flow = WithdrawalFlow.Legacy, Complete = null,
    Record = new WithdrawalRecord { Amount = 10, Method = method, PayNowNumber = null },
    Status = new WithdrawalStatus { Status = status },
    Payout = payout ? new WithdrawalPayout { Fee = 0.25m, Attempt = 1, ConfirmationNumber = null } : null,
  };

  [Fact]
  public void In_flight_means_a_sent_payout_that_is_not_settled_yet()
  {
    AutoReconcilePolicy.InFlight(Legacy(WithdrawStatus.Processing, WithdrawalMethod.PayNow)).Should().BeTrue();
    AutoReconcilePolicy.InFlight(Legacy(WithdrawStatus.Processing, WithdrawalMethod.CardRefund)).Should().BeTrue();
    AutoReconcilePolicy.InFlight(Legacy(WithdrawStatus.Processing, WithdrawalMethod.PayNow, payout: false)).Should().BeFalse("never sent");
    foreach (var s in new[] { WithdrawStatus.Pending, WithdrawStatus.Completed, WithdrawStatus.Rejected, WithdrawStatus.RequireManualIntervention })
      AutoReconcilePolicy.InFlight(Legacy(s, WithdrawalMethod.PayNow)).Should().BeFalse(s.ToString());
  }

  [Fact]
  public async Task Movement_is_a_status_change_not_a_gateway_word()
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 3, fingerprint: "fp_A"));
    var p = await w.CreateSource("card:fp_A", 30m);
    await w.Ok(w.Approve(p.Id));
    var sent = w.Now_(p.Id);
    AutoReconcilePolicy.InFlight(sent).Should().BeTrue();
    var word = sent with { Legs = sent.Legs.Select(l => l with { Payout = l.Payout! with { GatewayStatus = "ACCEPTED" } }).ToArray() };
    AutoReconcilePolicy.Fingerprint(word).Should().Be(AutoReconcilePolicy.Fingerprint(sent));
    var done = sent with { Legs = sent.Legs.Select(l => l with { Status = WithdrawalLegStatus.Completed }).ToArray() };
    AutoReconcilePolicy.Fingerprint(done).Should().NotBe(AutoReconcilePolicy.Fingerprint(sent));
    AutoReconcilePolicy.InFlight(done).Should().BeFalse();
  }

  [Fact]
  public async Task The_all_rails_reconcile_settles_a_pieces_card_leg_that_a_poke_leaves_alone()
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 3, fingerprint: "fp_A"));
    var p = await w.CreateSource("card:fp_A", 30m);
    await w.Ok(w.Approve(p.Id));
    var leg = w.Now_(p.Id).Legs.Single();
    leg.Status.Should().Be(WithdrawalLegStatus.Processing);
    w.Gateway.RefundStatuses[RefundOf(leg)] = new RefundStatus
    {
      Outcome = PayoutOutcome.Settled, ConfirmationNumber = RefundOf(leg), GatewayStatus = "SETTLED", AcquirerReferenceNumber = null,
    };

    await w.Ok(w.Svc.Reconcile(p.Id, countInconclusive: false));
    w.Now_(p.Id).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Processing, "a webhook poke only re-checks PayNow legs");

    await w.Ok(w.Svc.Reconcile(p.Id, countInconclusive: false, allRails: true));
    var after = w.Now_(p.Id);
    after.Legs.Single().Status.Should().Be(WithdrawalLegStatus.Completed);
    after.Status.Status.Should().Be(WithdrawStatus.Completed);
  }

  [Fact]
  public async Task The_all_rails_reconcile_never_strikes_or_parks_an_unreadable_card_leg()
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 3, fingerprint: "fp_A"));
    var p = await w.CreateSource("card:fp_A", 30m);
    await w.Ok(w.Approve(p.Id));
    w.Gateway.RefundStatusAnswer = _ => Task.FromResult<Result<RefundStatus>>(new HttpRequestException("synthetic gateway outage"));

    for (var i = 0; i < 20; i++)
      await w.Ok(w.Svc.Reconcile(p.Id, countInconclusive: false, allRails: true));

    var after = w.Now_(p.Id);
    after.Status.Status.Should().Be(WithdrawStatus.Processing);
    after.ManualReason.Should().BeNull("never parked");
    var leg = after.Legs.Single();
    leg.Status.Should().Be(WithdrawalLegStatus.Processing);
    leg.Payout!.ReconcileAttempts.Should().Be(0, "no strike is counted");
  }
}
