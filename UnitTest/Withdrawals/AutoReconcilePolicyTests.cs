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
    // too short an interval for the per-minute limit: the cycle is stretched instead of rounding the cap up
    var slow = new AutoReconcileOption { MaxPerRun = 50, MaxPerMinute = 1, IntervalSeconds = 10 };
    ReconcileWorker.EffectiveIntervalSeconds(slow).Should().Be(60);
    ReconcileWorker.CycleCap(slow).Should().Be(1, "one per 60 s cycle = 1 per minute, not 6");
    ReconcileWorker.EffectiveIntervalSeconds(new AutoReconcileOption { MaxPerMinute = 4, IntervalSeconds = 10 }).Should().Be(15);
    ReconcileWorker.EffectiveIntervalSeconds(new AutoReconcileOption { MaxPerMinute = 60, IntervalSeconds = 60 }).Should().Be(60);
  }

  [Fact]
  public void Out_of_range_settings_are_clamped_and_the_defaults_are_the_documented_ones()
  {
    var d = ReconcileWorker.Settings(null);
    (d.Enabled, d.IntervalSeconds, d.MinAgeSeconds, d.MaxPerRun, d.MaxPerMinute, d.ItemSpacingMs, d.FreeMisses, d.MaxBackoffMinutes, d.DepositMaxAgeHours)
      .Should().Be((true, 60, 30, 50, 60, 250, 3, 30, 72));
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

// The all-rails, non-counting reconcile on the pieces harness, against the gateway answers a webhook poke
// never had to face on card legs: none of them may bind, settle, strike or park on ambiguous evidence.
public class AutoReconcileAllRailsTests
{
  private static string RefundOf(WithdrawalLeg leg) => LegGateway.RefundId(leg.GetRequestId());

  private static Task<Result<WithdrawalPrincipal>> Auto(LegWorld w, Guid id) => w.Svc.Reconcile(id, countInconclusive: false, allRails: true);

  private static async Task<(LegWorld W, WithdrawalPrincipal P, WithdrawalLeg Leg)> SentCard()
  {
    var w = new LegWorld().Card(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    await w.Ok(w.Approve(p.Id));
    return (w, p, w.Now_(p.Id).Legs.Single());
  }

  private static void Untouched(LegWorld w, Guid id, WithdrawalLeg before)
  {
    var after = w.Now_(id);
    after.Status.Status.Should().Be(WithdrawStatus.Processing);
    after.ManualReason.Should().BeNull("never parked");
    var leg = after.Legs.Single();
    (leg.Status, leg.Attempt, leg.Payout!.ReconcileAttempts, leg.Payout.ConfirmationNumber)
      .Should().Be((WithdrawalLegStatus.Processing, before.Attempt, 0, before.Payout!.ConfirmationNumber));
  }

  [Fact]
  public async Task Legs_still_in_flight_are_looked_at_before_settled_ones()
  {
    var w = new LegWorld().Card(1, 10).Card(2, 10);
    var p = await w.Create(LegWorld.Picks((1, 10), (2, 10)));
    await w.Ok(w.Approve(p.Id));
    var legs = w.Now_(p.Id).Legs.OrderBy(l => l.LegNo).ToArray();
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, legs[0].Attempt, RefundOf(legs[0]), PayoutOutcome.Settled, "SETTLED", "ARN-1"));
    w.Now_(p.Id).Legs.Single(l => l.LegNo == 1).Status.Should().Be(WithdrawalLegStatus.Completed);
    var asked = new List<string>();
    w.Gateway.RefundStatusAnswer = id =>
    {
      asked.Add(id);
      return Task.FromResult<Result<RefundStatus>>(new RefundStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = id, GatewayStatus = "ACCEPTED", AcquirerReferenceNumber = null });
    };

    await w.Ok(Auto(w, p.Id));

    asked.First().Should().Be(RefundOf(legs[1]), "the Processing leg first, the settled one after it");
  }

  [Fact]
  public async Task An_answer_about_a_different_refund_is_never_applied()
  {
    var (w, p, leg) = await SentCard();
    w.Gateway.RefundStatusAnswer = _ => Task.FromResult<Result<RefundStatus>>(new RefundStatus
    {
      Outcome = PayoutOutcome.Settled, ConfirmationNumber = "rfd_foreign", GatewayStatus = "SETTLED", AcquirerReferenceNumber = null,
    });
    for (var i = 0; i < 10; i++) await w.Ok(Auto(w, p.Id));
    Untouched(w, p.Id, leg);
    w.Count(Domain.Transaction.TransactionType.WithdrawComplete).Should().Be(0);
  }

  [Fact]
  public async Task Not_found_is_never_a_failure_nor_a_strike()
  {
    var (w, p, leg) = await SentCard();
    w.Gateway.RefundStatuses[RefundOf(leg)] = new RefundStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null, AcquirerReferenceNumber = null };
    for (var i = 0; i < 10; i++) await w.Ok(Auto(w, p.Id));
    Untouched(w, p.Id, leg);
    w.Count(Domain.Transaction.TransactionType.WithdrawReturned).Should().Be(0);
  }

  private static async Task<(LegWorld W, WithdrawalPrincipal P, RefundRequest Sent)> LostRefund()
  {
    var w = new LegWorld().Card(1, 10);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    RefundRequest? sent = null;
    w.Gateway.RefundBehavior = r => { sent = r; return new TimeoutException("Synthetic lost refund response"); };
    (await w.Approve(p.Id)).IsFailure().Should().BeTrue();
    w.Gateway.RefundBehavior = null;
    return (w, p, sent!);
  }

  private static GatewayRefund Listed(RefundRequest sent, string id, PayoutOutcome outcome) => new()
  {
    Id = id, PaymentIntentId = sent.PaymentIntentId, Amount = sent.Amount, Outcome = outcome, AcquirerReferenceNumber = null,
    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, RequestId = sent.RequestId,
  };

  [Fact]
  public async Task A_lost_refund_id_with_one_exact_match_is_bound_once_without_resending()
  {
    var (w, p, sent) = await LostRefund();
    w.Gateway.Refunds[LegGateway.RefundId(sent.RequestId)] = sent;
    await w.Ok(Auto(w, p.Id));
    var leg = w.Now_(p.Id).Legs.Single();
    leg.Status.Should().Be(WithdrawalLegStatus.Processing);
    leg.Refund!.AirwallexRefundId.Should().Be(LegGateway.RefundId(sent.RequestId));
    w.Gateway.RefundCalls.Should().ContainSingle("recovery never re-sends");
  }

  [Fact]
  public async Task A_lost_refund_id_with_several_matches_binds_nothing_and_never_parks()
  {
    var (w, p, sent) = await LostRefund();
    w.Gateway.ListRefundsAnswer = _ => Task.FromResult<Result<List<GatewayRefund>>>(
      new List<GatewayRefund> { Listed(sent, "rfd_a", PayoutOutcome.Settled), Listed(sent, "rfd_b", PayoutOutcome.Settled) });
    for (var i = 0; i < 10; i++) await w.Ok(Auto(w, p.Id));
    var after = w.Now_(p.Id);
    (after.Status.Status, after.ManualReason).Should().Be((WithdrawStatus.Processing, (string?)null));
    var leg = after.Legs.Single();
    leg.Refund!.AirwallexRefundId.Should().BeNull();
    leg.Payout!.ReconcileAttempts.Should().Be(0, "ambiguous evidence parks only in the counting sweep (tin / admin)");
    w.Count(Domain.Transaction.TransactionType.WithdrawComplete).Should().Be(0);
  }

  [Fact]
  public async Task A_failed_card_leg_an_admin_claimed_is_never_revived_by_a_live_refund()
  {
    // claims exist on single-source card withdrawals only
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 3, fingerprint: "fp_A"));
    var p = await w.CreateSource("card:fp_A", 30m);
    await w.Ok(w.Approve(p.Id));
    var leg = w.Now_(p.Id).Legs.Single();
    // a failure the gateway cannot prove yet: the leg is Failed but not returned
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Failed, "FAILED"));
    // the admin checks the gateway (it now proves the failure) and claims the leg to pay it by hand
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying by hand"));
    // ...and then the same refund shows up alive again at the gateway
    w.Gateway.RefundStatuses[RefundOf(leg)] = new RefundStatus
    {
      Outcome = PayoutOutcome.InFlight, ConfirmationNumber = RefundOf(leg), GatewayStatus = "ACCEPTED", AcquirerReferenceNumber = null,
    };

    for (var i = 0; i < 3; i++) await w.Ok(Auto(w, p.Id));

    var after = w.Now_(p.Id).Legs.Single();
    after.Status.Should().Be(WithdrawalLegStatus.Failed, "a claimed leg is never reopened");
    after.ManualClaimedBy.Should().Be("admin-1");
    w.Count(Domain.Transaction.TransactionType.WithdrawReturned).Should().Be(0);
    w.Count(Domain.Transaction.TransactionType.WithdrawComplete).Should().Be(0);
  }
}
