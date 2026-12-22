using Domain.Exceptions;
using Domain.Withdrawal;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// The legacy (Flow=Legacy, CardRefund) refund pool holds CARD payments only, on real Postgres: card / googlepay /
// applepay count; PayNow and a payment with no recorded method do not. Create, Approve and the admin preview share
// the one filter (WithdrawalService.ComputePool). Synthetic rows only; the gateway is a fake.
public partial class LegacyWithdrawalLiveTests
{
  // a wallet funded by every kind of top-up, oldest first: PayNow 40, no method 15, card 20, Google Pay 10, Apple Pay 5
  private static async Task<(string PayNow, string None, string Card, string GPay, string APay)> MixedWallet(Rig rig) =>
    (await rig.Topup(40, "pay_now"), await rig.Topup(15, null), await rig.Topup(20, "card"),
      await rig.Topup(10, "googlepay"), await rig.Topup(5, "applepay"));

  [LocalPostgresFact]
  public async Task The_pool_holds_card_and_wallet_payments_only()
  {
    var rig = await NewRig();
    await MixedWallet(rig);
    rig.UseListing();
    var (svc, db) = rig.Build();
    await using var _ = db;

    (await svc.RefundablePool(rig.User)).Get().Should().Be(35m, "card 20 + Google Pay 10 + Apple Pay 5; PayNow 40 and the no-method 15 are out");
  }

  [LocalPostgresFact]
  public async Task Create_card_refund_is_sized_against_the_card_pool_only()
  {
    var rig = await NewRig();
    await MixedWallet(rig); // usable 90, card pool 35
    rig.UseListing();

    // net of 40 is 39: the pool WAS 90 with PayNow counted; it is 35 now, so the user is refused (steered to PayNow)
    var refused = await rig.Run(s => s.Create(rig.User, new WithdrawalRecord { Amount = 40, Method = WithdrawalMethod.CardRefund, PayNowNumber = null }));
    var error = refused.FailureOrDefault().Should().BeOfType<InsufficientRefundablePoolException>().Subject;
    (error.Required, error.Available).Should().Be((39m, 35m));
    (await rig.Books()).Should().Be((90m, 0m), "a refused request reserves nothing");

    // 30 fits the card pool (net 29.25)
    var ok = await rig.CreateCard(30);
    (await rig.Books()).Should().Be((60m, 30m));
    ok.Status.Status.Should().Be(WithdrawStatus.Pending);
  }

