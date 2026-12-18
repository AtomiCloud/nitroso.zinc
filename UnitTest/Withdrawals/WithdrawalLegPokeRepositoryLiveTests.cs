using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

public class WithdrawalLegPokeRepositoryLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  [LocalPostgresFact]
  public async Task Transfer_id_and_fallback_sweep_discover_paynow_legs_on_RMI_parents_and_rotate_by_leg_checks()
  {
    var rig = await NewRig(); var card = await rig.Card(10); var paynow = await rig.PayNow(30);
    var mixed = await rig.Create((card, 10), (paynow, 10));
    var pending = await rig.Create((paynow, 10)); var other = await rig.Create((paynow, 10));
    await rig.ApproveOk(mixed.Id); await rig.ApproveOk(other.Id);
    var cardLeg = (await rig.Read(mixed.Id)).Legs.Single(l => l.Rail == WithdrawalLegRail.Card);
    await rig.Do(s => s.ObserveRefund(mixed.Id, cardLeg.LegNo, cardLeg.Attempt, cardLeg.Refund!.AirwallexRefundId!, PayoutOutcome.Failed, "FAILED"));
    (await rig.Read(mixed.Id)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    async Task Stamp(Guid id, int year)
    {
      await using var db = pg.Context();
      var saved = await kit.Manager.Start<WithdrawalPrincipal>(async () => {
        var read = await kit.Legs(db).Lock(id); if (read.IsFailure()) return read.FailureOrDefault()!;
        var p = read.Get()!.Principal;
        return await kit.Legs(db).Save(p with { Legs = p.Legs.Select(l => l.Rail == WithdrawalLegRail.PayNow
          ? l with { Payout = l.Payout! with { GatewayCheckedAt = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc) } } : l).ToArray() });
      });
      saved.IsSuccess().Should().BeTrue(saved.FailureOrDefault()?.ToString());
    }
    await Stamp(mixed.Id, 2010); await Stamp(other.Id, 2011);
    await using var query = pg.Context(); var repo = new WithdrawalRepository(query, NullLogger<WithdrawalRepository>.Instance);
    var transfer = (await rig.Read(mixed.Id)).Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow).Payout!.ConfirmationNumber!;
    (await repo.FindIdByTransferId(transfer)).Get().Should().Be(mixed.Id);
    (await repo.FindIdByTransferId(cardLeg.Refund!.AirwallexRefundId!)).Get().Should().BeNull();
    (await repo.OpenPayNowPayoutIds(2)).Get().Should().Equal(mixed.Id, other.Id).And.NotContain(pending.Id);
    rig.Gateway.RefundStatusAnswer = _ => throw new InvalidOperationException("payout pokes must not fetch cards");
    (await rig.Run(s => s.Reconcile(mixed.Id, false))).IsSuccess().Should().BeTrue();
    (await repo.OpenPayNowPayoutIds(2)).Get().Should().Equal(other.Id, mixed.Id);
    (await rig.Read(mixed.Id)).Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow).Payout!.ReconcileAttempts.Should().Be(0);
    await kit.AssertInvariant(rig.Wallet);
  }
}
