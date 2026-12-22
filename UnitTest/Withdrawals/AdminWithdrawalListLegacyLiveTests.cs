using App.Modules.Withdrawals.API.V1;
using App.Modules.Withdrawals.Data;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// The admin list for OLD-STYLE (legacy) withdrawals on real Postgres: the card(s) a Pending back-to-card refund would
// hit (database estimate, no gateway) and its 180-day window; a PayNow one has none. Synthetic rows only.
public partial class LegacyWithdrawalLiveTests
{
  [LocalPostgresFact]
  public async Task Admin_list_shows_the_cards_a_pending_card_refund_would_hit_and_its_window()
  {
    var rig = await NewRig();
    var old = await rig.Card(20);
    var mid = await rig.Card(30);
    await rig.Card(25);
    await rig.Backdate(old, 176);
    await rig.Backdate(mid, 100);
    var w = await rig.CreateCard(60);
    await rig.PayNowDeposit(40);
    var pn = Rig.Ok(await rig.CreatePayNow(15));

    await using var db = postgres.Context();
    var page = await new AdminWithdrawalListReader(db, new AdminWithdrawalListLiveTests.NoFee()).List(new WithdrawalSearch { UserId = rig.User, Limit = 50 }, null, 180, CancellationToken.None);
    var rows = page.Rows.Select(r => r.ToRes(177, 180, DateTime.UtcNow)).ToDictionary(r => r.Principal.Id);

    var card = rows[w.Id];
    card.Principal.Flow.Should().Be("Legacy");
    card.PlannedCards.Select(c => (c.Amount, c.Card!.Brand)).Should().Equal((20m, "visa"), (30m, "visa"), (10m, "visa"));
    card.PlannedCards.Select(c => c.Source).Should().OnlyContain(s => s == "card");
    (card.Deadline!.Basis, card.Deadline.DaysLeft, card.Deadline.Urgent).Should().Be(("legacy", 4, true));
    card.Flags.Should().Equal("card_window_urgent");
    card.Legs.Should().BeEmpty();
    (card.Fee, card.Net).Should().Be((null, null), "an old-style fee is set at approval");

    var payNow = rows[pn.Id];
    payNow.PlannedCards.Should().BeEmpty();
    payNow.Deadline.Should().BeNull();
    payNow.Principal.PayeeName.Should().Be("Jane Tan");
  }

  // Z3: the plan is filled to the NET (Approve refunds amount - fee) and a card that refused money is not offered it again
  [LocalPostgresFact]
  public async Task Admin_list_plan_fills_to_the_net_and_skips_what_a_card_refused()
  {
    var rig = await NewRig();
    var old = await rig.Card(20);
    var mid = await rig.Card(30);
    await rig.Card(25);
    await rig.Backdate(old, 176);
    await rig.Backdate(mid, 100);
    var w = await rig.CreateCard(60);

    async Task<AdminWithdrawalListRowRes> Row(decimal fee)
    {
      await using var db = postgres.Context();
      var page = await new AdminWithdrawalListReader(db, new AdminWithdrawalListLiveTests.NoFee(fee)).List(new WithdrawalSearch { UserId = rig.User, Limit = 50 }, null, 180, CancellationToken.None);
      return page.Rows.Single(r => r.Withdrawal.Principal.Id == w.Id).ToRes(177, 180, DateTime.UtcNow);
    }

    (await Row(5m)).PlannedCards.Select(c => c.Amount).Should().Equal(20m, 30m, 5m);
    (await Row(5m)).PlannedCards.Sum(c => c.Amount).Should().Be(55m, "the net, not the gross 60");

    // the oldest card refused S$20 earlier: it is not offered again
    await using (var db = postgres.Context())
    {
      var intent = await db.Payments.Where(p => p.WalletId == rig.Wallet).OrderBy(p => p.CreatedAt).Select(p => p.ExternalReference).FirstAsync();
      db.CardRefundRefusals.Add(new CardRefundRefusalData
      {
        Id = Guid.NewGuid(), PaymentIntentId = intent!, PaymentId = Guid.NewGuid(), WalletId = rig.Wallet, WithdrawalId = Guid.NewGuid(),
        FragmentId = Guid.NewGuid(), Amount = 20m, ReturnedAmount = 20m, GatewayRefundId = "rf_test", ProvenAt = DateTime.UtcNow, Source = "admin",
      });
      await db.SaveChangesAsync();
    }
    (await Row(5m)).PlannedCards.Select(c => c.Amount).Should().Equal(30m, 25m);
  }
}