  [LocalPostgresFact]
  public async Task Paynow_mode_decides_by_the_money_the_cards_cannot_take()
  {
    var rig = await NewRig();
    await MixedWallet(rig); // usable 90: PayNow 40, no method 15 (young: may be card money), card 20 + Google Pay 10 + Apple Pay 5
    rig.UseListing();

    // FallbackOnly: the cards take 35 and the young no-method 15 may be card money: only the PayNow 40 is PayNow-able
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    var tooMuch = await rig.CreatePayNow(50);
    tooMuch.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("PayNow can carry up to SGD 40.00");
    (await rig.CreatePayNow(40)).IsSuccess().Should().BeTrue();

    // Disabled: refused whatever the wallet holds; Enabled: accepted
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.Disabled };
    (await rig.CreatePayNow(20)).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("disabled");
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.Enabled };
    (await rig.CreatePayNow(20)).IsSuccess().Should().BeTrue();
  }

  // card 100 + PayNow 5 in FallbackOnly: the whole 105 used to be PayNow-able (any pool shorter than the request opened it)
  [LocalPostgresFact]
  public async Task Fallback_only_paynow_may_take_the_non_card_part_and_not_the_card_money()
  {
    var rig = await NewRig();
    await rig.Topup(100, "card");
    await rig.Topup(5, "pay_now");
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();

    var all = await rig.CreatePayNow(105);
    all.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("PayNow can carry up to SGD 5.00");
    (await rig.Books()).Should().Be((105m, 0m), "a refused request reserves nothing");

    (await rig.CreatePayNow(5)).IsSuccess().Should().BeTrue();
    (await rig.Books()).Should().Be((100m, 5m));
    // the card money is still there for a card refund
    (await rig.CreateCard(40)).Status.Status.Should().Be(WithdrawStatus.Pending);
  }

  [LocalPostgresFact]
  public async Task Fallback_only_blocks_recent_unknown_method_money_and_frees_it_when_old_or_out_of_the_window()
  {
    var rig = await NewRig();
    var recent = await rig.Topup(60, null);
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();

    // recent NULL method: may be card money, blocked (the pieces engine's rule)
    (await rig.CreatePayNow(60)).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("PayNow can carry up to SGD 0.00");

    // 178 days old: inside the 180 day pool window but past the 177 day card rail, so it may go PayNow
    await rig.Execute($"UPDATE \"Payments\" SET \"CreatedAt\" = {DateTime.UtcNow.AddDays(-178)} WHERE \"ExternalReference\" = {recent}");
    (await rig.CreatePayNow(30)).IsSuccess().Should().BeTrue();

    // a card top-up past the 180 day window is not in the pool at all: PayNow-able
    var oldCard = await rig.Topup(40, "card");
    await rig.Execute($"UPDATE \"Payments\" SET \"CreatedAt\" = {DateTime.UtcNow.AddDays(-200)} WHERE \"ExternalReference\" = {oldCard}");
    (await rig.CreatePayNow(40)).IsSuccess().Should().BeTrue();
  }

  // review M1 of #141: a card refund that is Pending (no fragments yet) did not shrink the pool, though its money already left Usable
  [LocalPostgresFact]
  public async Task Fallback_only_counts_card_refunds_that_are_pending_or_processing()
  {
    var rig = await NewRig();
    await rig.Topup(100, "card");
    await rig.Topup(20, "pay_now");
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();
    var card = await rig.CreateCard(60); // net 58.50 (fee 1.50); usable 60 left, the pool still says 100

    // Pending: cards can still take 100 - 58.50 = 41.50 of the 60, so 18.50 is PayNow-able
    (await rig.CreatePayNow(19)).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("PayNow can carry up to SGD 18.50");

    // Processing (fragments planned, refunds at the gateway): the pool itself shrank by 58.50 — the same room, counted once
    Rig.Ok(await rig.Run(s => s.Approve(card.Id)));
    (await rig.Read(card.Id)).Status.Status.Should().Be(WithdrawStatus.Processing);
    (await rig.CreatePayNow(19)).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("PayNow can carry up to SGD 18.50");
    (await rig.CreatePayNow(18.5m)).IsSuccess().Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task Approve_of_a_pending_paynow_rechecks_the_rule_and_leaves_the_money_reserved()
  {
    var rig = await NewRig();
    await rig.Topup(100, "card");
    var id = await rig.Seed(60, WithdrawalMethod.PayNow); // created when the rule did not exist, or while the cards had less to take
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();

    var refused = await rig.Run(s => s.Approve(id));

    refused.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("PayNow can no longer carry this amount");
    rig.Gateway.PayoutCalls.Should().BeEmpty("nothing is sent");
    (await rig.Read(id)).Status.Status.Should().Be(WithdrawStatus.Pending);
    (await rig.Books()).Should().Be((40m, 60m), "the money stays reserved");

    // Enabled is not rechecked: the same withdrawal is approved
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.Enabled };
    Rig.Ok(await rig.Run(s => s.Approve(id)));
    rig.Gateway.PayoutCalls.Should().ContainSingle();
  }

  // CodeRabbit on #145: a refund window shorter than the card rail must not hide young unknown money from the rule
  [LocalPostgresFact]
  public async Task Fallback_only_counts_young_unknown_money_even_when_the_refund_window_is_shorter_than_the_card_rail()
  {
    var rig = await NewRig();
    var recent = await rig.Topup(60, null);
    await rig.Execute($"UPDATE \"Payments\" SET \"CreatedAt\" = {DateTime.UtcNow.AddDays(-10)} WHERE \"ExternalReference\" = {recent}");
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();
    var request = new WithdrawalRecord { Amount = 60, Method = WithdrawalMethod.PayNow, PayNowNumber = "+65-91234567", PayeeName = "Jane Tan" };

    // refund window 5 days: the 10 day old payment is outside the pool's window but inside the 177 day card rail
    var refused = await rig.Run(s => s.Create(rig.User, request, 5));

    refused.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("PayNow can carry up to SGD 0.00");
  }

  [LocalPostgresFact]
  public async Task Approve_of_a_paynow_the_cards_cannot_take_passes_the_recheck_and_a_redrive_is_never_rechecked()
  {
    var rig = await NewRig();
    await rig.Topup(20, "card");
    await rig.Topup(80, "pay_now");
    var id = await rig.Seed(60, WithdrawalMethod.PayNow); // room: 100 - 20 = 80 >= 60
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();
    rig.Gateway.PayoutBehavior = _ => new HttpRequestException("synthetic timeout");

    (await rig.Run(s => s.Approve(id))).IsFailure().Should().BeTrue();
    (await rig.Read(id)).Status.Status.Should().Be(WithdrawStatus.Processing, "the first send was claimed");

    // a fresh check would now refuse (the cards could take 520 of the 100 the wallet holds), but a re-drive resends an approved payout
    await rig.Uncredited(500, "card");
    rig.Gateway.PayoutBehavior = null;
    Rig.Ok(await rig.Run(s => s.Approve(id)));
    rig.Gateway.PayoutCalls.Should().HaveCount(2);
    rig.Gateway.PayoutCalls.Select(p => p.RequestId).Distinct().Should().ContainSingle("same attempt, same request id");
  }

  [LocalPostgresFact]
  public async Task Approve_plans_card_payments_only_and_the_preview_is_that_plan()
  {
    var rig = await NewRig();
    var (paynow, none, card, gpay, _) = await MixedWallet(rig);
    var w = await rig.CreateCard(30); // net 29.25: card 20 + Google Pay 9.25, though PayNow 40 and the no-method 15 are older
    rig.UseListing();

    var preview = (await Preview(rig, w.Id)).Get();
    preview.Fragments.Select(f => (f.Payment.PaymentIntentId, f.Amount)).Should().Equal((card, 20m), (gpay, 9.25m));

    Rig.Ok(await rig.Run(s => s.Approve(w.Id)));

    (await rig.Fragments(w.Id)).Select(f => (f.PaymentIntentId, f.Amount)).Should().Equal(preview.Fragments.Select(f => (f.Payment.PaymentIntentId, f.Amount)));
    rig.Gateway.RefundCalls.Select(r => r.PaymentIntentId).Should().Equal(card, gpay).And.NotContain([paynow, none]);
  }

  [LocalPostgresFact]
  public async Task Approve_returns_to_pending_when_the_card_pool_no_longer_covers_the_amount()
  {
    var rig = await NewRig();
    await rig.Topup(100, "pay_now");
    await rig.Topup(100, null);
    var id = await rig.Seed(60, WithdrawalMethod.CardRefund); // stored by an older zinc, when PayNow counted as card
    rig.UseListing();

    var preview = (await Preview(rig, id)).FailureOrDefault().Should().BeOfType<InsufficientRefundablePoolException>().Subject;
    var approve = (await rig.Run(s => s.Approve(id))).FailureOrDefault().Should().BeOfType<InsufficientRefundablePoolException>().Subject;

    (approve.Required, approve.Available, approve.Message).Should().Be((preview.Required, preview.Available, preview.Message));
    approve.Available.Should().Be(0m);
    (await rig.Read(id)).Status.Status.Should().Be(WithdrawStatus.Pending, "the existing short-pool path returns the claim");
    (await rig.Fragments(id)).Should().BeEmpty();
    rig.Gateway.RefundCalls.Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task Redrive_of_a_withdrawal_planned_before_the_change_sends_its_stored_fragments_unchanged()
  {
    var rig = await NewRig();
    var paynow = await rig.Topup(60, "pay_now");
    var id = await rig.Seed(40, WithdrawalMethod.CardRefund);
    rig.UseListing();
    // as an older zinc would have left it: claimed (Processing, attempt 1) with its fragment already planned on the PayNow payment
    await rig.Execute($"UPDATE \"Withdrawals\" SET \"Status\" = {(byte)WithdrawStatus.Processing}, \"PayoutAttempt\" = 1, \"PayoutRequestedAt\" = {DateTime.UtcNow}, \"Fee\" = 1 WHERE \"Id\" = {id}");
    await rig.PlanFragment(id, paynow, 39m, $"{id}-1-0");

    var redrive = await rig.Run(s => s.Approve(id));

    Rig.Ok(redrive);
    rig.Gateway.RefundCalls.Should().ContainSingle().Which.Should().Match<RefundRequest>(r => r.PaymentIntentId == paynow && r.Amount == 39m && r.RequestId == $"{id}-1-0");
    (await rig.Fragments(id)).Should().ContainSingle("a re-drive never re-plans");
  }
}
