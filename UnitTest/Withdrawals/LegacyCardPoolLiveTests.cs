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
  public async Task Paynow_mode_decides_by_the_card_pool_only()
  {
    var rig = await NewRig();
    await MixedWallet(rig); // usable 90, card pool 35
    rig.UseListing();

    // FallbackOnly: 50 > card pool 35, so the card rail cannot carry it and PayNow is the way (it was refused while PayNow counted as card)
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    (await rig.CreatePayNow(50)).IsSuccess().Should().BeTrue();
    // 30 <= card pool 35: the card rail can carry it, so PayNow is refused as before
    var covered = await rig.CreatePayNow(30);
    covered.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("fallback");

    // Disabled: refused whatever the pool; Enabled: accepted whatever the pool
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.Disabled };
    (await rig.CreatePayNow(20)).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("disabled");
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.Enabled };
    (await rig.CreatePayNow(20)).IsSuccess().Should().BeTrue();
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
