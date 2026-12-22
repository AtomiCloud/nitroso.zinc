using Domain.Exceptions;
using Domain.Withdrawal;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// The legacy (Flow=Legacy, CardRefund) refund pool holds CARD payments only, on real Postgres: card / googlepay /
// applepay count; PayNow and a payment with no recorded method do not. Create, Approve and the admin preview share
// the one filter (WithdrawalService.ComputePool). Synthetic rows only; the gateway is a fake.
public partial class LegacyWithdrawalLiveTests
{
  // a wallet funded by every kind of top-up, oldest first: PayNow 40, no method 15, card 20, Google Pay 10, Apple Pay (stored as card) 5
  private static async Task<(string PayNow, string None, string Card, string GPay, string APay)> MixedWallet(Rig rig) =>
    (await rig.Topup(40, "pay_now"), await rig.Topup(15, null), await rig.Topup(20, "card"),
      await rig.Topup(10, "googlepay"), await rig.Topup(5, "card"));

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
    await rig.Backdate(recent, 178);
    (await rig.CreatePayNow(30)).IsSuccess().Should().BeTrue();

    // a card top-up past the 180 day window is not in the pool at all: PayNow-able
    var oldCard = await rig.Topup(40, "card");
    await rig.Backdate(oldCard, 200);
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

    // Pending: the whole 60 (fee included) is card money that left; cards can still take 100 - 60 = 40 of the 60, so 20 is PayNow-able
    (await rig.CreatePayNow(21)).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("PayNow can carry up to SGD 20.00");

    // Processing (fragments planned, refunds at the gateway): the pool itself shrank by 58.50 and the 1.50 fee is still held — the same room, counted once
    Rig.Ok(await rig.Run(s => s.Approve(card.Id)));
    (await rig.Read(card.Id)).Status.Status.Should().Be(WithdrawStatus.Processing);
    (await rig.CreatePayNow(21)).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("PayNow can carry up to SGD 20.00");
    (await rig.CreatePayNow(20)).IsSuccess().Should().BeTrue();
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
    await rig.Backdate(recent, 10);
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();
    var request = new WithdrawalRecord { Amount = 60, Method = WithdrawalMethod.PayNow, PayNowNumber = "+65-91234567", PayeeName = "Jane Tan" };

    // refund window 5 days: the 10 day old payment is outside the pool's window but inside the 177 day card rail
    var refused = await rig.Run(s => s.Create(rig.User, request, 5));

