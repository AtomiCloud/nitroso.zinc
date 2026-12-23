using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// Abuse review findings #13 / #14 on REAL Postgres (opt-in with ZINC_TEST_POSTGRES_BIN): the manual-resolution
// claim against the automatic return, with explicit interleavings (gates at the gateway proof, no sleeps),
// and the late settlement after a return through the webhook and through reconcile, with every real
// repository, lock and CHECK constraint. Synthetic rows only, fake gateway.
public class PiecesManualLateLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  private const string Visa = "card:visa-4242";

  private static string RefundOf(WithdrawalLeg leg) => LegGateway.RefundId(leg.GetRequestId());

  // the gateway really did settle this refund (a webhook is only believed after one fresh read)
  private static void Settled(Rig rig, WithdrawalLeg leg) => rig.Gateway.RefundStatuses[RefundOf(leg)] = new RefundStatus {
    Outcome = PayoutOutcome.Settled, ConfirmationNumber = RefundOf(leg), AcquirerReferenceNumber = "ARN-LATE", GatewayStatus = "SETTLED" };

  // The first `Expected` gateway status reads wait (all of them entered) until Release; later reads pass.
  private sealed class ProofGate(LegGateway gateway, int expected)
  {
    private int calls;
    public TaskCompletionSource AllEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Func<string, Task<Result<RefundStatus>>> Answer => async id =>
    {
      var n = Interlocked.Increment(ref calls);
      if (n <= expected)
      {
        if (n == expected) AllEntered.TrySetResult();
        await Release.Task.WaitAsync(TimeSpan.FromSeconds(60));
      }
      return gateway.RefundStatuses[id];
    };
  }

  private static async Task<(WithdrawalPrincipal P, WithdrawalLeg Leg)> FailedUnproven(Rig rig, decimal amount = 30m)
  {
    await rig.Card(amount);
    var p = await rig.CreateSource(Visa, amount);
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, 1, proven: false);
    var read = await rig.Read(p.Id);
    (read.Status.Status, read.ManualReason).Should().Be((WithdrawStatus.Processing, "card_refund_returning"));
    var leg = read.Legs.Single();
    rig.Gateway.ConfirmFailedRefund(RefundOf(leg)); // now provable: the next return WOULD go through
    return (read, leg);
  }

  // a duplicate failure event: a harmless no-op that still runs the post-commit return (one proof read)
  private static Task<Result<WithdrawalPrincipal>> Return(Rig rig, WithdrawalPrincipal p, WithdrawalLeg leg) =>
    rig.Run(s => s.ObserveRefund(p.Id, leg.LegNo, leg.Attempt, RefundOf(leg), PayoutOutcome.Failed, "FAILED"));

  private async Task<(decimal Usable, decimal Reserve)> Wallet(Guid wallet)
  {
    var books = await kit.Books(wallet);
    return (books.Wallet.Usable, books.Wallet.WithdrawReserve);
  }

  private async Task<int> Count(Guid wallet, TransactionType type) =>
    (await kit.Books(wallet)).Rows.Count(t => t.TransactionType == (short)type);

  // ------------------------------------------------------------------ #13 (repro of the exploit)

  [LocalPostgresFact]
  public async Task Mark_paid_without_a_claim_is_refused_while_the_return_is_pending_and_nothing_changes()
  {
    var rig = await NewRig();
    var (p, leg) = await FailedUnproven(rig);

    var manual = await rig.Run(s => s.MarkPaid(p.Id, leg.Id, "staff-1", new MemoryStream([1, 2, 3])));

    Code(manual).Should().Be("manual_claim_required");
    var read = await rig.Read(p.Id);
    (read.Legs.Single().Status, read.Legs.Single().Receipt).Should().Be((WithdrawalLegStatus.Failed, (string?)null));
    (await Wallet(rig.Wallet)).Should().Be((0m, 30m));
    // and the automatic return is untouched: it still goes through
    await rig.Do(s => s.Reconcile(p.Id));
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Rejected);
    (await Wallet(rig.Wallet)).Should().Be((30m, 0m));
    await kit.AssertInvariant(rig.Wallet);
  }

  // ------------------------------------------------------------------ #13 claim vs return (real PG, explicit interleavings)

  [LocalPostgresFact]
  public async Task A_claim_committed_while_the_return_is_past_its_proof_makes_the_return_refuse_the_leg()
  {
    var rig = await NewRig();
    var (p, leg) = await FailedUnproven(rig);
    var gate = new ProofGate(rig.Gateway, 1);
    rig.Gateway.RefundStatusAnswer = gate.Answer;

    var returning = Task.Run(() => Return(rig, p, leg));
    await gate.AllEntered.Task.WaitAsync(TimeSpan.FromSeconds(60)); // the return holds a fresh proof, no lock yet
    var claimed = await rig.Run(s => s.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying it by hand", true));
    claimed.IsSuccess().Should().BeTrue(claimed.FailureOrDefault()?.ToString());
    gate.Release.SetResult();
    (await returning).IsSuccess().Should().BeTrue();

    var read = await rig.Read(p.Id);
    var held = read.Legs.Single();
    (held.Status, held.ManualClaimedBy).Should().Be((WithdrawalLegStatus.Failed, "admin-1"), "the claim won: the return refused the leg under the lock");
    (read.Status.Status, read.ManualReason).Should().Be((WithdrawStatus.RequireManualIntervention, "manual_resolution_claimed"));
    (await Wallet(rig.Wallet)).Should().Be((0m, 30m));
    (await Count(rig.Wallet, TransactionType.WithdrawReturned)).Should().Be(0);
    await kit.AssertInvariant(rig.Wallet);

    // the manual payment is now allowed and settles the reserve exactly once
    rig.Gateway.RefundStatusAnswer = null;
    var paid = await rig.Run(s => s.MarkPaid(p.Id, leg.Id, "admin-1", new MemoryStream([7]), HandPayments.CashOut));
    paid.IsSuccess().Should().BeTrue(paid.FailureOrDefault()?.ToString());
    var done = await rig.Read(p.Id);
    (done.Status.Status, done.Legs.Single().Status, done.ReserveCollectedAt != null).Should().Be((WithdrawStatus.Completed, WithdrawalLegStatus.Completed, true));
    (await Wallet(rig.Wallet)).Should().Be((0m, 0m));
    (await Count(rig.Wallet, TransactionType.WithdrawReturned)).Should().Be(0);
    (await Count(rig.Wallet, TransactionType.WithdrawComplete)).Should().Be(1);
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task A_return_committed_while_the_claim_is_past_its_proof_refuses_the_claim()
  {
    var rig = await NewRig();
    var (p, leg) = await FailedUnproven(rig);
    var gate = new ProofGate(rig.Gateway, 1);
    rig.Gateway.RefundStatusAnswer = gate.Answer;

    var claiming = Task.Run(() => rig.Run(s => s.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying it by hand", true)));
    await gate.AllEntered.Task.WaitAsync(TimeSpan.FromSeconds(60)); // the claim holds a fresh proof, no lock yet
    var returned = await Return(rig, p, leg);
    returned.IsSuccess().Should().BeTrue(returned.FailureOrDefault()?.ToString());
    (await rig.Read(p.Id)).Legs.Single().Status.Should().Be(WithdrawalLegStatus.ReturnedToWallet);
    gate.Release.SetResult();

    Code(await claiming).Should().Be("leg_already_returned", "the money is back in the wallet: nobody pays it by hand on top");
    var read = await rig.Read(p.Id);
    (read.Status.Status, read.Legs.Single().ManualClaimed).Should().Be((WithdrawStatus.Rejected, false));
    (await Wallet(rig.Wallet)).Should().Be((30m, 0m));
    (await Count(rig.Wallet, TransactionType.WithdrawReturned)).Should().Be(1);
    Code(await rig.Run(s => s.MarkPaid(p.Id, leg.Id, "admin-1", new MemoryStream([1])))).Should().Be("leg_not_failed");
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task A_claim_and_a_return_released_together_never_both_win()
  {
    for (var round = 0; round < 4; round++)
    {
      var rig = await NewRig();
      var (p, leg) = await FailedUnproven(rig);
      var gate = new ProofGate(rig.Gateway, 2); // BOTH proofs are in hand, then both race for the locks
      rig.Gateway.RefundStatusAnswer = gate.Answer;
      var returning = Task.Run(() => Return(rig, p, leg));
      var claiming = Task.Run(() => rig.Run(s => s.ClaimManualResolution(p.Id, leg.Id, "admin-1", "by hand", true)));
      await gate.AllEntered.Task.WaitAsync(TimeSpan.FromSeconds(60));
      gate.Release.SetResult();
      var claim = await claiming; await returning;

      var read = await rig.Read(p.Id);
      var l = read.Legs.Single();
      var books = await Wallet(rig.Wallet);
      if (claim.IsSuccess())
      {
        (l.Status, l.ManualClaimed, books).Should().Be((WithdrawalLegStatus.Failed, true, (0m, 30m)), $"round {round}: claim won");
        (await Count(rig.Wallet, TransactionType.WithdrawReturned)).Should().Be(0);
      }
      else
      {
        Code(claim).Should().Be("leg_already_returned");
        (l.Status, l.ManualClaimed, books).Should().Be((WithdrawalLegStatus.ReturnedToWallet, false, (30m, 0m)), $"round {round}: return won");
        (await Count(rig.Wallet, TransactionType.WithdrawReturned)).Should().Be(1);
      }
      await kit.AssertInvariant(rig.Wallet);
    }
  }

  // ------------------------------------------------------------------ #14 failure -> return -> late success

  private async Task<(Rig Rig, WithdrawalPrincipal P, WithdrawalLeg Leg)> Returned()
  {
    var rig = await NewRig();
    // PayNow money that is not the returned card money: once the gateway shows that card refund settled, the
    // card money itself is quarantined (funding_reversed, review #3), so a refused create below can only be the freeze
    await rig.PayNow(20);
    await rig.Card(30);
    var p = await rig.CreateSource(Visa, 30m);
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, 1);
    var read = await rig.Read(p.Id);
    (read.Status.Status, read.Legs.Single().Status).Should().Be((WithdrawStatus.Rejected, WithdrawalLegStatus.ReturnedToWallet));
    (await Wallet(rig.Wallet)).Should().Be((50m, 0m));
    return (rig, p, read.Legs.Single());
  }

  private async Task AssertParkedAndFrozen(Rig rig, WithdrawalPrincipal p, WithdrawalLeg leg)
  {
    var read = await rig.Read(p.Id);
    (read.Status.Status, read.ManualReason).Should().Be((WithdrawStatus.RequireManualIntervention, "late_settlement_after_return"));
    var flagged = read.Legs.Single();
    (flagged.Status, flagged.LateSettlementOpen, flagged.Refund!.Status).Should().Be((WithdrawalLegStatus.ReturnedToWallet, true, RefundFragmentStatus.Settled));
    flagged.Payout!.GatewayStatus.Should().Be("SETTLED");
    flagged.Payout.LastError.Should().Contain("LATE SETTLEMENT");
    // the ledger and the pieces are untouched: finance decides what to debit
    (await Wallet(rig.Wallet)).Should().Be((50m, 0m));
    (await Count(rig.Wallet, TransactionType.WithdrawReturned)).Should().Be(1);
    await kit.AssertInvariant(rig.Wallet);
    Code(await rig.TryCreateSource("paynow", 10m)).Should().Be("withdrawals_frozen");
    (await Wallet(rig.Wallet)).Should().Be((50m, 0m), "a refused create reserves nothing");
  }

  [LocalPostgresFact]
  public async Task Failure_then_return_then_late_success_via_the_webhook_parks_freezes_and_resolves()
  {
    var (rig, p, leg) = await Returned();

    Settled(rig, leg);
    var late = await rig.Do(s => s.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));

    late.Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    await AssertParkedAndFrozen(rig, p, leg);
    // a replayed late event and a reconcile are no-ops
    await rig.Do(s => s.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));
    await rig.Do(s => s.Reconcile(p.Id));
    await AssertParkedAndFrozen(rig, p, leg);
    // an admin cannot reject / approve it away
    Code(await rig.Run(s => s.Reject(p.Id, rig.User, "again"))).Should().Be("withdrawal_in_flight");

    await rig.Do(s => s.ResolveLateSettlement(p.Id, leg.Id, "admin-1", "recovered 30.00, F-1"));
    var read = await rig.Read(p.Id);
    (read.Status.Status, read.ManualReason, read.Legs.Single().LateResolvedBy).Should().Be((WithdrawStatus.Rejected, (string?)null, "admin-1"));
    (await rig.TryCreateSource("paynow", 10m)).IsSuccess().Should().BeTrue("resolved: the wallet withdraws again");
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task Failure_then_return_then_late_success_via_reconcile_parks_freezes_and_resolves()
  {
    var (rig, p, leg) = await Returned();
    rig.Gateway.RefundStatuses[RefundOf(leg)] = new RefundStatus {
      Outcome = PayoutOutcome.Settled, ConfirmationNumber = RefundOf(leg), AcquirerReferenceNumber = "ARN-LATE", GatewayStatus = "SETTLED" };

    await rig.Do(s => s.Reconcile(p.Id)); // the watch window: a Rejected withdrawal is still looked at

    await AssertParkedAndFrozen(rig, p, leg);
    await rig.Do(s => s.ResolveLateSettlement(p.Id, leg.Id, "admin-1", "recovered 30.00, F-1"));
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Rejected);
  }

  [LocalPostgresFact]
  public async Task The_watch_lists_only_recently_returned_attempts_and_stops_once_flagged()
  {
    var (rig, p, leg) = await Returned();
    async Task<IReadOnlyList<Guid>> Listed(DateTime since)
    {
      await using var db = pg.Context();
      return (await new LateSettlementWatchRepository(db, NullLogger<LateSettlementWatchRepository>.Instance)
        .RecentlyReturnedWithdrawalIds(since, 50)).Get();
    }
    (await Listed(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow)).Should().Contain(p.Id);
    (await Listed(DateTime.UtcNow.AddDays(1))).Should().NotContain(p.Id, "returned before the window start");

    Settled(rig, leg);
    await rig.Do(s => s.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));
    (await Listed(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow)).Should().NotContain(p.Id, "already flagged");
  }

  [LocalPostgresFact]
  public async Task A_hand_paid_leg_whose_refund_settles_later_and_a_failed_event_after_it_are_safe_in_postgres()
  {
    var rig = await NewRig();
    await rig.PayNow(20); // withdrawable money, so a refused create below can only be the freeze
    var (p, leg) = await FailedUnproven(rig);
    await using (var db = pg.Context())
    {
      (await new LateSettlementWatchRepository(db, NullLogger<LateSettlementWatchRepository>.Instance)
        .RecentlyReturnedWithdrawalIds(DateTime.UtcNow.AddDays(-14), 100)).Get().Should().NotContain(p.Id, "nothing is paid or returned yet");
    }
    await rig.Do(s => s.ClaimManualResolution(p.Id, leg.Id, "admin-1", "bank transfer", true));
    await rig.Do(s => s.MarkPaid(p.Id, leg.Id, "admin-1", new MemoryStream([9]), HandPayments.CashOut));
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    await using (var db = pg.Context())
    {
      (await new LateSettlementWatchRepository(db, NullLogger<LateSettlementWatchRepository>.Instance)
        .RecentlyReturnedWithdrawalIds(DateTime.UtcNow.AddDays(-14), 100)).Get().Should().Contain(p.Id, "a hand-paid attempt is watched too");
    }

    Settled(rig, leg); // the refund settles after all: the customer was paid twice
    await rig.Do(s => s.Reconcile(p.Id));
    var read = await rig.Read(p.Id);
    (read.Status.Status, read.ManualReason).Should().Be((WithdrawStatus.RequireManualIntervention, "late_settlement_after_return"));
    (read.Legs.Single().Status, read.Legs.Single().LateSettlementOpen).Should().Be((WithdrawalLegStatus.Completed, true));
    Code(await rig.TryCreateSource("paynow", 10m)).Should().Be("withdrawals_frozen");

    // a FAILED event afterwards (the gateway flapping) neither breaks the CHECK constraint nor erases the evidence
    (await rig.Run(s => s.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Failed, "FAILED")))
      .FailureOrDefault().Should().BeOfType<StalePayoutEventException>("a hand-paid leg is never undone by an old gateway event");
    var after = (await rig.Read(p.Id)).Legs.Single();
    (after.Status, after.PostSettlementFailure, after.Refund!.Status).Should().Be((WithdrawalLegStatus.Completed, false, RefundFragmentStatus.Settled));
    await kit.AssertInvariant(rig.Wallet);
    await rig.Do(s => s.ResolveLateSettlement(p.Id, leg.Id, "admin-1", "recovered from the customer"));
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
  }

  [LocalPostgresFact]
  public async Task A_claimed_failed_leg_whose_refund_settles_anyway_parks_in_postgres_and_resolves_to_Completed()
  {
    var rig = await NewRig();
    await rig.PayNow(20);
    var (p, leg) = await FailedUnproven(rig);
    await rig.Do(s => s.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying by bank", true));
    Settled(rig, leg);

    await rig.Do(s => s.Reconcile(p.Id)); // the revive path would have completed + collected it silently

    var read = await rig.Read(p.Id);
    (read.Status.Status, read.ManualReason, read.ReserveCollectedAt).Should().Be((WithdrawStatus.RequireManualIntervention, "late_settlement_after_return", (DateTime?)null));
    (read.Legs.Single().Status, read.Legs.Single().LateSettlementOpen).Should().Be((WithdrawalLegStatus.Failed, true));
    (await Wallet(rig.Wallet)).Should().Be((20m, 30m));
    Code(await rig.TryCreateSource("paynow", 10m)).Should().Be("withdrawals_frozen");
    Code(await rig.Run(s => s.Reject(p.Id, rig.User, "away"))).Should().Be("withdrawals_frozen");

    await rig.Do(s => s.ResolveLateSettlement(p.Id, leg.Id, "admin-1", "recovering 30.00 from the customer"));
    var done = await rig.Read(p.Id);
    (done.Status.Status, done.Legs.Single().Status, done.ReserveCollectedAt != null).Should().Be((WithdrawStatus.Completed, WithdrawalLegStatus.Completed, true));
    (await Count(rig.Wallet, TransactionType.WithdrawComplete)).Should().Be(1);
    (await Wallet(rig.Wallet)).Should().Be((20m, 0m));
    await kit.AssertInvariant(rig.Wallet);
  }

  // a claimed leg is that admin's to pay: any other admin is refused (no override), the claimer releases first
  [LocalPostgresFact]
  public async Task Only_the_admin_holding_the_claim_can_mark_the_leg_paid()
  {
    var rig = await NewRig();
    var (p, leg) = await FailedUnproven(rig);
    await rig.Do(s => s.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying it by hand", true));

    // another admin (even one holding the owner role: there is no override) is refused, and nothing moves
    rig.Actor.Id = "admin-2";
    Code(await rig.Run(s => s.MarkPaid(p.Id, leg.Id, "admin-2", new MemoryStream([1])))).Should().Be("manual_claim_held");
    var held = await rig.Read(p.Id);
    (held.Legs.Single().Status, held.Legs.Single().Receipt, held.Legs.Single().ManualClaimedBy)
      .Should().Be((WithdrawalLegStatus.Failed, (string?)null, "admin-1"));
    (held.Status.Status, held.ReserveCollectedAt).Should().Be((WithdrawStatus.RequireManualIntervention, (DateTime?)null));
    (await Wallet(rig.Wallet)).Should().Be((0m, 30m));
    (await Count(rig.Wallet, TransactionType.WithdrawComplete)).Should().Be(0);
    await using (var db = pg.Context())
      (await db.AdminAuditEvents.CountAsync(x => x.WithdrawalId == p.Id && x.Type == Domain.Audit.AdminAuditTypes.WithdrawalLegMarkPaid))
        .Should().Be(0, "a refused mark-paid leaves no audit row");

    // the other admin cannot release it for them either; the holder can mark it paid
    Code(await rig.Run(s => s.ReleaseManualResolution(p.Id, leg.Id, "admin-2"))).Should().Be("manual_claim_held");
    rig.Actor.Id = "admin-1";
    var paid = await rig.Run(s => s.MarkPaid(p.Id, leg.Id, "admin-1", new MemoryStream([7]), HandPayments.CashOut));
    paid.IsSuccess().Should().BeTrue(paid.FailureOrDefault()?.ToString());
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    (await Wallet(rig.Wallet)).Should().Be((0m, 0m));
    await using var check = pg.Context();
    (await check.AdminAuditEvents.CountAsync(x => x.WithdrawalId == p.Id && x.Type == Domain.Audit.AdminAuditTypes.WithdrawalLegMarkPaid)).Should().Be(1);
  }

  [LocalPostgresFact]
  public async Task After_the_holder_releases_nobody_can_mark_it_paid_without_claiming_again()
  {
    var rig = await NewRig();
    var (p, leg) = await FailedUnproven(rig);
    await rig.Do(s => s.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying it by hand", true));
    await rig.Do(s => s.ReleaseManualResolution(p.Id, leg.Id, "admin-1"));

    // released: the claim is gone, so mark-paid is refused for everybody, including the previous holder
    // (the leg may already be on its way back to the wallet, which is also a refusal)
    foreach (var admin in new[] { "admin-1", "admin-2" })
      Code(await rig.Run(s => s.MarkPaid(p.Id, leg.Id, admin, new MemoryStream([1])))).Should().BeOneOf("manual_claim_required", "leg_not_failed");
    (await Count(rig.Wallet, TransactionType.WithdrawComplete)).Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task Reject_is_refused_while_a_leg_is_claimed_in_postgres_and_the_reserve_stays_put()
  {
    var rig = await NewRig();
    var (p, leg) = await FailedUnproven(rig);
    await rig.Do(s => s.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying by hand", true));
    Code(await rig.Run(s => s.Reject(p.Id, rig.User, "stuck"))).Should().Be("withdrawal_in_flight");
    Code(await rig.Run(s => s.ReleaseManualResolution(p.Id, leg.Id, "admin-2"))).Should().Be("manual_claim_held");
    (await Wallet(rig.Wallet)).Should().Be((0m, 30m));
  }

  [LocalPostgresFact]
  public async Task The_watch_lists_the_newest_returns_first_and_keeps_a_parked_withdrawal_with_a_moving_card_leg()
  {
    var (rigA, a, _) = await Returned();
    var (rigB, b, _) = await Returned(); // returned after A
    async Task<IReadOnlyList<Guid>> Listed(int limit)
    {
      await using var db = pg.Context();
      return (await new LateSettlementWatchRepository(db, NullLogger<LateSettlementWatchRepository>.Instance)
        .RecentlyReturnedWithdrawalIds(DateTime.UtcNow.AddDays(-14), limit)).Get();
    }
    (await Listed(1)).Should().Equal(b.Id);
    (await Listed(2)).Should().BeEquivalentTo(new[] { a.Id, b.Id });

    // two cards: leg 2 returns and settles late (parked) while leg 1 is still in flight: still listed, so it is still reconciled
    var rig = await NewRig();
    await rig.Card(20); await rig.Card(30);
    var p = await rig.CreateSource(Visa, 50m);
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, 2);
    var two = (await rig.Read(p.Id)).Legs.Single(l => l.LegNo == 2);
    Settled(rig, two);
    await rig.Do(s => s.ObserveRefund(p.Id, 2, two.Attempt, RefundOf(two), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));
    var parked = await rig.Read(p.Id);
    (parked.ManualReason, parked.Legs.Single(l => l.LegNo == 1).Status).Should().Be(("late_settlement_after_return", WithdrawalLegStatus.Processing));
    (await Listed(100)).Should().Contain(p.Id);
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task A_withdrawal_created_just_before_the_late_settlement_is_still_frozen_at_approve()
  {
    var rig = await NewRig();
    // PayNow money that is not the returned card money: once the gateway shows that card refund settled, the
    // card money itself is quarantined (funding_reversed, review #3), so a refused create below can only be the freeze
    await rig.PayNow(30);
    await rig.Card(30);
    var first = await rig.CreateSource(Visa, 30m);
    await rig.ApproveOk(first.Id);
    await rig.FailCard(first.Id, 1);
    var leg = (await rig.Read(first.Id)).Legs.Single();
    (await Wallet(rig.Wallet)).Should().Be((60m, 0m));

    // a new PayNow withdrawal's create takes the wallet lock and is held right there
    var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    // the 1st settings read is the quote (outside any lock); the 2nd is the create re-quoting under the wallet lock
    var reads = 0;
    rig.BeforeSettings = async () => { if (Interlocked.Increment(ref reads) == 2) { inside.TrySetResult(); await go.Task.WaitAsync(TimeSpan.FromSeconds(60)); } };
    var creating = Task.Run(() => rig.TryCreateSource("paynow", 30m));
    await inside.Task.WaitAsync(TimeSpan.FromSeconds(60));
    Settled(rig, leg);
    var observing = Task.Run(() => rig.Run(s => s.ObserveRefund(first.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE")));
    await using (var db = pg.Context())
    await using (var monitor = new NpgsqlConnection(db.Database.GetConnectionString()))
    {
      await monitor.OpenAsync();
      var blocked = 0;
      for (var i = 0; i < 400 && blocked == 0; i++)
      {
        await using var cmd = new NpgsqlCommand("SELECT count(*)::int FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND wait_event_type='Lock'", monitor);
        blocked = (int)(await cmd.ExecuteScalarAsync())!;
        if (blocked == 0) await Task.Delay(25);
      }
      blocked.Should().BeGreaterThan(0, "the late-settlement commit must wait for the wallet lock the create holds");
    }
    rig.BeforeSettings = null;
    go.SetResult();
    var created = await creating;
    created.IsSuccess().Should().BeTrue(created.FailureOrDefault()?.ToString());
    (await observing).IsSuccess().Should().BeTrue();

    // it slipped in before the incident, but nothing of this wallet may be approved now
    var second = created.Get();
    Code(await rig.Approve(second.Id)).Should().Be("withdrawals_frozen");
    rig.Gateway.PayoutCalls.Should().BeEmpty();
    await rig.Do(s => s.ResolveLateSettlement(first.Id, leg.Id, "admin-1", "recovered"));
    (await rig.Approve(second.Id)).IsSuccess().Should().BeTrue();
    await kit.AssertInvariant(rig.Wallet);
  }
}
