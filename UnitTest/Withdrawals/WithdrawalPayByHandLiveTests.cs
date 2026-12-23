using App.Modules.Withdrawals;
using System.Text.Json;
using App.Modules.Admin.Data;
using App.Modules.Payments.Airwallex;
using App.Modules.Payments.Data;
using App.Modules.Withdrawals.API.V1;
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
  private const string Visa = "card:visa-4242";
  private static readonly TimeSpan Day = TimeSpan.FromHours(25);

  private static HandPayment Pay(string via, string? note = null, bool ack = false, string? refund = null, bool owner = false) =>
    new() { PaidVia = via, Note = note, AcknowledgeCardCashOut = ack, RefundId = refund, IsOwner = owner };

  // its own transaction, even when a test hook calls it from inside Approve's (the ambient transaction flows into hooks)
  // step 1 (the hold)
  // round 4 (8): Start names its method. The default here is the one a plain admin would pick for the part's rail: a card refund made by hand for a
  // card part, PayNow for a PayNow part (cash-out of card money is exercised by the tests that pass the method, the acknowledgement and the note)
  private static async Task<Result<WithdrawalPrincipal>> Start(Rig rig, Guid id, Guid legId, string admin = "admin-1", bool owner = false,
    string? via = null, bool ack = false, string? note = null)
  {
    using var own = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Suppress,
      System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
    var rail = (await rig.Read(id)).Legs.SingleOrDefault(l => l.Id == legId)?.Rail;
    via ??= rail == WithdrawalLegRail.Card ? HandPaidVia.CardManualRefund : HandPaidVia.PayNow;
    // an owner who starts a part gives the acknowledgement and a reason, so a cash-out of card money is not refused for lacking them
    if (owner) { ack = true; note ??= "customer card is closed; paying by PayNow"; }
    return await rig.Run(s => { rig.Actor.Id = admin; return s.StartHandPay(id, legId, admin, new HandStart { PaidVia = via, IsOwner = owner, AcknowledgeCardCashOut = ack, Note = note }); });
  }

  private static async Task<Result<WithdrawalPrincipal>> StartVia(Rig rig, Guid id, Guid legId, string? via, string admin = "admin-1", bool owner = false,
    bool ack = false, string? note = null)
  {
    using var own = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Suppress,
      System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
    return await rig.Run(s => { rig.Actor.Id = admin; return s.StartHandPay(id, legId, admin, new HandStart { PaidVia = via, IsOwner = owner, AcknowledgeCardCashOut = ack, Note = note }); });
  }

  // step 2 (the receipt)
  private static async Task<Result<WithdrawalPrincipal>> Submit(Rig rig, Guid id, Guid legId, HandPayment pay, string admin = "admin-1")
  {
    using var own = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Suppress,
      System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
    return await rig.Run(s => { rig.Actor.Id = admin; return s.PayByHand(id, legId, admin, pay, new MemoryStream([1, 2, 3])); });
  }

  private static async Task<Result<WithdrawalPrincipal>> Release(Rig rig, Guid id, Guid legId, string admin = "admin-1", bool owner = false)
  {
    using var own = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Suppress,
      System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
    return await rig.Run(s => { rig.Actor.Id = admin; return s.ReleaseHandPay(id, legId, admin, owner); });
  }

  // both steps in a row; the first refusal is the answer
  private static async Task<Result<WithdrawalPrincipal>> Hand(Rig rig, Guid id, Guid legId, HandPayment pay, string admin = "admin-1")
  {
    // like the real flow: the method, the owner gate's acknowledgement and reason are given at Start, then the receipt at the submit
    var started = await StartVia(rig, id, legId, pay.PaidVia, admin, pay.IsOwner, pay.AcknowledgeCardCashOut, pay.Note);
    return started.IsFailure() ? started : await Submit(rig, id, legId, pay, admin);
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

  // the wallet freeze predicate itself (what every withdrawal start, approve and hand pay asks), not "any refusal code"
  private async Task<bool> WalletFrozen(Rig rig)
  {
    await using var db = pg.Context();
    await using var tx = await db.Database.BeginTransactionAsync();   // the production predicate insists on an enclosing money transaction
    return (await kit.Legs(db).HasOpenLateSettlement(rig.Wallet)).Get();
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

    // both parts were sent a moment ago: Airwallex may still pay them, so neither is offered at all (no gateway read either)
    Code(await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).Should().Be("hand_pay_too_early");
    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_x"))).Should().Be("hand_pay_too_early");
    rig.Gateway.RefundLookups.Should().BeEmpty();
    // a day later the gateway is asked, and a part that is still moving is refused
    rig.Later(Day);
    Code(await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).Should().Be("airwallex_in_flight");
    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_x"))).Should().Be("airwallex_in_flight");
    (await rig.Read(p.Id)).Legs.Should().OnlyContain(l => !l.HandHeld, "a refused start holds nothing");

    (await Ledger(rig.Wallet)).Should().Be(before);
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task A_withdrawal_whose_other_part_was_already_sent_refuses_the_pending_one()
  {
    // defence in depth: a Pending part whose OWN row says Approve touched it (an attempt) is refused, whatever its siblings did
    var (rig, p, card, paynow, _) = await Mixed();
    await using (var db = pg.Context())
      await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"WithdrawalLegs\" SET \"Attempt\" = 1 WHERE \"Id\" = {paynow.Id}");
    Code(await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).Should().Be("approve_started");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).Status.Should().Be(WithdrawalLegStatus.Pending);
    // ... but a sibling's attempt does not make an untouched part unpayable (RR3)
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task An_ended_withdrawal_refuses_a_hand_payment()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    await using (var db = pg.Context())
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"UPDATE \"Withdrawals\" SET \"Status\" = {(short)WithdrawStatus.Rejected} WHERE \"Id\" = {p.Id}");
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
      // the hand-pay asks for the withdrawal lock while Approve still holds it: it blocks behind Approve's claim
      var probe = rig.ProbeNextLegLock();
      hand = Hand(rig, p.Id, leg.Id, Pay("paynow"));
      await probe.Reached.Task;
    };

    var approved = await rig.Approve(p.Id);

    approved.IsSuccess().Should().BeTrue(approved.FailureOrDefault()?.ToString());
    calls.Should().BeGreaterThanOrEqualTo(1);
    Code(await hand!).Should().BeOneOf(["hand_pay_too_early", "wallet_busy"], "the claim committed first: the part is Processing and was just sent (a busy wallet asks to retry)");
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
        Code(hand.Result).Should().BeOneOf("leg_not_pending", "approve_started", "hand_pay_too_early", "wallet_busy");
      }
      await kit.AssertInvariant(rig.Wallet);
    }
    (handWins + approveWins).Should().Be(14);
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
    rig.Later(Day);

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
      await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"WithdrawalLegs\" SET \"Status\" = 1, \"Attempt\" = 1, \"PayoutFee\" = 0.5, \"PayoutAttempt\" = 1, \"PayoutRequestedAt\" = now() WHERE \"WithdrawalId\" = {p.Id}");
    var leg = (await rig.Read(p.Id)).Legs.Single();
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null };

    Code(await Hand(rig, p.Id, leg.Id, Pay("paynow"))).Should().Be("hand_pay_too_early", "its claim is fresh: the sender may still be alive");
    rig.Later(Day);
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
    rig.Later(Day);

    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_hand_b"))).Should().Be("airwallex_in_flight");
    rig.Gateway.RefundStatuses[refund] = Refund(refund, fund.Intent, card.Net, PayoutOutcome.Settled, "SETTLED");
    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_hand_b"))).Should().Be("airwallex_already_paid");
    rig.Gateway.ConfirmFailedRefund(refund);

    var ok = await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_hand_b"));

    ok.IsSuccess().Should().BeTrue(ok.FailureOrDefault()?.ToString());
    var after = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    // the leg keeps its own failed attempt (the late-settlement watch reads it); the hand refund is a fragment of the withdrawal
    (after.Status, after.HandPaidVia, after.Refund!.AirwallexRefundId).Should().Be((WithdrawalLegStatus.Completed, "card_manual_refund", refund));
    await using var db = pg.Context();
    (await db.WithdrawalRefunds.AsNoTracking().Where(r => r.WithdrawalId == p.Id && r.AirwallexRefundId == refund).Select(r => r.Status).SingleAsync())
      .Should().Be((byte)RefundFragmentStatus.Failed, "the failed attempt's fragment is closed, not left open");
    (await db.WithdrawalRefunds.AsNoTracking().Where(r => r.WithdrawalId == p.Id && r.AirwallexRefundId == "rfd_hand_b").Select(r => r.RequestId).SingleAsync())
      .Should().StartWith(WithdrawalLegService.HandFragmentPrefix);
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).Status.Should().Be(WithdrawalLegStatus.Processing, "the other part is untouched");
  }

  [LocalPostgresFact]
  public async Task A_gateway_proof_goes_stale_when_the_attempt_moves_before_the_lock_is_taken()
  {
    var rig = await NewRig(); var fund = await rig.PayNow(20);
    var p = await rig.Create((fund, 20)); await rig.ApproveOk(p.Id);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var request = leg.GetRequestId();
    rig.Later(Day);
    var proof = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = LegGateway.TransferId(request), GatewayStatus = "CANCELLED" };
    // the start reads "cancelled", then a re-drive starts a new attempt before it takes the lock: that proof is about the old attempt
    rig.Gateway.PayoutStatusAnswer = async (_, _) =>
    {
      rig.Gateway.PayoutStatusAnswer = null;
      await using var db = pg.Context();
      await db.WithdrawalLegs.Where(l => l.Id == leg.Id).ExecuteUpdateAsync(s => s.SetProperty(l => l.Attempt, l => l.Attempt + 1));
      return proof;
    };

    var r = await Start(rig, p.Id, leg.Id);

    Code(r).Should().Be("leg_changed");
    var after = (await rig.Read(p.Id)).Legs.Single();
    (after.Status, after.HandHeld).Should().Be((WithdrawalLegStatus.Processing, false), "nothing is held on a stale proof");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegHandPayStarted)).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task A_gateway_proof_goes_stale_when_only_the_dispatch_time_moves()
  {
    var rig = await NewRig(); var fund = await rig.PayNow(20);
    var p = await rig.Create((fund, 20)); await rig.ApproveOk(p.Id);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var request = leg.GetRequestId();
    rig.Later(Day);
    var proof = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = LegGateway.TransferId(request), GatewayStatus = "CANCELLED" };
    rig.Gateway.PayoutStatusAnswer = async (_, _) =>
    {
      rig.Gateway.PayoutStatusAnswer = null;
      await using var db = pg.Context();
      await db.WithdrawalLegs.Where(l => l.Id == leg.Id).ExecuteUpdateAsync(s => s.SetProperty(l => l.DispatchStartedAt, l => l.DispatchStartedAt!.Value.AddSeconds(5)));
      return proof;
    };

    Code(await Start(rig, p.Id, leg.Id)).Should().Be("leg_changed");
    (await rig.Read(p.Id)).Legs.Single().HandHeld.Should().BeFalse();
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
    var (legService, _, legDb) = rig.Build();
    await using var _ = legDb;
    var web = new AirwallexWebhookService(null!, null!, new AirwallexEventAdapter(), Hmac, NullLogger<AirwallexWebhookService>.Instance,
      legService: legService,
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
  // ---------------------------------------------------------------- step 1: the hold

  [LocalPostgresFact]
  public async Task A_held_part_is_skipped_by_approve_and_the_rest_is_paid_then_the_holder_submits()
  {
    var (rig, p, card, paynow, _) = await Mixed();

    var held = await Start(rig, p.Id, paynow.Id);

    held.IsSuccess().Should().BeTrue(held.FailureOrDefault()?.ToString());
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id);
    (leg.HandHoldBy, leg.HandHoldAt != null, leg.Status).Should().Be(("admin-1", true, WithdrawalLegStatus.Pending));
    leg.IsExecutable(DateTime.UtcNow).Should().BeFalse("the API tells argon that Approve will not send it");
    var row = (await Audit(p.Id, AdminAuditTypes.WithdrawalLegHandPayStarted)).Should().ContainSingle().Subject;
    (row.LegId, row.ActorId).Should().Be((paynow.Id, "admin-1"));
    (await Start(rig, p.Id, paynow.Id)).IsSuccess().Should().BeTrue("asking again for a part you hold is a no-op");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegHandPayStarted)).Should().ContainSingle();

    await rig.ApproveOk(p.Id);

    rig.Gateway.PayoutCalls.Should().BeEmpty("the held PayNow part is never sent");
    rig.Gateway.RefundCalls.Should().ContainSingle().Which.Amount.Should().Be(card.Net);
    await rig.Settle(p.Id, card.LegNo);
    var mid = await rig.Read(p.Id);
    (mid.Status.Status != WithdrawStatus.Completed, mid.ReserveCollectedAt).Should().Be((true, (DateTime?)null), "the held part is the only one left");
    var again = await rig.Approve(p.Id);
    rig.Gateway.PayoutCalls.Should().BeEmpty("a second Approve does not send it either");

    var done = await Submit(rig, p.Id, paynow.Id, Pay("bank"));

    done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
    var end = await rig.Read(p.Id);
    var paid = end.Legs.Single(l => l.Id == paynow.Id);
    (end.Status.Status, end.ReserveCollectedAt != null, paid.HandPaidVia, paid.HandHoldBy).Should().Be((WithdrawStatus.Completed, true, "bank", (string?)null));
    (await Ledger(rig.Wallet)).Should().Be((48.75m, 1.25m, 1, 1));
    await kit.AssertInvariant(rig.Wallet);
    var paidRow = (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().ContainSingle().Subject;
    Details(paidRow).Should().ContainKey("heldAt");
    paid.Receipt.Should().NotBeNull("the receipt is accepted and stored");
  }

  [LocalPostgresFact]
  public async Task An_approve_that_reviewed_the_part_before_it_was_held_is_stale_and_sends_nothing()
  {
    var rig = await NewRig(); var fund = await rig.PayNow(20);
    var p = await rig.Create((fund, 20)); var leg = p.Legs.Single();
    // the admin's screen listed this part as one Approve would send; the hold lands before the click reaches the lock
    var review = (await rig.Read(p.Id)).Review(DateTime.UtcNow);
    (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();

    var r = await rig.Run(s => s.Approve(p.Id, null, review));

    Code(r).Should().Be("legs_changed");
    rig.Gateway.PayoutCalls.Should().BeEmpty();
    (await rig.Read(p.Id)).Legs.Single().Should().Match<WithdrawalLeg>(l => l.HandHeld && l.Status == WithdrawalLegStatus.Pending);
  }

  [LocalPostgresFact]
  public async Task A_hold_stops_a_customer_cancel_and_a_reject_until_it_is_released()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    (await Start(rig, p.Id, paynow.Id)).IsSuccess().Should().BeTrue();
    var before = await Ledger(rig.Wallet);

    Code(await rig.Run(s => s.Cancel(p.Id, rig.User, "changed my mind"))).Should().Be("withdrawal_in_flight");
    Code(await rig.Run(s => s.Reject(p.Id, "admin-2", "no"))).Should().Be("withdrawal_in_flight");
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Pending);
    (await Ledger(rig.Wallet)).Should().Be(before);

    (await Release(rig, p.Id, paynow.Id)).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Should().OnlyContain(l => !l.HandHeld);
    (await rig.Run(s => s.Cancel(p.Id, rig.User, "changed my mind"))).IsSuccess().Should().BeTrue("nothing is held any more");
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task Another_admin_cannot_start_submit_or_release_a_held_part_but_an_owner_can_release_it()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    (await Start(rig, p.Id, paynow.Id, "admin-1")).IsSuccess().Should().BeTrue();

    Code(await Start(rig, p.Id, paynow.Id, "admin-2")).Should().Be("hand_hold_held");
    Code(await Submit(rig, p.Id, paynow.Id, Pay("paynow"), "admin-2")).Should().Be("hand_hold_held");
    Code(await Release(rig, p.Id, paynow.Id, "admin-2")).Should().Be("hand_hold_held");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).HandHoldBy.Should().Be("admin-1");

    (await Release(rig, p.Id, paynow.Id, "admin-2", owner: true)).IsSuccess().Should().BeTrue();
    var released = (await Audit(p.Id, AdminAuditTypes.WithdrawalLegHandPayReleased)).Should().ContainSingle().Subject;
    (released.ActorId, Details(released)["heldBy"]).Should().Be(("admin-2", "admin-1"));
    Code(await Release(rig, p.Id, paynow.Id, "admin-1")).Should().Be("hand_hold_not_held");
    (await Start(rig, p.Id, paynow.Id, "admin-2")).IsSuccess().Should().BeTrue("the part is free again");
  }

  [LocalPostgresFact]
  public async Task A_second_admin_who_asked_at_the_same_moment_loses_under_the_lock()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    // admin-2 has read the part as free and is about to take the lock; admin-1 takes the hold first
    var probe = rig.ProbeNextLegLock(pause: true);
    var second = Task.Run(() => Start(rig, p.Id, paynow.Id, "admin-2"));
    await probe.Reached.Task;
    (await Start(rig, p.Id, paynow.Id, "admin-1")).IsSuccess().Should().BeTrue();
    probe.Release();

    Code(await second).Should().Be("hand_hold_held");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).HandHoldBy.Should().Be("admin-1");
  }

  [LocalPostgresFact]
  public async Task Nothing_is_paid_without_the_hold_first()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    var before = await Ledger(rig.Wallet);

    Code(await Submit(rig, p.Id, paynow.Id, Pay("paynow"))).Should().Be("hand_hold_required");

    (await Ledger(rig.Wallet)).Should().Be(before);
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).Status.Should().Be(WithdrawalLegStatus.Pending);
    rig.Gateway.Saved.Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task A_held_failed_single_source_card_part_is_not_returned_to_the_wallet_until_it_is_released()
  {
    var rig = await NewRig(); await rig.Card(30);
    var p = await rig.CreateSource(Visa, 30); await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, 1, proven: false);
    var leg = (await rig.Read(p.Id)).Legs.Single();
    rig.Gateway.ConfirmFailedRefund(LegGateway.RefundId(leg.GetRequestId())); // now provable: a return WOULD go through

    (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue("no #13 claim is needed: the hold suppresses the return the same way");
    Code(await rig.Run(s => s.ClaimManualResolution(p.Id, leg.Id, "admin-2", "me too", true))).Should().Be("hand_hold_held");
    await rig.Do(s => s.Reconcile(p.Id));

    var held = await rig.Read(p.Id);
    (held.Legs.Single().Status, held.Legs.Single().HandHeld, held.ManualReason).Should().Be((WithdrawalLegStatus.Failed, true, "manual_resolution_claimed"));
    (await Release(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();
    await rig.Do(s => s.Reconcile(p.Id));
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Rejected, "released: the automatic return went through");
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task A_late_settlement_open_on_another_withdrawal_of_the_wallet_stops_a_hold()
  {
    var rig = await NewRig(); var a = await rig.Card(20); var b = await rig.PayNow(20);
    var p1 = await rig.Create((a, 20)); var p2 = await rig.Create((b, 20));
    // a card leg of ANOTHER withdrawal of this wallet carries an open late settlement
    await using (var db = pg.Context())
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"UPDATE \"WithdrawalLegs\" SET \"Status\" = 5, \"LateSettledAt\" = now() WHERE \"WithdrawalId\" = {p1.Id}");

    Code(await Start(rig, p2.Id, p2.Legs.Single().Id)).Should().Be("withdrawals_frozen");

    (await rig.Read(p2.Id)).Legs.Single().HandHeld.Should().BeFalse();
  }

  [LocalPostgresFact]
  public async Task Starting_a_stuck_part_waits_for_a_send_that_is_in_progress()
  {
    var rig = await NewRig(); var fund = await rig.PayNow(20);
    var p = await rig.Create((fund, 20)); await rig.ApproveOk(p.Id);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var request = leg.GetRequestId();
    rig.Later(Day);
    rig.Gateway.PayoutStatuses[request] = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = LegGateway.TransferId(request), GatewayStatus = "CANCELLED" };
    await using var db = pg.Context();
    var sending = await new WithdrawalPayoutDeliveryRepository(db).Lock(p.Id);   // a send of this withdrawal holds its send lock

    var start = Task.Run(() => Start(rig, p.Id, leg.Id));

    (await Task.WhenAny(start, Task.Delay(1500))).Should().NotBe(start, "the hold waits for the send in progress");
    await sending.DisposeAsync();
    (await start).IsSuccess().Should().BeTrue();
  }

  // ---------------------------------------------------------------- card refunds made by hand: the edges

  [LocalPostgresFact]
  public async Task Two_dashboard_refunds_made_first_do_not_block_each_others_hand_payment()
  {
    var rig = await NewRig(); var c1 = await rig.Card(30); var c2 = await rig.Card(30);
    var p = await rig.Create((c1, 30), (c2, 30));
    var l1 = p.Legs[0]; var l2 = p.Legs[1];
    rig.Gateway.RefundStatuses["rfd_two_a"] = Refund("rfd_two_a", l1.Slices.Single().PaymentIntentId, l1.Net);
    rig.Gateway.RefundStatuses["rfd_two_b"] = Refund("rfd_two_b", l2.Slices.Single().PaymentIntentId, l2.Net);
    (await Webhook(rig, RefundEvent("refund.settled", "rfd_two_a", l1.Slices.Single().PaymentIntentId!, "SETTLED", l1.Net))).IsSuccess().Should().BeTrue();
    (await Webhook(rig, RefundEvent("refund.settled", "rfd_two_b", l2.Slices.Single().PaymentIntentId!, "SETTLED", l2.Net))).IsSuccess().Should().BeTrue();
    (await Loss(rig, "rfd_two_a")).Frozen.Should().BeTrue("both dashboard refunds froze the wallet");

    var first = await Hand(rig, p.Id, l1.Id, Pay("card_manual_refund", refund: "rfd_two_a"));
    first.IsSuccess().Should().BeTrue(first.FailureOrDefault()?.ToString());
    var second = await Hand(rig, p.Id, l2.Id, Pay("card_manual_refund", refund: "rfd_two_b"));

    second.IsSuccess().Should().BeTrue(second.FailureOrDefault()?.ToString());
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    (await Loss(rig, "rfd_two_a")).Frozen.Should().BeFalse();
  }

  [LocalPostgresFact]
  public async Task A_hand_refunded_card_attempt_whose_original_refund_settles_later_is_a_double_payment_incident()
  {
    var (rig, p, card, paynow, fund) = await Mixed();
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, card.LegNo);
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id); var attemptRefund = LegGateway.RefundId(leg.GetRequestId());
    rig.Gateway.RefundStatuses["rfd_hand_l"] = Refund("rfd_hand_l", fund.Intent, card.Net);
    var paid = await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_hand_l"));
    paid.IsSuccess().Should().BeTrue(paid.FailureOrDefault()?.ToString());
    await using (var db = pg.Context())
      (await new LateSettlementWatchRepository(db, NullLogger<LateSettlementWatchRepository>.Instance)
        .RecentlyReturnedWithdrawalIds(DateTime.UtcNow.AddDays(-14), 100)).Get().Should().Contain(p.Id, "the failed attempt of a hand-refunded leg is watched");

    // the ORIGINAL refund settles after all: the customer was refunded twice
    rig.Gateway.RefundStatuses[attemptRefund] = Refund(attemptRefund, fund.Intent, card.Net);
    await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, leg.Attempt, attemptRefund, PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));

    var read = await rig.Read(p.Id);
    var after = read.Legs.Single(l => l.Id == card.Id);
    (after.LateSettlementOpen, after.Status).Should().Be((true, WithdrawalLegStatus.Completed));
    (read.Status.Status, read.ManualReason).Should().Be((WithdrawStatus.RequireManualIntervention, "late_settlement_after_return"));
  }

  [LocalPostgresFact]
  public async Task A_refund_zinc_created_for_another_withdrawal_cannot_pay_a_part_by_hand()
  {
    var rig = await NewRig(); var card = await rig.Card(60);
    var p1 = await rig.Create((card, 30)); var p2 = await rig.Create((card, 30));
    await rig.ApproveOk(p1.Id);
    var leg1 = (await rig.Read(p1.Id)).Legs.Single(); var zincRefund = LegGateway.RefundId(leg1.GetRequestId());
    // the create response was lost: the refund exists at Airwallex, its fragment holds no refund id yet
    await using (var db = pg.Context())
      await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"WithdrawalRefunds\" SET \"AirwallexRefundId\" = NULL WHERE \"WithdrawalId\" = {p1.Id}");
    rig.Gateway.RefundStatuses[zincRefund] = Refund(zincRefund, card.Intent, leg1.Net) with { RequestId = leg1.GetRequestId() };
    var leg2 = p2.Legs.Single();
    leg2.Net.Should().Be(leg1.Net);

    Code(await Hand(rig, p2.Id, leg2.Id, Pay("card_manual_refund", refund: zincRefund))).Should().Be("refund_already_linked");

    (await rig.Read(p2.Id)).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Pending);
  }

  [LocalPostgresFact]
  public async Task A_refund_made_before_the_withdrawal_cannot_pay_it()
  {
    var (rig, p, card, _, fund) = await Mixed();
    rig.Gateway.RefundStatuses["rfd_old"] = Refund("rfd_old", fund.Intent, card.Net) with { CreatedAt = DateTime.UtcNow.AddDays(-30) };

    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_old"))).Should().Be("refund_too_old");
  }

  [LocalPostgresFact]
  public async Task A_hand_refund_that_fails_later_parks_the_part_for_finance_instead_of_staying_paid_for_good()
  {
    var (rig, p, card, paynow, fund) = await Mixed();
    rig.Gateway.RefundStatuses["rfd_hand_f"] = Refund("rfd_hand_f", fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_hand_f"))).IsSuccess().Should().BeTrue();
    (await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);

    (await Webhook(rig, RefundEvent("refund.failed", "rfd_hand_f", fund.Intent!, "FAILED", card.Net))).IsSuccess().Should().BeTrue();

    var read = await rig.Read(p.Id);
    var leg = read.Legs.Single(l => l.Id == card.Id);
    (leg.Status, leg.PostSettlementFailure).Should().Be((WithdrawalLegStatus.Failed, true));
    (read.Status.Status, read.ManualReason).Should().Be((WithdrawStatus.RequireManualIntervention, "post_settlement_failure"));
    await using var db = pg.Context();
    (await db.WithdrawalRefunds.Where(r => r.AirwallexRefundId == "rfd_hand_f").Select(r => r.Status).SingleAsync()).Should().Be((byte)RefundFragmentStatus.Failed);
    // a failed event never reopens it for another hand payment: finance reconciles
    Code(await Start(rig, p.Id, card.Id)).Should().Be("withdrawal_not_pending");
  }

  [LocalPostgresFact]
  public async Task Paying_card_money_out_as_cash_closes_the_dead_attempts_open_refund()
  {
    var (rig, p, card, _, _) = await Mixed();
    await rig.ApproveOk(p.Id);
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id); var refund = LegGateway.RefundId(leg.GetRequestId());
    rig.Later(Day);
    rig.Gateway.ConfirmFailedRefund(refund);

    var ok = await Hand(rig, p.Id, card.Id, Pay("paynow", "customer card is closed", true, owner: true));

    ok.IsSuccess().Should().BeTrue(ok.FailureOrDefault()?.ToString());
    await using var db = pg.Context();
    (await db.WithdrawalRefunds.Where(r => r.WithdrawalId == p.Id && r.AirwallexRefundId == refund).Select(r => r.Status).SingleAsync())
      .Should().Be((byte)RefundFragmentStatus.Failed, "the dead refund's fragment is closed, not left open");
  }

  [LocalPostgresFact]
  public async Task A_held_failed_part_cannot_be_switched_marked_paid_or_changed_by_another_admin()
  {
    var (rig, p, card, _, _) = await Mixed();
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, card.LegNo);
    (await Start(rig, p.Id, card.Id, "admin-1")).IsSuccess().Should().BeTrue();

    Code(await rig.Run(s => s.SwitchToPayNow(p.Id, card.Id, true, "owner switches the card money"))).Should().Be("hand_hold_held");
    Code(await rig.Run(s => s.MarkPaid(p.Id, card.Id, "admin-2", new MemoryStream([1])))).Should().Be("hand_hold_held");

    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (leg.Status, leg.HandHoldBy).Should().Be((WithdrawalLegStatus.Failed, "admin-1"));
    // RR5: not even the holder marks a HELD part paid the old way (it is paid through Pay by hand, or released first)
    Code(await rig.Run(s => s.MarkPaid(p.Id, card.Id, "admin-1", new MemoryStream([1]), Pay("paynow", "customer card is closed", true, owner: true)))).Should().Be("hand_hold_held");
    (await Release(rig, p.Id, card.Id, "admin-1")).IsSuccess().Should().BeTrue();
    (await rig.Run(s => s.MarkPaid(p.Id, card.Id, "owner-1", new MemoryStream([1]), Pay("paynow", "customer card is closed", true, owner: true)))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandHoldBy.Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task A_held_paynow_part_keeps_its_payee_details_locked()
  {
    var rig = await NewRig(); var fund = await rig.PayNow(20);
    var p = await rig.Create((fund, 20)); var leg = p.Legs.Single();
    (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();

    Code(await rig.Run(s => s.SetPayNowDetails(p.Id, rig.User, "SOMEONE ELSE", "+65 9123 4568"))).Should().Be("paynow_details_locked");
  }

  [LocalPostgresFact]
  public async Task A_cancel_that_read_the_withdrawal_before_the_hold_landed_is_refused_under_the_lock()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    var probe = rig.ProbeNextLegLock(pause: true);
    var cancel = Task.Run(() => rig.Run(s => s.Cancel(p.Id, rig.User, "changed my mind")));
    await probe.Reached.Task;   // the cancel has read a withdrawal with nothing held and is about to lock it
    (await Start(rig, p.Id, paynow.Id)).IsSuccess().Should().BeTrue();
    probe.Release();

    Code(await cancel).Should().Be("withdrawal_in_flight");

    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Pending);
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).HandHeld.Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task A_refused_cancel_of_a_held_withdrawal_makes_no_gateway_call()
  {
    var (rig, p, card, _, _) = await Mixed();
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, card.LegNo);
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundLookups.Clear();

    Code(await rig.Run(s => s.Cancel(p.Id, rig.User, "changed my mind"))).Should().Be("withdrawal_in_flight");

    rig.Gateway.RefundLookups.Should().BeEmpty("the refusal comes before any proof of the failed attempt is read");
  }

  [LocalPostgresFact]
  public async Task A_held_part_whose_card_rail_closed_does_not_block_approve_of_the_other_part()
  {
    var (rig, p, card, paynow, _) = await Mixed();
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    // card refunds were switched off after the withdrawal was made: a Pending card part would now stop Approve ...
    rig.Settings = new WithdrawalSettingsRecord { CardRefundEnabled = false, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };

    var approved = await rig.Approve(p.Id);

    // ... but this one is held for a hand payment, so Approve only looks at the PayNow part
    approved.IsSuccess().Should().BeTrue(approved.FailureOrDefault()?.ToString());
    rig.Gateway.PayoutCalls.Should().ContainSingle();
    rig.Gateway.RefundCalls.Should().BeEmpty();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Should().Match<WithdrawalLeg>(l => l.HandHeld && l.Status == WithdrawalLegStatus.Pending);
  }

  // ---------------------------------------------------------------- round 3

  [LocalPostgresFact]
  public async Task RR1_start_refuses_a_paynow_part_and_a_card_cash_out_on_a_frozen_wallet_but_not_a_card_refund()
  {
    var (rig, p, card, paynow, fund) = await Mixed();
    (await Webhook(rig, RefundEvent("refund.settled", "rfd_rr1_other", fund.Intent!, "SETTLED", 5m))).IsSuccess().Should().BeTrue();

    Code(await Start(rig, p.Id, paynow.Id)).Should().Be(PieceReason.FundingFrozen, "no money leaves a frozen wallet, said BEFORE the admin pays");
    Code(await StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: "customer card is closed; paying by PayNow")).Should().Be(PieceReason.FundingFrozen);
    (await StartVia(rig, p.Id, card.Id, "card_manual_refund")).IsSuccess().Should().BeTrue("a card refund made on the dashboard moves no new money");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).HandHeld.Should().BeFalse();
  }

  [LocalPostgresFact]
  public async Task RR2_a_hand_refund_that_fails_while_another_part_is_open_makes_the_part_payable_again()
  {
    var (rig, p, card, paynow, fund) = await Mixed();
    rig.Gateway.RefundStatuses["rfd_rr2"] = Refund("rfd_rr2", fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_rr2"))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Pending, "the PayNow part is still waiting");

    (await Webhook(rig, RefundEvent("refund.failed", "rfd_rr2", fund.Intent!, "FAILED", card.Net))).IsSuccess().Should().BeTrue();

    var read = await rig.Read(p.Id);
    var reopened = read.Legs.Single(l => l.Id == card.Id);
    (reopened.Status, reopened.HandPaidVia, reopened.Receipt, reopened.PostSettlementFailure, reopened.HandHeld).Should().Be((WithdrawalLegStatus.Pending, null, null, false, false));
    (read.Status.Status, read.ManualReason).Should().Be((WithdrawStatus.Pending, null), "not parked: nothing is lost while the withdrawal is open");
    await using (var db = pg.Context())
      (await db.WithdrawalRefunds.Where(r => r.AirwallexRefundId == "rfd_rr2").Select(r => r.Status).SingleAsync()).Should().Be((byte)RefundFragmentStatus.Failed);
    // every part can still be paid, the dead refund id cannot be used again
    rig.Gateway.RefundStatuses["rfd_rr2b"] = Refund("rfd_rr2b", fund.Intent, card.Net);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_rr2b"))).IsSuccess().Should().BeTrue();
    (await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task RR2_a_failed_hand_refund_of_an_attempted_part_puts_it_back_to_Failed_with_its_own_failed_attempt()
  {
    var (rig, p, card, paynow, fund) = await Mixed();
    await rig.ApproveOk(p.Id);
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id); var original = LegGateway.RefundId(leg.GetRequestId());
    rig.Later(Day); rig.Gateway.ConfirmFailedRefund(original);
    rig.Gateway.RefundStatuses["rfd_rr2c"] = Refund("rfd_rr2c", fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_rr2c"))).IsSuccess().Should().BeTrue();

    (await Webhook(rig, RefundEvent("refund.failed", "rfd_rr2c", fund.Intent!, "FAILED", card.Net))).IsSuccess().Should().BeTrue();

    var back = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (back.Status, back.HandPaidVia, back.DefinitivelyFailed, back.PostSettlementFailure).Should().Be((WithdrawalLegStatus.Failed, null, true, false));
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue("an admin can hold it again");
  }

  [LocalPostgresFact]
  public async Task RR3_a_part_released_after_Approve_sent_the_other_one_can_still_be_paid_by_hand_even_when_the_card_rail_closed()
  {
    var rig = await NewRig(); await rig.Card(30); await rig.Card(20);
    var p = await rig.CreateSource(Visa, 50); var a = p.Legs[0]; var b = p.Legs[1];
    (await Start(rig, p.Id, a.Id)).IsSuccess().Should().BeTrue();
    await rig.ApproveOk(p.Id);                                  // sends B only: A is held
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == a.Id).Status.Should().Be(WithdrawalLegStatus.Pending);
    (await Release(rig, p.Id, a.Id, "other", owner: true)).IsSuccess().Should().BeTrue();
    rig.Settings = new WithdrawalSettingsRecord { CardRefundEnabled = false, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };
    Code(await rig.Approve(p.Id)).Should().Be("leg_rail_changed", "Approve can no longer send it: the dead end the review found");

    rig.Gateway.RefundStatuses["rfd_rr3"] = Refund("rfd_rr3", a.Slices[0].PaymentIntentId, a.Net);
    var ok = await Hand(rig, p.Id, a.Id, Pay("card_manual_refund", refund: "rfd_rr3"));

    ok.IsSuccess().Should().BeTrue(ok.FailureOrDefault()?.ToString());
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == a.Id).HandPaidVia.Should().Be("card_manual_refund");
  }

  [LocalPostgresFact]
  public async Task RR4_a_stuck_part_the_gateway_proves_failed_is_written_Failed_before_the_hold_so_a_late_settle_raises_the_incident()
  {
    var (rig, p, card, _, fund) = await Mixed();
    await rig.ApproveOk(p.Id);
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id); var original = LegGateway.RefundId(leg.GetRequestId());
    rig.Later(Day); rig.Gateway.ConfirmFailedRefund(original);
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();

    var held = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (held.Status, held.HandHeld, held.Refund!.Status, held.DefinitivelyFailed).Should().Be((WithdrawalLegStatus.Failed, true, RefundFragmentStatus.Failed, true));

    // the admin pays by hand; the original refund settles anyway before the receipt is uploaded
    rig.Gateway.RefundStatuses[original] = Refund(original, fund.Intent, card.Net);
    await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, leg.Attempt, original, PayoutOutcome.Settled, "SETTLED", "ARN-LATE"));

    var after = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (after.LateSettlementOpen, after.PostSettlementFailure || after.Status == WithdrawalLegStatus.Failed).Should().Be((true, true), "a double payment is flagged, not silent");
  }

  [LocalPostgresFact]
  public async Task RR5_mark_paid_of_a_card_part_is_owner_only_with_an_acknowledgement_and_a_reason_and_shows_Paid_by_hand()
  {
    var (rig, p, card, _, _) = await Mixed();
    await rig.ApproveOk(p.Id); await rig.FailCard(p.Id, card.LegNo);

    Code(await rig.Run(s => s.MarkPaid(p.Id, card.Id, "admin-1", new MemoryStream([1])))).Should().Be("card_cash_out_owner_only");
    Code(await rig.Run(s => s.MarkPaid(p.Id, card.Id, "admin-1", new MemoryStream([1]), Pay("paynow", "customer card is closed", true)))).Should().Be("card_cash_out_owner_only");
    Code(await rig.Run(s => s.MarkPaid(p.Id, card.Id, "owner-1", new MemoryStream([1]), Pay("paynow", "customer card is closed", false, owner: true)))).Should().Be("card_cash_out_ack_required");
    Code(await rig.Run(s => s.MarkPaid(p.Id, card.Id, "owner-1", new MemoryStream([1]), Pay("paynow", "short", true, owner: true)))).Should().Be("card_cash_out_note_required");
    Code(await rig.Run(s => s.MarkPaid(p.Id, card.Id, "owner-1", new MemoryStream([1]), Pay("card_manual_refund", "customer card is closed", true, owner: true)))).Should().Be("paid_via_invalid");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Status.Should().Be(WithdrawalLegStatus.Failed);
    rig.Gateway.Saved.Should().Be(0, "nothing is stored for a refused cash-out");

    var ok = await rig.Run(s => s.MarkPaid(p.Id, card.Id, "owner-1", new MemoryStream([1]), Pay("bank", "customer card is closed", true, owner: true)));

    ok.IsSuccess().Should().BeTrue(ok.FailureOrDefault()?.ToString());
    var done = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (done.Status, done.HandPaidVia, done.HandPaid).Should().Be((WithdrawalLegStatus.Completed, "bank", true));
    var row = (await Audit(p.Id, AdminAuditTypes.WithdrawalLegMarkPaid)).Single();
    (row.Reason, Details(row)["cardCashOutAcknowledged"], Details(row)["paidVia"]).Should().Be(("customer card is closed", "true", "bank"));
  }

  [LocalPostgresFact]
  public async Task RR5_the_single_source_claim_then_mark_paid_path_is_owner_only_too()
  {
    var rig = await NewRig(); await rig.Card(30);
    var p = await rig.CreateSource(Visa, 30); await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, 1, proven: false);
    var leg = (await rig.Read(p.Id)).Legs.Single();
    rig.Gateway.ConfirmFailedRefund(LegGateway.RefundId(leg.GetRequestId()));
    (await rig.Run(s => s.ClaimManualResolution(p.Id, leg.Id, "admin-1", "paying it by hand", true))).IsSuccess().Should().BeTrue();

    Code(await rig.Run(s => s.MarkPaid(p.Id, leg.Id, "admin-1", new MemoryStream([1])))).Should().Be("card_cash_out_owner_only");
  }

  [LocalPostgresFact]
  public async Task RR5_the_owner_who_claimed_a_single_source_card_part_pays_it_out_and_it_shows_Paid_by_hand()
  {
    var rig = await NewRig(); await rig.Card(30);
    var p = await rig.CreateSource(Visa, 30); await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, 1, proven: false);
    var leg = (await rig.Read(p.Id)).Legs.Single();
    rig.Gateway.ConfirmFailedRefund(LegGateway.RefundId(leg.GetRequestId()));
    (await rig.Run(s => s.ClaimManualResolution(p.Id, leg.Id, "owner-1", "paying it by hand", true))).IsSuccess().Should().BeTrue();

    (await rig.Run(s => s.MarkPaid(p.Id, leg.Id, "owner-1", new MemoryStream([1]), Pay("paynow", "customer card is closed", true, owner: true)))).IsSuccess().Should().BeTrue();

    var done = (await rig.Read(p.Id)).Legs.Single();
    (done.Status, done.HandPaidVia, done.HandPaid).Should().Be((WithdrawalLegStatus.Completed, "paynow", true));
  }

  [LocalPostgresFact]
  public async Task RR5_a_paynow_part_funded_by_card_money_that_Approve_refuses_is_a_cash_out_owner_only()
  {
    var rig = await NewRig(); var c = await rig.Card(30);
    rig.Settings = new WithdrawalSettingsRecord { CardRefundEnabled = false, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };
    var p = (await rig.TryCreate(null, (c, 30))).Get(); var leg = p.Legs.Single();
    leg.Rail.Should().Be(WithdrawalLegRail.PayNow);
    rig.Settings = new WithdrawalSettingsRecord { CardRefundEnabled = true, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };
    Code(await rig.Approve(p.Id)).Should().Be("leg_rail_changed");
    (await rig.Read(p.Id)).Legs.Single().RailChanged.Should().BeTrue();

    Code(await Hand(rig, p.Id, leg.Id, Pay("paynow"))).Should().Be("card_cash_out_owner_only", "refused at Start, before anything is paid");
    (await Start(rig, p.Id, leg.Id, "owner-1", owner: true)).IsSuccess().Should().BeTrue();
    Code(await Submit(rig, p.Id, leg.Id, Pay("paynow", "customer card is closed", false, owner: true), "owner-1")).Should().Be("card_cash_out_ack_required");
    (await Submit(rig, p.Id, leg.Id, Pay("paynow", "customer card is closed", true, owner: true), "owner-1")).IsSuccess().Should().BeTrue();
    var row = (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Single();
    Details(row)["cardCashOutAcknowledged"].Should().Be("true");
  }

  [LocalPostgresFact]
  public async Task RR6_a_FAILED_webhook_between_the_gateway_read_and_the_lock_is_refused_not_swallowed()
  {
    var (rig, p, card, _, fund) = await Mixed();
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundStatuses["rfd_rr6"] = Refund("rfd_rr6", fund.Intent, card.Net, PayoutOutcome.InFlight, "RECEIVED", null);
    rig.Gateway.AfterRefundLookup = async _ =>
    {
      rig.Gateway.RefundStatuses["rfd_rr6"] = Refund("rfd_rr6", fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
      (await Webhook(rig, RefundEvent("refund.failed", "rfd_rr6", fund.Intent!, "FAILED", card.Net))).IsSuccess().Should().BeTrue();
    };

    Code(await Submit(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_rr6"))).Should().Be("refund_failed");
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (leg.Status, leg.HandHeld, leg.HandPaidVia).Should().Be((WithdrawalLegStatus.Pending, true, null));
    (await Loss(rig, "rfd_rr6")).Row!.ResolvedAt.Should().BeNull("the failed row stays visible to an admin");
  }

  [LocalPostgresFact]
  public async Task RR8_a_refund_whose_loss_row_finance_already_resolved_cannot_pay_a_part()
  {
    var (rig, p, card, _, fund) = await Mixed();
    (await Webhook(rig, RefundEvent("refund.settled", "rfd_rr8", fund.Intent!, "SETTLED", card.Net))).IsSuccess().Should().BeTrue();
    var row = (await Loss(rig, "rfd_rr8")).Row!;
    await using (var db = pg.Context())
      (await new FundingLossRepository(db, NullLogger<FundingLossRepository>.Instance).Resolve(row.Id, "finance", "debited from the wallet")).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundStatuses["rfd_rr8"] = Refund("rfd_rr8", fund.Intent, card.Net) with { CreatedAt = DateTime.UtcNow };

    Code(await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_rr8"))).Should().Be("refund_already_accounted");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandPaidVia.Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task RR7_reconcile_finds_a_missed_FAILED_webhook_of_a_hand_refund_and_the_watch_lists_the_withdrawal()
  {
    var (rig, p, card, _, fund) = await Mixed();
    rig.Gateway.RefundStatuses["rfd_rr7"] = Refund("rfd_rr7", fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_rr7"))).IsSuccess().Should().BeTrue("a card refund takes days: SETTLED is never required at submit");
    await using (var db = pg.Context())
      (await new App.Modules.Withdrawals.Data.LateSettlementWatchRepository(db, NullLogger<App.Modules.Withdrawals.Data.LateSettlementWatchRepository>.Instance)
        .RecentlyReturnedWithdrawalIds(DateTime.UtcNow.AddDays(-14), 100)).Get().Should().Contain(p.Id, "the sweep lists a withdrawal with an open hand refund");

    rig.Gateway.RefundStatuses["rfd_rr7"] = Refund("rfd_rr7", fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    rig.Gateway.RefundLookups.Clear();
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();

    rig.Gateway.RefundLookups.Should().Contain("rfd_rr7");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Status.Should().Be(WithdrawalLegStatus.Pending, "payable again: the missed event was found");
  }

  [LocalPostgresFact]
  public async Task RR9_a_frozen_paynow_submit_next_to_a_held_card_part_says_to_submit_the_card_part_first()
  {
    var (rig, p, card, paynow, fund) = await Mixed();
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    (await Start(rig, p.Id, paynow.Id)).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundStatuses["rfd_rr9"] = Refund("rfd_rr9", fund.Intent, card.Net);
    (await Webhook(rig, RefundEvent("refund.settled", "rfd_rr9", fund.Intent!, "SETTLED", card.Net))).IsSuccess().Should().BeTrue();

    var refused = await Submit(rig, p.Id, paynow.Id, Pay("paynow"));

    Code(refused).Should().Be(PieceReason.FundingFrozen);
    ((WithdrawalPiecesException)refused.FailureOrDefault()!).Message.Should().Contain("submit that card part first");
    (await Submit(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_rr9"))).IsSuccess().Should().BeTrue();
    (await Submit(rig, p.Id, paynow.Id, Pay("paynow"))).IsSuccess().Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task T2_the_server_switch_off_refuses_only_START_a_held_part_can_always_be_finished_or_released()
  {
    var (rig, p, card, paynow, _) = await Mixed();
    (await Start(rig, p.Id, paynow.Id)).IsSuccess().Should().BeTrue();
    rig.Config.PayByHandEnabled = false;

    Code(await Start(rig, p.Id, card.Id)).Should().Be("pay_by_hand_disabled");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).HandHeld.Should().BeTrue("a switch-off changes nothing already held");

    // the rollback order of the docs works: the holder records the payment he already made ...
    (await Submit(rig, p.Id, paynow.Id, Pay("paynow"))).IsSuccess().Should().BeTrue("submit works with the switch off");
    // ... and another hold is released by its holder, and by an owner
    rig.Config.PayByHandEnabled = true;
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    rig.Config.PayByHandEnabled = false;
    Code(await Release(rig, p.Id, card.Id, "admin-2")).Should().Be("hand_hold_held");
    (await Release(rig, p.Id, card.Id, "owner-1", owner: true)).IsSuccess().Should().BeTrue("an owner releases with the switch off");
    Code(await Start(rig, p.Id, card.Id)).Should().Be("pay_by_hand_disabled", "no new hold");
  }
  // ================================================================ round 4 (review #3)

  private static async Task<Result<WithdrawalPrincipal>> AsRun(Rig rig, string admin, Func<IWithdrawalLegService, Task<Result<WithdrawalPrincipal>>> f)
  {
    using var own = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeOption.Suppress,
      System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
    return await rig.Run(s => { rig.Actor.Id = admin; return f(s); });
  }

  private static Task<Result<WithdrawalPrincipal>> Mark(Rig rig, Guid id, Guid legId, string admin, bool owner) =>
    AsRun(rig, admin, s => s.MarkPaid(id, legId, admin, new MemoryStream([1]),
      new HandPayment { PaidVia = "paynow", Note = "customer card is closed", AcknowledgeCardCashOut = owner, IsOwner = owner }));

  // T1: the FIRST hand refund FAILED, the part was paid again by a SECOND refund; a redelivered FAILED of the first must not undo it
  [LocalPostgresFact]
  public Task T1_a_redelivered_FAILED_of_the_first_hand_refund_never_un_pays_a_part_the_second_one_paid_open() => T1(false);

  [LocalPostgresFact]
  public Task T1_a_redelivered_FAILED_of_the_first_hand_refund_never_un_pays_a_part_the_second_one_paid_ended() => T1(true);

  private async Task T1(bool ended)
  {
    var (rig, p, card, paynow, fund) = await Mixed();
    var a = "rfd_t1a" + ended; var b = "rfd_t1b" + ended;
    rig.Gateway.RefundStatuses[a] = Refund(a, fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: a))).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundStatuses[a] = Refund(a, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await Webhook(rig, RefundEvent("refund.failed", a, fund.Intent!, "FAILED", card.Net))).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundStatuses[b] = Refund(b, fund.Intent, card.Net);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: b))).IsSuccess().Should().BeTrue("paid again by the second refund");
    if (ended) (await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).IsSuccess().Should().BeTrue();
    var before = await Ledger(rig.Wallet);

    (await Webhook(rig, RefundEvent("refund.failed", a, fund.Intent!, "FAILED", card.Net))).IsSuccess().Should().BeTrue();
    (await Webhook(rig, RefundEvent("refund.failed", a, fund.Intent!, "FAILED", card.Net))).IsSuccess().Should().BeTrue("a second redelivery too");

    var after = await rig.Read(p.Id); var leg = after.Legs.Single(l => l.Id == card.Id);
    (leg.Status, leg.HandPaidVia, leg.PostSettlementFailure).Should().Be((WithdrawalLegStatus.Completed, "card_manual_refund", false));
    after.Status.Status.Should().Be(ended ? WithdrawStatus.Completed : WithdrawStatus.Pending);
    after.ManualReason.Should().BeNull();
    (await Ledger(rig.Wallet)).Should().Be(before);
    await kit.AssertInvariant(rig.Wallet);
  }

  // T3: a PayNow part Approve claimed but never sent: start -> release -> start -> submit works, the books are exact
  [LocalPostgresFact]
  public async Task T3_start_then_release_of_a_never_sent_paynow_part_leaves_it_startable()
  {
    var rig = await NewRig(); var n = await rig.PayNow(30); var p = await rig.Create((n, 30)); await rig.ApproveOk(p.Id);
    var leg = (await rig.Read(p.Id)).Legs.Single();
    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == leg.Id).ExecuteUpdateAsync(s => s.SetProperty(l => l.DispatchStartedAt, (DateTime?)null)
        .SetProperty(l => l.ConfirmationNumber, (string?)null).SetProperty(l => l.GatewayStatus, (string?)null));
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null };
    rig.Later(Day);

    (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();
    (await Release(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single().HandHeld.Should().BeFalse();
    (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue("startable again after a release");
    var done = await Submit(rig, p.Id, leg.Id, Pay("paynow"));

    done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
    var after = await rig.Read(p.Id);
    (after.Status.Status, after.Legs.Single().Status, after.Legs.Single().HandPaidVia).Should().Be((WithdrawStatus.Completed, WithdrawalLegStatus.Completed, "paynow"));
    var twin = await NewRig(); var tn = await twin.PayNow(30); var tp = await twin.Create((tn, 30)); await twin.ApproveOk(tp.Id); await twin.Settle(tp.Id, 1);
    (await Ledger(rig.Wallet)).Should().Be(await Ledger(twin.Wallet), "the same books as a part Airwallex paid");
    await kit.AssertInvariant(rig.Wallet);
  }

  // T4: card money on a PayNow part is judged from the part's slices at START: nobody had to press Approve or Sync first
  [LocalPostgresFact]
  public async Task T4_a_paynow_part_funded_by_card_money_is_owner_only_at_start_whether_or_not_anyone_pressed_approve()
  {
    var rig = await NewRig(); var c = await rig.Card(30);
    rig.Settings = new WithdrawalSettingsRecord { CardRefundEnabled = false, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };
    var p = (await rig.TryCreate(null, (c, 30))).Get(); var leg = p.Legs.Single();
    rig.Settings = new WithdrawalSettingsRecord { CardRefundEnabled = true, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };
    leg.RailChanged.Should().BeFalse("nobody pressed Approve or Sync: the stored flag is not set");

    Code(await Start(rig, p.Id, leg.Id)).Should().Be("card_cash_out_owner_only", "refused before anything is paid");
    (await rig.Read(p.Id)).Legs.Single().HandHeld.Should().BeFalse();
    (await rig.Run(s => s.Sync(p.Id))).IsSuccess().Should().BeTrue();
    Code(await Start(rig, p.Id, leg.Id)).Should().Be("card_cash_out_owner_only", "the same after a Sync");
    (await Start(rig, p.Id, leg.Id, "owner-1", owner: true)).IsSuccess().Should().BeTrue();
    Code(await Submit(rig, p.Id, leg.Id, Pay("paynow", "customer card is closed", false, owner: true), "owner-1")).Should().Be("card_cash_out_ack_required");
    (await Submit(rig, p.Id, leg.Id, Pay("paynow", "customer card is closed", true, owner: true), "owner-1")).IsSuccess().Should().BeTrue();
    Details((await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Single())["cardCashOutAcknowledged"].Should().Be("true");
  }

  [LocalPostgresFact]
  public async Task T4_a_paynow_part_funded_by_paynow_money_stays_open_to_a_plain_admin()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    (await Hand(rig, p.Id, paynow.Id, Pay("paynow"))).IsSuccess().Should().BeTrue();
  }

  // T5: claim-manual is owner only; an owner can take over another's claim
  [LocalPostgresFact]
  public async Task T5_claim_manual_is_owner_only_and_an_owner_can_finish_or_release_anothers_claim()
  {
    var rig = await NewRig(); await rig.Card(30); await rig.Card(20); var p = await rig.CreateSource(Visa, 50);
    await rig.ApproveOk(p.Id); var a = p.Legs[0];
    var refundId = LegGateway.RefundId((await rig.Read(p.Id)).Legs[0].GetRequestId());
    await rig.Run(s => s.ObserveRefund(p.Id, 1, 1, refundId, PayoutOutcome.Failed, "FAILED"));
    rig.Gateway.ConfirmFailedRefund(refundId);

    var plain = await AsRun(rig, "admin-1", s => s.ClaimManualResolution(p.Id, a.Id, "admin-1", "paying the customer by PayNow myself", false));
    Code(plain).Should().Be("card_cash_out_owner_only");
    (await rig.Read(p.Id)).Legs[0].ManualClaimed.Should().BeFalse("a plain admin cannot get into the trap");

    var ownerClaim = await AsRun(rig, "owner-1", s => s.ClaimManualResolution(p.Id, a.Id, "owner-1", "paying the customer by PayNow myself", true));
    ownerClaim.IsSuccess().Should().BeTrue(ownerClaim.FailureOrDefault()?.ToString());
    Code(await Mark(rig, p.Id, a.Id, "admin-1", owner: false)).Should().Be("manual_claim_held", "no plain admin finishes another's claim");
    var done = await Mark(rig, p.Id, a.Id, "owner-2", owner: true);
    done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
    (await rig.Read(p.Id)).Legs[0].Status.Should().Be(WithdrawalLegStatus.Completed);
  }

  [LocalPostgresFact]
  public async Task T5_an_owner_releases_another_admins_claim()
  {
    var rig = await NewRig(); await rig.Card(30); await rig.Card(20); var p = await rig.CreateSource(Visa, 50);
    await rig.ApproveOk(p.Id); var a = p.Legs[0];
    var refundId = LegGateway.RefundId((await rig.Read(p.Id)).Legs[0].GetRequestId());
    await rig.Run(s => s.ObserveRefund(p.Id, 1, 1, refundId, PayoutOutcome.Failed, "FAILED"));
    rig.Gateway.ConfirmFailedRefund(refundId);
    (await AsRun(rig, "owner-1", s => s.ClaimManualResolution(p.Id, a.Id, "owner-1", "paying the customer by PayNow myself", true))).IsSuccess().Should().BeTrue();

    Code(await AsRun(rig, "admin-2", s => s.ReleaseManualResolution(p.Id, a.Id, "admin-2", false))).Should().Be("manual_claim_held");
    (await AsRun(rig, "owner-2", s => s.ReleaseManualResolution(p.Id, a.Id, "owner-2", true))).IsSuccess().Should().BeTrue("an owner releases another's claim");
  }

  // T6: switching a failed card part must not add money to a PayNow part somebody holds
  [LocalPostgresFact]
  public async Task T6_switch_to_paynow_makes_a_new_part_instead_of_adding_to_a_held_one()
  {
    var (rig, p, card, paynow, _) = await Mixed();
    (await Start(rig, p.Id, paynow.Id)).IsSuccess().Should().BeTrue();
    await rig.ApproveOk(p.Id); await rig.FailCard(p.Id, card.LegNo);

    var switched = await AsRun(rig, "owner-1", s => s.SwitchToPayNow(p.Id, card.Id, true, "customer card is closed"));

    switched.IsSuccess().Should().BeTrue(switched.FailureOrDefault()?.ToString());
    var after = await rig.Read(p.Id);
    after.Legs.Single(l => l.Id == paynow.Id).Net.Should().Be(paynow.Net, "the holder was told this amount");
    after.Legs.Count(l => l.Rail == WithdrawalLegRail.PayNow).Should().Be(2, "a new part carries the switched money");
    after.Legs.Single(l => l.Id == paynow.Id).HandHeld.Should().BeTrue();
  }

  // T7: a hand refund that FAILED, the part paid another way, then that refund SETTLES after all
  [LocalPostgresFact]
  public async Task T7_a_failed_hand_refund_that_settles_after_the_part_was_paid_another_way_is_a_late_settlement_incident()
  {
    var (rig, p, card, _, fund) = await Mixed();
    rig.Gateway.RefundStatuses["rfd_t7"] = Refund("rfd_t7", fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_t7"))).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundStatuses["rfd_t7"] = Refund("rfd_t7", fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await Webhook(rig, RefundEvent("refund.failed", "rfd_t7", fund.Intent!, "FAILED", card.Net))).IsSuccess().Should().BeTrue();
    (await Hand(rig, p.Id, card.Id, Pay("paynow", "customer card is closed", true, owner: true), "owner-1")).IsSuccess().Should().BeTrue("paid as cash by the owner");

    rig.Gateway.RefundStatuses["rfd_t7"] = Refund("rfd_t7", fund.Intent, card.Net);
    var lateHook = await Webhook(rig, RefundEvent("refund.settled", "rfd_t7", fund.Intent!, "SETTLED", card.Net));
    lateHook.IsSuccess().Should().BeTrue(lateHook.FailureOrDefault()?.ToString());

    var after = await rig.Read(p.Id); var leg = after.Legs.Single(l => l.Id == card.Id);
    leg.LateSettlementOpen.Should().BeTrue("the customer was paid twice: finance must look");
    after.Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    var other = await Start(rig, p.Id, after.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow).Id);
    Code(other).Should().Be("withdrawals_frozen", "the wallet is frozen until an admin resolves it");
  }

  // T8: a held PayNow part whose FAILED transfer Airwallex then PAID: parked for finance, the submit is refused
  [LocalPostgresFact]
  public async Task T8_a_held_paynow_part_whose_failed_transfer_is_paid_after_all_is_parked_and_refuses_the_submit()
  {
    var rig = await NewRig(); var n = await rig.PayNow(30); var p = await rig.Create((n, 30)); await rig.ApproveOk(p.Id); rig.Later(Day);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var t = LegGateway.TransferId(leg.GetRequestId());
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = t, GatewayStatus = "FAILED" };
    (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();
    // the fresh read now says PAID (N3: an old event alone is not believed)
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = t, GatewayStatus = "PAID" };

    var observed = await rig.Run(s => s.ObservePayout(p.Id, 1, 1, t, PayoutOutcome.Settled, "PAID"));

    observed.IsSuccess().Should().BeTrue(observed.FailureOrDefault()?.ToString());
    var after = await rig.Read(p.Id);
    after.Legs.Single().PostSettlementFailure.Should().BeTrue("it must not stay a quiet stale event");
    Code(await Submit(rig, p.Id, leg.Id, Pay("paynow"))).Should().Be("leg_not_payable");
    await kit.AssertInvariant(rig.Wallet);
  }

  // The strict owner rule is for the HAND paths only: Approve -> Airwallex PayNow of a card-funded part has no owner gate
  [LocalPostgresFact]
  public async Task Q1_approve_still_sends_a_card_funded_paynow_part_through_airwallex_with_no_owner_gate()
  {
    var rig = await NewRig(); var c = await rig.Card(30);
    rig.Settings = new WithdrawalSettingsRecord { CardRefundEnabled = false, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };
    var p = (await rig.TryCreate(null, (c, 30))).Get(); var leg = p.Legs.Single();
    leg.Slices.Should().Contain(s => s.Source == Domain.Wallet.Lots.LotSource.Card);

    var approved = await rig.Approve(p.Id);

    approved.IsSuccess().Should().BeTrue(approved.FailureOrDefault()?.ToString());
    rig.Gateway.PayoutCalls.Should().ContainSingle("Airwallex sent it, exactly as before");
    (await rig.Read(p.Id)).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Processing);
  }

  // Q1: every path that pays card money out as cash needs the owner
  [LocalPostgresFact]
  public async Task Q1_switching_card_money_to_paynow_is_owner_only_with_a_reason()
  {
    var (rig, p, card, _, _) = await Mixed();
    await rig.ApproveOk(p.Id); await rig.FailCard(p.Id, card.LegNo);

    Code(await AsRun(rig, "admin-1", s => s.SwitchToPayNow(p.Id, card.Id, false, "a perfectly long reason"))).Should().Be("card_cash_out_owner_only");
    Code(await AsRun(rig, "owner-1", s => s.SwitchToPayNow(p.Id, card.Id, true, "short"))).Should().Be("card_cash_out_note_required");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Status.Should().Be(WithdrawalLegStatus.Failed);

    (await AsRun(rig, "owner-1", s => s.SwitchToPayNow(p.Id, card.Id, true, "customer card is closed"))).IsSuccess().Should().BeTrue();
    var row = (await Audit(p.Id, AdminAuditTypes.WithdrawalLegSwitchToPayNow)).Single();
    (row.ActorId, row.Reason).Should().Be(("owner-1", "customer card is closed"));
  }

  [LocalPostgresFact]
  public async Task Q1_a_paynow_part_a_card_part_was_switched_onto_needs_the_owner_to_hand_pay_and_to_mark_paid()
  {
    foreach (var how in new[] { "hand", "markpaid" })
    {
      var (rig, p, card, _, _) = await Mixed();
      await rig.ApproveOk(p.Id); await rig.FailCard(p.Id, card.LegNo);
      (await AsRun(rig, "owner-1", s => s.SwitchToPayNow(p.Id, card.Id, true, "customer card is closed"))).IsSuccess().Should().BeTrue();
      var part = (await rig.Read(p.Id)).Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow && l.Status == WithdrawalLegStatus.Pending);
      part.Slices.Should().Contain(s => s.Source == Domain.Wallet.Lots.LotSource.Card);
      if (how == "hand")
      {
        Code(await Start(rig, p.Id, part.Id)).Should().Be("card_cash_out_owner_only");
        (await Start(rig, p.Id, part.Id, "owner-1", owner: true)).IsSuccess().Should().BeTrue();
        continue;
      }
      await rig.ApproveOk(p.Id);
      var sent = (await rig.Read(p.Id)).Legs.Single(l => l.Id == part.Id); var t = LegGateway.TransferId(sent.GetRequestId());
      rig.Gateway.PayoutStatuses[sent.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = t, GatewayStatus = "FAILED" };
      (await rig.Run(s => s.ObservePayout(p.Id, part.LegNo, 1, t, PayoutOutcome.Failed, "FAILED"))).IsSuccess().Should().BeTrue();
      Code(await Mark(rig, p.Id, part.Id, "admin-1", owner: false)).Should().Be("card_cash_out_owner_only");
      var ok = await Mark(rig, p.Id, part.Id, "owner-1", owner: true);
      ok.IsSuccess().Should().BeTrue(ok.FailureOrDefault()?.ToString());
      var paid = (await rig.Read(p.Id)).Legs.Single(l => l.Id == part.Id);
      paid.HandPaidVia.Should().Be("paynow", "the part reads Paid by hand");
      Details((await Audit(p.Id, AdminAuditTypes.WithdrawalLegMarkPaid)).Last())["cardCashOutAcknowledged"].Should().Be("true");
    }
  }
  // ================================================================ round 5 (review #4)

  // N1: an owner's Start must not take a hand hold another admin already holds (a stale page would pay twice)
  [LocalPostgresFact]
  public async Task N1_an_owner_start_never_takes_another_admins_hand_hold_the_owner_releases_it_first()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    (await Start(rig, p.Id, paynow.Id, "admin-1")).IsSuccess().Should().BeTrue();

    Code(await Start(rig, p.Id, paynow.Id, "owner-1", owner: true)).Should().Be("hand_hold_held");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).HandHoldBy.Should().Be("admin-1", "the hold did not move");

    (await Release(rig, p.Id, paynow.Id, "owner-1", owner: true)).IsSuccess().Should().BeTrue("the deliberate, audited way");
    (await Start(rig, p.Id, paynow.Id, "owner-1", owner: true)).IsSuccess().Should().BeTrue();
    Code(await Submit(rig, p.Id, paynow.Id, Pay("paynow"), "admin-1")).Should().Be("hand_hold_held", "admin-1 lost it");
  }

  // N2: the reopened part is still Pending when the first (failed) hand refund settles after all
  [LocalPostgresFact]
  public async Task N2_a_failed_hand_refund_that_settles_while_the_reopened_part_is_still_pending_raises_the_incident()
  {
    var (rig, p, card, paynow, fund) = await Mixed();
    rig.Gateway.RefundStatuses["rfd_n2"] = Refund("rfd_n2", fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_n2"))).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundStatuses["rfd_n2"] = Refund("rfd_n2", fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await Webhook(rig, RefundEvent("refund.failed", "rfd_n2", fund.Intent!, "FAILED", card.Net))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Status.Should().Be(WithdrawalLegStatus.Pending, "reopened, not paid again yet");

    rig.Gateway.RefundStatuses["rfd_n2"] = Refund("rfd_n2", fund.Intent, card.Net);
    var settled = await Webhook(rig, RefundEvent("refund.settled", "rfd_n2", fund.Intent!, "SETTLED", card.Net));

    settled.IsSuccess().Should().BeTrue(settled.FailureOrDefault()?.ToString());
    var after = await rig.Read(p.Id); var leg = after.Legs.Single(l => l.Id == card.Id);
    leg.LateSettlementOpen.Should().BeTrue("the card HAS the money: the part must not look unpaid");
    after.Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    Code(await Start(rig, p.Id, card.Id)).Should().Be("withdrawals_frozen");
    Code(await Start(rig, p.Id, paynow.Id)).Should().Be("withdrawals_frozen", "the wallet is frozen until an admin resolves it");
    (await rig.Run(s => s.Cancel(p.Id, rig.User, "x"))).IsFailure().Should().BeTrue("the customer cannot cancel it back to the wallet");

    var resolved = await AsRun(rig, "owner-1", s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "the card was refunded by the first hand refund"));
    resolved.IsSuccess().Should().BeTrue(resolved.FailureOrDefault()?.ToString());
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Status.Should().Be(WithdrawalLegStatus.Completed, "resolving makes the part paid");
  }

  // N3: an old success event is only believed after ONE fresh read
  [LocalPostgresFact]
  public async Task N3_a_late_settled_event_for_a_hand_refund_is_ignored_while_airwallex_still_says_failed()
  {
    var (rig, p, card, _, fund) = await Mixed();
    rig.Gateway.RefundStatuses["rfd_n3"] = Refund("rfd_n3", fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_n3"))).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundStatuses["rfd_n3"] = Refund("rfd_n3", fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await Webhook(rig, RefundEvent("refund.failed", "rfd_n3", fund.Intent!, "FAILED", card.Net))).IsSuccess().Should().BeTrue();

    (await Webhook(rig, RefundEvent("refund.settled", "rfd_n3", fund.Intent!, "SETTLED", card.Net))).IsSuccess().Should().BeTrue("ignored, not an error");

    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeFalse("Airwallex still says FAILED");
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue("no freeze");
  }

  [LocalPostgresFact]
  public async Task N3_a_paid_event_for_a_held_failed_transfer_is_ignored_while_airwallex_still_says_failed()
  {
    var rig = await NewRig(); var n = await rig.PayNow(30); var p = await rig.Create((n, 30)); await rig.ApproveOk(p.Id); rig.Later(Day);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var t = LegGateway.TransferId(leg.GetRequestId());
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = t, GatewayStatus = "FAILED" };
    (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();

    var observed = await rig.Run(s => s.ObservePayout(p.Id, 1, 1, t, PayoutOutcome.Settled, "PAID"));

    (observed.FailureOrDefault() is Domain.Exceptions.StalePayoutEventException).Should().BeTrue("a stale event, not a parking");
    (await rig.Read(p.Id)).Legs.Single().PostSettlementFailure.Should().BeFalse();
    (await Submit(rig, p.Id, leg.Id, Pay("paynow"))).IsSuccess().Should().BeTrue("the admin can still record the payment");
  }

  // N5: the card-money check fails closed
  [LocalPostgresFact]
  public async Task N5_when_the_pieces_cannot_be_read_start_is_refused_with_try_again_not_waved_through()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    rig.PiecesLoadFails = true;

    Code(await Start(rig, p.Id, paynow.Id)).Should().Be("card_money_unverified");
    Code(await Start(rig, p.Id, paynow.Id, "owner-1", owner: true)).Should().Be("card_money_unverified");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).HandHeld.Should().BeFalse();

    rig.PiecesLoadFails = false;
    (await Start(rig, p.Id, paynow.Id)).IsSuccess().Should().BeTrue("nothing was changed: try again works");
  }

  // N6: the decision is made at Start and kept in the hold
  [LocalPostgresFact]
  public async Task N6_start_records_whether_the_paynow_part_is_card_money_and_the_hold_keeps_it()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    (await Start(rig, p.Id, paynow.Id)).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).HandHoldCardMoney.Should().Be(false);

    var cardRig = await NewRig(); var c = await cardRig.Card(30);
    cardRig.Settings = new WithdrawalSettingsRecord { CardRefundEnabled = false, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };
    var q = (await cardRig.TryCreate(null, (c, 30))).Get(); var leg = q.Legs.Single();
    (await Start(cardRig, q.Id, leg.Id, "owner-1", owner: true)).IsSuccess().Should().BeTrue();
    (await cardRig.Read(q.Id)).Legs.Single().HandHoldCardMoney.Should().Be(true);
    // the submit uses the recorded value: an owner needs the acknowledgement and a reason
    Code(await Submit(cardRig, q.Id, leg.Id, Pay("paynow", null, false, owner: true), "owner-1")).Should().Be("card_cash_out_ack_required");
  }
  // ================================================================ follow-ups: N3 (re-find) and N4 (owner resolve)

  // N3: a settled event dropped because the fresh read said "still moving" is re-found by the reconcile / watch
  [LocalPostgresFact]
  public async Task N3_a_dropped_settled_event_of_a_failed_hand_refund_is_found_by_reconcile_open_withdrawal()
  {
    var (rig, p, card, _, fund) = await Mixed();
    await FailFirstHandRefund(rig, p, card, fund, "rfd_n3o");
    // the event arrives while Airwallex still says in flight: dropped (ignored)
    rig.Gateway.RefundStatuses["rfd_n3o"] = Refund("rfd_n3o", fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    (await Webhook(rig, RefundEvent("refund.settled", "rfd_n3o", fund.Intent!, "SETTLED", card.Net))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeFalse();

    // it settles later and no event ever comes again: reconcile finds it
    rig.Gateway.RefundStatuses["rfd_n3o"] = Refund("rfd_n3o", fund.Intent, card.Net);
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();

    var after = await rig.Read(p.Id);
    after.Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeTrue("the customer was refunded by the card: the incident is raised");
    after.Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
  }

  [LocalPostgresFact]
  public async Task N3_a_dropped_settled_event_of_a_failed_hand_refund_is_found_by_reconcile_after_the_withdrawal_was_cancelled()
  {
    var (rig, p, card, _, fund) = await Mixed();
    await FailFirstHandRefund(rig, p, card, fund, "rfd_n3c");
    (await rig.Run(s => s.Cancel(p.Id, rig.User, "x"))).IsSuccess().Should().BeTrue("nothing is hand-paid: the customer may cancel");
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Cancel);

    rig.Gateway.RefundStatuses["rfd_n3c"] = Refund("rfd_n3c", fund.Intent, card.Net);
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();

    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeTrue("a cancelled withdrawal whose card was refunded anyway is a double payment");
  }

  [LocalPostgresFact]
  public async Task N3_a_dropped_paid_event_of_a_held_failed_transfer_is_found_by_reconcile()
  {
    var rig = await NewRig(); var n = await rig.PayNow(30); var p = await rig.Create((n, 30)); await rig.ApproveOk(p.Id); rig.Later(Day);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var t = LegGateway.TransferId(leg.GetRequestId());
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = t, GatewayStatus = "FAILED" };
    (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();
    // the PAID event arrives while Airwallex says in flight: dropped
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = t, GatewayStatus = "PROCESSING" };
    (await rig.Run(s => s.ObservePayout(p.Id, 1, 1, t, PayoutOutcome.Settled, "PAID"))).IsFailure().Should().BeTrue("stale");
    (await rig.Read(p.Id)).Legs.Single().PostSettlementFailure.Should().BeFalse();

    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = t, GatewayStatus = "PAID" };
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();

    var after = (await rig.Read(p.Id)).Legs.Single();
    after.PostSettlementFailure.Should().BeTrue("found and parked for finance");
    Code(await Submit(rig, p.Id, leg.Id, Pay("paynow"))).Should().Be("leg_not_payable");
  }

  // N4: the owner closes the paid-after-failure parking
  private async Task<(Rig Rig, WithdrawalPrincipal P, WithdrawalLeg Leg, string Transfer)> ParkedPaidAfterFailure()
  {
    var rig = await NewRig(); var n = await rig.PayNow(30); var p = await rig.Create((n, 30)); await rig.ApproveOk(p.Id); rig.Later(Day);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var t = LegGateway.TransferId(leg.GetRequestId());
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = t, GatewayStatus = "FAILED" };
    (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = t, GatewayStatus = "PAID" };
    (await rig.Run(s => s.ObservePayout(p.Id, 1, 1, t, PayoutOutcome.Settled, "PAID"))).IsSuccess().Should().BeTrue();
    return (rig, p, leg, t);
  }

  [LocalPostgresFact]
  public async Task N4_only_an_owner_with_a_reason_and_a_fresh_proof_resolves_the_paid_after_failure_parking()
  {
    var (rig, p, leg, t) = await ParkedPaidAfterFailure();
    WithdrawalLeg Parked() => rig.Read(p.Id).GetAwaiter().GetResult().Legs.Single();
    Parked().PostSettlementFailure.Should().BeTrue();

    Code(await AsRun(rig, "admin-1", s => s.ResolvePaidAfterFailure(p.Id, leg.Id, "admin-1", "Airwallex paid it, confirmed", false))).Should().Be("owner_only");
    Code(await AsRun(rig, "owner-1", s => s.ResolvePaidAfterFailure(p.Id, leg.Id, "owner-1", "short", true))).Should().Be("resolve_note_required");
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = t, GatewayStatus = "PROCESSING" };
    Code(await AsRun(rig, "owner-1", s => s.ResolvePaidAfterFailure(p.Id, leg.Id, "owner-1", "Airwallex paid it, confirmed", true))).Should().Be("paid_not_confirmed");
    Parked().PostSettlementFailure.Should().BeTrue("nothing changed");

    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = t, GatewayStatus = "PAID" };
    var ok = await AsRun(rig, "owner-1", s => s.ResolvePaidAfterFailure(p.Id, leg.Id, "owner-1", "Airwallex paid it, I recovered the extra cash", true));

    ok.IsSuccess().Should().BeTrue(ok.FailureOrDefault()?.ToString());
    var after = await rig.Read(p.Id);
    (after.Status.Status, after.Legs.Single().Status, after.Legs.Single().PostSettlementFailure, after.Legs.Single().HandHeld)
      .Should().Be((WithdrawStatus.Completed, WithdrawalLegStatus.Completed, false, false));
    var row = (await Audit(p.Id, AdminAuditTypes.WithdrawalLegResolvePaidAfterFailure)).Should().ContainSingle().Subject;
    (row.ActorId, row.Reason).Should().Be(("owner-1", "Airwallex paid it, I recovered the extra cash"));
    Details(row)["transferId"].Should().Be(t);
    // the same books as a part Airwallex paid straight away
    var twin = await NewRig(); var tn = await twin.PayNow(30); var tp = await twin.Create((tn, 30)); await twin.ApproveOk(tp.Id); await twin.Settle(tp.Id, 1);
    (await Ledger(rig.Wallet)).Should().Be(await Ledger(twin.Wallet));
    await kit.AssertInvariant(rig.Wallet);
    Code(await AsRun(rig, "owner-1", s => s.ResolvePaidAfterFailure(p.Id, leg.Id, "owner-1", "Airwallex paid it, confirmed again", true))).Should().Be("not_paid_after_failure");
  }

  [LocalPostgresFact]
  public async Task N4_a_genuine_post_settlement_failure_is_not_resolved_here()
  {
    var rig = await NewRig(); var n = await rig.PayNow(30); var p = await rig.Create((n, 30)); await rig.ApproveOk(p.Id);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var t = LegGateway.TransferId(leg.GetRequestId());
    await rig.Settle(p.Id, 1);
    // PAID, then FAILED: a real post-settlement failure, finance's
    (await rig.Run(s => s.ObservePayout(p.Id, 1, 1, t, PayoutOutcome.Failed, "FAILED", "bank returned it"))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single().PostSettlementFailure.Should().BeTrue();

    Code(await AsRun(rig, "owner-1", s => s.ResolvePaidAfterFailure(p.Id, leg.Id, "owner-1", "Airwallex paid it, confirmed", true))).Should().Be("not_paid_after_failure");
  }

  private async Task FailFirstHandRefund(Rig rig, WithdrawalPrincipal p, WithdrawalLeg card, LegLiveKit.Fund fund, string refundId)
  {
    rig.Gateway.RefundStatuses[refundId] = Refund(refundId, fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: refundId))).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundStatuses[refundId] = Refund(refundId, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await Webhook(rig, RefundEvent("refund.failed", refundId, fund.Intent!, "FAILED", card.Net))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Status.Should().Be(WithdrawalLegStatus.Pending, "reopened");
  }
  // ================================================================ combined round (review #154 + lead decision)

  private async Task<List<Guid>> WatchList()
  {
    await using var db = pg.Context();
    var listed = await new App.Modules.Withdrawals.Data.LateSettlementWatchRepository(db,
      Microsoft.Extensions.Logging.Abstractions.NullLogger<App.Modules.Withdrawals.Data.LateSettlementWatchRepository>.Instance)
      .RecentlyReturnedWithdrawalIds(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow, 100000);   // membership only: the shared database holds earlier tests, and a stamped one sorts last
    return [.. listed.Get()];
  }

  private static PayoutStatus Payout(PayoutOutcome o, string transfer, string word) => new() { Outcome = o, ConfirmationNumber = transfer, GatewayStatus = word };

  // F1: a held PayNow part Airwallex pays is found by the WATCH (not only by a person pressing Reconcile), and the submit refuses it
  [LocalPostgresFact]
  public async Task F1_the_watch_lists_a_held_failed_paynow_part_and_a_tick_parks_it_before_the_admin_can_submit()
  {
    var rig = await NewRig(); var n = await rig.PayNow(30); var p = await rig.Create((n, 30)); await rig.ApproveOk(p.Id); rig.Later(Day);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var t = LegGateway.TransferId(leg.GetRequestId());
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Failed, t, "FAILED");
    (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.InFlight, t, "PROCESSING");
    (await rig.Run(s => s.ObservePayout(p.Id, 1, 1, t, PayoutOutcome.Settled, "PAID"))).IsFailure().Should().BeTrue("the dropped PAID event");
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Settled, t, "PAID");

    (await WatchList()).Should().Contain(p.Id, "the watch lists a held failed PayNow part by itself");
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue("the tick");

    (await rig.Read(p.Id)).Legs.Single().PostSettlementFailure.Should().BeTrue("found and parked");
    Code(await Submit(rig, p.Id, leg.Id, Pay("paynow"))).Should().Be("leg_not_payable");
  }

  [LocalPostgresFact]
  public async Task F1_a_submit_reads_the_transfer_first_a_paid_one_is_parked_and_refused()
  {
    var rig = await NewRig(); var n = await rig.PayNow(30); var p = await rig.Create((n, 30)); await rig.ApproveOk(p.Id); rig.Later(Day);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var t = LegGateway.TransferId(leg.GetRequestId());
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Failed, t, "FAILED");
    (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Settled, t, "PAID");

    Code(await Submit(rig, p.Id, leg.Id, Pay("paynow"))).Should().Be("airwallex_already_paid");

    (await rig.Read(p.Id)).Legs.Single().PostSettlementFailure.Should().BeTrue("parked for the owner");
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = t };
    rig.Gateway.PayoutStatusAnswer = (_, _) => Task.FromResult<Result<PayoutStatus>>(new TimeoutException("down"));
    var rig2 = await NewRig(); var n2 = await rig2.PayNow(30); var p2 = await rig2.Create((n2, 30)); await rig2.ApproveOk(p2.Id); rig2.Later(Day);
    var leg2 = (await rig2.Read(p2.Id)).Legs.Single(); var t2 = LegGateway.TransferId(leg2.GetRequestId());
    rig2.Gateway.PayoutStatuses[leg2.GetRequestId()] = Payout(PayoutOutcome.Failed, t2, "FAILED");
    (await Start(rig2, p2.Id, leg2.Id)).IsSuccess().Should().BeTrue();
    rig2.Gateway.PayoutStatusAnswer = (_, _) => Task.FromResult<Result<PayoutStatus>>(new TimeoutException("down"));
    Code(await Submit(rig2, p2.Id, leg2.Id, Pay("paynow"))).Should().Be("leg_unverified", "an unreadable gateway never lets it through");
  }

  // LEAD DECISION: a PayNow part completed by hand is watched; a later PAID raises the incident once
  private async Task<(Rig Rig, WithdrawalPrincipal P, WithdrawalLeg Leg, string Transfer)> HandCompletedPayNow(bool oldMarkPaid)
  {
    var rig = await NewRig(); var n = await rig.PayNow(30); var p = await rig.Create((n, 30)); await rig.ApproveOk(p.Id); rig.Later(Day);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var t = LegGateway.TransferId(leg.GetRequestId());
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Failed, t, "FAILED");
    if (oldMarkPaid)
    {
      (await rig.Run(s => s.ObservePayout(p.Id, 1, 1, t, PayoutOutcome.Failed, "FAILED", "bank rejected"))).IsSuccess().Should().BeTrue();
      (await Mark(rig, p.Id, leg.Id, "admin-1", owner: false)).IsSuccess().Should().BeTrue();
    }
    else
    {
      (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();
      (await Submit(rig, p.Id, leg.Id, Pay("paynow"))).IsSuccess().Should().BeTrue();
    }
    (await rig.Read(p.Id)).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Completed);
    return (rig, p, leg, t);
  }

  [LocalPostgresFact]
  public async Task Lead_a_paynow_part_paid_by_hand_is_watched_and_a_later_PAID_raises_the_incident_once_hand_pay()
  {
    var (rig, p, leg, t) = await HandCompletedPayNow(oldMarkPaid: false);
    (await WatchList()).Should().Contain(p.Id);
    var quiet = await rig.Run(s => s.Reconcile(p.Id));
    quiet.IsSuccess().Should().BeTrue(quiet.FailureOrDefault()?.ToString());
    (await rig.Read(p.Id)).Legs.Single().LateSettlementOpen.Should().BeFalse("the transfer is still failed: nothing");

    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Settled, t, "PAID");
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();
    var after = await rig.Read(p.Id);
    after.Legs.Single().LateSettlementOpen.Should().BeTrue();
    after.Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidAfterHandPayment)).Should().ContainSingle();

    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidAfterHandPayment)).Should().ContainSingle("raised once");
    (await WatchList()).Should().NotContain(p.Id, "flagged: no longer watched for this");
  }

  [LocalPostgresFact]
  public async Task Lead_a_paynow_part_paid_by_the_old_mark_paid_is_watched_too_and_a_PAID_event_raises_the_incident()
  {
    var (rig, p, leg, t) = await HandCompletedPayNow(oldMarkPaid: true);
    (await WatchList()).Should().Contain(p.Id);

    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Settled, t, "PAID");
    var observed = await rig.Run(s => s.ObservePayout(p.Id, 1, 1, t, PayoutOutcome.Settled, "PAID"));

    observed.IsSuccess().Should().BeTrue(observed.FailureOrDefault()?.ToString());
    (await rig.Read(p.Id)).Legs.Single().LateSettlementOpen.Should().BeTrue("a PAID event is read, not called stale");
  }

  [LocalPostgresFact]
  public async Task Lead_a_hand_paid_paynow_part_without_a_transfer_is_not_watched_and_an_old_one_is_dropped()
  {
    var (rig, p, leg, _) = await HandCompletedPayNow(oldMarkPaid: false);
    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == leg.Id).ExecuteUpdateAsync(s => s.SetProperty(l => l.CompletedAt, DateTime.UtcNow.AddDays(-20)));
    (await WatchList()).Should().NotContain(p.Id, "older than the 14 days");
    var rig2 = await NewRig(); var n = await rig2.PayNow(30); var p2 = await rig2.Create((n, 30));
    (await Hand(rig2, p2.Id, p2.Legs.Single().Id, Pay("paynow"))).IsSuccess().Should().BeTrue();
    (await WatchList()).Should().NotContain(p2.Id, "never sent: no transfer to wait for");
  }

  // CR1: a FAILED that lands after the owner's proving read is never completed over
  [LocalPostgresFact]
  public async Task CR1_a_failed_event_after_the_proving_read_blocks_the_completion()
  {
    var (rig, p, leg, t) = await ParkedPaidAfterFailure();
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Settled, t, "PAID");
    rig.Gateway.AfterPayoutLookup = async () =>
    {
      rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Failed, t, "FAILED");
      (await rig.Run(s => s.ObservePayout(p.Id, 1, 1, t, PayoutOutcome.Failed, "FAILED", "returned"))).IsSuccess().Should().BeTrue();
    };

    Code(await AsRun(rig, "owner-1", s => s.ResolvePaidAfterFailure(p.Id, leg.Id, "owner-1", "Airwallex paid it, confirmed", true))).Should().Be("transfer_failed_after_proof");

    var after = (await rig.Read(p.Id)).Legs.Single();
    (after.Status, after.PostSettlementFailure, after.Payout!.GatewayStatus).Should().Be((WithdrawalLegStatus.Failed, true, "FAILED"));
    (await rig.Read(p.Id)).Status.Status.Should().NotBe(WithdrawStatus.Completed);
  }

  // F5: FAILED -> PAID -> FAILED has an exit: a fresh read that proves FAILED returns the part to be paid by hand
  [LocalPostgresFact]
  public async Task F5_a_part_that_failed_again_after_being_paid_is_returned_to_payable_by_the_owner_after_a_fresh_read()
  {
    var (rig, p, leg, t) = await ParkedPaidAfterFailure();
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Failed, t, "FAILED");
    (await rig.Run(s => s.ObservePayout(p.Id, 1, 1, t, PayoutOutcome.Failed, "FAILED", "returned"))).IsSuccess().Should().BeTrue();
    Code(await Submit(rig, p.Id, leg.Id, Pay("paynow"))).Should().Be("leg_not_payable", "still parked");

    Code(await AsRun(rig, "admin-1", s => s.ResolvePaidAfterFailure(p.Id, leg.Id, "admin-1", "Airwallex failed it again", false))).Should().Be("owner_only");
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.InFlight, t, "PROCESSING");
    Code(await AsRun(rig, "owner-1", s => s.ResolvePaidAfterFailure(p.Id, leg.Id, "owner-1", "Airwallex failed it again", true))).Should().Be("paid_not_confirmed");
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Failed, t, "FAILED");
    var ok = await AsRun(rig, "owner-1", s => s.ResolvePaidAfterFailure(p.Id, leg.Id, "owner-1", "Airwallex failed it again, I checked", true));

    ok.IsSuccess().Should().BeTrue(ok.FailureOrDefault()?.ToString());
    var after = (await rig.Read(p.Id)).Legs.Single();
    (after.Status, after.PostSettlementFailure, after.HandHeld).Should().Be((WithdrawalLegStatus.Failed, false, true));
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegResolvePaidAfterFailure)).Should().ContainSingle();
    (await Submit(rig, p.Id, leg.Id, Pay("paynow"))).IsSuccess().Should().BeTrue("payable by hand again, and paid once");
    var twin = await NewRig(); var tn = await twin.PayNow(30); var tp = await twin.Create((tn, 30)); await twin.ApproveOk(tp.Id); await twin.Settle(tp.Id, 1);
    (await Ledger(rig.Wallet)).Should().Be(await Ledger(twin.Wallet), "the same books as a part Airwallex paid");
  }

  // CR3: Approve re-claimed the reopened part, then the failed hand refund settles
  [LocalPostgresFact]
  public async Task CR3_a_failed_hand_refund_that_settles_after_approve_re_claimed_the_part_raises_the_incident_once()
  {
    var (rig, p, card, _, fund) = await Mixed();
    await FailFirstHandRefund(rig, p, card, fund, "rfd_cr3");
    // Approve re-claimed the reopened part (it is Processing with an attempt of its own)
    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(s => s.SetProperty(l => l.Status, (byte)1).SetProperty(l => l.Attempt, 1));
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Status.Should().Be(WithdrawalLegStatus.Processing);

    rig.Gateway.RefundStatuses["rfd_cr3"] = Refund("rfd_cr3", fund.Intent, card.Net);
    var hook = await Webhook(rig, RefundEvent("refund.settled", "rfd_cr3", fund.Intent!, "SETTLED", card.Net));

    hook.IsSuccess().Should().BeTrue(hook.FailureOrDefault()?.ToString());
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeTrue();
    var again = await rig.Run(s => s.Reconcile(p.Id));
    again.IsSuccess().Should().BeTrue(again.FailureOrDefault()?.ToString() + " (no database error on later ticks)");
  }

  // F2: open hand refunds are read first, the failed ones in a rotation
  [LocalPostgresFact]
  public async Task F2_open_hand_refunds_are_read_before_old_failed_ones_even_when_there_are_many()
  {
    var rig = await NewRig(); var funds = new List<LegLiveKit.Fund>(); for (var i = 0; i < 7; i++) funds.Add(await rig.Card(10 + i));
    var p = await rig.Create(funds.Select((f, i) => (f, 10m + i)).ToArray());
    var legs = p.Legs.OrderBy(l => l.Id.ToString("N"), StringComparer.Ordinal).ToArray();
    string Intent(WithdrawalLeg l) => l.Slices.Single().PaymentIntentId!;
    for (var i = 0; i < legs.Length; i++)
    {
      var rid = "rfd_f2_" + i;
      rig.Gateway.RefundStatuses[rid] = Refund(rid, Intent(legs[i]), legs[i].Net, PayoutOutcome.InFlight, "ACCEPTED", null);
      (await Hand(rig, p.Id, legs[i].Id, Pay("card_manual_refund", refund: rid))).IsSuccess().Should().BeTrue();
      if (i < 5)
      {
        rig.Gateway.RefundStatuses[rid] = Refund(rid, Intent(legs[i]), legs[i].Net, PayoutOutcome.Failed, "FAILED", null);
        (await Webhook(rig, RefundEvent("refund.failed", rid, Intent(legs[i]), "FAILED", legs[i].Net))).IsSuccess().Should().BeTrue();
      }
    }
    rig.Gateway.RefundStatuses["rfd_f2_6"] = Refund("rfd_f2_6", Intent(legs[6]), legs[6].Net, PayoutOutcome.Failed, "FAILED", null);

    rig.Gateway.RefundLookups.Clear();
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();

    rig.Gateway.RefundLookups.Should().Contain("rfd_f2_5").And.Contain("rfd_f2_6", "both OPEN refunds are read first");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == legs[6].Id).Status.Should().Be(WithdrawalLegStatus.Pending, "the missed FAILED of the open refund was found");
  }

  // F3: the 14 days did not count from the failure: a refund made 15 days ago that failed today and settles tomorrow is still found
  [LocalPostgresFact]
  public async Task F3_a_hand_refund_made_long_ago_that_failed_recently_is_still_watched()
  {
    var (rig, p, card, _, fund) = await Mixed();
    await FailFirstHandRefund(rig, p, card, fund, "rfd_f3");
    await using (var db = pg.Context())
      await db.WithdrawalRefunds.Where(r => r.WithdrawalId == p.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.CreatedAt, DateTime.UtcNow.AddDays(-15)));
    rig.Gateway.RefundStatuses["rfd_f3"] = Refund("rfd_f3", fund.Intent, card.Net);

    (await WatchList()).Should().Contain(p.Id);
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();

    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeTrue();
  }

  // F4: a part with a hand refund on record is never switched to PayNow
  [LocalPostgresFact]
  public async Task F4_a_part_with_a_hand_refund_on_record_is_not_switched_to_paynow()
  {
    var (rig, p, card, _, fund) = await Mixed();
    await rig.ApproveOk(p.Id); await rig.FailCard(p.Id, card.LegNo);
    rig.Gateway.RefundStatuses["rfd_f4"] = Refund("rfd_f4", fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    (await Hand(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_f4"))).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundStatuses["rfd_f4"] = Refund("rfd_f4", fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await Webhook(rig, RefundEvent("refund.failed", "rfd_f4", fund.Intent!, "FAILED", card.Net))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Status.Should().Be(WithdrawalLegStatus.Failed, "reopened as its own failed attempt");

    Code(await AsRun(rig, "owner-1", s => s.SwitchToPayNow(p.Id, card.Id, true, "customer card is closed"))).Should().Be("hand_refund_on_record");
  }

  // R1: an OLD (redelivered) FAILED stored on the parked part must not block a Resolve that a fresh read proves PAID
  [LocalPostgresFact]
  public async Task R1_an_old_failed_event_does_not_lock_a_parked_part_when_a_fresh_read_says_paid()
  {
    var (rig, p, leg, t) = await ParkedPaidAfterFailure();
    (await rig.Run(s => s.ObservePayout(p.Id, 1, 1, t, PayoutOutcome.Failed, "FAILED", "the first failure, redelivered"))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single().Payout!.GatewayStatus.Should().Be("FAILED", "the old FAILED was stored");
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Settled, t, "PAID");

    var ok = await AsRun(rig, "owner-1", s => s.ResolvePaidAfterFailure(p.Id, leg.Id, "owner-1", "Airwallex paid it, confirmed", true));

    ok.IsSuccess().Should().BeTrue(ok.FailureOrDefault()?.ToString());
    var after = await rig.Read(p.Id);
    (after.Status.Status, after.Legs.Single().Status, after.Legs.Single().Payout!.GatewayStatus).Should().Be((WithdrawStatus.Completed, WithdrawalLegStatus.Completed, "PAID"));
  }

  // R2: a parked part keeps its hold: Release is refused, so Resolve always has its exit
  [LocalPostgresFact]
  public async Task R2_releasing_a_parked_part_is_refused_and_resolve_still_works()
  {
    var (rig, p, leg, t) = await ParkedPaidAfterFailure();

    Code(await Release(rig, p.Id, leg.Id, "admin-1")).Should().Be("leg_not_payable");
    Code(await Release(rig, p.Id, leg.Id, "owner-1", owner: true)).Should().Be("leg_not_payable", "not even the owner: resolving is the way");
    (await rig.Read(p.Id)).Legs.Single().HandHeld.Should().BeTrue();

    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Settled, t, "PAID");
    (await AsRun(rig, "owner-1", s => s.ResolvePaidAfterFailure(p.Id, leg.Id, "owner-1", "Airwallex paid it, confirmed", true))).IsSuccess().Should().BeTrue();
  }

  // R5: a PAID event that cannot be checked is not consumed: it is retried
  [LocalPostgresFact]
  public async Task R5_a_paid_event_for_a_hand_paid_paynow_part_is_retried_when_airwallex_cannot_be_read()
  {
    var (rig, p, leg, t) = await HandCompletedPayNow(oldMarkPaid: false);
    rig.Gateway.PayoutStatusAnswer = (_, _) => Task.FromResult<Result<PayoutStatus>>(new TimeoutException("down"));

    var down = await rig.Run(s => s.ObservePayout(p.Id, 1, 1, t, PayoutOutcome.Settled, "PAID"));

    down.IsFailure().Should().BeTrue("the read failure is returned so the event comes again");
    (down.FailureOrDefault() is Domain.Exceptions.StalePayoutEventException).Should().BeFalse();
    (await rig.Read(p.Id)).Legs.Single().LateSettlementOpen.Should().BeFalse();

    rig.Gateway.PayoutStatusAnswer = null;
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Settled, t, "PAID");
    (await rig.Run(s => s.ObservePayout(p.Id, 1, 1, t, PayoutOutcome.Settled, "PAID"))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single().LateSettlementOpen.Should().BeTrue("the retried event raised it");
  }
  // ================================================================ small round (CodeRabbit 1-4)

  // (3) the LIVE new refund of a part flagged late is never dropped
  private async Task<(Rig Rig, WithdrawalPrincipal P, WithdrawalLeg Card, LegLiveKit.Fund Fund, string OldId, string LiveId)> ReclaimedWithLiveRefund()
  {
    var (rig, p, card, _, fund) = await Mixed();
    var oldId = "rfd_old_" + Guid.NewGuid().ToString("N")[..8]; var liveId = "rfd_live_" + Guid.NewGuid().ToString("N")[..8];
    await FailFirstHandRefund(rig, p, card, fund, oldId);
    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(s => s.SetProperty(l => l.Status, (byte)1).SetProperty(l => l.Attempt, 1));
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    var slice = leg.Slices.Single();
    var live = new WithdrawalRefundFragment
    {
      Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = slice.PaymentId!.Value, PaymentIntentId = slice.PaymentIntentId!, AirwallexRefundId = liveId,
      RequestId = leg.GetRequestId(), Amount = leg.Net, Status = RefundFragmentStatus.Created, CreatedAt = DateTime.UtcNow, SettledAt = null, GatewayStatus = "ACCEPTED",
    };
    await using (var db = pg.Context())
    {
      (await new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance).CreateMany([live])).IsSuccess().Should().BeTrue();
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(s => s.SetProperty(l => l.RefundFragmentId, live.Id));
    }
    // the OLD hand refund settles first: the incident is raised, the part counts as Failed
    rig.Gateway.RefundStatuses[oldId] = Refund(oldId, fund.Intent, card.Net);
    (await Webhook(rig, RefundEvent("refund.settled", oldId, fund.Intent!, "SETTLED", card.Net))).IsSuccess().Should().BeTrue();
    var flagged = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (flagged.LateSettlementOpen, flagged.Status, flagged.Refund!.Status).Should().Be((true, WithdrawalLegStatus.Failed, RefundFragmentStatus.Created));
    return (rig, p, card, fund, oldId, liveId);
  }

  [LocalPostgresFact]
  public async Task Live_refund_settling_after_the_late_flag_is_recorded_and_the_double_payment_is_audited_once()
  {
    var (rig, p, card, fund, _, live) = await ReclaimedWithLiveRefund();
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net);

    var seen = await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, 1, live, PayoutOutcome.Settled, "SETTLED"));

    seen.IsSuccess().Should().BeTrue(seen.FailureOrDefault()?.ToString());
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (leg.Refund!.Status, leg.LateSettlementOpen).Should().Be((RefundFragmentStatus.Settled, true));
    leg.Payout!.LastError.Should().Contain("DOUBLE PAYMENT");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().ContainSingle();
    ((await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, 1, live, PayoutOutcome.Settled, "SETTLED"))).FailureOrDefault() is Domain.Exceptions.StalePayoutEventException).Should().BeTrue("a replay is a stale event, ignored");
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().ContainSingle("raised once");
  }

  [LocalPostgresFact]
  public async Task Live_refund_failing_after_the_late_flag_is_recorded_and_no_double_payment_is_claimed()
  {
    var (rig, p, card, fund, _, live) = await ReclaimedWithLiveRefund();
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);

    (await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, 1, live, PayoutOutcome.Failed, "FAILED"))).IsSuccess().Should().BeTrue();

    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (leg.Refund!.Status, leg.LateSettlementOpen).Should().Be((RefundFragmentStatus.Failed, true));
    leg.Payout!.LastError.Should().Contain("FAILED").And.Contain("only the refund made by hand");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task Live_refund_settled_event_is_only_believed_after_a_fresh_read()
  {
    var (rig, p, card, fund, _, live) = await ReclaimedWithLiveRefund();
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);

    (await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, 1, live, PayoutOutcome.Settled, "SETTLED"))).IsFailure().Should().BeTrue("a stale event");

    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!.Status.Should().Be(RefundFragmentStatus.Created);
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().BeEmpty();
  }

  // (4) reconcile stores a FAILED on a parked held PayNow part: a resolve whose proof came before it is blocked
  [LocalPostgresFact]
  public async Task Reconcile_stores_a_failed_word_on_a_parked_part_so_the_locked_resolve_sees_it()
  {
    var (rig, p, leg, t) = await ParkedPaidAfterFailure();
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Settled, t, "PAID");
    rig.Gateway.AfterPayoutLookup = async () =>
    {
      // Airwallex reports FAILED in the gap; NO event reaches zinc, only a reconcile tick
      rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Failed, t, "FAILED");
      (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();
    };

    Code(await AsRun(rig, "owner-1", s => s.ResolvePaidAfterFailure(p.Id, leg.Id, "owner-1", "Airwallex paid it, confirmed", true))).Should().Be("transfer_failed_after_proof");

    (await rig.Read(p.Id)).Legs.Single().Payout!.GatewayStatus.Should().Be("FAILED");
    (await rig.Read(p.Id)).Status.Status.Should().NotBe(WithdrawStatus.Completed);
  }

  [LocalPostgresFact]
  public async Task The_watch_lists_a_parked_held_paynow_part_so_a_failed_after_paid_is_found()
  {
    var (rig, p, leg, t) = await ParkedPaidAfterFailure();
    (await WatchList()).Should().Contain(p.Id);
  }
  // CodeRabbit: a Failed card part with an open late settlement is never returned to the wallet by Sync / Reconcile
  [LocalPostgresFact]
  public async Task A_part_with_an_open_late_settlement_is_never_returned_to_the_wallet()
  {
    // a single-source card withdrawal: its only card part failed (refund on record FAILED, gateway agrees) and a hand refund settled late
    var rig = await NewRig(); var fund = await rig.Card(30);
    var p = await rig.CreateSource(Visa, 30); var card = p.Legs.Single();
    const string refundId = "rfd_ret_only";
    var failed = new WithdrawalRefundFragment
    {
      Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = card.Slices.Single().PaymentId!.Value, PaymentIntentId = card.Slices.Single().PaymentIntentId!,
      AirwallexRefundId = refundId, RequestId = WithdrawalLegRequestId.Format(p.Id, card.LegNo, 1), Amount = card.Net, Status = RefundFragmentStatus.Failed,
      CreatedAt = DateTime.UtcNow, SettledAt = null, GatewayStatus = "FAILED",
    };
    await using (var db = pg.Context())
    {
      (await new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance).CreateMany([failed])).IsSuccess().Should().BeTrue();
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.Status, (byte)3).SetProperty(l => l.Attempt, 1)
        .SetProperty(l => l.RefundFragmentId, failed.Id).SetProperty(l => l.LateSettledAt, DateTime.UtcNow));
    }
    rig.Gateway.RefundStatuses[refundId] = Refund(refundId, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    var before = (await rig.Read(p.Id)).Legs.Single();
    (before.LateSettlementOpen, before.Status, before.DefinitivelyFailed).Should().Be((true, WithdrawalLegStatus.Failed, true));

    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();
    (await rig.Run(s => s.Sync(p.Id))).IsSuccess().Should().BeTrue();

    var after = await rig.Read(p.Id);
    after.Legs.Single(l => l.Id == card.Id).Status.Should().NotBe(WithdrawalLegStatus.ReturnedToWallet, "the customer may already hold the card refund");
    after.Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeTrue();
  }

  // ================================================================ final review (romel): findings 1, 2, 3, 5, 6

  // 1 (romel's probe, verbatim): a live refund that settles WITHOUT its webhook is stored by the real reconcile
  [LocalPostgresFact]
  public async Task Review_live_refund_settlement_is_reconciled_without_event()
  {
    var (rig, p, card, fund, _, live) = await ReclaimedWithLiveRefund();
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net);
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!.Status.Should().Be(RefundFragmentStatus.Settled);
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task F1_reconcile_keeps_both_refund_ids_and_audits_both_settled_once()
  {
    var (rig, p, card, fund, old, live) = await ReclaimedWithLiveRefund();
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net);

    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();

    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    leg.Payout!.ConfirmationNumber.Should().Be(old, "the refund made by hand keeps its id");
    leg.Refund!.AirwallexRefundId.Should().Be(live, "the live refund keeps its own");
    leg.Payout.LastError.Should().Contain(old).And.Contain(live);
    var audit = await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled);
    audit.Should().ContainSingle();
    var d = Details(audit.Single());
    (d["handRefundId"], d["liveRefundId"], d["handRefundOutcome"], d["liveRefundOutcome"]).Should().Be((old, live, "settled", "settled"));
  }

  [LocalPostgresFact]
  public async Task F1_reconcile_records_a_live_refund_that_failed_without_a_webhook()
  {
    var (rig, p, card, fund, _, live) = await ReclaimedWithLiveRefund();
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);

    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();

    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!.Status.Should().Be(RefundFragmentStatus.Failed);
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().BeEmpty();
  }

  // 2: the owner's resolve waits until every refund tied to the part is final
  [LocalPostgresFact]
  public async Task F2_resolve_is_refused_while_the_live_refund_is_in_flight_then_goes_ahead_with_both_outcomes_in_the_audit()
  {
    var (rig, p, card, fund, old, live) = await ReclaimedWithLiveRefund();
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);

    Code(await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance recovered it"))).Should().Be("refund_outcome_pending");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeTrue("the incident stays open");

    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net);
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance recovered it"))).IsSuccess().Should().BeTrue();

    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    leg.LateSettlementOpen.Should().BeFalse();
    leg.Refund!.Status.Should().Be(RefundFragmentStatus.Settled, "the fresh read at resolve time was recorded");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().ContainSingle();
    var resolved = Details((await Audit(p.Id, AdminAuditTypes.WithdrawalLegResolveLateSettlement)).Single());
    (resolved["lateRefundId"], resolved["liveRefundId"]).Should().Be((old, live));
    resolved["liveRefundOutcome"].Should().Be("Settled");
  }

  [LocalPostgresFact]
  public async Task F2_a_later_authoritative_settlement_after_a_recorded_live_failure_is_both_settled_once()
  {
    var (rig, p, card, fund, _, live) = await ReclaimedWithLiveRefund();
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, 1, live, PayoutOutcome.Failed, "FAILED"))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!.Status.Should().Be(RefundFragmentStatus.Failed);

    // Airwallex now says SETTLED after all: a fresh read is believed, the part is both-settled, audited once
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net);
    (await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, 1, live, PayoutOutcome.Settled, "SETTLED"))).IsSuccess().Should().BeTrue();
    (await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, 1, live, PayoutOutcome.Settled, "SETTLED"))).FailureOrDefault().Should().BeOfType<StalePayoutEventException>("a replay is stale");

    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!.Status.Should().Be(RefundFragmentStatus.Settled);
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().ContainSingle();
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance recovered it"))).IsSuccess().Should().BeTrue();
  }

  // 3: legacy Mark paid and manual Claim refuse an open late settlement (pre-check and locked decision)
  private async Task<(Rig Rig, WithdrawalPrincipal P, WithdrawalLeg Card)> FlaggedFailedCardOnly()
  {
    var rig = await NewRig(); var fund = await rig.Card(30);
    var p = await rig.CreateSource(Visa, 30); var card = p.Legs.Single();
    const string refundId = "rfd_flagged_only";
    var failed = new WithdrawalRefundFragment
    {
      Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = card.Slices.Single().PaymentId!.Value, PaymentIntentId = card.Slices.Single().PaymentIntentId!,
      AirwallexRefundId = refundId, RequestId = WithdrawalLegRequestId.Format(p.Id, card.LegNo, 1), Amount = card.Net, Status = RefundFragmentStatus.Failed,
      CreatedAt = DateTime.UtcNow, SettledAt = null, GatewayStatus = "FAILED",
    };
    await using (var db = pg.Context())
    {
      (await new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance).CreateMany([failed])).IsSuccess().Should().BeTrue();
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.Status, (byte)3).SetProperty(l => l.Attempt, 1)
        .SetProperty(l => l.RefundFragmentId, failed.Id).SetProperty(l => l.LateSettledAt, DateTime.UtcNow));
    }
    rig.Gateway.RefundStatuses[refundId] = Refund(refundId, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    var before = (await rig.Read(p.Id)).Legs.Single();
    (before.LateSettlementOpen, before.DefinitivelyFailed).Should().Be((true, true));
    return (rig, p, card);
  }

  [LocalPostgresFact]
  public async Task F3_claim_is_refused_while_a_late_settlement_is_open()
  {
    var (rig, p, card) = await FlaggedFailedCardOnly();
    Code(await rig.Run(s => s.ClaimManualResolution(p.Id, card.Id, "owner-1", "paying it by hand", true))).Should().Be("late_settlement_open");
    (await rig.Read(p.Id)).Legs.Single().ManualClaimed.Should().BeFalse();
  }

  [LocalPostgresFact]
  public async Task F3_mark_paid_is_refused_while_a_late_settlement_is_open()
  {
    var (rig, p, card) = await FlaggedFailedCardOnly();
    Code(await rig.Run(s => s.MarkPaid(p.Id, card.Id, "owner-1", new MemoryStream([1, 2, 3]), null))).Should().Be("late_settlement_open");
    (await rig.Read(p.Id)).Legs.Single().Receipt.Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task F3_the_locked_decision_also_refuses_a_part_flagged_after_the_pre_check()
  {
    // the pre-check sees an unflagged definitively failed part; the incident is raised between the pre-check and the lock
    var (rig, p, card) = await FlaggedFailedCardOnly();
    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.LateSettledAt, (DateTime?)null));
    rig.Gateway.AfterRefundLookup = async _ =>
    {
      await using var db = pg.Context();
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.LateSettledAt, DateTime.UtcNow));
    };

    Code(await rig.Run(s => s.ClaimManualResolution(p.Id, card.Id, "owner-1", "paying it by hand", true))).Should().Be("late_settlement_open");
    (await rig.Read(p.Id)).Legs.Single().ManualClaimed.Should().BeFalse();
  }

  [LocalPostgresFact]
  public async Task F3_mark_paid_locked_decision_also_refuses_a_part_flagged_after_the_pre_check()
  {
    var (rig, p, card) = await FlaggedFailedCardOnly();
    // the owner already claimed the part (Mark paid needs that), and the incident is not raised yet when the pre-check runs
    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.LateSettledAt, (DateTime?)null)
        .SetProperty(l => l.ManualClaimedBy, "owner-1").SetProperty(l => l.ManualClaimedAt, DateTime.UtcNow).SetProperty(l => l.ManualClaimNote, "paying it by hand"));
    rig.Gateway.AfterRefundLookup = async _ =>
    {
      await using var db = pg.Context();
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.LateSettledAt, DateTime.UtcNow));
    };

    Code(await rig.Run(s => s.MarkPaid(p.Id, card.Id, "owner-1", new MemoryStream([1, 2, 3]), new HandPayment { PaidVia = "paynow", Note = "customer card is closed", AcknowledgeCardCashOut = true, IsOwner = true }))).Should().Be("late_settlement_open");
    (await rig.Read(p.Id)).Legs.Single().Receipt.Should().BeNull();
  }

  // 5: the locked live-refund SETTLED branch needs the verification fence too
  [LocalPostgresFact]
  public async Task F5_a_settled_live_refund_event_that_slipped_past_the_pre_check_is_not_recorded_unverified()
  {
    var (rig, p, card, _, _, live) = await ReclaimedWithLiveRefund();
    // the unlocked pre-check was skipped (verified = false): the locked branch must still refuse
    var result = await rig.Run(svc =>
    {
      var plain = svc.GetType().GetMethod("ObserveRefundPlain", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
      return (Task<Result<WithdrawalPrincipal>>)plain.Invoke(svc, [p.Id, card.LegNo, 1, live, PayoutOutcome.Settled, "SETTLED", null, false])!;
    });

    Code(result).Should().Be("late_unverified");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!.Status.Should().Be(RefundFragmentStatus.Created);
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task F6_a_failed_hand_refund_that_raised_the_flag_is_not_watched_but_a_different_one_is()
  {
    var (rig, p, card, _, fund) = await Mixed();
    await FailFirstHandRefund(rig, p, card, fund, "rfd_f6");
    (await WatchList()).Should().Contain(p.Id, "a failed hand refund of an unflagged part is watched");

    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.Status, (byte)2).SetProperty(l => l.LateSettledAt, DateTime.UtcNow).SetProperty(l => l.ConfirmationNumber, "rfd_f6"));

    // round 7 (B2'): by refund identity: this IS the refund that raised the flag (the leg's payout keeps its id): nothing left to find
    (await WatchList()).Should().NotContain(p.Id, "the incident is already raised by this very refund: nothing left to find");
    // a flag raised by ANOTHER refund does not make this one final: it may still settle
    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.ConfirmationNumber, "rfd_other"));
    (await WatchList()).Should().Contain(p.Id, "a different hand refund of a flagged part is still watched");
  }

  // ================================================================ round 2 on #156 (jeannette's re-review + CodeRabbit 2, 3, 4)

  // romel's / jeannette's proof, verbatim
  [LocalPostgresFact]
  public async Task Rr156_resolve_refreshes_the_retained_refund_with_a_recorded_final_failure()
  {
    var (rig, p, card, fund, _, live) = await ReclaimedWithLiveRefund();
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, 1, live, PayoutOutcome.Failed, "FAILED"))).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundLookups.Clear();
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance confirmed both outcomes"))).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundLookups.Count(x => x == live).Should().Be(1, "resolve must refresh the retained refund before recording the outcome");
  }

  [LocalPostgresFact]
  public async Task R2_resolve_audit_row_lists_every_refund_read_with_its_fresh_outcome()
  {
    var (rig, p, card, fund, old, live) = await ReclaimedWithLiveRefund();
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, 1, live, PayoutOutcome.Failed, "FAILED"))).IsSuccess().Should().BeTrue();

    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance confirmed both outcomes"))).IsSuccess().Should().BeTrue();

    var d = Details((await Audit(p.Id, AdminAuditTypes.WithdrawalLegResolveLateSettlement)).Single());
    d["lateRefundId"].Should().Be(old);
    d["refundReads"].Should().Contain($"live:{live}:failed");
  }

  // CodeRabbit 2: a locally FAILED live refund that Airwallex now says SETTLED is both-settled: recorded + audited ONCE, the incident
  // STAYS OPEN, no money moves, the resolve is refused with a clear code
  [LocalPostgresFact]
  public async Task R2_a_failed_live_refund_that_airwallex_now_settled_is_audited_once_and_keeps_the_incident_open()
  {
    var (rig, p, card, fund, _, live) = await ReclaimedWithLiveRefund();
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, 1, live, PayoutOutcome.Failed, "FAILED"))).IsSuccess().Should().BeTrue();
    var before = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);

    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net);
    Code(await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance confirmed both outcomes"))).Should().Be("refund_outcome_changed");

    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (leg.Refund!.Status, leg.LateSettlementOpen, leg.Status).Should().Be((RefundFragmentStatus.Settled, true, before.Status), "recorded, incident open, nothing moved");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().ContainSingle();
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegResolveLateSettlement)).Should().BeEmpty();
    // asking again does not audit it twice; the owner can now resolve with the audit in front of them
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance confirmed both outcomes"))).IsSuccess().Should().BeTrue();
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().ContainSingle();
  }

  // CodeRabbit 2/3 + jeannette: a retained refund with NO gateway id
  private async Task ForgetLiveRefundId(Guid withdrawalId, Guid legId, bool old)
  {
    await using var db = pg.Context();
    var leg = (await db.WithdrawalLegs.AsNoTracking().SingleAsync(l => l.Id == legId));
    await db.WithdrawalRefunds.Where(r => r.Id == leg.RefundFragmentId)
      .ExecuteUpdateAsync(x => x.SetProperty(r => r.AirwallexRefundId, (string?)null).SetProperty(r => r.CreatedAt, old ? DateTime.UtcNow.AddHours(-3) : DateTime.UtcNow));
  }

  private static void ListsAtAirwallex(Rig rig, WithdrawalRefundFragment fragment, string id, PayoutOutcome outcome)
  {
    rig.Gateway.ListRefundsAnswer = _ => Task.FromResult<Result<List<GatewayRefund>>>(new List<GatewayRefund> { new GatewayRefund
    {
      Id = id, PaymentIntentId = fragment.PaymentIntentId, Amount = fragment.Amount, Outcome = outcome, AcquirerReferenceNumber = null,
      CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, RequestId = fragment.RequestId,
    } });
  }

  [LocalPostgresFact]
  public async Task R2_missing_id_the_refund_exists_at_airwallex_resolve_binds_it_and_records_its_outcome()
  {
    var (rig, p, card, fund, _, live) = await ReclaimedWithLiveRefund();
    await ForgetLiveRefundId(p.Id, card.Id, old: true);
    var fragment = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!;
    ListsAtAirwallex(rig, fragment, live, PayoutOutcome.Settled);

    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance confirmed both outcomes"))).IsSuccess().Should().BeTrue();

    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (leg.Refund!.AirwallexRefundId, leg.Refund.Status).Should().Be((live, RefundFragmentStatus.Settled));
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().ContainSingle();
    rig.Gateway.RefundCalls.Where(c => c.RequestId == fragment.RequestId).Should().BeEmpty("a refund is never created here");
  }

  // ================================================================ round 3 on #156 (lead decisions A-D)

  // A: ABSENCE IS NEVER A RESULT: nothing listed stays UNKNOWN (never Failed) however old, however often it is looked at
  [LocalPostgresFact]
  public async Task Rr3_A_nothing_listed_stays_unknown_never_failed_however_old_and_however_often_it_is_looked_at()
  {
    var (rig, p, card, _, _, _) = await ReclaimedWithLiveRefund();
    await ForgetLiveRefundId(p.Id, card.Id, old: true);
    rig.Gateway.ListRefundsAnswer = _ => Task.FromResult<Result<List<GatewayRefund>>>(new List<GatewayRefund>());
    var calls = rig.Gateway.RefundCalls.Count;

    Code(await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance confirmed both outcomes", true))).Should().Be("refund_outcome_unknown");
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();

    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (leg.Refund!.Status, leg.LateSettlementOpen).Should().Be((RefundFragmentStatus.Created, true), "unknown stays unknown, the incident stays open");
    rig.Gateway.RefundCalls.Count.Should().Be(calls, "a refund is never created here");
  }

  [LocalPostgresFact]
  public async Task Rr3_A_an_unreadable_list_stays_pending_not_unknown()
  {
    var (rig, p, card, _, _, _) = await ReclaimedWithLiveRefund();
    await ForgetLiveRefundId(p.Id, card.Id, old: true);
    rig.Gateway.ListRefundsAnswer = _ => Task.FromResult<Result<List<GatewayRefund>>>(new HttpRequestException("gateway timeout"));
    Code(await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance confirmed both outcomes", true, "anything"))).Should().Be("refund_outcome_pending", "an override needs a COMPLETE list that holds no such refund");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!.Status.Should().Be(RefundFragmentStatus.Created);
  }

  [LocalPostgresFact]
  public async Task Rr3_A_a_refund_found_later_is_bound_recorded_and_audited_once()
  {
    var (rig, p, card, _, _, live) = await ReclaimedWithLiveRefund();
    await ForgetLiveRefundId(p.Id, card.Id, old: true);
    var fragment = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!;
    rig.Gateway.ListRefundsAnswer = _ => Task.FromResult<Result<List<GatewayRefund>>>(new List<GatewayRefund>());
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!.Status.Should().Be(RefundFragmentStatus.Created);

    ListsAtAirwallex(rig, fragment, live, PayoutOutcome.Settled);
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();

    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (leg.Refund!.AirwallexRefundId, leg.Refund.Status).Should().Be((live, RefundFragmentStatus.Settled));
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().ContainSingle("audited once");
  }

  private async Task<(Rig Rig, WithdrawalPrincipal P, WithdrawalLeg Card, WithdrawalRefundFragment Fragment, string LiveId)> UnknownLiveRefund()
  {
    var (rig, p, card, _, _, live) = await ReclaimedWithLiveRefund();
    await ForgetLiveRefundId(p.Id, card.Id, old: true);
    rig.Gateway.ListRefundsAnswer = _ => Task.FromResult<Result<List<GatewayRefund>>>(new List<GatewayRefund>());
    return (rig, p, card, (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!, live);
  }

  private const string Checked = "checked the Airwallex dashboard: no refund for this key";

  // B: only the OWNER, with the exact request key and a typed reason, resolves past an unknown refund; the audit says everything
  [LocalPostgresFact]
  public async Task Rr3_B_only_the_owner_with_the_exact_key_and_a_reason_resolves_past_an_unknown_refund()
  {
    var (rig, p, card, fragment, _) = await UnknownLiveRefund();
    var key = fragment.RequestId;
    Code(await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "admin-1", Checked, false, key))).Should().Be("owner_only");
    Code(await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", Checked, true, key + "x"))).Should().Be("override_key_mismatch");
    Code(await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "short", true, key))).Should().Be("override_reason_required");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegResolveLateSettlement)).Should().BeEmpty();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeTrue();

    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", Checked, true, key))).IsSuccess().Should().BeTrue();

    var d = Details((await Audit(p.Id, AdminAuditTypes.WithdrawalLegResolveLateSettlement)).Single());
    d["ownerOverride"].Should().Be("no_refund_for_request_key");
    d["overrideRequestKey"].Should().Be(key);
    d["overrideBy"].Should().Be("owner-1");
    d["overridePartId"].Should().Be(card.Id.ToString());
    d["overrideReason"].Should().Be(Checked);
    d["overrideLookup"].Should().Contain("complete refund list");
    d["refundReads"].Should().Contain("owner-override");
    d["refundEvidence"].Should().Contain(key).And.Contain(fragment.Id.ToString());
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (leg.LateSettlementOpen, leg.Refund!.Status).Should().Be((false, RefundFragmentStatus.Created), "no money moved, the refund is still unknown");
  }

  [LocalPostgresFact]
  public async Task Rr3_B_an_override_for_a_refund_that_is_no_longer_unknown_is_refused()
  {
    var (rig, p, card, fragment, live) = await UnknownLiveRefund();
    ListsAtAirwallex(rig, fragment, live, PayoutOutcome.InFlight);
    Code(await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", Checked, true, fragment.RequestId))).Should().BeOneOf("refund_outcome_pending", "refund_outcome_changed");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegResolveLateSettlement)).Should().BeEmpty();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task Rr3_B_a_refund_that_turns_up_after_the_override_is_found_and_audited()
  {
    var (rig, p, card, fragment, live) = await UnknownLiveRefund();
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", Checked, true, fragment.RequestId))).IsSuccess().Should().BeTrue();
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!.Status.Should().Be(RefundFragmentStatus.Created, "still looked for, still unknown");

    ListsAtAirwallex(rig, fragment, live, PayoutOutcome.Settled);
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();

    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (leg.Refund!.AirwallexRefundId, leg.Refund.Status).Should().Be((live, RefundFragmentStatus.Settled));
    var audit = Details((await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Single());
    audit["afterOwnerOverride"].Should().Be("true");
    audit["requestKey"].Should().Be(fragment.RequestId);
    // lead decision: the customer was paid twice, so the incident is RE-OPENED (the wallet's withdrawals freeze), audited once, no money moves
    audit["incidentReopened"].Should().Be("true");
    leg.LateSettlementOpen.Should().BeTrue("a refund that settled after the override re-opens the incident");
    leg.LateResolvedAt.Should().BeNull();
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().HaveCount(1, "audited once");
  }

  [LocalPostgresFact]
  public async Task Rr3_B_a_refund_that_turns_up_FAILED_after_the_override_is_recorded_and_audited_only()
  {
    var (rig, p, card, fragment, live) = await UnknownLiveRefund();
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", Checked, true, fragment.RequestId))).IsSuccess().Should().BeTrue();

    ListsAtAirwallex(rig, fragment, live, PayoutOutcome.Failed);
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();

    var after = await rig.Read(p.Id); var leg = after.Legs.Single(l => l.Id == card.Id);
    (leg.Refund!.AirwallexRefundId, leg.Refund.Status).Should().Be((live, RefundFragmentStatus.Failed), "recorded");
    leg.LateSettlementOpen.Should().BeFalse("a refund that failed leaves the resolved incident resolved");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().BeEmpty("only a settled refund is a double payment");
    // round 4 (1): the saved fragment is not an audit record: ONE row of its own, written with the update, nothing more on later ticks
    var rows = await Audit(p.Id, AdminAuditTypes.WithdrawalLegRefundFoundAfterOverride);
    rows.Should().HaveCount(1, "exactly one row, however many ticks look again");
    var d = Details(rows.Single());
    (d["liveRefundId"], d["liveRefundOutcome"], d["requestKey"], d["afterOwnerOverride"], d["partId"]).Should().Be((live, "failed", fragment.RequestId, "true", card.Id.ToString()));
  }

  // ---------------------------------------------------------------- round 4 (6)-(9): Start decides, from fresh facts, BEFORE the hold

  private static readonly WithdrawalSettingsRecord CardRefundsOff = new() { CardRefundEnabled = false, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };
  private const string Reason = "customer's card is closed; paying by PayNow";

  // (6) like Approve: the wallet's recently returned card refunds are read before the hold; one that SETTLED freezes the wallet and refuses this Start
  [LocalPostgresFact]
  public async Task Rr4_6_start_reads_the_wallets_returned_refunds_and_a_settled_one_freezes_the_wallet_and_refuses_the_start()
  {
    var rig = await NewRig();
    var payNowFund = await rig.PayNow(20);
    await rig.Card(30);
    var first = await rig.CreateSource(Visa, 30m);
    await rig.ApproveOk(first.Id);
    await rig.FailCard(first.Id, 1);
    var returned = (await rig.Read(first.Id)).Legs.Single();
    returned.Status.Should().Be(WithdrawalLegStatus.ReturnedToWallet);
    var second = await rig.Create((payNowFund, 20));
    var part = second.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow);
    var refundId = LegGateway.RefundId(returned.GetRequestId());
    rig.Gateway.RefundStatuses[refundId] = new RefundStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = refundId, AcquirerReferenceNumber = "ARN-LATE", GatewayStatus = "SETTLED" };

    Code(await Start(rig, second.Id, part.Id)).Should().Be("withdrawals_frozen");

    (await rig.Read(first.Id)).Legs.Single().LateSettlementOpen.Should().BeTrue("the probe found the late settlement and flagged it");
    (await rig.Read(second.Id)).Legs.Single(l => l.Id == part.Id).HandHeld.Should().BeFalse("no hold was taken");
  }

  // (7) a cash-out of card money needs FRESH backing from Airwallex, at Start and again at the submit
  [LocalPostgresFact]
  public async Task Rr4_7_a_card_cash_out_needs_fresh_funding_backing_at_start_and_at_the_submit()
  {
    var (rig, p, card, _, fund) = await Mixed();
    rig.External[fund.Intent!] = 30m;   // support refunded the whole deposit on the dashboard
    Code(await StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: Reason)).Should().Be("card_funding_not_backed");
    rig.External.Clear();
    rig.Unread.Add(fund.Intent!);
    Code(await StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: Reason)).Should().Be("card_funding_unverified", "an unreadable Airwallex fails closed");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandHeld.Should().BeFalse();
    rig.Unread.Clear();

    (await StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: Reason)).IsSuccess().Should().BeTrue("backed = ok");
    rig.External[fund.Intent!] = 30m;
    Code(await Submit(rig, p.Id, card.Id, Pay("paynow", Reason, true, owner: true))).Should().Be("card_funding_not_backed", "the submit reads again before the receipt is accepted");
    rig.External.Clear();
    rig.Unread.Add(fund.Intent!);
    Code(await Submit(rig, p.Id, card.Id, Pay("paynow", Reason, true, owner: true))).Should().Be("card_funding_unverified");
    rig.Unread.Clear();
    (await Submit(rig, p.Id, card.Id, Pay("paynow", Reason, true, owner: true))).IsSuccess().Should().BeTrue();
    await kit.AssertInvariant(rig.Wallet);
  }

  // (7) a PayNow part funded by card money is a cash-out too; the card rail being open again is NOT a refusal for the owner
  [LocalPostgresFact]
  public async Task Rr4_7_a_card_funded_paynow_part_is_checked_the_same_way_and_an_open_card_rail_does_not_refuse_the_owner()
  {
    var rig = await NewRig();
    rig.Settings = CardRefundsOff;
    var card = await rig.Card(50m);
    var p = await rig.Create((card, 50m));
    var part = p.Legs.Single();
    part.Rail.Should().Be(WithdrawalLegRail.PayNow);

    rig.External[card.Intent!] = 50m;
    Code(await StartVia(rig, p.Id, part.Id, "paynow", owner: true, ack: true, note: Reason)).Should().Be("card_funding_not_backed");
    rig.External.Clear();
    rig.Settings = new() { CardRefundEnabled = true, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };   // the card rail is open again
    (await StartVia(rig, p.Id, part.Id, "paynow", owner: true, ack: true, note: Reason)).IsSuccess().Should().BeTrue("an open card rail is the owner's call");
    (await Submit(rig, p.Id, part.Id, Pay("paynow", Reason, true, owner: true))).IsSuccess().Should().BeTrue();
  }

  // (8) the method is explicit and its gate is decided at Start, before anything is paid
  [LocalPostgresFact]
  public async Task Rr4_8_start_needs_an_explicit_method_and_decides_the_owner_gate_before_anything_is_paid()
  {
    var (rig, p, card, paynow, _) = await Mixed();
    Code(await StartVia(rig, p.Id, card.Id, null)).Should().Be("paid_via_required");
    Code(await StartVia(rig, p.Id, card.Id, "  ")).Should().Be("paid_via_required");
    Code(await StartVia(rig, p.Id, card.Id, "cash")).Should().Be("paid_via_invalid");
    Code(await StartVia(rig, p.Id, paynow.Id, "card_manual_refund")).Should().Be("paid_via_invalid", "a PayNow part is not a card refund");

    Code(await StartVia(rig, p.Id, card.Id, "paynow", owner: false, ack: true, note: Reason)).Should().Be("card_cash_out_owner_only");
    Code(await StartVia(rig, p.Id, card.Id, "bank", owner: true, ack: false, note: Reason)).Should().Be("card_cash_out_ack_required");
    Code(await StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: "too short")).Should().Be("card_cash_out_note_required");
    Code(await StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: "   ten  chr   ")).Should().Be("card_cash_out_note_required", "trimmed first");
    Code(await StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: new string('x', 501))).Should().Be("hand_pay_note_too_long");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandHeld.Should().BeFalse("every refusal came before any hold");

    (await StartVia(rig, p.Id, card.Id, "card_manual_refund")).IsSuccess().Should().BeTrue("a refund of the same card by hand needs no owner");
    var held = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (held.HandHoldPaidVia, held.HandHoldBy).Should().Be(("card_manual_refund", "admin-1"));
    Code(await StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: Reason)).Should().Be("hand_hold_paid_via_differs", "the method of a hold cannot change by asking again");
    var started = Details((await Audit(p.Id, AdminAuditTypes.WithdrawalLegHandPayStarted)).Single());
    (started["paidVia"], started["cardCashOut"]).Should().Be(("card_manual_refund", "false"));
  }

  [LocalPostgresFact]
  public async Task Rr4_8_the_owner_cash_out_is_audited_at_start_and_the_submit_must_use_the_method_it_started_with()
  {
    var (rig, p, card, _, _) = await Mixed();
    (await StartVia(rig, p.Id, card.Id, "paynow", admin: "owner-1", owner: true, ack: true, note: "  " + Reason + "  ")).IsSuccess().Should().BeTrue();
    var started = Details((await Audit(p.Id, AdminAuditTypes.WithdrawalLegHandPayStarted)).Single());
    (started["paidVia"], started["cardCashOut"], started["cardCashOutAcknowledged"], started["cardCashOutNote"]).Should().Be(("paynow", "true", "true", Reason));
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandHoldPaidVia.Should().Be("paynow");

    Code(await Submit(rig, p.Id, card.Id, Pay("card_manual_refund", null, false, "rfd_x", owner: true), admin: "owner-1")).Should().Be("hand_hold_paid_via_differs", "cash was declared, a card refund is another class");
    (await Submit(rig, p.Id, card.Id, Pay("bank", Reason, true, owner: true), admin: "owner-1")).IsSuccess().Should().BeTrue("PayNow and bank are the same class: same gates");
  }

  // (8) no path skips the gate: a hold taken before this round (no recorded method) asked for again by a plain admin on a cash-out is refused
  [LocalPostgresFact]
  public async Task Rr4_8_asking_again_for_a_part_you_already_hold_does_not_skip_the_owner_gate()
  {
    var (rig, p, card, _, _) = await Mixed();
    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.HandHoldBy, "admin-2").SetProperty(l => l.HandHoldAt, DateTime.UtcNow));

    Code(await StartVia(rig, p.Id, card.Id, "paynow", admin: "admin-2", owner: false, ack: true, note: Reason)).Should().Be("card_cash_out_owner_only");
    Code(await StartVia(rig, p.Id, card.Id, "paynow", admin: "admin-2", owner: true, ack: false, note: Reason)).Should().Be("card_cash_out_ack_required");
    (await StartVia(rig, p.Id, card.Id, "card_manual_refund", admin: "admin-2")).IsSuccess().Should().BeTrue("a card refund needs no owner, so asking again answers the same");
  }

  // (9) Approve sends the OTHER part during a hold, and it FAILS at Airwallex: the held part is still submitted, the failed one follows its normal path
  [LocalPostgresFact]
  public async Task Rr4_9_a_part_that_fails_while_the_other_is_held_does_not_stop_the_holder_and_the_books_stay_exact()
  {
    var (rig, p, card, paynow, _) = await Mixed();
    var started = await Start(rig, p.Id, paynow.Id);
    started.IsSuccess().Should().BeTrue(started.FailureOrDefault()?.ToString());
    await rig.ApproveOk(p.Id);
    rig.Gateway.PayoutCalls.Should().BeEmpty("the held part is never sent");
    rig.Gateway.RefundCalls.Should().ContainSingle();
    await rig.FailCard(p.Id, card.LegNo);
    var mid = await rig.Read(p.Id);
    mid.Legs.Single(l => l.Id == card.Id).Status.Should().BeOneOf(WithdrawalLegStatus.ReturnedToWallet, WithdrawalLegStatus.Failed);
    mid.Legs.Single(l => l.Id == paynow.Id).HandHoldBy.Should().Be("admin-1", "the hold survives the sibling's failure");

    var done = await Submit(rig, p.Id, paynow.Id, Pay("bank"));

    done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
    var end = await rig.Read(p.Id);
    var paid = end.Legs.Single(l => l.Id == paynow.Id);
    (paid.Status, paid.HandPaidVia, paid.Receipt != null).Should().Be((WithdrawalLegStatus.Completed, "bank", true));
    rig.Gateway.PayoutCalls.Should().BeEmpty();
    end.Legs.Single(l => l.Id == card.Id).Status.Should().Be(mid.Legs.Single(l => l.Id == card.Id).Status, "the failed part keeps its own normal path: the hand payment did not touch it");
    var (net, fee, completes, feeRows) = await Ledger(rig.Wallet);
    (net, fee, completes, feeRows).Should().Be((0m, 0m, 0, 0), "the withdrawal has not ended (the failed card part still waits for finance), so nothing is booked yet");
    end.Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    await kit.AssertInvariant(rig.Wallet);
  }

  // round 4 (2): the reopened-incident follow-up, permanent: settled after the override -> re-opened + wallet FROZEN -> a normal finance
  // resolution -> wallet UNFROZEN -> it stays closed over more reconciles and a watch tick, and nothing is audited twice
  [LocalPostgresFact]
  public async Task Rr4_2_a_reopened_incident_freezes_the_wallet_a_finance_resolution_unfreezes_it_and_it_stays_closed()
  {
    var (rig, p, card, fragment, live) = await UnknownLiveRefund();
    var paynow = p.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow);
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", Checked, true, fragment.RequestId))).IsSuccess().Should().BeTrue();
    ListsAtAirwallex(rig, fragment, live, PayoutOutcome.Settled);
    (await rig.WatchTick()).Should().BeTrue("a tick of the real watch worker ran");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeTrue("re-opened");
    (await WalletFrozen(rig)).Should().BeTrue("the wallet freeze predicate itself: frozen while the re-opened incident is open");
    Code(await Start(rig, p.Id, paynow.Id)).Should().Be("withdrawals_frozen", "the wallet's withdrawals are frozen while the incident is open");

    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance reconciled the double payment"))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeFalse();
    (await WalletFrozen(rig)).Should().BeFalse("the wallet freeze predicate itself: unfrozen once finance resolved it");
    var again = await Start(rig, p.Id, paynow.Id);
    (again.IsSuccess() || Code(again) != "withdrawals_frozen").Should().BeTrue("the wallet is unfrozen once finance resolved it");

    for (var i = 0; i < 2; i++) (await rig.WatchTick()).Should().BeTrue("a tick of the real watch worker ran");
    (await WalletFrozen(rig)).Should().BeFalse("still unfrozen");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeFalse("still closed");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().HaveCount(1, "the double payment is audited once");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegResolveLateSettlement)).Should().HaveCount(2, "the override and the finance resolution");
  }

  // round 4 (3): a refund FOUND by its request key and BOUND, but still in flight, on a part an owner already resolved: the watch keeps it listed

  // round 6 (B1) twin: a CARD attempt. The original refund was proven failed at Start; at the submit Airwallex says it is moving again (or paid): nothing is recorded, the hold stays
  [LocalPostgresFact]
  public async Task Rr6_B1_a_card_attempt_whose_original_refund_is_no_longer_proven_failed_keeps_the_hold_at_the_submit()
  {
    var (rig, p, card, _, fund) = await Mixed();
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, card.LegNo);
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id); var original = LegGateway.RefundId(leg.GetRequestId());
    rig.Gateway.RefundStatuses[original] = Refund(original, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    var books = await Ledger(rig.Wallet);
    rig.Gateway.RefundStatuses["rfd_hand_b1"] = Refund("rfd_hand_b1", fund.Intent, card.Net);

    rig.Gateway.RefundStatuses[original] = Refund(original, fund.Intent, card.Net, PayoutOutcome.InFlight, "ACCEPTED", null);
    var inFlight = await Submit(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_hand_b1"));
    Code(inFlight).Should().Be("airwallex_in_flight");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandHeld.Should().BeTrue();
    (await Ledger(rig.Wallet)).Should().Be(books);

    rig.Gateway.RefundStatuses[original] = Refund(original, fund.Intent, card.Net);
    var paid = await Submit(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_hand_b1"));
    Code(paid).Should().Be("airwallex_already_paid");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandHeld.Should().BeTrue("the hold stays while finance looks");
    (await Ledger(rig.Wallet)).Should().Be(books);
  }

  // round 6 (B2) twin: an incident flagged by hand refund A and RESOLVED stays reopenable: a DIFFERENT hand refund B of the same part that settles later is a second
  // payment (older flag is not "final" for another refund id): stored by identity, audited once, incident re-opened, wallet frozen
  [LocalPostgresFact]
  public async Task Rr6_B2_a_different_hand_refund_settling_after_the_incident_was_resolved_reopens_it_once()
  {
    var (rig, p, card, _, fund) = await Mixed();
    var a = "rfd_a_" + Guid.NewGuid().ToString("N")[..8]; var b = "rfd_b_" + Guid.NewGuid().ToString("N")[..8];
    await FailFirstHandRefund(rig, p, card, fund, a);
    rig.Gateway.RefundStatuses[a] = Refund(a, fund.Intent, card.Net);
    (await Webhook(rig, RefundEvent("refund.settled", a, fund.Intent!, "SETTLED", card.Net))).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeTrue();
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance confirmed the first hand refund"))).IsSuccess().Should().BeTrue();
    (await WalletFrozen(rig)).Should().BeFalse();

    // a second hand refund of the same part, recorded failed before: it settles after all
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id); var slice = leg.Slices.Single();
    var second = new WithdrawalRefundFragment
    {
      Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = slice.PaymentId!.Value, PaymentIntentId = slice.PaymentIntentId!, AirwallexRefundId = b,
      RequestId = WithdrawalLegService.HandFragmentPrefix + card.Id.ToString("N") + "-1", Amount = card.Net, Status = RefundFragmentStatus.Failed, CreatedAt = DateTime.UtcNow, SettledAt = null, GatewayStatus = "FAILED",
    };
    await using (var db = pg.Context())
      (await new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance).CreateMany([second])).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundStatuses[b] = Refund(b, fund.Intent, card.Net);
    (await Webhook(rig, RefundEvent("refund.settled", b, fund.Intent!, "SETTLED", card.Net))).IsSuccess().Should().BeTrue();
    (await Webhook(rig, RefundEvent("refund.settled", b, fund.Intent!, "SETTLED", card.Net))).IsSuccess().Should().BeTrue();   // a redelivery: still one audit

    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeTrue("a second payment re-opens the resolved incident");
    (await WalletFrozen(rig)).Should().BeTrue();
    var rows = await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled);
    rows.Count(r => Details(r).GetValueOrDefault("secondHandRefundId") == b).Should().Be(1);
  }

  // round 6 (B1) fence: the attempt proven dead before the lock is exactly the one under it; a part that moved in between (a re-drive, a new attempt) is refused, the hold stays
  [LocalPostgresFact]
  public async Task Rr6_B1_an_attempt_that_moved_between_the_proof_and_the_lock_is_refused_and_keeps_the_hold()
  {
    var rig = await NewRig(); var n = await rig.PayNow(30); var p = await rig.Create((n, 30));
    await rig.ApproveOk(p.Id); rig.Later(Day);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var transfer = LegGateway.TransferId(leg.GetRequestId());
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Failed, transfer, "FAILED");
    (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();
    var books = await Ledger(rig.Wallet);

    var probe = rig.ProbeNextLegLock(pause: true);
    var submit = Task.Run(() => Submit(rig, p.Id, leg.Id, Pay("paynow")));
    await probe.Reached.Task;
    await using (var db = pg.Context())
      (await db.WithdrawalLegs.Where(l => l.Id == leg.Id).ExecuteUpdateAsync(s => s.SetProperty(l => l.Attempt, l => l.Attempt + 1))).Should().Be(1);
    probe.Release();

    Code(await submit).Should().Be("leg_changed");
    (await rig.Read(p.Id)).Legs.Single().HandHeld.Should().BeTrue();
    (await Ledger(rig.Wallet)).Should().Be(books);
  }

  // ================================================================ round 7: residual gaps inside B1-B3 (florencia, on b7b7007)

  // B1': the ORIGINAL card refund has no stored id and the exact request listing shows it SETTLED: it is bound and parked like the bound case
  [LocalPostgresFact]
  public async Task Rr7_B1_an_unbound_original_card_refund_found_settled_is_bound_parked_and_the_hold_kept()
  {
    var (rig, p, card, _, fund) = await Mixed();
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, card.LegNo);
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id); var original = LegGateway.RefundId(leg.GetRequestId());
    rig.Gateway.RefundStatuses[original] = Refund(original, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    var books = await Ledger(rig.Wallet);
    await using (var db = pg.Context())
    {
      await db.WithdrawalRefunds.Where(r => r.Id == leg.RefundFragmentId).ExecuteUpdateAsync(x => x.SetProperty(r => r.AirwallexRefundId, (string?)null));
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.ConfirmationNumber, (string?)null));
    }
    var fragment = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!;
    fragment.AirwallexRefundId.Should().BeNull();
    ListsAtAirwallex(rig, fragment, original, PayoutOutcome.Settled);
    rig.Gateway.RefundStatuses[original] = Refund(original, fund.Intent, card.Net);   // by id it reads the same SETTLED once it is bound
    rig.Gateway.RefundStatuses["rfd_hand_r7"] = Refund("rfd_hand_r7", fund.Intent, card.Net);

    Code(await Submit(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_hand_r7"))).Should().Be("airwallex_already_paid");

    var after = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (after.HandHeld, after.LateSettlementOpen).Should().Be((true, true), "the settlement is parked for finance and the hold stays");
    after.Refund!.AirwallexRefundId.Should().Be(original, "the id was bound");
    (await WalletFrozen(rig)).Should().BeTrue();
    (await Ledger(rig.Wallet)).Should().Be(books);
  }

  // B2': a DIFFERENT hand refund of an already flagged and resolved part settles with NO webhook: the real watch finds it by refund identity
  [LocalPostgresFact]
  public async Task Rr7_B2_a_different_hand_refund_settling_with_no_webhook_is_found_by_the_watch_and_reopens_once()
  {
    var (rig, p, card, _, fund) = await Mixed();
    var a = "rfd_a_" + Guid.NewGuid().ToString("N")[..8]; var b = "rfd_b_" + Guid.NewGuid().ToString("N")[..8];
    await FailFirstHandRefund(rig, p, card, fund, a);
    rig.Gateway.RefundStatuses[a] = Refund(a, fund.Intent, card.Net);
    (await Webhook(rig, RefundEvent("refund.settled", a, fund.Intent!, "SETTLED", card.Net))).IsSuccess().Should().BeTrue();
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance confirmed the first hand refund"))).IsSuccess().Should().BeTrue();
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id); var slice = leg.Slices.Single();
    var second = new WithdrawalRefundFragment
    {
      Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = slice.PaymentId!.Value, PaymentIntentId = slice.PaymentIntentId!, AirwallexRefundId = b,
      RequestId = WithdrawalLegService.HandFragmentPrefix + card.Id.ToString("N") + "-1", Amount = card.Net, Status = RefundFragmentStatus.Failed, CreatedAt = DateTime.UtcNow, SettledAt = null, GatewayStatus = "FAILED",
    };
    await using (var db = pg.Context())
      (await new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance).CreateMany([second])).IsSuccess().Should().BeTrue();
    (await WatchList()).Should().Contain(p.Id, "a different Failed hand refund of a flagged part is still watched");
    rig.Gateway.RefundStatuses[b] = Refund(b, fund.Intent, card.Net);

    (await rig.WatchTick()).Should().BeTrue();
    (await rig.WatchTick()).Should().BeTrue();

    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeTrue("the second payment re-opened the resolved incident");
    (await WalletFrozen(rig)).Should().BeTrue();
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Count(r => Details(r).GetValueOrDefault("secondHandRefundId") == b).Should().Be(1);
  }

  // B3': a retained refund recorded FAILED with no id and none listed is genuinely unknown: the response carries its key, only the owner resolves it
  [LocalPostgresFact]
  public async Task Rr7_B3_a_failed_retained_refund_without_id_and_not_listed_shows_its_key_and_only_the_owner_resolves_it()
  {
    var (rig, p, card, _, _, _) = await ReclaimedWithLiveRefund();
    await ForgetLiveRefundId(p.Id, card.Id, old: true);
    var fragment = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!;
    await using (var db = pg.Context())
      await db.WithdrawalRefunds.Where(r => r.Id == fragment.Id).ExecuteUpdateAsync(x => x.SetProperty(r => r.Status, (byte)RefundFragmentStatus.Failed));
    rig.Gateway.ListRefundsAnswer = _ => Task.FromResult<Result<List<GatewayRefund>>>(new List<GatewayRefund>());

    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).UnknownRefundRequestKey.Should().Be(fragment.RequestId);
    Code(await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "admin-1", Checked, false, fragment.RequestId))).Should().Be("owner_only");
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", Checked, true, fragment.RequestId))).IsSuccess().Should().BeTrue();
    Details((await Audit(p.Id, AdminAuditTypes.WithdrawalLegResolveLateSettlement)).Single())["ownerOverride"].Should().Be("no_refund_for_request_key");
    (await WalletFrozen(rig)).Should().BeFalse();
  }

  // B1'': listing evidence for an UNBOUND original refund must carry a real id and be on this intent for exactly this amount, or it proves nothing
  [LocalPostgresFact] public Task Rr7_B1b_a_listing_with_the_wrong_amount_cannot_authorise_a_receipt() => WrongListing("amount");
  [LocalPostgresFact] public Task Rr7_B1b_a_listing_with_the_wrong_intent_cannot_authorise_a_receipt() => WrongListing("intent");
  [LocalPostgresFact] public Task Rr7_B1b_a_listing_without_an_id_cannot_authorise_a_receipt() => WrongListing("id");
  private async Task WrongListing(string wrong)
  {
    var (rig, p, card, _, fund) = await Mixed();
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, card.LegNo);
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id); var original = LegGateway.RefundId(leg.GetRequestId());
    rig.Gateway.RefundStatuses[original] = Refund(original, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    var books = await Ledger(rig.Wallet);
    await using (var db = pg.Context())
    {
      await db.WithdrawalRefunds.Where(r => r.Id == leg.RefundFragmentId).ExecuteUpdateAsync(x => x.SetProperty(r => r.AirwallexRefundId, (string?)null));
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.ConfirmationNumber, (string?)null));
    }
    var fragment = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!;
    rig.Gateway.ListRefundsAnswer = _ => Task.FromResult<Result<List<GatewayRefund>>>(new List<GatewayRefund> { new GatewayRefund
    {
      Id = wrong == "id" ? "" : original, PaymentIntentId = wrong == "intent" ? "pi_other" : fragment.PaymentIntentId, Amount = wrong == "amount" ? fragment.Amount + 1 : fragment.Amount,
      Outcome = PayoutOutcome.Failed, AcquirerReferenceNumber = null, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, RequestId = fragment.RequestId,
    } });
    rig.Gateway.RefundStatuses["rfd_hand_r7b"] = Refund("rfd_hand_r7b", fund.Intent, card.Net);

    var response = await Submit(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_hand_r7b"));

    Code(response).Should().Be("leg_unverified");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandHeld.Should().BeTrue();
    (await Ledger(rig.Wallet)).Should().Be(books);
  }

  // round 7 gate: florencia's four acceptance assertions, verbatim
  private async Task<(Rig Rig, WithdrawalPrincipal P, WithdrawalLeg Card, LegLiveKit.Fund Fund, WithdrawalRefundFragment Fragment, string Original)> UnboundOriginalHold()
  {
    var (rig, p, card, _, fund) = await Mixed();
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, card.LegNo);
    var after = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    var original = LegGateway.RefundId(after.GetRequestId());
    await ForgetLiveRefundId(p.Id, card.Id, old: false);
    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.ConfirmationNumber, (string?)null));
    var fragment = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!;
    ListsAtAirwallex(rig, fragment, original, PayoutOutcome.Failed);
    rig.Gateway.RefundStatuses[original] = Refund(original, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    return (rig, p, card, fund, fragment, original);
  }

  [LocalPostgresFact]
  public async Task Rr6Independent_B1_authoritative_unbound_original_settlement_parks_the_hold()
  {
    var (rig, p, card, fund, fragment, original) = await UnboundOriginalHold();
    ListsAtAirwallex(rig, fragment, original, PayoutOutcome.Settled);
    rig.Gateway.RefundStatuses[original] = Refund(original, fund.Intent, card.Net);
    var result = await Submit(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_receipt_b1_unbound"));
    Code(result).Should().Be("airwallex_already_paid");
    var held = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    held.HandHeld.Should().BeTrue();
    held.LateSettlementOpen.Should().BeTrue("the original settled refund must be parked even when the create response never bound its id");
    (await WalletFrozen(rig)).Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task Rr6Independent_B1_an_inexact_original_refund_listing_cannot_prove_the_hold_payable()
  {
    var (rig, p, card, fund, fragment, original) = await UnboundOriginalHold();
    ListsAtAirwallex(rig, fragment with { Amount = fragment.Amount - 1m }, original, PayoutOutcome.Failed);
    rig.Gateway.RefundStatuses["rfd_receipt_b1_exact"] = Refund("rfd_receipt_b1_exact", fund.Intent, card.Net);
    var response = await Submit(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_receipt_b1_exact"));
    response.IsFailure().Should().BeTrue("a listing for the wrong amount cannot definitively prove the original attempt is dead");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandHeld.Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task Rr6Independent_B2_second_hand_refund_reopens_resolved_incident_via_watch_without_event()
  {
    var (rig, p, card, _, fund) = await Mixed();
    var a = "rfd_rr6_watch_a_" + Guid.NewGuid().ToString("N")[..8]; var b = "rfd_rr6_watch_b_" + Guid.NewGuid().ToString("N")[..8];
    await FailFirstHandRefund(rig, p, card, fund, a);
    await FailFirstHandRefund(rig, p, card, fund, b);
    rig.Gateway.RefundStatuses[a] = Refund(a, fund.Intent, card.Net);
    (await Webhook(rig, RefundEvent("refund.settled", a, fund.Intent!, "SETTLED", card.Net))).IsSuccess().Should().BeTrue();
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance reconciled the first outcome"))).IsSuccess().Should().BeTrue();
    (await WalletFrozen(rig)).Should().BeFalse();
    rig.Gateway.RefundStatuses[b] = Refund(b, fund.Intent, card.Net);
    await rig.WatchTick();
    var after = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    after.LateSettlementOpen.Should().BeTrue("the worker must reopen on a new authoritative outcome for the distinct retained hand refund");
    (await WalletFrozen(rig)).Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task Rr6Independent_B3_genuinely_unknown_failed_retained_refund_exposes_owner_override_key()
  {
    var (rig, p, card, _, _) = await UnknownLiveRefund();
    var fragment = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!;
    await using (var db = pg.Context())
      await db.WithdrawalRefunds.Where(r => r.Id == fragment.Id).ExecuteUpdateAsync(x => x.SetProperty(r => r.Status, (byte)RefundFragmentStatus.Failed));
    Code(await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", Checked, true))).Should().Be("refund_outcome_unknown");
    var current = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    current.ToRes(includePayoutDiagnostics: true).UnknownRefundRequestKey.Should().Be(fragment.RequestId, "the normal owner finance UI needs the exact request key to perform its audited override");
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", Checked, true, fragment.RequestId))).IsSuccess().Should().BeTrue();
  }

  // round 8: montana's resilience probe, verbatim
  [LocalPostgresFact]
  public async Task Rr7Independent_B1_exact_settlement_evidence_survives_a_transient_listing_failure()
  {
    var (rig, p, card, fund, fragment, original) = await UnboundOriginalHold();
    ListsAtAirwallex(rig, fragment, original, PayoutOutcome.Settled);
    rig.Gateway.RefundStatuses[original] = Refund(original, fund.Intent, card.Net);
    var firstListing = rig.Gateway.ListRefundsAnswer!;
    var reads = 0;
    rig.Gateway.ListRefundsAnswer = intent => Interlocked.Increment(ref reads) == 1
      ? firstListing(intent)
      : Task.FromResult<Result<List<GatewayRefund>>>(new HttpRequestException("transient listing unavailable"));

    var result = await Submit(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_resilience_receipt"));
    Code(result).Should().Be("airwallex_already_paid");
    var held = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    held.HandHeld.Should().BeTrue();
    var frozen = await WalletFrozen(rig);
    (held.LateSettlementOpen, frozen).Should().Be((true, true), "a fresh exact settled result remains valid when the redundant listing call is unavailable");
  }
  // and a tick reads its fresh status by id, with NO webhook. Settled = incident re-opened + one audit; failed = recorded + the one new audit row.
  [LocalPostgresFact]
  public async Task Rr5Independent_Submit_requires_current_definitive_transfer_outcome()
  {
    var rig = await NewRig(); var n = await rig.PayNow(30); var p = await rig.Create((n, 30));
    await rig.ApproveOk(p.Id); rig.Later(Day);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var transfer = LegGateway.TransferId(leg.GetRequestId());
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Failed, transfer, "FAILED");
    (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();
    var books = await Ledger(rig.Wallet);
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.InFlight, transfer, "PROCESSING");
    var response = await Submit(rig, p.Id, leg.Id, Pay("paynow"));
    response.IsFailure().Should().BeTrue("receipt recording must preserve a hold when the gateway can no longer prove the old transfer failed");
    (await rig.Read(p.Id)).Legs.Single().HandHeld.Should().BeTrue();
    (await Ledger(rig.Wallet)).Should().Be(books);
  }

  [LocalPostgresFact]
  public async Task Rr5Independent_Resolved_incident_reopens_if_retained_failure_later_settles()
  {
    var (rig, p, card, fragment, live) = await BoundInFlightAfterOverride();
    rig.Gateway.RefundStatuses[live] = Refund(live, fragment.PaymentIntentId, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await rig.WatchTick()).Should().BeTrue();
    var failed = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (failed.Refund!.Status, failed.LateSettlementOpen).Should().Be((RefundFragmentStatus.Failed, false));
    rig.Gateway.RefundStatuses[live] = Refund(live, fragment.PaymentIntentId, card.Net);
    await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, failed.Attempt, live, PayoutOutcome.Settled, "SETTLED"));
    var after = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (after.Refund!.Status, after.LateSettlementOpen).Should().Be((RefundFragmentStatus.Settled, true), "new authoritative evidence must reopen finance review");
    (await WalletFrozen(rig)).Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task Rr5Independent_Failed_retained_refund_without_id_has_finance_exit()
  {
    var (rig, p, card, _, _, live) = await ReclaimedWithLiveRefund();
    await ForgetLiveRefundId(p.Id, card.Id, old: true);
    var fragment = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!;
    await using (var db = pg.Context())
      await db.WithdrawalRefunds.Where(r => r.Id == fragment.Id).ExecuteUpdateAsync(x => x.SetProperty(r => r.Status, (byte)RefundFragmentStatus.Failed));
    ListsAtAirwallex(rig, fragment, live, PayoutOutcome.Failed);
    rig.Gateway.RefundStatuses[live] = Refund(live, fragment.PaymentIntentId, card.Net, PayoutOutcome.Failed, "FAILED", null);
    var result = await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance confirmed retained failed refund"));
    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.Message);
    (await WalletFrozen(rig)).Should().BeFalse();
  }

  // round 4 (3): a refund FOUND by its request key and BOUND, but still in flight, on a part an owner already resolved:
  // and a tick reads its fresh status by id, with NO webhook. Settled = incident re-opened + one audit; failed = record
  private async Task<(Rig Rig, WithdrawalPrincipal P, WithdrawalLeg Card, WithdrawalRefundFragment Fragment, string Live)> BoundInFlightAfterOverride()
  {
    var (rig, p, card, fragment, live) = await UnknownLiveRefund();
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", Checked, true, fragment.RequestId))).IsSuccess().Should().BeTrue();
    ListsAtAirwallex(rig, fragment, live, PayoutOutcome.InFlight);
    (await rig.WatchTick()).Should().BeTrue("a tick of the real watch worker ran");
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (leg.Refund!.AirwallexRefundId, leg.Refund.Status).Should().Be((live, RefundFragmentStatus.Created), "bound, still in flight");
    leg.LateSettlementOpen.Should().BeFalse("still resolved");
    return (rig, p, card, fragment, live);
  }

  [LocalPostgresFact]
  public async Task Rr4_3_a_bound_in_flight_refund_on_a_resolved_part_that_settles_without_a_webhook_is_found_by_a_watch_tick()
  {
    var (rig, p, card, fragment, live) = await BoundInFlightAfterOverride();
    (await WatchList()).Should().Contain(p.Id, "a bound in-flight refund of a resolved part stays watched");
    rig.Gateway.RefundStatuses[live] = Refund(live, fragment.PaymentIntentId, card.Net);   // SETTLED at Airwallex, and no event reaches zinc

    (await rig.WatchTick()).Should().BeTrue("a tick of the real watch worker ran");
    (await rig.WatchTick()).Should().BeTrue("a tick of the real watch worker ran");

    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    leg.Refund!.Status.Should().Be(RefundFragmentStatus.Settled);
    leg.LateSettlementOpen.Should().BeTrue("the customer was paid twice: re-opened");
    (await WalletFrozen(rig)).Should().BeTrue("the wallet freeze predicate itself says frozen");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().HaveCount(1, "audited once");
  }

  [LocalPostgresFact]
  public async Task Rr4_3_a_bound_in_flight_refund_on_a_resolved_part_that_fails_without_a_webhook_is_recorded_with_its_own_audit_row()
  {
    var (rig, p, card, fragment, live) = await BoundInFlightAfterOverride();
    (await WatchList()).Should().Contain(p.Id);
    rig.Gateway.RefundStatuses[live] = Refund(live, fragment.PaymentIntentId, card.Net, PayoutOutcome.Failed, "FAILED", null);

    (await rig.WatchTick()).Should().BeTrue("a tick of the real watch worker ran");
    (await rig.WatchTick()).Should().BeTrue("a tick of the real watch worker ran");

    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    leg.Refund!.Status.Should().Be(RefundFragmentStatus.Failed);
    leg.LateSettlementOpen.Should().BeFalse();
    (await WalletFrozen(rig)).Should().BeFalse("a failed retained refund never freezes the wallet");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegBothRefundsSettled)).Should().BeEmpty();
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegRefundFoundAfterOverride)).Should().HaveCount(1, "one row, however many ticks");
    // round 6 (B2): a FAILED retained refund stays watched for the window after the flag (a later SETTLED re-opens the incident); past it, it leaves
    (await WatchList()).Should().Contain(p.Id, "a failed retained refund stays watched for the 14 days after the flag");
    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.LateSettledAt, DateTime.UtcNow - WithdrawalLegService.LateWatchWindow - TimeSpan.FromDays(1)));
    (await WatchList()).Should().NotContain(p.Id, "past the window a final refund leaves the watch");
  }

  // round 4 (4a): the money-critical group is ordered by last look IN SQL before its cap: a capped group still reaches every id
  [LocalPostgresFact]
  public async Task Rr4_4_the_retained_live_group_takes_the_never_looked_at_ones_first_in_sql_before_its_cap()
  {
    var ids = new List<Guid>();
    for (var i = 0; i < 3; i++)
    {
      var (rig, p, card, fragment, _) = await UnknownLiveRefund();
      ids.Add(p.Id);
    }
    await using var db0 = pg.Context();
    var repo0 = new LateSettlementWatchRepository(db0, NullLogger<LateSettlementWatchRepository>.Instance);
    // the database is shared: everything else this group lists was looked at an hour ago; the NEWEST of ours 10 minutes ago, the two older ones never
    var all = (await repo0.RetainedLiveOpen()).Select(x => x.Id).ToArray();
    (await repo0.MarkChecked(all.Where(x => !ids.Contains(x)).ToArray(), DateTime.UtcNow.AddHours(-1))).IsSuccess().Should().BeTrue();
    (await repo0.MarkChecked([ids[2]], DateTime.UtcNow.AddMinutes(-10))).IsSuccess().Should().BeTrue();

    await using var db = pg.Context();
    var capped = new LateSettlementWatchRepository(db, NullLogger<LateSettlementWatchRepository>.Instance) { GroupLimit = 2 };
    var picked = (await capped.RetainedLiveOpen()).Select(x => x.Id).ToArray();

    picked.Should().BeEquivalentTo(new[] { ids[0], ids[1] }, "the two never-looked-at ones (the older two), not the newest, which was looked at");
  }

  [LocalPostgresFact]
  public async Task Rr3_B_a_plain_resolve_without_an_unknown_refund_ignores_nothing_and_needs_no_override()
  {
    var (rig, p, card, _, _, live) = await ReclaimedWithLiveRefund();
    var key = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!.RequestId;
    rig.Gateway.RefundStatuses[live] = Refund(live, (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Slices.Single().PaymentIntentId!, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, 1, live, PayoutOutcome.Failed, "FAILED"))).IsSuccess().Should().BeTrue();
    Code(await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", Checked, true, key))).Should().Be("refund_outcome_changed", "an override for a refund that is not unknown is never taken as a plain resolve");
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance confirmed both outcomes"))).IsSuccess().Should().BeTrue();
  }

  // C: the locked decision re-checks the evidence the audit holds; a retained refund that moved after the read refuses and writes nothing
  [LocalPostgresFact]
  public async Task Rr3_C_a_retained_refund_that_moved_after_the_read_refuses_under_the_lock()
  {
    var (rig, p, card, fund, _, live) = await ReclaimedWithLiveRefund();
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, 1, live, PayoutOutcome.Failed, "FAILED"))).IsSuccess().Should().BeTrue();
    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();   // the observed outcome is recorded first, so the resolve itself writes nothing before its own lock
    var key = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!.RequestId;
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!.Status.Should().Be(RefundFragmentStatus.Failed);

    var probe = rig.ProbeNextLegLock(pause: true, beforeTransaction: true);
    var resolve = Task.Run(() => rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance confirmed both outcomes")));
    await probe.Reached.Task;
    await using (var db = pg.Context())
      { (await db.WithdrawalRefunds.Where(r => r.RequestId == key).ExecuteUpdateAsync(x => x.SetProperty(r => r.Status, (byte)RefundFragmentStatus.Settled))).Should().Be(1, "the fragment moved"); }
    probe.Release();

    Code(await resolve).Should().Be("refund_outcome_changed");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegResolveLateSettlement)).Should().BeEmpty("nothing is written");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task Rr3_C_the_resolve_audit_row_holds_the_evidence_of_every_retained_refund()
  {
    var (rig, p, card, fund, old, live) = await ReclaimedWithLiveRefund();
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, 1, live, PayoutOutcome.Failed, "FAILED"))).IsSuccess().Should().BeTrue();
    (await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance confirmed both outcomes"))).IsSuccess().Should().BeTrue();
    var evidence = Details((await Audit(p.Id, AdminAuditTypes.WithdrawalLegResolveLateSettlement)).Single())["refundEvidence"];
    evidence.Should().Contain(live).And.Contain(old).And.Contain("Failed");
  }

  // D: persistent least-recently-looked-at-first order
  [LocalPostgresFact]
  public async Task Rr3_D_the_watch_takes_the_least_recently_looked_at_first_and_reaches_all_within_the_bound()
  {
    var ids = new List<Guid>();
    for (var i = 0; i < 3; i++)
    {
      var (rig, p, card, _, _, _) = await ReclaimedWithLiveRefund();
      await ForgetLiveRefundId(p.Id, card.Id, old: true);
      ids.Add(p.Id);
    }
    var since = DateTime.UtcNow - WithdrawalLegService.LateWatchWindow;
    {
      // the database is shared with the other tests of this class: mark everything else it lists as looked at an hour ago,
      // so only these three are never-checked
      await using var db0 = pg.Context();
      var all = (await new LateSettlementWatchRepository(db0, NullLogger<LateSettlementWatchRepository>.Instance).RecentlyReturnedWithdrawalIds(since, 100000)).Get();
      var others = all.Where(x => !ids.Contains(x)).ToArray();
      (await new LateSettlementWatchRepository(db0, NullLogger<LateSettlementWatchRepository>.Instance).MarkChecked(others, DateTime.UtcNow.AddHours(-1))).IsSuccess().Should().BeTrue();
    }
    var seen = new HashSet<Guid>();
    for (var run = 0; run < 2; run++)   // ceil(3 / 2) runs of a 2-place watch
    {
      await using var db = pg.Context();
      var repo = new LateSettlementWatchRepository(db, NullLogger<LateSettlementWatchRepository>.Instance);
      var picked = (await repo.RecentlyReturnedWithdrawalIds(since, 2)).Get();
      if (run == 0) picked.Where(ids.Contains).Should().HaveCount(2, "never-checked ones come first");
      (await repo.MarkChecked(picked.ToArray(), DateTime.UtcNow.AddMinutes(run))).IsSuccess().Should().BeTrue();
      seen.UnionWith(picked);
    }
    seen.Should().Contain(ids, "every eligible withdrawal is looked at within ceil(3 / 2) runs");
  }

  [LocalPostgresFact]
  public async Task Rr3_D_hand_refunds_are_read_least_recently_read_first_so_a_long_list_cannot_starve_its_tail()
  {
    var rig = await NewRig(); var funds = new List<LegLiveKit.Fund>(); for (var i = 0; i < 8; i++) funds.Add(await rig.Card(10 + i));
    var p = await rig.Create(funds.Select((f, i) => (f, 10m + i)).ToArray());
    var legs = p.Legs.OrderBy(l => l.Id.ToString("N"), StringComparer.Ordinal).ToArray();
    for (var i = 0; i < legs.Length; i++)
    {
      var rid = "rfd_d_" + i;
      rig.Gateway.RefundStatuses[rid] = Refund(rid, legs[i].Slices.Single().PaymentIntentId!, legs[i].Net, PayoutOutcome.InFlight, "ACCEPTED", null);
      (await Hand(rig, p.Id, legs[i].Id, Pay("card_manual_refund", refund: rid))).IsSuccess().Should().BeTrue();
    }
    var reached = new HashSet<string>();
    for (var run = 0; run < 2; run++)   // ceil(8 / 5) runs
    {
      rig.Gateway.RefundLookups.Clear();
      (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();
      reached.UnionWith(rig.Gateway.RefundLookups.Where(x => x.StartsWith("rfd_d_")));
    }
    reached.Should().HaveCount(8, "every open hand refund is read within ceil(8 / 5) reconciles");
  }

  [LocalPostgresFact]
  public async Task R2_a_reconcile_of_a_flagged_part_binds_the_lost_live_refund_id()
  {
    var (rig, p, card, _, _, live) = await ReclaimedWithLiveRefund();
    await ForgetLiveRefundId(p.Id, card.Id, old: true);
    var fragment = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Refund!;
    ListsAtAirwallex(rig, fragment, live, PayoutOutcome.InFlight);

    (await rig.Run(s => s.Reconcile(p.Id))).IsSuccess().Should().BeTrue();

    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (leg.Refund!.AirwallexRefundId, leg.Refund.Status).Should().Be((live, RefundFragmentStatus.Created));
  }

  // CodeRabbit 4: a hand refund's stale FAILED read never overwrites a SETTLED recorded in between
  [LocalPostgresFact]
  public async Task R2_a_stale_failed_read_never_overwrites_a_settled_hand_refund_recorded_meanwhile()
  {
    var (rig, p, card, fund, _, live) = await ReclaimedWithLiveRefund();
    rig.Gateway.RefundStatuses[live] = Refund(live, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    (await rig.Run(s => s.ObserveRefund(p.Id, card.LegNo, 1, live, PayoutOutcome.Failed, "FAILED"))).IsSuccess().Should().BeTrue();
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    const string second = "rfd_hand_second";
    var fragment = new WithdrawalRefundFragment
    {
      Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = leg.Slices.Single().PaymentId!.Value, PaymentIntentId = leg.Slices.Single().PaymentIntentId!,
      AirwallexRefundId = second, RequestId = "hand-" + leg.Id.ToString("N") + "-2", Amount = leg.Net, Status = RefundFragmentStatus.Created,
      CreatedAt = DateTime.UtcNow, SettledAt = null, GatewayStatus = "ACCEPTED",
    };
    await using (var db = pg.Context())
      (await new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance).CreateMany([fragment])).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundStatuses[second] = Refund(second, fund.Intent, card.Net, PayoutOutcome.Failed, "FAILED", null);
    // the gap: a concurrent reconcile records SETTLED right after the owner's read said FAILED
    rig.Gateway.AfterRefundLookup = async _ =>
    {
      await using var db = pg.Context();
      await db.WithdrawalRefunds.Where(r => r.Id == fragment.Id).ExecuteUpdateAsync(x => x.SetProperty(r => r.Status, (byte)RefundFragmentStatus.Settled));
    };

    await rig.Run(s => s.ResolveLateSettlement(p.Id, card.Id, "owner-1", "finance confirmed both outcomes"));

    await using var check = pg.Context();
    (await check.WithdrawalRefunds.AsNoTracking().SingleAsync(r => r.Id == fragment.Id)).Status.Should().Be((byte)RefundFragmentStatus.Settled, "the stale FAILED never overwrites it");
  }


  // ================================================================ round 5 (re-review 4): evidence bound to the locked decision, the hold after a refusal,
  // the REAL worker, honest watch stamps, the held method on the admin response

  private static WithdrawalRefundFragment MovedFact(Guid withdrawal, LegLiveKit.Fund fund, string key) => new()
  {
    Id = Guid.NewGuid(), WithdrawalId = withdrawal, PaymentId = fund.Payment!.Value, PaymentIntentId = fund.Intent!, Amount = 1m, RequestId = key,
    AirwallexRefundId = null, Status = RefundFragmentStatus.Failed, CreatedAt = DateTime.UtcNow, SettledAt = null,
  };

  // (1a) the facts the fresh read proved are re-taken under the lock: a refund fragment that appeared on the checked card payment after the read refuses, nothing held
  [LocalPostgresFact]
  public async Task Rr5_1a_start_refuses_when_the_money_facts_moved_after_the_read_and_holds_nothing()
  {
    var (rig, p, card, _, fund) = await Mixed();
    var probe = rig.ProbeNextLegLock(pause: true);
    var start = Task.Run(() => StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: Reason));
    await probe.Reached.Task.WaitAsync(TimeSpan.FromSeconds(120));
    await using (var db = pg.Context())
      (await new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance).CreateMany([MovedFact(p.Id, fund, "rr5-1a-moved")])).IsSuccess().Should().BeTrue();
    probe.Release();

    Code(await start).Should().Be("hand_pay_evidence_changed");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandHeld.Should().BeFalse("nothing was held");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegHandPayStarted)).Should().BeEmpty("nothing was written");

    (await StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: Reason)).IsSuccess().Should().BeTrue("with the facts still, the same Start goes through");
  }

  // (1b i) the backing is lost AFTER the hold: the submit is refused, the hold is KEPT, the words say what to do, and once the cause is gone the same holder records it once
  [LocalPostgresFact]
  public async Task Rr5_1b_i_a_submit_refused_because_the_backing_is_lost_keeps_the_hold_and_the_holder_records_it_once_when_it_is_back()
  {
    var (rig, p, card, _, fund) = await Mixed();
    (await StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: Reason)).IsSuccess().Should().BeTrue();
    var before = await Ledger(rig.Wallet);
    rig.External[fund.Intent!] = 30m;   // support refunded the deposit on the dashboard while the admin was paying

    var refused = await Submit(rig, p.Id, card.Id, Pay("paynow", Reason, true, owner: true));

    Code(refused).Should().Be("card_funding_not_backed");
    refused.FailureOrDefault()!.Message.Should().Contain("Do not pay again").And.Contain("Keep the receipt").And.Contain("Finance must resolve");
    var held = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (held.HandHeld, held.HandHoldBy, held.HandHoldPaidVia, held.Status).Should().Be((true, "admin-1", "paynow", WithdrawalLegStatus.Pending), "the hold is never auto-released");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().BeEmpty("nothing else was written");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegHandPayReleased)).Should().BeEmpty();
    (await Ledger(rig.Wallet)).Should().Be(before, "the books did not move");

    rig.External.Clear();   // finance put the money back / the backing is proven again
    (await Submit(rig, p.Id, card.Id, Pay("paynow", Reason, true, owner: true))).IsSuccess().Should().BeTrue();
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().HaveCount(1, "recorded exactly once");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Status.Should().Be(WithdrawalLegStatus.Completed);
    await kit.AssertInvariant(rig.Wallet);
  }

  // (1b i) a foreign refund on the intent freezes the wallet after the hold: refused, kept, and recorded once finance resolved the loss
  [LocalPostgresFact]
  public async Task Rr5_1b_i_a_foreign_loss_after_the_hold_refuses_the_submit_keeps_the_hold_and_finance_resolving_it_lets_the_holder_record_once()
  {
    var (rig, p, card, _, fund) = await Mixed();
    (await StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: Reason)).IsSuccess().Should().BeTrue();
    (await Webhook(rig, RefundEvent("refund.settled", "rfd_rr5_foreign", fund.Intent!, "SETTLED", 5m))).IsSuccess().Should().BeTrue();
    var (row, frozen) = await Loss(rig, "rfd_rr5_foreign");
    frozen.Should().BeTrue();
    (await WalletFrozen(rig)).Should().BeFalse("the loss freeze is the funding-loss predicate, not a late settlement");
    var booksBeforeResolve = await Ledger(rig.Wallet);

    var refused = await Submit(rig, p.Id, card.Id, Pay("paynow", Reason, true, owner: true));

    Code(refused).Should().Be(PieceReason.FundingFrozen);
    refused.FailureOrDefault()!.Message.Should().Contain("Do not pay again");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandHeld.Should().BeTrue("kept");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().BeEmpty();

    await using (var db = pg.Context())
      (await new FundingLossRepository(db, NullLogger<FundingLossRepository>.Instance).Resolve(row!.Id, "finance", "debited from the wallet")).IsSuccess().Should().BeTrue();
    var resolved = await Loss(rig, "rfd_rr5_foreign");
    (resolved.Row!.ResolvedAt != null, resolved.Frozen).Should().Be((true, false), "finance's resolve is recorded and unfreezes the wallet");
    (await Ledger(rig.Wallet)).Should().Be(booksBeforeResolve, "resolving a loss moves nothing in the books by itself");
    (await Submit(rig, p.Id, card.Id, Pay("paynow", Reason, true, owner: true))).IsSuccess().Should().BeTrue();
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().HaveCount(1);
    (await Ledger(rig.Wallet)).Should().Be(booksBeforeResolve, "recording one part of a two-part withdrawal moves no money: the books move only when the whole withdrawal completes");
  }

  // (1b ii) the failed card refund of a HELD part SETTLES during the hold, with no webhook: the real watch worker finds it, the incident opens and the wallet freezes, the
  // submit is refused with the hold kept, and the incident names who holds the part and how they said they would pay
  [LocalPostgresFact]
  public async Task Rr5_1b_ii_a_held_failed_card_refund_that_settles_without_a_webhook_opens_the_incident_with_the_hold_in_its_evidence()
  {
    var (rig, p, card, _, fund) = await Mixed();
    await rig.ApproveOk(p.Id);
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id); var original = LegGateway.RefundId(leg.GetRequestId());
    rig.Later(Day); rig.Gateway.ConfirmFailedRefund(original);
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    (await WalletFrozen(rig)).Should().BeFalse();

    rig.Gateway.RefundStatuses[original] = Refund(original, fund.Intent, card.Net);   // it SETTLED at Airwallex; nothing reaches zinc
    (await rig.WatchTick()).Should().BeTrue();

    var after = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    after.LateSettlementOpen.Should().BeTrue("the watch found it");
    (await WalletFrozen(rig)).Should().BeTrue("the wallet is frozen");
    (after.HandHeld, after.HandHoldBy).Should().Be((true, "admin-1"), "the hold stays");
    after.Payout!.LastError.Should().Contain("held by admin-1").And.Contain("card_manual_refund").And.Contain("do not pay again", Exactly.Once());

    var refused = await Submit(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_rr5_hand"));
    Code(refused).Should().Be("withdrawals_frozen");
    refused.FailureOrDefault()!.Message.Should().Contain("Do not pay again").And.Contain("Keep the receipt");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandHeld.Should().BeTrue("kept");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().BeEmpty();
  }

  // (1b iii) a hold held across days: the submit never decides from cached facts: its money read is a FRESH, exhaustive one, and it sees what changed
  [LocalPostgresFact]
  public async Task Rr5_1b_iii_a_hold_held_across_three_days_is_checked_again_from_a_fresh_read_at_the_submit()
  {
    var (rig, p, card, _, fund) = await Mixed();
    (await StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: Reason)).IsSuccess().Should().BeTrue();
    rig.Later(TimeSpan.FromDays(3));
    rig.External[fund.Intent!] = 30m;
    rig.SyncModes.Clear();

    Code(await Submit(rig, p.Id, card.Id, Pay("paynow", Reason, true, owner: true))).Should().Be("card_funding_not_backed");

    rig.SyncModes.Should().NotBeEmpty().And.OnlyContain(m => m.Fresh && m.Exhaustive, "every read of the card funding at the submit is a fresh, exhaustive one");
  }

  // (3) the REAL worker stamps only what it actually read: a withdrawal deferred because the tick's gateway budget ran out keeps its old stamp and goes first next tick
  [LocalPostgresFact]
  public async Task Rr5_3_a_withdrawal_deferred_by_the_gateway_budget_keeps_its_stamp_and_comes_first_next_tick()
  {
    var (rigA, a) = await ReturnedCardWithdrawal();
    var (rigB, b) = await ReturnedCardWithdrawal();
    var pacing = new GatewayPacing { Spacing = TimeSpan.Zero, MaxRetries = 1, BaseBackoff = TimeSpan.Zero, StopWhenExhausted = true };
    rigA.Pacer = new GatewayCallPacer(pacing, (_, _) => Task.CompletedTask);
    // the first withdrawal the worker takes is read fine (and stamped right after); from then on Airwallex answers 429
    rigA.Gateway.RefundStatusAnswer = async id =>
    {
      Result<RefundStatus> answer = (await Stamp(a.Id) ?? await Stamp(b.Id)) != null ? new GatewayRateLimitedException("429")
        : new RefundStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = id, GatewayStatus = "FAILED", AcquirerReferenceNumber = null };
      return answer;
    };
    await StampOthers(a.Id, b.Id);

    (await rigA.WatchTick(null, rigB.Wallet)).Should().BeTrue();

    var (stampA, stampB) = (await Stamp(a.Id), await Stamp(b.Id));
    (stampA == null).Should().NotBe(stampB == null, "exactly one was read at the gateway and stamped; the other was deferred when the budget ran out and never stamped");
    var deferred = stampA == null ? a.Id : b.Id; var read = stampA == null ? b.Id : a.Id;

    rigA.Pacer = null; rigA.Gateway.RefundStatusAnswer = id => Task.FromResult<Result<RefundStatus>>(new RefundStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = id, GatewayStatus = "FAILED", AcquirerReferenceNumber = null });
    await using var db = pg.Context();
    var watch = new LateSettlementWatchRepository(db, NullLogger<LateSettlementWatchRepository>.Instance);
    var order = (await watch.RecentlyReturnedWithdrawalIds(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow, 100000)).Get().Where(x => x == a.Id || x == b.Id).ToArray();
    order.Should().Equal([deferred, read], "the deferred one is first next tick");
  }

  // (3) never-looked-at work older than a day is as visible as work looked at long ago: the falling-behind WARNING covers it, and stays quiet when nothing is old
  [LocalPostgresFact]
  public async Task Rr5_3_the_falling_behind_warning_also_covers_a_never_looked_at_withdrawal_older_than_a_day()
  {
    var (rig, p, card, _, _) = await UnknownLiveRefund();
    await using (var db0 = pg.Context())
    {
      await db0.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.LateSettledAt, DateTime.UtcNow.AddDays(-2)));
      var all = (await new LateSettlementWatchRepository(db0, NullLogger<LateSettlementWatchRepository>.Instance)
        .RecentlyReturnedWithdrawalIds(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow, 100000)).Get();
      // everything else in this shared database was looked at a moment ago: only ours was never looked at
      (await new LateSettlementWatchRepository(db0, NullLogger<LateSettlementWatchRepository>.Instance).MarkChecked(all.Where(x => x != p.Id).ToArray(), DateTime.UtcNow)).IsSuccess().Should().BeTrue();
    }
    var seen = new CapturedWarnings();
    await using (var db = pg.Context())
      (await new LateSettlementWatchRepository(db, seen.Logger<LateSettlementWatchRepository>()).RecentlyReturnedWithdrawalIds(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow, 100000)).IsSuccess().Should().BeTrue();
    seen.Lines.Should().Contain(x => x.Contains("falling behind"), "a never-looked-at withdrawal eligible for two days");

    await using (var db1 = pg.Context())
      (await new LateSettlementWatchRepository(db1, NullLogger<LateSettlementWatchRepository>.Instance).MarkChecked([p.Id], DateTime.UtcNow)).IsSuccess().Should().BeTrue();
    var quiet = new CapturedWarnings();
    await using (var db2 = pg.Context())
      (await new LateSettlementWatchRepository(db2, quiet.Logger<LateSettlementWatchRepository>()).RecentlyReturnedWithdrawalIds(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow, 100000)).IsSuccess().Should().BeTrue();
    quiet.Lines.Should().NotContain(x => x.Contains("falling behind"), "everything was looked at a moment ago");
  }

  // (4) the held method is on the admin leg response (never on a customer's): reload of a hold, a release, and a legacy hold without one
  [LocalPostgresFact]
  public async Task Rr5_4_the_admin_leg_response_carries_the_declared_method_of_a_hold_and_nothing_else_does()
  {
    var (rig, p, card, paynow, _) = await Mixed();
    (await StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: Reason)).IsSuccess().Should().BeTrue();
    (await Start(rig, p.Id, paynow.Id, "admin-2")).IsSuccess().Should().BeTrue();

    var now = await rig.Read(p.Id);
    now.Legs.Single(l => l.Id == card.Id).ToRes(includePayoutDiagnostics: true).HandHoldPaidVia.Should().Be("paynow", "a reload of the hold shows its method");
    now.Legs.Single(l => l.Id == paynow.Id).ToRes(includePayoutDiagnostics: true).HandHoldPaidVia.Should().Be("paynow");
    now.Legs.Single(l => l.Id == card.Id).ToRes().HandHoldPaidVia.Should().BeNull("a customer never sees it");

    (await Release(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).ToRes(includePayoutDiagnostics: true).HandHoldPaidVia.Should().BeNull("no hold, no method");

    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.HandHoldPaidVia, (string?)null));
    var legacy = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id);
    (legacy.HandHeld, legacy.ToRes(includePayoutDiagnostics: true).HandHoldPaidVia).Should().Be((true, null), "a hold made before the method was stored: null, the server decides");
  }

  // follow-up 7 support: the stored card-money decision of a hold is on the admin leg response (only while held, never on a customer's)
  [LocalPostgresFact]
  public async Task Fu7_the_admin_leg_response_carries_the_stored_card_money_decision_of_a_hold()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    (await Start(rig, p.Id, paynow.Id, "admin-2")).IsSuccess().Should().BeTrue();   // a plain PayNow part
    var cardRig = await NewRig(); var c = await cardRig.Card(30);
    cardRig.Settings = new WithdrawalSettingsRecord { CardRefundEnabled = false, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };
    var q = (await cardRig.TryCreate(null, (c, 30))).Get(); var leg = q.Legs.Single();
    (await Start(cardRig, q.Id, leg.Id, "owner-1", owner: true)).IsSuccess().Should().BeTrue();   // a PayNow part funded by card money

    (await cardRig.Read(q.Id)).Legs.Single().ToRes(includePayoutDiagnostics: true).HandHoldCardMoney.Should().Be(true);
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).ToRes(includePayoutDiagnostics: true).HandHoldCardMoney.Should().Be(false);
    (await cardRig.Read(q.Id)).Legs.Single().ToRes().HandHoldCardMoney.Should().BeNull("a customer never sees it");
    // on the wire: the customer's serialized leg has no value (null or absent), the admin's carries true
    var customerJson = JsonSerializer.SerializeToElement((await cardRig.Read(q.Id)).Legs.Single().ToRes(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
    (!customerJson.TryGetProperty("handHoldCardMoney", out var onWire) || onWire.ValueKind == JsonValueKind.Null).Should().BeTrue("the serialized customer response never carries it");
    JsonSerializer.SerializeToElement((await cardRig.Read(q.Id)).Legs.Single().ToRes(includePayoutDiagnostics: true), new JsonSerializerOptions(JsonSerializerDefaults.Web))
      .GetProperty("handHoldCardMoney").GetBoolean().Should().BeTrue("the admin's serialized leg carries it");
    // a hold on a CARD-rail part (paid as a card refund by hand) has no stored decision: null, never a guess
    var (rig3, p3, card3, _, _) = await Mixed();
    (await Start(rig3, p3.Id, card3.Id)).IsSuccess().Should().BeTrue();
    (await rig3.Read(p3.Id)).Legs.Single(l => l.Id == card3.Id).ToRes(includePayoutDiagnostics: true).HandHoldCardMoney.Should().BeNull("a card-rail hold stores no card-money decision");

    (await Release(cardRig, q.Id, leg.Id, "owner-1")).IsSuccess().Should().BeTrue();
    (await cardRig.Read(q.Id)).Legs.Single().ToRes(includePayoutDiagnostics: true).HandHoldCardMoney.Should().BeNull("released: no hold, no decision");

    (await Start(cardRig, q.Id, leg.Id, "owner-1", owner: true)).IsSuccess().Should().BeTrue();
    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == leg.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.HandHoldCardMoney, (bool?)null));
    var legacy = (await cardRig.Read(q.Id)).Legs.Single();
    (legacy.HandHeld, legacy.ToRes(includePayoutDiagnostics: true).HandHoldCardMoney).Should().Be((true, null), "a legacy hold without the stored decision: null");
  }

  // a single-source card withdrawal whose refund FAILED and went back to the wallet: the watch re-reads that refund at the gateway (a paced read)
  private async Task<(Rig Rig, WithdrawalPrincipal P)> ReturnedCardWithdrawal()
  {
    var rig = await NewRig();
    await rig.Card(30);
    var p = await rig.CreateSource(Visa, 30m);
    await rig.ApproveOk(p.Id);
    await rig.FailCard(p.Id, 1);
    (await rig.Read(p.Id)).Legs.Single().Status.Should().Be(WithdrawalLegStatus.ReturnedToWallet);
    return (rig, p);
  }

  // ================================================================ follow-up batch after pay by hand went ON

  private async Task<WithdrawalRefundFragment> HandFragment(Rig rig, WithdrawalPrincipal p, WithdrawalLeg card, string suffix, string? refundId, RefundFragmentStatus status = RefundFragmentStatus.Created)
  {
    var slice = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).Slices.Single();
    var fragment = new WithdrawalRefundFragment
    {
      Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = slice.PaymentId!.Value, PaymentIntentId = slice.PaymentIntentId!, AirwallexRefundId = refundId,
      RequestId = WithdrawalLegService.HandFragmentPrefix + card.Id.ToString("N") + suffix, Amount = card.Net, Status = status, CreatedAt = DateTime.UtcNow, SettledAt = null, GatewayStatus = null,
    };
    await using var db = pg.Context();
    (await new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance).CreateMany([fragment])).IsSuccess().Should().BeTrue();
    return fragment;
  }

  private async Task<DateTime?> FragmentStamp(Guid fragmentId)
  {
    await using var db = pg.Context();
    return await db.WithdrawalRefunds.AsNoTracking().Where(r => r.Id == fragmentId).Select(r => r.LateWatchCheckedAt).SingleAsync();
  }

  // follow-up 1: the attempt the gateway proved dead is compared by its whole state, not by its ids: the transfer status moving after the proof refuses the submit
  [LocalPostgresFact]
  public async Task Fu1_an_attempt_whose_transfer_status_moved_between_the_proof_and_the_lock_is_refused_and_keeps_the_hold()
  {
    var rig = await NewRig(); var n = await rig.PayNow(30); var p = await rig.Create((n, 30));
    await rig.ApproveOk(p.Id); rig.Later(Day);
    var leg = (await rig.Read(p.Id)).Legs.Single(); var transfer = LegGateway.TransferId(leg.GetRequestId());
    rig.Gateway.PayoutStatuses[leg.GetRequestId()] = Payout(PayoutOutcome.Failed, transfer, "FAILED");
    (await Start(rig, p.Id, leg.Id)).IsSuccess().Should().BeTrue();
    var books = await Ledger(rig.Wallet);

    var probe = rig.ProbeNextLegLock(pause: true);
    var submit = Task.Run(() => Submit(rig, p.Id, leg.Id, Pay("paynow")));
    await probe.Reached.Task;
    await using (var db = pg.Context())
      (await db.WithdrawalLegs.Where(l => l.Id == leg.Id).ExecuteUpdateAsync(s => s.SetProperty(l => l.GatewayStatus, "MOVED_AFTER_THE_PROOF"))).Should().Be(1);
    probe.Release();

    Code(await submit).Should().Be("leg_changed");
    (await rig.Read(p.Id)).Legs.Single().HandHeld.Should().BeTrue();
    (await Ledger(rig.Wallet)).Should().Be(books);
  }

  // follow-up 1: the part's OWN refund fragment is part of the evidence: its status moving after the read refuses the cash-out Start and holds nothing
  [LocalPostgresFact]
  public async Task Fu1_the_own_refund_fragment_moving_after_the_read_refuses_the_cash_out_start_and_holds_nothing()
  {
    var (rig, p, card, _, _) = await Mixed();
    await rig.ApproveOk(p.Id);
    var leg = (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id); var original = LegGateway.RefundId(leg.GetRequestId());
    rig.Later(Day); rig.Gateway.ConfirmFailedRefund(original);
    var probe = rig.ProbeNextLegLock(pause: true);
    var start = Task.Run(() => StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: Reason));
    await probe.Reached.Task.WaitAsync(TimeSpan.FromSeconds(120));
    await using (var db = pg.Context())
      (await db.WithdrawalRefunds.Where(r => r.WithdrawalId == p.Id && r.RequestId == leg.Refund!.RequestId).ExecuteUpdateAsync(x => x.SetProperty(r => r.Status, (byte)RefundFragmentStatus.Settled))).Should().Be(1);   // the STATUS only: amount and ids unchanged
    probe.Release();

    Code(await start).Should().Be("hand_pay_evidence_changed");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandHeld.Should().BeFalse("nothing was held");
  }

  // follow-up 1: the lot ownership of the checked card payment is part of the evidence: a lot reclassified after the read refuses the Start and holds nothing
  [LocalPostgresFact]
  public async Task Fu1_lot_ownership_that_moved_after_the_read_refuses_the_start_and_holds_nothing()
  {
    var (rig, p, card, _, _) = await Mixed();
    var probe = rig.ProbeNextLegLock(pause: true);
    var start = Task.Run(() => StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: Reason));
    await probe.Reached.Task.WaitAsync(TimeSpan.FromSeconds(120));
    await using (var db = pg.Context())
      (await db.WalletLots.Where(l => l.WalletId == rig.Wallet && l.PaymentId != null).ExecuteUpdateAsync(s => s.SetProperty(l => l.Source, (short)3))).Should().BeGreaterThan(0);
    probe.Release();

    Code(await start).Should().Be("hand_pay_evidence_changed");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandHeld.Should().BeFalse("nothing was held");
  }

  // follow-up 1: a return candidate of the wallet that appeared AFTER the wallet's returns were probed was never read for a settled refund: refused, nothing held
  [LocalPostgresFact]
  public async Task Fu1_a_return_candidate_that_appeared_after_the_probe_refuses_the_start_and_holds_nothing()
  {
    var (rig, p, card, _, _) = await Mixed();
    var probe = rig.ProbeNextLegLock(pause: true);
    var start = Task.Run(() => StartVia(rig, p.Id, card.Id, "paynow", owner: true, ack: true, note: Reason));
    await probe.Reached.Task.WaitAsync(TimeSpan.FromSeconds(120));
    await rig.Card(10);
    var p2 = await rig.CreateSource(Visa, 10m);
    await rig.ApproveOk(p2.Id);
    await rig.FailCard(p2.Id, 1);
    probe.Release();

    Code(await start).Should().Be("hand_pay_evidence_changed");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).HandHeld.Should().BeFalse("nothing was held");
  }

  // follow-up 2: every evidence refusal of a submit says the same words (do not pay again, keep the receipt) and keeps the hold, writing nothing else
  private async Task KeptWithTheNotice(Rig rig, WithdrawalPrincipal p, WithdrawalLeg leg, Result<WithdrawalPrincipal> refused, string code)
  {
    Code(refused).Should().Be(code);
    refused.FailureOrDefault()!.Message.Should().Contain("Do not pay again").And.Contain("Keep the receipt");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == leg.Id).HandHeld.Should().BeTrue("the hold is kept");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().BeEmpty("nothing else was written");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegHandPayReleased)).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task Fu2_refund_not_found_keeps_the_hold_and_says_do_not_pay_again()
  {
    var (rig, p, card, _, _) = await Mixed();
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundStatuses["rfd_fu2_gone"] = new RefundStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null, AcquirerReferenceNumber = null };
    await KeptWithTheNotice(rig, p, card, await Submit(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_fu2_gone")), "refund_not_found");
  }

  [LocalPostgresFact]
  public async Task Fu2_refund_unverified_keeps_the_hold_and_says_do_not_pay_again()
  {
    var (rig, p, card, _, _) = await Mixed();
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    rig.Gateway.RefundStatusAnswer = _ => Task.FromResult<Result<RefundStatus>>(new TimeoutException("synthetic gateway timeout"));
    await KeptWithTheNotice(rig, p, card, await Submit(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_fu2_down")), "refund_unverified");
  }

  [LocalPostgresFact]
  public async Task Fu2_leg_not_payable_keeps_the_hold_and_says_do_not_pay_again()
  {
    var (rig, p, card, _, _) = await Mixed();
    (await Start(rig, p.Id, card.Id)).IsSuccess().Should().BeTrue();
    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.PostSettlementFailure, true));
    await KeptWithTheNotice(rig, p, card, await Submit(rig, p.Id, card.Id, Pay("card_manual_refund", refund: "rfd_fu2_any")), "leg_not_payable");
  }

  [LocalPostgresFact]
  public async Task Fu2_card_money_unverified_keeps_the_hold_and_says_do_not_pay_again()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    (await Start(rig, p.Id, paynow.Id)).IsSuccess().Should().BeTrue();
    await using (var db = pg.Context())
      await db.WithdrawalLegs.Where(l => l.Id == paynow.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.HandHoldCardMoney, (bool?)null));   // an older hold: decided fresh at the submit
    rig.PiecesLoadFails = true;                                                                                                         // ... and the wallet's pieces cannot be read
    await KeptWithTheNotice(rig, p, paynow, await Submit(rig, p.Id, paynow.Id, Pay("paynow")), "card_money_unverified");
  }

  // follow-up 2: an OWNER may record the receipt of a hold another admin took (the holder is away): audited with who acted, in which role and for whom; recorded ONCE;
  // a plain admin still may not
  [LocalPostgresFact]
  public async Task Fu2_an_owner_records_the_receipt_of_a_hold_another_admin_took_and_it_is_audited_for_the_holder()
  {
    var (rig, p, _, paynow, _) = await Mixed();
    (await StartVia(rig, p.Id, paynow.Id, "paynow", admin: "admin-1")).IsSuccess().Should().BeTrue();

    Code(await Submit(rig, p.Id, paynow.Id, Pay("paynow"), admin: "admin-2")).Should().Be("hand_hold_held");
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().BeEmpty("the plain admin recorded nothing");
    (await Submit(rig, p.Id, paynow.Id, Pay("paynow", owner: true), admin: "owner-1")).IsSuccess().Should().BeTrue();

    var row = (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Single();
    (row.ActorId, Details(row)["recordedForHolder"], Details(row)["actorRole"]).Should().Be(("owner-1", "admin-1", "owner"));
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == paynow.Id).Status.Should().Be(WithdrawalLegStatus.Completed);

    // recorded once: the same receipt again (by the owner, or by the original holder) is refused and adds nothing
    var books = await Ledger(rig.Wallet);
    (await Submit(rig, p.Id, paynow.Id, Pay("paynow", owner: true), admin: "owner-1")).IsFailure().Should().BeTrue();
    (await Submit(rig, p.Id, paynow.Id, Pay("paynow"), admin: "admin-1")).IsFailure().Should().BeTrue();
    (await Audit(p.Id, AdminAuditTypes.WithdrawalLegPaidByHand)).Should().HaveCount(1, "recorded exactly once");
    (await Ledger(rig.Wallet)).Should().Be(books);
  }

  // follow-up 3: a reconcile that called the gateway for nothing is no look: it stays unstamped (first next tick, visible in the age warning); one that read is stamped
  [LocalPostgresFact]
  public async Task Fu3_a_reconcile_that_read_nothing_at_the_gateway_is_not_stamped_as_a_look()
  {
    var (rig, p, card, _, fund) = await Mixed();
    var fragment = await HandFragment(rig, p, card, "", refundId: null);   // eligible for the watch, but there is nothing to read yet
    await StampOthers(p.Id);

    (await rig.WatchTick()).Should().BeTrue();
    (await Stamp(p.Id)).Should().BeNull("nothing was read at the gateway: that is no look");

    await using (var db = pg.Context())
      await db.WithdrawalRefunds.Where(r => r.Id == fragment.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.AirwallexRefundId, "rfd_fu3"));
    rig.Gateway.RefundStatuses["rfd_fu3"] = Refund("rfd_fu3", fund.Intent, card.Net, PayoutOutcome.InFlight, "PENDING", null);
    (await rig.WatchTick()).Should().BeTrue();
    (await Stamp(p.Id)).Should().NotBeNull("a real read of the gateway is a look");
  }

  // follow-up 3: fragment by fragment: the one read is stamped, the one whose read hit the budget and the one never reached keep their old stamp
  [LocalPostgresFact]
  public async Task Fu3_hand_refund_fragments_deferred_by_the_gateway_budget_keep_their_stamp()
  {
    var (rig, p, card, _, fund) = await Mixed();
    var a = await HandFragment(rig, p, card, "", "rfd_fu3_a");
    var b = await HandFragment(rig, p, card, "-1", "rfd_fu3_b");
    var c = await HandFragment(rig, p, card, "-2", "rfd_fu3_c");
    await StampOthers(p.Id);
    var pacing = new GatewayPacing { Spacing = TimeSpan.Zero, MaxRetries = 1, BaseBackoff = TimeSpan.Zero, StopWhenExhausted = true };
    rig.Pacer = new GatewayCallPacer(pacing, (_, _) => Task.CompletedTask);
    // the first read is answered; from then on Airwallex answers 429
    var answered = 0;
    rig.Gateway.RefundStatusAnswer = id => Interlocked.Increment(ref answered) == 1
      ? Task.FromResult<Result<RefundStatus>>(new RefundStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = id, GatewayStatus = "PENDING", AcquirerReferenceNumber = null })
      : Task.FromResult<Result<RefundStatus>>(new GatewayRateLimitedException("429"));

    (await rig.WatchTick()).Should().BeTrue();

    var stamps = new[] { await FragmentStamp(a.Id), await FragmentStamp(b.Id), await FragmentStamp(c.Id) };
    stamps.Count(s => s != null).Should().Be(1, "only the fragment that was really read is stamped");
    (await Stamp(p.Id)).Should().BeNull("the withdrawal ran out of budget: it is not stamped either");
  }

  // follow-up 4: a candidate that is only PARKED (an open late settlement, a card leg still moving) has the age of its incident, never MinValue: the falling-behind warning sees it
  [LocalPostgresFact]
  public async Task Fu4_a_parked_only_candidate_never_looked_at_is_covered_by_the_age_warning()
  {
    var (rig, p, card, _, _) = await Mixed();
    await using (var db0 = pg.Context())
    {
      await db0.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.Status, (byte)WithdrawalLegStatus.Failed).SetProperty(l => l.LateSettledAt, DateTime.UtcNow.AddDays(-2)));
      var all = (await new LateSettlementWatchRepository(db0, NullLogger<LateSettlementWatchRepository>.Instance)
        .RecentlyReturnedWithdrawalIds(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow, 100000)).Get();
      all.Should().Contain(p.Id, "a card leg still failing next to an open late settlement is a parked-only candidate");
      (await new LateSettlementWatchRepository(db0, NullLogger<LateSettlementWatchRepository>.Instance).MarkChecked(all.Where(x => x != p.Id).ToArray(), DateTime.UtcNow)).IsSuccess().Should().BeTrue();
    }
    var seen = new CapturedWarnings();
    await using (var db = pg.Context())
      (await new LateSettlementWatchRepository(db, seen.Logger<LateSettlementWatchRepository>()).RecentlyReturnedWithdrawalIds(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow, 100000)).IsSuccess().Should().BeTrue();
    seen.Lines.Should().Contain(x => x.Contains("falling behind"), "a parked-only withdrawal never looked at, eligible for two days");

    await using (var db1 = pg.Context())
      (await new LateSettlementWatchRepository(db1, NullLogger<LateSettlementWatchRepository>.Instance).MarkChecked([p.Id], DateTime.UtcNow)).IsSuccess().Should().BeTrue();
    var quiet = new CapturedWarnings();
    await using (var db2 = pg.Context())
      (await new LateSettlementWatchRepository(db2, quiet.Logger<LateSettlementWatchRepository>()).RecentlyReturnedWithdrawalIds(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow, 100000)).IsSuccess().Should().BeTrue();
    quiet.Lines.Should().NotContain(x => x.Contains("falling behind"), "looked at a moment ago");
  }

  // follow-up 4: hand-refund fragments are read before they are grouped: hitting that bound says so
  [LocalPostgresFact]
  public async Task Fu4_the_hand_refund_read_cap_logs_a_warning_when_it_is_hit()
  {
    var (rig, p, card, _, _) = await Mixed();
    await HandFragment(rig, p, card, "", "rfd_fu4_a");
    await HandFragment(rig, p, card, "-1", "rfd_fu4_b");
    var seen = new CapturedWarnings();
    await using (var db = pg.Context())
      (await new LateSettlementWatchRepository(db, seen.Logger<LateSettlementWatchRepository>()) { HandFragmentCap = 1 }
        .RecentlyReturnedWithdrawalIds(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow, 100000)).IsSuccess().Should().BeTrue();
    seen.Lines.Should().Contain(x => x.Contains("hand-refund fragments"));
  }

  // ---- round 2 of #162 (review): pacing belongs to the watch only; verified return attempts bound on every Start; honest observation stamps; telemetry; finance debit

  private static GatewayCallPacer Giveup() =>
    new(new GatewayPacing { Spacing = TimeSpan.Zero, MaxRetries = 1, BaseBackoff = TimeSpan.Zero, StopWhenExhausted = true }, (_, _) => Task.CompletedTask);

  private async Task<(Rig Rig, WithdrawalPrincipal P)> ProcessingCardWithdrawal()
  {
    var rig = await NewRig();
    await rig.Card(30);
    var p = await rig.CreateSource(Visa, 30m);
    await rig.ApproveOk(p.Id);
    (await rig.Read(p.Id)).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Processing);
    return (rig, p);
  }

  // BLOCKER: the pacer of the DI scope must not touch an ordinary reconcile (API request, auto reconcile): no pacing, no deferral, the strike counts exactly as on main
  [LocalPostgresFact]
  public async Task Fu3_an_ordinary_reconcile_is_not_paced_or_deferred_even_when_the_scope_holds_a_pacer()
  {
    var (rig, p) = await ProcessingCardWithdrawal();
    var pacer = Giveup(); rig.Pacer = pacer;
    rig.Gateway.RefundStatusAnswer = _ => Task.FromResult<Result<RefundStatus>>(new GatewayRateLimitedException("429"));
    var before = (await rig.Read(p.Id)).Legs.Single().Payout!.ReconcileAttempts;

    await rig.Run(s => s.Reconcile(p.Id));

    (pacer.GatewayCalls, pacer.Exhausted).Should().Be((0, false), "a read outside the watch never goes through the pacer");
    (await rig.Read(p.Id)).Legs.Single().Payout!.ReconcileAttempts.Should().Be(before + 1, "an unanswered read is a strike, as on main");
  }

  // the SAME read inside the watch is metered; when the budget is spent it is deferred work: no strike, no state change
  [LocalPostgresFact]
  public async Task Fu3_a_reconcile_read_the_watch_budget_gave_up_on_is_deferred_and_never_a_strike()
  {
    var (rig, p) = await ProcessingCardWithdrawal();
    var pacer = Giveup(); rig.Pacer = pacer;
    rig.Gateway.RefundStatusAnswer = _ => Task.FromResult<Result<RefundStatus>>(new GatewayRateLimitedException("429"));
    var before = (await rig.Read(p.Id)).Legs.Single();

    using (WatchMetering.Begin())
      await rig.Run(s => s.Reconcile(p.Id));

    pacer.Exhausted.Should().BeTrue("the watch's budget gave up");
    var after = (await rig.Read(p.Id)).Legs.Single();
    (after.Status, after.Payout!.ReconcileAttempts).Should().Be((before.Status, before.Payout!.ReconcileAttempts), "deferred: no strike, no state change");
  }

  // FIX FIRST 1: the return attempts the Start probe verified are bound on EVERY Start path (a plain PayNow part here): one that moved before the lock refuses, nothing held
  [LocalPostgresFact]
  public async Task Fu1_a_verified_return_attempt_that_moved_before_the_lock_refuses_a_plain_start_and_holds_nothing()
  {
    var rig = await NewRig();
    await rig.Card(30);
    var returned = await rig.CreateSource(Visa, 30m);
    await rig.ApproveOk(returned.Id);
    await rig.FailCard(returned.Id, 1);
    var n = await rig.PayNow(20); var p = await rig.Create((n, 20)); var paynow = p.Legs.Single();
    var probe = rig.ProbeNextLegLock(pause: true);
    var start = Task.Run(() => Start(rig, p.Id, paynow.Id));
    await probe.Reached.Task.WaitAsync(TimeSpan.FromSeconds(120));
    await using (var db = pg.Context())
      (await db.WithdrawalLegs.Where(l => l.WithdrawalId == returned.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.Attempt, l => l.Attempt + 1))).Should().BeGreaterThan(0);
    probe.Release();

    Code(await start).Should().Be("hand_pay_evidence_changed");
    (await rig.Read(p.Id)).Legs.Single().HandHeld.Should().BeFalse("nothing was held");
  }

  // review of #162, round 2 (item 1): the evidence is built from the rows the PROBE read, so an attempt that moves WHILE the gateway answers is a different fact than the one verified
  [LocalPostgresFact]
  public async Task Fu1_a_return_attempt_that_moves_during_its_own_verification_refuses_the_start_and_holds_nothing()
  {
    var rig = await NewRig();
    await rig.Card(30);
    var returned = await rig.CreateSource(Visa, 30m);
    await rig.ApproveOk(returned.Id);
    await rig.FailCard(returned.Id, 1);
    var n = await rig.PayNow(20); var p = await rig.Create((n, 20)); var paynow = p.Legs.Single();
    var moved = 0;
    rig.Gateway.RefundStatusAnswer = async id =>
    {
      await using var db = pg.Context();
      moved += await db.WithdrawalLegs.Where(l => l.WithdrawalId == returned.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.Attempt, l => l.Attempt + 1));
      return new RefundStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = id, GatewayStatus = "FAILED", AcquirerReferenceNumber = null };
    };

    Code(await Start(rig, p.Id, paynow.Id)).Should().Be("hand_pay_evidence_changed");
    moved.Should().BeGreaterThan(0);
    (await rig.Read(p.Id)).Legs.Single().HandHeld.Should().BeFalse("nothing was held");
  }

  // the status of a verified return attempt alone is bound too (the amount and attempt are unchanged)
  [LocalPostgresFact]
  public async Task Fu1_a_status_only_move_of_a_verified_return_attempt_refuses_the_start_and_holds_nothing()
  {
    var rig = await NewRig();
    await rig.Card(30);
    var returned = await rig.CreateSource(Visa, 30m);
    await rig.ApproveOk(returned.Id);
    await rig.FailCard(returned.Id, 1);
    var n = await rig.PayNow(20); var p = await rig.Create((n, 20)); var paynow = p.Legs.Single();
    var probe = rig.ProbeNextLegLock(pause: true);
    var start = Task.Run(() => Start(rig, p.Id, paynow.Id));
    await probe.Reached.Task.WaitAsync(TimeSpan.FromSeconds(120));
    await using (var db = pg.Context())
      (await db.WithdrawalLegs.Where(l => l.WithdrawalId == returned.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.Status, (byte)WithdrawalLegStatus.Cancelled))).Should().Be(1);
    probe.Release();

    Code(await start).Should().Be("hand_pay_evidence_changed");
    (await rig.Read(p.Id)).Legs.Single().HandHeld.Should().BeFalse("nothing was held");
  }

  // FIX FIRST 3: the authoritative observation of a settled FAILED hand refund is metered too: when it is deferred, nothing is stamped as looked at
  [LocalPostgresFact]
  public async Task Fu3_a_hand_refund_whose_authoritative_observation_was_deferred_is_not_stamped()
  {
    var (rig, p, card, _, _) = await Mixed();
    var fragment = await HandFragment(rig, p, card, "", "rfd_fu3_late", RefundFragmentStatus.Failed);
    await StampOthers(p.Id);
    rig.Pacer = Giveup();
    var calls = 0;
    // the fragment's own read says SETTLED; the second read (the one before the incident is raised) hits the gateway's 429
    rig.Gateway.RefundStatusAnswer = id => Task.FromResult<Result<RefundStatus>>(Interlocked.Increment(ref calls) == 1
      ? new RefundStatus { Outcome = PayoutOutcome.Settled, ConfirmationNumber = id, GatewayStatus = "SETTLED", AcquirerReferenceNumber = null }
      : new GatewayRateLimitedException("429"));

    (await rig.WatchTick()).Should().BeTrue();

    (await FragmentStamp(fragment.Id)).Should().BeNull("its authoritative observation was deferred: not looked at");
    (await Stamp(p.Id)).Should().BeNull("and the withdrawal is not stamped either");
    (await rig.Read(p.Id)).Legs.Single(l => l.Id == card.Id).LateSettlementOpen.Should().BeFalse("nothing was raised from a deferred read");
  }

  // FIX FIRST 4: the age of a parked-only candidate feeds the WARNING only; who is picked is exactly what it was (a parked-only one never outranks one with a time)
  [LocalPostgresFact]
  public async Task Fu4_a_parked_only_candidates_age_does_not_change_the_pick_order()
  {
    var (rigA, a) = await ReturnedCardWithdrawal();
    var (rigB, p, card, _, _) = await Mixed();
    await using (var db0 = pg.Context())
    {
      await db0.WithdrawalLegs.Where(l => l.WithdrawalId == a.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.ReturnedAt, DateTime.UtcNow.AddHours(-3)));
      await db0.WithdrawalLegs.Where(l => l.Id == card.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.Status, (byte)WithdrawalLegStatus.Failed).SetProperty(l => l.LateSettledAt, DateTime.UtcNow));
    }
    await StampOthers(a.Id, p.Id);
    await using var db = pg.Context();
    var order = (await new LateSettlementWatchRepository(db, NullLogger<LateSettlementWatchRepository>.Instance)
      .RecentlyReturnedWithdrawalIds(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow, 100000)).Get().Where(x => x == a.Id || x == p.Id).ToArray();
    order.Should().Equal([a.Id, p.Id], "the one with its own time comes first; the parked-only one keeps no priority time");
  }

  // FIX FIRST 4: a group that holds MORE than its cap before it is cut says so (the pre-cap size, not the capped rows)
  [LocalPostgresFact]
  public async Task Fu4_a_group_larger_than_its_cap_is_reported_before_the_cut()
  {
    var (rig1, p1, card1, _, _) = await Mixed(); var (rig2, p2, card2, _, _) = await Mixed();
    await HandFragment(rig1, p1, card1, "", "rfd_fu4_g1");
    await HandFragment(rig2, p2, card2, "", "rfd_fu4_g2");
    var seen = new CapturedWarnings();
    await using (var db = pg.Context())
      (await new LateSettlementWatchRepository(db, seen.Logger<LateSettlementWatchRepository>()) { GroupLimit = 1 }
        .RecentlyReturnedWithdrawalIds(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow, 100000)).IsSuccess().Should().BeTrue();
    seen.Lines.Should().Contain(x => x.Contains("hand-refunds") && x.Contains("before the cut"));
  }

  // FIX FIRST 4: an open hand refund that has lived longer than a week is visible (eligibility unchanged: it is still watched)
  [LocalPostgresFact]
  public async Task Fu4_a_long_open_hand_refund_is_reported_and_still_watched()
  {
    var (rig, p, card, _, _) = await Mixed();
    var fragment = await HandFragment(rig, p, card, "", "rfd_fu4_old");
    await using (var db0 = pg.Context())
      await db0.WithdrawalRefunds.Where(r => r.Id == fragment.Id).ExecuteUpdateAsync(x => x.SetProperty(r => r.CreatedAt, DateTime.UtcNow.AddDays(-8)));
    var seen = new CapturedWarnings();
    await using (var db = pg.Context())
    {
      var listed = await new LateSettlementWatchRepository(db, seen.Logger<LateSettlementWatchRepository>()).RecentlyReturnedWithdrawalIds(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow, 100000);
      listed.Get().Should().Contain(p.Id, "still watched");
    }
    seen.Lines.Should().Contain(x => x.Contains("still open after more than 7 days"));
  }

  // FIX FIRST 5: finance's REAL wallet debit (the admin transfer out) runs before the resolve; the exact debit, the available balance and the payout and fee rows are asserted
  [LocalPostgresFact]
  public async Task Fu5_the_foreign_loss_is_debited_by_finance_then_resolved_and_the_withdrawal_completes_with_exact_rows()
  {
    var rig = await NewRig();
    var card = await rig.Card(30); var paynow = await rig.PayNow(20); await rig.PayNow(10);   // 10 more is usable: room for the 5 finance debits
    var p = await rig.Create((card, 30), (paynow, 20));
    var cardLeg = p.Legs.Single(l => l.Rail == WithdrawalLegRail.Card); var paynowLeg = p.Legs.Single(l => l.Rail == WithdrawalLegRail.PayNow);
    (await StartVia(rig, p.Id, cardLeg.Id, "paynow", owner: true, ack: true, note: Reason)).IsSuccess().Should().BeTrue();
    (await Webhook(rig, RefundEvent("refund.settled", "rfd_fu5_foreign", card.Intent!, "SETTLED", 5m))).IsSuccess().Should().BeTrue();
    var (row, frozen) = await Loss(rig, "rfd_fu5_foreign");
    frozen.Should().BeTrue();
    (await kit.Books(rig.Wallet)).Wallet.Usable.Should().Be(10m);

    await using (var db = pg.Context())
    {
      var manager = new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance, db, Options.Create(new AppOption { WalletPiecesEnabled = true }));
      var admin = new Domain.Admin.AdminService(kit.Wallets(db), kit.Txs(db), LegLiveKit.Generator, manager, AdminAuditKit.Log(db, rig.Actor));
      (await admin.TransferOut(rig.User, 5m, "foreign refund of 5 debited by finance")).IsSuccess().Should().BeTrue();
    }
    var afterDebit = await kit.Books(rig.Wallet);
    afterDebit.Wallet.Usable.Should().Be(5m, "10 usable less the exact 5 debited");
    afterDebit.Rows.Where(t => t.TransactionType == (short)Domain.Transaction.TransactionType.Transfer).Select(t => t.Amount).Should().Equal(5m);
    await kit.AssertInvariant(rig.Wallet);

    Code(await Submit(rig, p.Id, cardLeg.Id, Pay("paynow", Reason, true, owner: true))).Should().Be(PieceReason.FundingFrozen);
    await using (var db = pg.Context())
      (await new FundingLossRepository(db, NullLogger<FundingLossRepository>.Instance).Resolve(row!.Id, "finance", "debited from the wallet")).IsSuccess().Should().BeTrue();
    (await Submit(rig, p.Id, cardLeg.Id, Pay("paynow", Reason, true, owner: true))).IsSuccess().Should().BeTrue();
    (await Start(rig, p.Id, paynowLeg.Id)).IsSuccess().Should().BeTrue();
    (await Submit(rig, p.Id, paynowLeg.Id, Pay("paynow"))).IsSuccess().Should().BeTrue();

    var done = await rig.Read(p.Id);
    done.Status.Status.Should().Be(WithdrawStatus.Completed);
    var books = await Ledger(rig.Wallet);
    (books.Completes, books.Net).Should().Be((1, p.Legs.Sum(l => l.Net)), "one payout row for exactly what was paid out");
    books.Fee.Should().Be(p.Legs.Sum(l => l.Fee));
    var end = await kit.Books(rig.Wallet);
    (end.Wallet.Usable, end.Wallet.WithdrawReserve).Should().Be((5m, 0m), "available balance is what finance left, nothing stuck in reserve");
    await kit.AssertInvariant(rig.Wallet);
  }

  private async Task<DateTime?> Stamp(Guid withdrawal)
  {
    await using var db = pg.Context();
    return await db.Withdrawals.AsNoTracking().Where(w => w.Id == withdrawal).Select(w => w.LateWatchCheckedAt).SingleAsync();
  }

  // everything else in the shared database was looked at a moment ago, so only the given withdrawals are in play for the order
  private async Task StampOthers(params Guid[] mine)
  {
    await using var db = pg.Context();
    var repo = new LateSettlementWatchRepository(db, NullLogger<LateSettlementWatchRepository>.Instance);
    var all = (await repo.RecentlyReturnedWithdrawalIds(DateTime.UtcNow - WithdrawalLegService.LateWatchWindow, 100000)).Get();
    (await repo.MarkChecked(all.Where(x => !mine.Contains(x)).ToArray(), DateTime.UtcNow)).IsSuccess().Should().BeTrue();
  }

  private sealed class CapturedWarnings
  {
    public List<string> Lines { get; } = [];
    public Microsoft.Extensions.Logging.ILogger<T> Logger<T>() => new Capture<T>(Lines);
    private sealed class Capture<T>(List<string> lines) : Microsoft.Extensions.Logging.ILogger<T>
    {
      public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
      public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
      public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
      { if (logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning) lock (lines) lines.Add(formatter(state, exception)); }
    }
  }
}