    refused.FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("PayNow can carry up to SGD 0.00");
  }

  // review M3 of #145: the promo exclusion at create (plain Usable would make PayNow 50 look like non-card room)
  [LocalPostgresFact]
  public async Task Fallback_only_never_treats_promotional_credit_as_money_the_cards_cannot_take()
  {
    var rig = await NewRig();
    await rig.Topup(100, "card");
    await rig.Promo(50);
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();

    (await rig.CreatePayNow(50)).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("PayNow can carry up to SGD 0.00");
    (await rig.RunAny(s => s.PayNowRoom(rig.User))).Get().Should().Be(0m);
  }

  // ... and at approve
  [LocalPostgresFact]
  public async Task Approve_never_treats_promotional_credit_as_money_the_cards_cannot_take()
  {
    var rig = await NewRig();
    await rig.Topup(100, "card");
    await rig.Promo(50);
    var id = await rig.Seed(50, WithdrawalMethod.PayNow);
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();

    (await rig.Run(s => s.Approve(id))).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("PayNow can no longer carry this amount");
    rig.Gateway.PayoutCalls.Should().BeEmpty();
  }

  // review M2: unknown-method money that was spent must not block real PayNow money (the pieces engine blocks only what is still held)
  [LocalPostgresFact]
  public async Task Fallback_only_counts_only_unknown_money_that_is_still_held()
  {
    var rig = await NewRig();
    await rig.Topup(500, null);
    await rig.Outflow(500); // spent
    await rig.Topup(100, "pay_now");
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();

    (await rig.CreatePayNow(100)).IsSuccess().Should().BeTrue("the no-method 500 is gone; the PayNow 100 is not card money");
  }

  // review L3: what the cards "can still take" is capped by what the wallet holds, unconfirmed money is its own sentence
  [LocalPostgresFact]
  public async Task The_refusal_message_separates_card_money_from_money_whose_method_is_not_confirmed()
  {
    var rig = await NewRig();
    await rig.Topup(100, "card");
    await rig.Topup(60, null);
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();

    var message = (await rig.CreatePayNow(160)).FailureOrDefault()!.Message;

    message.Should().Contain("PayNow can carry up to SGD 0.00")
      .And.Contain("Card refunds can still take SGD 100.00 of it")
      .And.Contain("SGD 60.00 comes from top-ups whose payment method is not confirmed yet");
  }

  // review L4: a card refund parked for a person still holds its reserve and its share of the pool
  [LocalPostgresFact]
  public async Task Fallback_only_counts_a_card_refund_waiting_for_manual_intervention()
  {
    var rig = await NewRig();
    await rig.Topup(100, "card");
    await rig.Topup(20, "pay_now");
    var card = await rig.CreateCard(100); // net 97.50 + fee 2.50, usable 20 left
    await rig.Execute($"UPDATE \"Withdrawals\" SET \"Status\" = {(byte)WithdrawStatus.RequireManualIntervention} WHERE \"Id\" = {card.Id}");
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    rig.UseListing();

    (await rig.CreatePayNow(21)).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>().Which.Message.Should().Contain("PayNow can carry up to SGD 20.00");
    (await rig.CreatePayNow(20)).IsSuccess().Should().BeTrue();
  }

  // review H2: GET Withdrawal/refundable exposes the exact room create checks
  [LocalPostgresFact]
  public async Task The_paynow_room_is_what_create_accepts_in_every_mode()
  {
    var rig = await NewRig();
    await rig.Topup(100, "card");
    await rig.Topup(5, "pay_now");
    await rig.Promo(10);
    rig.UseListing();

    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    (await rig.RunAny(s => s.PayNowRoom(rig.User))).Get().Should().Be(5m);
    (await rig.CreatePayNow(5.01m)).IsFailure().Should().BeTrue();
    // Enabled: the usable money that is not promotional credit; Disabled: nothing
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.Enabled };
    (await rig.RunAny(s => s.PayNowRoom(rig.User))).Get().Should().Be(105m);
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.Disabled };
    (await rig.RunAny(s => s.PayNowRoom(rig.User))).Get().Should().Be(0m);

    var json = System.Text.Json.JsonSerializer.SerializeToElement(new App.Modules.Withdrawals.API.V1.RefundablePoolRes(100m, 180, 0m, 5m),
      new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
    json.GetProperty("payNowRoom").GetDecimal().Should().Be(5m);
  }

  // review M1: a card refund created while approve is reading the gateway must be seen with the usable money that left for it
  [LocalPostgresFact]
  public async Task Approve_sees_a_card_refund_created_during_its_gateway_reads()
  {
    var rig = await NewRig();
    await rig.Topup(150, "card");
    var id = await rig.Seed(50, WithdrawalMethod.PayNow); // room 0 for it already; the point is the pair of reads below
    // an Enabled-era request that fits, then the rule turns on and a card refund lands during the pool's gateway reads
    rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
    var landed = false;
    rig.Gateway.ListRefundsAnswer = async intent =>
    {
      if (!landed)
      {
        landed = true;
        rig.Settings = rig.Settings with { PayNowMode = PayNowMode.Enabled };
        Rig.Ok(await rig.Run(s => s.Create(rig.User, new WithdrawalRecord { Amount = 100, Method = WithdrawalMethod.CardRefund, PayNowNumber = null })));
        rig.Settings = rig.Settings with { PayNowMode = PayNowMode.FallbackOnly };
      }
      return rig.Listing(intent);
    };

    (await rig.Run(s => s.Approve(id))).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    rig.Gateway.PayoutCalls.Should().BeEmpty();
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

    // money leaves the wallet (a spend): a fresh check would now refuse (room 100 - 60 - 20 = 20 < 60), but a re-drive resends an approved payout
    await rig.Outflow(40);
    (await rig.Books()).Should().Be((0m, 60m));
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
