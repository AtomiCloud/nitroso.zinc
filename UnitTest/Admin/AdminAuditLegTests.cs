using CSharp_Result;
using Domain.Audit;
using Domain.Transaction;
using Domain.Withdrawal;
using UnitTest.Withdrawals;

namespace UnitTest.Admin;

// Every admin decision on a pieces withdrawal writes exactly one audit entry with the right ids and amounts,
// inside the action's (fake) transaction: a refused or rolled-back action leaves none, and a failed audit
// write rolls the action back. The real-Postgres side is AdminAuditLiveTests.
public class AdminAuditLegTests
{
  private const string Fp = "card:fp_A";

  private static string RefundOf(WithdrawalLeg leg) => LegGateway.RefundId(leg.GetRequestId());

  private static async Task<(LegWorld World, WithdrawalPrincipal P, WithdrawalLeg Leg)> FailedCard(decimal amount = 30m, bool payNowFunds = false)
  {
    var w = new LegWorld(x => { x.Card(1, amount, ageDays: 3, fingerprint: "fp_A"); if (payNowFunds) x.PayNow(2, 20m, ageDays: 2); });
    var p = await w.CreateSource(Fp, amount);
    await w.Ok(w.Approve(p.Id));
    var leg = w.Now_(p.Id).Legs.Single();
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Failed, "FAILED"));
    return (w, p, w.Now_(p.Id).Legs.Single());
  }

  [Fact]
  public async Task Approve_of_a_card_and_paynow_withdrawal_is_one_entry_with_both_legs_and_a_hashed_beneficiary()
  {
    var w = new LegWorld(x => x.Card(1, 20).PayNow(2, 20));
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 20)));
    w.Audit.Entries.Should().BeEmpty();

    await w.Ok(w.Approve(p.Id));

    var e = w.Audit.Entries.Should().ContainSingle().Subject;
    (e.Type, e.Outcome, e.WithdrawalId, e.Amount, e.LegId).Should().Be((AdminAuditTypes.WithdrawalApprove, "approved", p.Id, 40m, (Guid?)null));
    e.Details["legCount"].Should().Be("2");
    var legs = w.Now_(p.Id).Legs;
    legs.Should().AllSatisfy(l => e.Details["legs"].Should().Contain(l.Id.ToString()));
    e.Fee.Should().Be(legs.Sum(l => l.Fee));
    e.Beneficiaries.Should().ContainSingle().Which.Name.Should().Be(LegWorld.Name, "hashed by the recorder, never stored");
    e.Details.Values.Should().NotContain(v => v != null && (v.Contains("TAN") || v.Contains("91234567")));
  }

  [Fact]
  public async Task Approve_details_say_which_payment_and_top_up_each_leg_pays_without_last4_and_keep_the_legs_string_unchanged()
  {
    var w = new LegWorld(x => x.Card(1, 20, ageDays: 3, last4: "0008").Card(2, 10, ageDays: 2, brand: "mastercard", last4: "2267", method: "googlepay").PayNow(3, 20));
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 10), (3, 20)));

    await w.Ok(w.Approve(p.Id));

    var legs = w.Now_(p.Id).Legs.OrderBy(l => l.LegNo).ToArray();
    var details = w.Audit.Entries.Single().Details;
    details["legs"].Should().Be(string.Join(";", legs.Select(l =>
      $"{l.Id}:{l.LegNo}:{l.Rail}:{AdminAuditEntry.Money(l.Gross)}:{AdminAuditEntry.Money(l.Net)}:{l.Attempt}")), "argon parses these six fields");

    var entries = details["legDetail"]!.Split(';').Select(e => e.Split('|')).ToArray();
    entries.Should().HaveCount(3).And.AllSatisfy(e => e.Should().HaveCount(8));
    entries.Select(e => (e[0], e[1], e[2], e[3])).Should().Equal(
      ("1", "Card", "visa", legs[0].Slices.Single().PaymentId!.Value.ToString()),
      ("2", "Card", "mastercard", legs[1].Slices.Single().PaymentId!.Value.ToString()),
      ("3", "PayNow", "", ""));
    entries.Should().NotContain(e => e.Contains("0008") || e.Contains("2267"), "the card's last4 is never stored in the trail");
    entries.Zip(legs).Should().AllSatisfy(x =>
    {
      x.First[4].Should().Be(x.Second.Slices.Min(s => s.PieceCreatedAt).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
      x.First[5..].Should().Equal(AdminAuditEntry.Money(x.Second.Gross), AdminAuditEntry.Money(x.Second.Fee), AdminAuditEntry.Money(x.Second.Net));
    });
    details.Values.Should().NotContain(v => v != null && (v.Contains("TAN") || v.Contains("91234567")));
  }

  [Fact]
  public void The_leg_detail_encoding_is_eight_fields_whatever_the_card_brand_says()
  {
    var at = new DateTime(2026, 12, 19, 3, 0, 0, 750, DateTimeKind.Utc);
    var lot = new WithdrawalLegSlice(Guid.NewGuid(), 20m, 0.5m, Domain.Wallet.Lots.LotSource.Card, at, Guid.Parse("abcdef01-2345-6789-abcd-ef0123456789"), "int_x");
    var card = new WithdrawalLeg
    {
      Id = Guid.NewGuid(), WithdrawalId = Guid.NewGuid(), LegNo = 1, Rail = WithdrawalLegRail.Card, Gross = 20m, Fee = 0.5m, Net = 19.5m,
      Card = new Domain.Withdrawal.Pieces.PieceCard("visa", "4242"), Slices = [lot],
    };
    var payNow = card with
    {
      LegNo = 2, Rail = WithdrawalLegRail.PayNow, PayNowFullName = "TAN AH KOW", PayNowPhone = "+65-91234567",
      Slices = [lot with { PieceCreatedAt = at.AddDays(2) }, lot with { PieceCreatedAt = at.AddDays(1) }],
    };

    AdminAuditPass.LegDetail([card, payNow]).Should().Be(
      "1|Card|visa|abcdef01-2345-6789-abcd-ef0123456789|2026-12-19T03:00:00Z|20.00|0.50|19.50;2|PayNow|||2026-12-20T03:00:00Z|20.00|0.50|19.50");
    AdminAuditPass.LegDetail([card with { Card = new("a|b;c", null), Slices = [] }])
      .Should().Be("1|Card|a b c|||20.00|0.50|19.50");
  }

  [Fact]
  public async Task Reject_writes_one_entry_with_its_ledger_and_a_failed_audit_write_rolls_the_reject_back()
  {
    var w = new LegWorld(x => x.PayNow(1, 30));
    var p = await w.Create(LegWorld.Picks((1, 20)));
    var ledger = w.Ledger.Count;

    w.Audit.Fail = true;
    (await w.Svc.Reject(p.Id, "admin-1", "fraud check")).IsFailure().Should().BeTrue();
    (w.Now_(p.Id).Status.Status, w.Ledger.Count, w.State.Balance.WithdrawReserve).Should().Be((WithdrawStatus.Pending, ledger, 20m),
      "no reject without its audit row");
    w.Audit.Entries.Should().BeEmpty();

    w.Audit.Fail = false;
    await w.Ok(w.Svc.Reject(p.Id, "admin-1", "fraud check"));
    var e = w.Audit.Entries.Should().ContainSingle().Subject;
    (e.Type, e.Reason, e.Details["released"]).Should().Be((AdminAuditTypes.WithdrawalReject, "fraud check", "20.00"));
    e.LedgerTransactionId.Should().NotBeNull();
  }

  [Fact]
  public async Task Cancel_is_audited_only_when_an_admin_makes_it()
  {
    var w = new LegWorld(x => x.PayNow(1, 50));
    var mine = await w.Create(LegWorld.Picks((1, 20)));
    w.Audit.Actor.Kind = AdminAuditActorKinds.User;
    await w.Ok(w.Svc.Cancel(mine.Id, LegWorld.UserId, "changed my mind"));
    w.Audit.Entries.Should().BeEmpty();

    var theirs = await w.Create(LegWorld.Picks((1, 20)));
    w.Audit.Actor.Kind = AdminAuditActorKinds.Admin;
    await w.Ok(w.Svc.Cancel(theirs.Id, LegWorld.UserId, "cancelled for the upgrade"));
    w.Audit.Entries.Should().ContainSingle().Which.Type.Should().Be(AdminAuditTypes.WithdrawalCancel);
  }

  [Fact]
  public async Task Claim_and_mark_paid_each_write_one_entry_and_a_refused_claim_writes_none()
  {
    var (w, p, leg) = await FailedCard();
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    (await w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", " ", true)).IsFailure().Should().BeTrue();
    w.Audit.Entries.Where(x => x.Type != AdminAuditTypes.WithdrawalApprove).Should().BeEmpty();

    await w.Ok(w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "card closed, paying by bank", true));
    await w.Ok(w.Svc.MarkPaid(p.Id, leg.Id, "admin-1", new MemoryStream([1]), HandPayments.CashOut));

    var claim = w.Audit.Of(AdminAuditTypes.WithdrawalLegClaimManual).Should().ContainSingle().Subject;
    (claim.LegId, claim.Reason, claim.Amount).Should().Be((leg.Id, "card closed, paying by bank", leg.Gross));
    var paid = w.Audit.Of(AdminAuditTypes.WithdrawalLegMarkPaid).Should().ContainSingle().Subject;
    (paid.LegId, paid.Direction, paid.Amount, paid.Fee).Should().Be((leg.Id, AdminAuditDirections.Debit, leg.Gross, leg.Fee));
    paid.Details["net"].Should().Be(AdminAuditEntry.Money(leg.Net));
  }

  [Fact]
  public async Task Releasing_a_claim_writes_one_entry()
  {
    var (w, p, leg) = await FailedCard();
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.ClaimManualResolution(p.Id, leg.Id, "admin-1", "looking into it", true));
    (await w.Svc.ReleaseManualResolution(p.Id, leg.Id, "admin-2")).IsFailure().Should().BeTrue("only the claimer releases");

    await w.Ok(w.Svc.ReleaseManualResolution(p.Id, leg.Id, "admin-1"));

    w.Audit.Of(AdminAuditTypes.WithdrawalLegReleaseManual).Should().ContainSingle().Which.LegId.Should().Be(leg.Id);
  }

  [Fact]
  public async Task Resolving_a_late_settlement_writes_one_entry()
  {
    var (w, p, leg) = await FailedCard(payNowFunds: true);
    w.Gateway.ConfirmFailedRefund(RefundOf(leg));
    await w.Ok(w.Svc.Sync(p.Id));
    leg = w.Now_(p.Id).Legs.Single();
    w.Gateway.RefundStatuses[RefundOf(leg)] = new RefundStatus
    {
      Outcome = PayoutOutcome.Settled, ConfirmationNumber = RefundOf(leg), AcquirerReferenceNumber = "ARN-LATE", GatewayStatus = "SETTLED",
    };
    await w.Ok(w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, RefundOf(leg), PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));

    await w.Ok(w.Svc.ResolveLateSettlement(p.Id, leg.Id, "admin-1", "debited 30.00 by hand, ticket F-1"));

    var e = w.Audit.Of(AdminAuditTypes.WithdrawalLegResolveLateSettlement).Should().ContainSingle().Subject;
    (e.LegId, e.Reason).Should().Be((leg.Id, "debited 30.00 by hand, ticket F-1"));
  }

  [Fact]
  public async Task Switch_to_paynow_writes_one_entry()
  {
    var w = new LegWorld(x => x.Card(1, 20).PayNow(2, 20));
    var p = await w.Create(LegWorld.Picks((1, 20), (2, 20)));
    await w.Ok(w.Approve(p.Id));
    var card = w.Now_(p.Id).Legs.Single(l => l.Rail == WithdrawalLegRail.Card);
    await w.Ok(w.Svc.ObserveRefund(p.Id, card.LegNo, card.Attempt, card.Refund!.AirwallexRefundId!, PayoutOutcome.Failed, "FAILED"));
    w.Gateway.ConfirmFailedRefund(card.Refund!.AirwallexRefundId!);

    await w.Ok(w.Svc.SwitchToPayNow(p.Id, card.Id, true, "owner switches the card money"));

    var e = w.Audit.Of(AdminAuditTypes.WithdrawalLegSwitchToPayNow).Should().ContainSingle().Subject;
    (e.LegId, e.Amount, e.Details["rail"]).Should().Be((card.Id, card.Gross, "Card"));
    e.Beneficiaries.Should().ContainSingle();
  }

  [Fact]
  public async Task An_admin_editing_paynow_details_is_audited_with_a_hash_and_the_owner_is_not()
  {
    var w = new LegWorld(x => x.PayNow(1, 30));
    var p = await w.Create(LegWorld.Picks((1, 20)));
    w.Audit.Actor.Kind = AdminAuditActorKinds.User;
    await w.Ok(w.Svc.SetPayNowDetails(p.Id, LegWorld.UserId, "TAN AH KOW", "81234567"));
    w.Audit.Entries.Should().BeEmpty();

    w.Audit.Actor.Kind = AdminAuditActorKinds.Admin;
    await w.Ok(w.Svc.SetPayNowDetails(p.Id, LegWorld.UserId, "LIM BENG", "87654321"));
    var e = w.Audit.Entries.Should().ContainSingle().Subject;
    (e.Type, e.WithdrawalId).Should().Be((AdminAuditTypes.WithdrawalPayNowDetails, p.Id));
    e.Beneficiaries.Should().ContainSingle();
    e.Details.Values.Should().NotContain(v => v != null && (v.Contains("LIM") || v.Contains("87654321")));
  }

  [Fact]
  public async Task Recording_outside_the_harness_transaction_is_refused()
  {
    var w = new LegWorld();
    (await w.Audit.Record(new AdminAuditEntry { Type = AdminAuditTypes.FeeAdd })).IsFailure().Should().BeTrue();
  }
}
