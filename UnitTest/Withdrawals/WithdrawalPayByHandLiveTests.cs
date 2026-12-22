using System.Text.Json;
using App.Modules.Admin.Data;
using App.Modules.Payments.Airwallex;
using App.Modules.Payments.Data;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Audit;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using UnitTest.Admin;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// Pay by hand: an admin pays a PENDING part of a pieces withdrawal outside Airwallex and uploads its receipt. Real
// Postgres, real service, real repositories; only the gateway, the storage and the effects are fakes (no real
// Airwallex call anywhere: the one GET that verifies a card refund made by hand is the LegGateway fake).
// Synthetic rows only.
public class WithdrawalPayByHandLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  private static HandPayment Pay(string via, string? note = null, bool ack = false, string? refund = null, bool owner = false) =>
    new() { PaidVia = via, Note = note, AcknowledgeCardCashOut = ack, RefundId = refund, IsOwner = owner };

  // its own transaction, even when a test hook calls it from inside Approve's (the ambient transaction flows into hooks)
  private static async Task<Result<WithdrawalPrincipal>> Hand(Rig rig, Guid id, Guid legId, HandPayment pay, string admin = "admin-1")
  {
    using var own = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Suppress,
      System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
    return await rig.Run(s => { rig.Actor.Id = admin; return s.PayByHand(id, legId, admin, pay, new MemoryStream([1, 2, 3])); });
  }

  private static RefundStatus Refund(string id, string? intent, decimal? amount, PayoutOutcome outcome = PayoutOutcome.Settled,
    string word = "SETTLED", string? arn = "ARN-HAND") => new()
  {
    Outcome = outcome, ConfirmationNumber = id, AcquirerReferenceNumber = arn, GatewayStatus = word, PaymentIntentId = intent, Amount = amount,
  };

  // a card part (30.00) and a PayNow part (20.00, fee 1.25 -> net 18.75): the card leg is leg 1, PayNow leg 2
  private async Task<(Rig Rig, WithdrawalPrincipal P, WithdrawalLeg Card, WithdrawalLeg PayNow, LegLiveKit.Fund Fund)> Mixed()
  {
    var rig = await NewRig();
    var card = await rig.Card(30); var paynow = await rig.PayNow(20);
    var p = await rig.Create((card, 30), (paynow, 20));
    return (rig, p, p.Legs.Single(l => l.Rail == WithdrawalLegRail.Card), p.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow), card);
  }

  private async Task<List<AdminAuditEventData>> Audit(Guid withdrawal, string type)
  {
    await using var db = pg.Context();
    return await db.AdminAuditEvents.AsNoTracking().Where(x => x.WithdrawalId == withdrawal && x.Type == type).OrderBy(x => x.Seq).ToListAsync();
  }

  private static Dictionary<string, string?> Details(AdminAuditEventData row) =>
    JsonSerializer.Deserialize<Dictionary<string, string?>>(row.Details)!;

  private sealed class RecordingEffects : IWithdrawalLegEffects
  {
    public List<Guid> Delivered { get; } = [];
    public Task TryDeliver(Guid withdrawalId) { Delivered.Add(withdrawalId); return Task.CompletedTask; }
    public Task<Result<Unit>> Regenerate(Guid id) { Delivered.Add(id); return Task.FromResult<Result<Unit>>(new Unit()); }
  }

  // ---------------------------------------------------------------- the happy paths

  [LocalPostgresFact]
  public async Task A_paynow_part_paid_by_hand_settles_like_a_paid_leg_and_approve_then_pays_only_the_rest()
  {
    var (rig, p, card, paynow, _) = await Mixed();
    var effects = new RecordingEffects(); rig.EffectsFactory = _ => effects;

    var paid = await Hand(rig, p.Id, paynow.Id, Pay("paynow"));

    paid.IsSuccess().Should().BeTrue(paid.FailureOrDefault()?.ToString());
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id);
    (leg.Status, leg.HandPaidVia, leg.Receipt != null, leg.CompleterId, leg.Attempt, leg.Payout).Should()
      .Be((WithdrawalLegStatus.Completed, "paynow", true, "admin-1", 0, null));
    var mid = await rig.Read(p.Id);
    (mid.Status.Status, mid.ReserveCollectedAt).Should().Be((WithdrawStatus.Pending, (DateTime?)null), "one part is still waiting");
    rig.Gateway.PayoutCalls.Should().BeEmpty(); rig.Gateway.RefundCalls.Should().BeEmpty(); rig.Gateway.RefundLookups.Should().BeEmpty();
    effects.Delivered.Should().ContainSingle("the effects run once, after the commit");

    // Approve pays ONLY what is left
    var approved = await rig.ApproveOk(p.Id);
    rig.Gateway.PayoutCalls.Should().BeEmpty("the hand-paid PayNow part is never sent");
    rig.Gateway.RefundCalls.Should().ContainSingle().Which.Amount.Should().Be(card.Net);
    approved.Legs.Single(l => l.Id == paynow.Id).Status.Should().Be(WithdrawalLegStatus.Completed);
    await rig.Settle(p.Id, card.LegNo);

    var done = await rig.Read(p.Id);
    (done.Status.Status, done.ReserveCollectedAt != null).Should().Be((WithdrawStatus.Completed, true));
    (await Ledger(rig.Wallet)).Should().Be((48.75m, 1.25m, 1, 1));
    await kit.AssertInvariant(rig.Wallet);

    var rows = await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand);
    var row = rows.Should().ContainSingle().Subject;
    (row.LegId, row.Direction, row.ActorId, row.Reason).Should().Be((paynow.Id, "debit", "admin-1", null));
    row.BeneficiaryHash.Should().NotBeNullOrEmpty("the payee is stored as a keyed hash");
    Details(row).Should().ContainKey("paidVia");
  }

  [LocalPostgresFact]
  public async Task Every_part_paid_by_hand_completes_the_withdrawal_once_with_no_gateway_write()
  {
    var (rig, p, card, paynow, fund) = await Mixed();
    var effects = new RecordingEffects(); rig.EffectsFactory = _ => effects;
    rig.Gateway.RefundStatuses["rfd_dash_1"] = Refund("rfd_dash_1", fund.Intent, card.Net);

    (await Hand(rig, p.Id, paynow.Id, Pay("bank"))).IsSuccess().Should().BeTrue();
    var last = await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_dash_1"));
    last.IsSuccess().Should().BeTrue(last.FailureOrDefault()?.ToString());

    var done = await rig.Read(p.Id);
    (done.Status.Status, done.ReserveCollectedAt != null, done.Complete != null).Should().Be((WithdrawStatus.Completed, true, true));
    rig.Gateway.RefundCalls.Should().BeEmpty(); rig.Gateway.PayoutCalls.Should().BeEmpty();
    rig.Gateway.RefundLookups.Should().ContainSingle("ONE Airwallex GET proves the refund");
    effects.Delivered.Should().HaveCount(2, "the Completed email path runs after every commit; the withdrawal ends on the last");
    (await Ledger(rig.Wallet)).Should().Be((48.75m, 1.25m, 1, 1));
    await kit.AssertInvariant(rig.Wallet);

    var cardLeg = done.Legs.Single(l => l.Id == card.Id);
    (cardLeg.Status, cardLeg.HandPaidVia, cardLeg.Attempt).Should().Be((WithdrawalLegStatus.Completed, "card_manual_refund", 0));
    var fragment = cardLeg.Refund!;
    (fragment.AirwallexRefundId, fragment.PaymentIntentId, fragment.Amount, fragment.Status, fragment.AcquirerReferenceNumber)
      .Should().Be(("rfd_dash_1", fund.Intent, card.Net, RefundFragmentStatus.Settled, "ARN-HAND"));
    fragment.RequestId.Should().StartWith(WithdrawalLegService.HandFragmentPrefix);
    WithdrawalLegRequestId.TryParse(fragment.RequestId, out _, out _, out _).Should().BeFalse("no attempt or event can address it");
    var cardRow = (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Single(r => r.LegId == card.Id);
    Details(cardRow)["refundId"].Should().Be("rfd_dash_1");
    cardRow.SubjectId.Should().Be(fragment.Id);
    await using var db = pg.Context();
    var raw = await AdminAuditKit.RawText(db, withdrawalId: p.Id);
    // a random id can hold "4242" by chance, so look for the digits as a value, never as part of a hex id
    raw.Should().NotContain("\"4242\"").And.NotContain("last4", "the card last4 never reaches the trail");
  }

  [LocalPostgresFact]
  public async Task A_second_call_for_the_same_part_is_refused_and_changes_nothing()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    (await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).IsSuccess().Should().BeTrue();
    var before = await Ledger(rig.Wallet); var saved = rig.Gateway.Saved;

    Code(await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).Should().Be("leg_not_pending");

    (await Ledger(rig.Wallet)).Should().Be(before);
    rig.Gateway.Saved.Should().Be(saved, "a refused call stores no receipt");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().HaveCount(1);
  }

  [LocalPostgresFact]
  public async Task Two_simultaneous_submits_settle_the_part_once()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => Hand(rig, p.Id, paynow.Id, Pay("paynow")))));
    results.Count(r => r.IsSuccess()).Should().Be(1);
    Code(results.Single(r => r.IsFailure())).Should().Be("leg_not_pending");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().HaveCount(1);
    await kit.AssertInvariant(rig.Wallet);
  }

  // ---------------------------------------------------------------- cancel / reject / approve interplay

  [LocalPostgresFact]
  public async Task Reject_and_cancel_are_refused_once_any_part_is_paid_by_hand()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    (await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).IsSuccess().Should().BeTrue();
    var before = await Ledger(rig.Wallet);

    Code(await rig.Run(s => s.Reject(p.Id, "admin-2", "no"))).Should().Be("withdrawal_in_flight");
    Code(await rig.Run(s => s.Cancel(p.Id, rig.User, "changed my mind"))).Should().Be("withdrawal_in_flight");

    var read = await rig.Read(p.Id);
    (read.Status.Status, read.Complete).Should().Be((WithdrawStatus.Pending, null));
    (await Ledger(rig.Wallet)).Should().Be(before);
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task A_reject_before_any_hand_payment_leaves_nothing_to_pay_by_hand()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    await rig.Do(s => s.Reject(p.Id, rig.User, "no"));
    Code(await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).Should().Be("leg_not_pending");
  }

  [LocalPostgresFact]
  public async Task An_approve_review_that_still_lists_a_part_paid_by_hand_in_the_meantime_is_refused_without_a_send()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    var review = (await rig.Read(p.Id)).Review(DateTime.UtcNow);
    (await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).IsSuccess().Should().BeTrue();

    Code(await rig.Run(s => s.Approve(p.Id, null, review))).Should().Be("legs_changed");

    rig.Gateway.PayoutCalls.Should().BeEmpty(); rig.Gateway.RefundCalls.Should().BeEmpty();
    (await rig.Read(p.Id)).Legs.Select(l => (l.Status, l.Attempt)).Should()
      .BeEquivalentTo([(WithdrawalLegStatus.Pending, 0), (WithdrawalLegStatus.Completed, 0)]);
  }

  [LocalPostgresFact]
  public async Task A_part_approve_has_claimed_can_no_longer_be_paid_by_hand()
  {
    var (rig, p, card, paynow, _) = await Mixed();
    await rig.ApproveOk(p.Id);
    var before = await Ledger(rig.Wallet);

    // both parts are Processing now: the gateway still has them moving, so neither may be paid by hand
    Code(await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).Should().Be("airwallex_in_flight");
    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_x"))).Should().Be("airwallex_in_flight");

    (await Ledger(rig.Wallet)).Should().Be(before);
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task A_withdrawal_whose_other_part_was_already_sent_refuses_the_pending_one()
  {
    // defence in depth: a Pending part next to a part Approve touched (not reachable through the service today)
    var (rig, p, card, paynow, _) = await Mixed();
    await using (var db = pg.Context())
      await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"WithdrawalLegs\" SET \"Attempt\" = 1 WHERE \"Id\" = {card.Id}");
    Code(await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).Should().Be("approve_started");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).Status.Should().Be(WithdrawalLegStatus.Pending);
  }

  [LocalPostgresFact]
  public async Task A_withdrawal_that_is_not_pending_refuses_a_hand_payment()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    await using (var db = pg.Context())
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"UPDATE \"Withdrawals\" SET \"Status\" = {(short)WithdrawStatus.RequireManualIntervention} WHERE \"Id\" = {p.Id}");
    Code(await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).Should().Be("withdrawal_not_pending");
  }

  // ---------------------------------------------------------------- Approve vs hand-pay: exactly one wins

  [LocalPostgresFact]
  public async Task Approve_claim_under_the_lock_wins_and_a_hand_payment_waiting_behind_it_is_refused()
  {
    var rig = await NewRig(); var fund = await rig.PayNow(20);
    var p = await rig.Create((fund, 20)); var leg = p.Legs.Single();
    var calls = 0; Task<Result<WithdrawalPrincipal>>? hand = null;
    rig.BeforeServiceSettings = async () =>
    {
      // the first settings read of a PayNow approve is ClaimLegs', under the wallet + withdrawal lock
      if (Interlocked.Increment(ref calls) != 1) return;
      hand = Hand(rig, p.Id, leg.Id, Pay("paynow"));
      await WaitUntilSomeoneWaitsOnALock();
    };

    var approved = await rig.Approve(p.Id);

    approved.IsSuccess().Should().BeTrue(approved.FailureOrDefault()?.ToString());
    calls.Should().BeGreaterThanOrEqualTo(1);
    Code(await hand!).Should().BeOneOf(["leg_not_pending", "wallet_busy"], "the claim committed first: the part is Processing (the waiting snapshot retries, and a busy wallet asks to retry)");
    rig.Gateway.PayoutCalls.Should().ContainSingle();
    var read = await rig.Read(p.Id);
    (read.Legs.Single().HandPaidVia, read.Legs.Single().Status).Should().Be(((string?)null, WithdrawalLegStatus.Processing));
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task Racing_approve_and_hand_pay_never_both_pay_the_same_part()
  {
    var handWins = 0; var approveWins = 0;
    for (var i = 0; i < 14; i++)
    {
      var rig = await NewRig(); var fund = await rig.PayNow(20);
      var p = await rig.Create((fund, 20)); var leg = p.Legs.Single();
      var review = (await rig.Read(p.Id)).Review(DateTime.UtcNow);
      var approve = Task.Run(() => rig.Run(s => s.Approve(p.Id, null, review)));
      var hand = Task.Run(() => Hand(rig, p.Id, leg.Id, Pay("paynow")));
      await Task.WhenAll(approve, hand);
      var sent = rig.Gateway.PayoutCalls.Count;
      var read = (await rig.Read(p.Id)).Legs.Single();
      if (hand.Result.IsSuccess())
      {
        handWins++;
        (sent, read.HandPaidVia, read.Status).Should().Be((0, "paynow", WithdrawalLegStatus.Completed), "hand-pay won: Approve sent nothing");
        approve.Result.IsFailure().Should().BeTrue();
      }
      else
      {
        approveWins++;
        sent.Should().Be(1, "Approve won: the part was sent once");
        (read.HandPaidVia, read.Status).Should().Be(((string?)null, WithdrawalLegStatus.Processing));
        Code(hand.Result).Should().BeOneOf("leg_not_pending", "approve_started", "wallet_busy");
      }
      await kit.AssertInvariant(rig.Wallet);
    }
    (handWins + approveWins).Should().Be(14);
  }

  private async Task WaitUntilSomeoneWaitsOnALock()
  {
    await using var db = pg.Context();
    await using var monitor = new NpgsqlConnection(db.Database.GetConnectionString()); await monitor.OpenAsync();
    for (var i = 0; i < 800; i++)
    {
      await using var cmd = new NpgsqlCommand("SELECT count(*)::int FROM pg_stat_activity WHERE datname=current_database() AND pid<>pg_backend_pid() AND wait_event_type='Lock'", monitor);
      if ((int)(await cmd.ExecuteScalarAsync())! > 0) return;
      await Task.Delay(25);
    }
    throw new TimeoutException("the hand payment never waited on the approve lock");
  }

  // ---------------------------------------------------------------- the input rules

  [LocalPostgresFact]
  public async Task Bad_input_is_refused_before_anything_changes()
  {
    var (rig, p, card, paynow, _) = await Mixed();
    Code(await Hand(rig, p.Id, paynow.Id, Pay("cash"))).Should().Be("paid_via_invalid");
    Code(await Hand(rig, p.Id, paynow.Id, Pay("card_manual_refund", refund: "rfd_1"))).Should().Be("paid_via_invalid", "a PayNow part has no card refund");
    Code(await Hand(rig, p.Id, paynow.Id, Pay("paynow", note: new string('x', 501)))).Should().Be("hand_pay_note_too_long");
    Code(await rig.Run(s => s.PayByHand(p.Id, paynow.Id, "admin-1", Pay("paynow"), new MemoryStream()))).Should().Be("receipt_required");
    Code(await Hand(rig, p.Id, Guid.NewGuid(), Pay("paynow"))).Should().Be("leg_not_found");
    rig.Gateway.Saved.Should().Be(0);
    (await rig.Read(p.Id)).Legs.Should().OnlyContain(l => l.Status == WithdrawalLegStatus.Pending && l.HandPaidVia == null);
  }

  // ---------------------------------------------------------------- CARD money paid out as cash: owner only

  [LocalPostgresFact]
  public async Task A_plain_admin_cannot_pay_card_money_out_as_cash_the_owner_needs_the_acknowledgement_and_a_reason()
  {
    var (rig, p, card, _, _) = await Mixed();
    var cashOut = (bool ack, string? note, bool owner) => Hand(rig, p.Id, card.Id, Pay("paynow", note, ack, owner: owner));

    Code(await cashOut(true, "a long enough reason", false)).Should().Be("card_cash_out_owner_only");
    Code(await cashOut(false, "a long enough reason", true)).Should().Be("card_cash_out_ack_required");
    Code(await cashOut(true, "too short", true)).Should().Be("card_cash_out_note_required");   // 9 characters
    Code(await cashOut(true, null, true)).Should().Be("card_cash_out_note_required");
    Code(await cashOut(true, "   ten  chr   ", true)).Should().Be("card_cash_out_note_required", "the note is trimmed first");
    (await Hand(rig, p.Id, card.Id, Pay("bank", "a long enough reason", true, owner: false))).FailureOrDefault()
      .Should().BeOfType<WithdrawalPiecesException>().Which.Status.Should().Be(403);
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Status.Should().Be(WithdrawalLegStatus.Pending);
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().BeEmpty();
    rig.Gateway.RefundLookups.Should().BeEmpty("no Airwallex call for a cash-out");

    var ok = await cashOut(true, "customer's card is cancelled; paying by PayNow", true);

    ok.IsSuccess().Should().BeTrue(ok.FailureOrDefault()?.ToString());
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (leg.Status, leg.HandPaidVia, leg.Refund, leg.RefundFragmentId).Should().Be((WithdrawalLegStatus.Completed, "paynow", null, (Guid?)null));
    var row = (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Single();
    row.Reason.Should().Be("customer's card is cancelled; paying by PayNow");
    (Details(row)["cardCashOutAcknowledged"], Details(row)["actorRole"], Details(row)["paidVia"]).Should().Be(("true", "owner", "paynow"));
    await using var db = pg.Context();
    (await AdminAuditKit.RawText(db, withdrawalId: p.Id)).Should().NotContain("\"4242\"").And.NotContain("last4");
  }

  [LocalPostgresFact]
  public async Task A_plain_admin_may_refund_the_card_by_hand_without_the_cash_out_rules()
  {
    var (rig, p, card, _, fund) = await Mixed();
    rig.Gateway.RefundStatuses["rfd_dash_2"] = Refund("rfd_dash_2", fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);

    var ok = await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: " rfd_dash_2 "));

    ok.IsSuccess().Should().BeTrue(ok.FailureOrDefault()?.ToString());
    var fragment = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!;
    (fragment.AirwallexRefundId, fragment.Status, fragment.SettledAt, fragment.GatewayStatus).Should()
      .Be(("rfd_dash_2", RefundFragmentStatus.Created, (DateTime?)null, "ACCEPTED"), "an accepted refund is recorded as still in flight");
  }

  // ---------------------------------------------------------------- the card refund made by hand

  [LocalPostgresFact]
  public async Task A_card_refund_made_by_hand_must_be_proven_on_this_legs_payment_and_amount()
  {
    var (rig, p, card, _, fund) = await Mixed();
    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund"))).Should().Be("refund_id_required");
    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "  "))).Should().Be("refund_id_required");
    rig.Gateway.RefundLookups.Should().BeEmpty();

    rig.Gateway.RefundStatuses["rfd_wrong_intent"] = Refund("rfd_wrong_intent", "int_someone_else", card.Net);
    rig.Gateway.RefundStatuses["rfd_wrong_amount"] = Refund("rfd_wrong_amount", fund.Intent, card.Net - 0.01m);
    rig.Gateway.RefundStatuses["rfd_no_intent"] = Refund("rfd_no_intent", null, card.Net);
    rig.Gateway.RefundStatuses["rfd_failed"] = Refund("rfd_failed", fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    rig.Gateway.RefundStatuses["rfd_gone"] = new RefundStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null, AcquirerReferenceNumber = null };
    rig.Gateway.RefundStatuses["rfd_other_id"] = Refund("rfd_something_else", fund.Intent, card.Net);

    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_wrong_intent"))).Should().Be("refund_mismatch");
    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_wrong_amount"))).Should().Be("refund_mismatch");
    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_no_intent"))).Should().Be("refund_mismatch");
    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_failed"))).Should().Be("refund_failed");
    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_gone"))).Should().Be("refund_not_found");
    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_other_id"))).Should().Be("refund_not_found");
    rig.Gateway.RefundStatusAnswer = _ => Task.FromResult<Result<RefundStatus>>(new TimeoutException("airwallex down"));
    var down = await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_x"));
    down.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Should().Match<WithdrawalPiecesException>(e => e.Code == "refund_unverified" && e.Status == 502);

    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Should().Match<WithdrawalLeg>(l => l.Status == WithdrawalLegStatus.Pending && l.Refund == null);
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().BeEmpty();
    rig.Gateway.Saved.Should().Be(0);
    rig.Gateway.RefundCalls.Should().BeEmpty("a hand-pay never creates a refund");
  }

  [LocalPostgresFact]
  public async Task A_refund_id_already_on_another_leg_is_refused()
  {
    var rig = await NewRig();
    var c1 = await rig.Card(30); var c2 = await rig.Card(30);
    var p1 = await rig.Create((c1, 30)); var p2 = await rig.Create((c2, 30));
    var leg1 = p1.Legs.Single(); var leg2 = p2.Legs.Single();
    rig.Gateway.RefundStatuses["rfd_shared"] = Refund("rfd_shared", c1.Intent, leg1.Net);
    (await Hand(rig, p1.Id, leg1.Id, Pay("card_manual_refund", refund: "rfd_shared"))).IsSuccess().Should().BeTrue();
    // the gateway (wrongly, or after a copy-paste) answers the same refund for the second leg's payment
    rig.Gateway.RefundStatuses["rfd_shared"] = Refund("rfd_shared", c2.Intent, leg2.Net);

    Code(await Hand(rig, p2.Id, leg2.Id, Pay("card_manual_refund", refund: "rfd_shared"))).Should().Be("refund_already_linked");

    (await rig.Read(p2.Id)).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Pending);
    await using var db = pg.Context();
    (await db.WithdrawalRefunds.CountAsync(r => r.AirwallexRefundId == "rfd_shared")).Should().Be(1);
  }

  // ---------------------------------------------------------------- failed or stuck parts: the gateway decides

  [LocalPostgresFact]
  public async Task A_stuck_part_is_paid_by_hand_only_when_the_gateway_proves_it_is_not_paid()
  {
    var rig = await NewRig(); var fund = await rig.PayNow(20);
    var p = await rig.Create((fund, 20)); await rig.ApproveOk(p.Id);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var request = leg.GetRequestId(); var transfer = LegGateway.TransferId(request);
    var before = await Ledger(rig.Wallet);
    leg.Status.Should().Be(WithdrawalLegStatus.Processing);

    // still moving at Airwallex: cancel it there first
    Code(await Hand(rig, p.Id, leg.Id, Pay("bank"))).Should().Be("airwallex_in_flight");
    rig.Gateway.PayoutStatuses[request] = new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = transfer, GatewayStatus = "PAID" };
    Code(await Hand(rig, p.Id, leg.Id, Pay("bank"))).Should().Be("airwallex_already_paid");
    rig.Gateway.PayoutStatuses[request] = new PayoutStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null };
    Code(await Hand(rig, p.Id, leg.Id, Pay("bank"))).Should().Be("airwallex_unconfirmed", "a sent transfer the gateway does not show is not proof");
    rig.Gateway.PayoutStatuses[request] = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = "trf_other" };
    Code(await Hand(rig, p.Id, leg.Id, Pay("bank"))).Should().Be("airwallex_unconfirmed", "the failed transfer is not this leg's");
    rig.Gateway.PayoutStatusAnswer = (_, _) => Task.FromResult<Result<PayoutStatus>>(new TimeoutException("down"));
    (await Hand(rig, p.Id, leg.Id, Pay("bank"))).FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>()
      .Which.Should().Match<WithdrawalPiecesException>(e => e.Code == "leg_unverified" && e.Status == 502);
    rig.Gateway.PayoutStatusAnswer = null;

    (await Ledger(rig.Wallet)).Should().Be(before);
    (await rig.Read(p.Id)).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Processing);
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().BeEmpty();
    rig.Gateway.Saved.Should().Be(0);

    // the transfer was cancelled / failed at Airwallex: now the admin may pay it
    rig.Gateway.PayoutStatuses[request] = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = transfer, GatewayStatus = "CANCELLED" };
    var ok = await Hand(rig, p.Id, leg.Id, Pay("bank"));

    ok.IsSuccess().Should().BeTrue(ok.FailureOrDefault()?.ToString());
    var done = await rig.Read(p.Id);
    (done.Status.Status, done.Legs.Single().Status, done.Legs.Single().HandPaidVia).Should().Be((WithdrawStatus.Completed, WithdrawalLegStatus.Completed, "bank"));
    (await Ledger(rig.Wallet)).Should().Be((19.5m, 0.5m, 1, 1));
    // a later approve or callback can never pay it again
    (await rig.Approve(p.Id)).IsFailure().Should().BeTrue("the withdrawal is over");
    rig.Gateway.PayoutCalls.Should().ContainSingle("only the original attempt was ever sent");
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task A_part_that_never_reached_the_gateway_may_be_paid_by_hand()
  {
    var rig = await NewRig(); var fund = await rig.PayNow(20);
    var p = await rig.Create((fund, 20));
    // Approve's claim committed (Processing, attempt 1) but the process died before any send
    await using (var db = pg.Context())
      await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"WithdrawalLegs\" SET \"Status\" = 1, \"Attempt\" = 1, \"PayoutFee\" = 0.5, \"PayoutAttempt\" = 1, \"PayoutRequestedAt\" = now() at time zone 'utc' WHERE \"WithdrawalId\" = {p.Id}");
    var leg = (await rig.Read(p.Id)).Legs.Single();
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null };

    (await Hand(rig, p.Id, leg.Id, Pay("paynow"))).IsSuccess().Should().BeTrue();

    rig.Gateway.PayoutCalls.Should().BeEmpty();
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
  }

  [LocalPostgresFact]
  public async Task A_stuck_card_part_is_checked_the_same_way_and_a_proven_failed_refund_is_replaced_by_the_hand_refund()
  {
    var (rig, p, card, paynow, fund) = await Mixed();
    await rig.ApproveOk(p.Id);
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id); var refund = LegGateway.RefundId(leg.GetRequestId());
    rig.Gateway.RefundStatuses["rfd_hand_b"] = Refund("rfd_hand_b", fund.Intent, card.Net);

    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_hand_b"))).Should().Be("airwallex_in_flight");
    rig.Gateway.RefundStatuses[refund] = Refund(refund, fund.Intent, card.Net, PayoutOutcome.Settled, "SETTLED");
    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_hand_b"))).Should().Be("airwallex_already_paid");
    rig.Gateway.ConfirmFailedRefund(refund);

    var ok = await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_hand_b"));

    ok.IsSuccess().Should().BeTrue(ok.FailureOrDefault()?.ToString());
    var after = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (after.Status, after.HandPaidVia, after.Refund!.AirwallexRefundId).Should().Be((WithdrawalLegStatus.Completed, "card_manual_refund", "rfd_hand_b"));
    await using var db = pg.Context();
    (await db.WithdrawalRefunds.AsNoTracking().Where(r => r.WithdrawalId == p.Id && r.AirwallexRefundId == refund).Select(r => r.Status).SingleAsync())
      .Should().Be((byte)RefundFragmentStatus.Failed, "the failed attempt's fragment is closed, not left open");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).Status.Should().Be(WithdrawalLegStatus.Processing, "the other part is untouched");
  }

  [LocalPostgresFact]
  public async Task A_gateway_proof_goes_stale_when_the_attempt_moves_before_the_lock_is_taken()
  {
    var rig = await NewRig(); var fund = await rig.PayNow(20);
    var p = await rig.Create((fund, 20)); await rig.ApproveOk(p.Id);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var request = leg.GetRequestId();
    var proof = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = LegGateway.TransferId(request), GatewayStatus = "CANCELLED" };
    // the hand-pay reads "cancelled", then a re-drive starts a new attempt before it takes the lock: that proof is about the old attempt
    rig.Gateway.PayoutStatusAnswer = async (_, _) =>
    {
      rig.Gateway.PayoutStatusAnswer = null;
      await using var db = pg.Context();
      await db.WithdrawalLegs.Where(l => l.Id == leg.Id).ExecuteUpdateAsync(s => s.SetProperty(l => l.Attempt, l => l.Attempt + 1));
      return proof;
    };

    var r = await Hand(rig, p.Id, leg.Id, Pay("bank"));

    Code(r).Should().Be("leg_changed");
    var after = (await rig.Read(p.Id)).Legs.Single();
    (after.Status, after.HandPaidVia).Should().Be((WithdrawalLegStatus.Processing, null));
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().BeEmpty();
    rig.Gateway.Saved.Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task A_part_Approve_claims_between_the_first_read_and_the_lock_is_refused_not_paid_without_proof()
  {
    var (rig, p, card, paynow, fund) = await Mixed();
    rig.Gateway.RefundStatuses["rfd_hand_race"] = Refund("rfd_hand_race", fund.Intent, card.Net);
    // the hand-pay read the part as untouched and checked the refund; Approve then sends it before the hand-pay takes the lock
    rig.Gateway.AfterRefundLookup = async _ => { (await rig.Approve(p.Id)).IsSuccess().Should().BeTrue(); };

    var r = await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_hand_race"));

    Code(r).Should().Be("leg_not_pending");
    var after = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    after.Status.Should().Be(WithdrawalLegStatus.Processing, "Approve's send stands; nothing was paid by hand without the gateway proof");
    after.HandPaidVia.Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task A_failed_card_part_is_paid_by_hand_after_the_failure_is_proven_and_the_wallet_is_consumed()
  {
    var (rig, p, card, _, fund) = await Mixed();
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, card.LegNo);
    var failed = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    failed.DefinitivelyFailed.Should().BeTrue();
    rig.Gateway.RefundStatuses["rfd_hand_c"] = Refund("rfd_hand_c", fund.Intent, card.Net);

    Code(await Hand(rig, p.Id, card.Id, Pay("paynow", "customer card is closed", true, owner: false))).Should().Be("card_cash_out_owner_only");
    var ok = await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_hand_c"));

    ok.IsSuccess().Should().BeTrue(ok.FailureOrDefault()?.ToString());
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Should().Match<WithdrawalLeg>(l => l.Status == WithdrawalLegStatus.Completed && l.HandPaidVia == "card_manual_refund");
  }

  // ---------------------------------------------------------------- the books after a hand payment

  private async Task<string> Books(Guid wallet)
  {
    var books = await kit.Books(wallet);
    var lots = await kit.Lots(wallet);
    var w = books.Wallet;
    return string.Join("\n", new[] { $"wallet {w.Usable} {w.BookingReserve} {w.WithdrawReserve} {w.PiecesBroken}" }
      .Concat(lots.OrderBy(l => l.Source).ThenBy(l => l.Original).Select(l => $"lot {l.Source} {l.Original} {l.Usable} {l.BookingReserve} {l.WithdrawReserve}"))
      .Concat(books.Rows.GroupBy(t => (t.TransactionType, t.Amount)).OrderBy(g => g.Key.TransactionType).ThenBy(g => g.Key.Amount)
        .Select(g => $"tx {g.Key.TransactionType} {g.Key.Amount} x{g.Count()}")));
  }

  [LocalPostgresFact]
  public async Task Paying_every_part_by_hand_leaves_the_wallet_pieces_and_ledger_exactly_as_paying_them_through_Airwallex()
  {
    // A: through Airwallex
    var (a, pa, ca, _, _) = await Mixed();
    await a.ApproveOk(pa.Id);
    await a.Settle(pa.Id, ca.LegNo); await a.Settle(pa.Id, pa.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow).LegNo);
    // B: the same amounts, every part by hand
    var (b, pb, cb, nb, fb) = await Mixed();
    b.Gateway.RefundStatuses["rfd_hand_d"] = Refund("rfd_hand_d", fb.Intent, cb.Net);
    (await Hand(b, pb.Id, nb.Id, Pay("bank"))).IsSuccess().Should().BeTrue();
    (await Hand(b, pb.Id, cb.Id, Pay("card_manual_refund", refund: "rfd_hand_d"))).IsSuccess().Should().BeTrue();

    (await rig_Done(a, pa.Id)).Should().Be((await rig_Done(b, pb.Id)));
    var booksA = await Books(a.Wallet); var booksB = await Books(b.Wallet);
    booksB.Should().Be(booksA, "a hand-paid part consumes its reserve exactly like a paid one (nothing returns to the wallet)");
    booksB.Should().Contain("wallet 0.00000000 0.00000000 0.00000000 False");
    await kit.AssertInvariant(b.Wallet);
    // the same holds when the part is paid by hand AFTER Airwallex failed it
  }

  private static async Task<(WithdrawStatus, bool, int, decimal)> rig_Done(Rig rig, Guid id)
  {
    var p = await rig.Read(id);
    return (p.Status.Status, p.ReserveCollectedAt != null, p.Legs.Count(l => l.Status == WithdrawalLegStatus.Completed), p.FinalFee ?? 0m);
  }

  // ---------------------------------------------------------------- the funding-loss webhook, both orders

  private static readonly AirwallexHmacCalculator Hmac = new(Options.Create(new PaymentOption {
    Airwallex = new AirwallexOption { WebhookKey = "synthetic-pay-by-hand-key", ApiKey = "", ClientId = "", BaseAddress = "" },
  }));

  private static AirwallexEvent RefundEvent(string name, string id, string intent, string status, decimal amount, bool withRequestId = true) => new() {
    Id = $"evt_{Guid.NewGuid():N}", Name = name,
    Data = new AirwallexEventData { Object = new AirwallexEventDataObject {
      Id = id, PaymentIntentId = intent, RequestId = withRequestId ? "dashboard-" + id : null, Status = status, Amount = amount, Currency = "SGD",
    } },
  };

  private async Task<Result<Unit>> Webhook(Rig rig, AirwallexEvent evt)
  {
    await using var db = pg.Context();
    var web = new AirwallexWebhookService(null!, null!, new AirwallexEventAdapter(), Hmac, NullLogger<AirwallexWebhookService>.Instance,
      refundRepo: new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance),
      refundGateway: rig.Gateway, fundingLoss: new FundingLossRepository(db, NullLogger<FundingLossRepository>.Instance));
    var payload = JsonSerializer.Serialize(evt);
    const string timestamp = "1700000000000";
    return await web.ProcessEvent(AirwallexEventAdapter.ParseWebhookEvent(payload)!, timestamp, payload, Hmac.Compute(timestamp, payload).Get());
  }

  private async Task<(FundingLoss? Row, bool Frozen)> Loss(Rig rig, string refundId)
  {
    await using var db = pg.Context();
    var repo = new FundingLossRepository(db, NullLogger<FundingLossRepository>.Instance);
    return ((await repo.Find(FundingLossKind.Refund, refundId)).Get(), (await repo.IsWalletFrozen(rig.Wallet)).Get());
  }

  [LocalPostgresFact]
  public async Task The_webhook_landing_first_freezes_the_wallet_and_the_hand_payment_attaches_the_refund_and_unfreezes_it()
  {
    var (rig, p, card, paynow, fund) = await Mixed();
    rig.Gateway.RefundStatuses["rfd_dash_3"] = Refund("rfd_dash_3", fund.Intent, card.Net);
    (await Webhook(rig, RefundEvent("refund.settled", "rfd_dash_3", fund.Intent!, "SETTLED", card.Net))).IsSuccess().Should().BeTrue();
    var (row, frozen) = await Loss(rig, "rfd_dash_3");
    (row!.Active, frozen).Should().Be((true, true), "the dashboard refund froze the wallet");
    Code(await rig.Approve(p.Id)).Should().Be(PieceReason.FundingFrozen);
    Code(await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).Should().Be(PieceReason.FundingFrozen, "another unrelated freeze would also stop a hand payment");

    var ok = await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_dash_3"));

    ok.IsSuccess().Should().BeTrue(ok.FailureOrDefault()?.ToString());
    var after = await Loss(rig, "rfd_dash_3");
    (after.Row!.ResolvedAt != null, after.Row.ResolvedBy, after.Frozen).Should().Be((true, "admin-1", false));
    (await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).IsSuccess().Should().BeTrue("the wallet is not frozen any more");
    var resolved = await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand);
    Details(resolved.Single(r => r.LegId == card.Id))["fundingLossResolved"].Should().Be(row.Id.ToString());
    await using var db = pg.Context();
    (await db.AdminAuditEvents.CountAsync(x => x.Type == AdminAuditTypes.FundingLossResolve && x.SubjectId == row.Id)).Should().Be(1);
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
  }

  [LocalPostgresFact]
  public async Task The_hand_payment_landing_first_leaves_no_funding_loss_row_for_the_later_webhook()
  {
    var (rig, p, card, paynow, fund) = await Mixed();
    rig.Gateway.RefundStatuses["rfd_dash_4"] = Refund("rfd_dash_4", fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_dash_4"))).IsSuccess().Should().BeTrue();

    (await Webhook(rig, RefundEvent("refund.accepted", "rfd_dash_4", fund.Intent!, "ACCEPTED", card.Net))).IsSuccess().Should().BeTrue();
    (await Webhook(rig, RefundEvent("refund.settled", "rfd_dash_4", fund.Intent!, "SETTLED", card.Net))).IsSuccess().Should().BeTrue();

    var (row, frozen) = await Loss(rig, "rfd_dash_4");
    (row, frozen).Should().Be(((FundingLoss?)null, false));
    var fragment = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!;
    (fragment.Status, fragment.SettledAt != null).Should().Be((RefundFragmentStatus.Settled, true), "the settled webhook completes the fragment");
    (await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).IsSuccess().Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task A_refund_event_without_any_request_id_is_matched_to_the_hand_attached_refund_too()
  {
    var (rig, p, card, _, fund) = await Mixed();
    rig.Gateway.RefundStatuses["rfd_dash_9"] = Refund("rfd_dash_9", fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_dash_9"))).IsSuccess().Should().BeTrue();

    (await Webhook(rig, RefundEvent("refund.settled", "rfd_dash_9", fund.Intent!, "SETTLED", card.Net, withRequestId: false))).IsSuccess().Should().BeTrue();

    var (row, frozen) = await Loss(rig, "rfd_dash_9");
    (row, frozen).Should().Be(((FundingLoss?)null, false), "a dashboard refund carries no request id: it is still the leg's own refund");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!.Status.Should().Be(RefundFragmentStatus.Settled);
  }

  [LocalPostgresFact]
  public async Task A_failed_event_for_a_hand_attached_refund_is_still_recorded_but_never_freezes()
  {
    var (rig, p, card, _, fund) = await Mixed();
    rig.Gateway.RefundStatuses["rfd_dash_5"] = Refund("rfd_dash_5", fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_dash_5"))).IsSuccess().Should().BeTrue();

    (await Webhook(rig, RefundEvent("refund.failed", "rfd_dash_5", fund.Intent!, "FAILED", card.Net))).IsSuccess().Should().BeTrue();

    var (row, frozen) = await Loss(rig, "rfd_dash_5");
    (row != null, row!.Freezes, frozen).Should().Be((true, false, false), "visible to an admin, but a failed refund moved no money");
  }

  [LocalPostgresFact]
  public async Task An_unresolved_loss_of_another_refund_stops_a_hand_payment()
  {
    var (rig, p, _, paynow, fund) = await Mixed();
    (await Webhook(rig, RefundEvent("refund.settled", "rfd_other", fund.Intent!, "SETTLED", 5m))).IsSuccess().Should().BeTrue();

    Code(await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).Should().Be(PieceReason.FundingFrozen);

    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).Status.Should().Be(WithdrawalLegStatus.Pending);
  }

  [LocalPostgresFact]
  public async Task A_funding_loss_row_for_another_amount_is_not_attached_by_a_hand_payment()
  {
    // the row of the SAME refund id but a different intent / amount is not evidence of this leg: it keeps the freeze
    var (rig, p, card, _, fund) = await Mixed();
    rig.Gateway.RefundStatuses["rfd_dash_6"] = Refund("rfd_dash_6", fund.Intent, card.Net);
    (await Webhook(rig, RefundEvent("refund.settled", "rfd_dash_6", fund.Intent!, "SETTLED", card.Net - 5m))).IsSuccess().Should().BeTrue();

    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_dash_6"))).Should().Be(PieceReason.FundingFrozen);

    (await Loss(rig, "rfd_dash_6")).Row!.ResolvedAt.Should().BeNull();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund.Should().BeNull("the whole transaction rolled back, fragment included");
    await using var db = pg.Context();
    (await db.WithdrawalRefunds.CountAsync(r => r.AirwallexRefundId == "rfd_dash_6")).Should().Be(0);
  }
}
