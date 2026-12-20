using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// "Back to card" (source key "card") on real Postgres, through the real repositories and
// services: ONE choice over every card source. The amount is split oldest piece first, one card
// leg per payment, and every leg refunds ONLY its own payment's intent (never merged, never
// sent to another payment). Opt-in with ZINC_TEST_POSTGRES_BIN; synthetic rows only, no gateway.
public class AllCardsSourceLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  private const string All = WithdrawalSources.AllCardsKey;

  [LocalPostgresFact]
  public async Task Plain_card_and_two_Google_Pay_payments_are_S15_back_to_card_and_S8_refunds_each_payment_its_own_part()
  {
    var rig = await NewRig();
    var a = await rig.Card(5m, last4: "0008", fingerprint: "fp_plain");
    var b1 = await rig.Card(5m, method: "googlepay", last4: "2267", fingerprint: "tok_2267");
    var b2 = await rig.Card(5m, method: "googlepay", last4: "1041", fingerprint: "tok_1041");

    var view = await rig.Sources();
    view.AllCards.Should().NotBeNull();
    (view.AllCards!.Key, view.AllCards.Kind, view.AllCards.Available, view.AllCards.TopUpCount)
      .Should().Be((All, WithdrawalSourceKind.Card, 15m, 3));
    view.AllCards.Card.Should().Be(new PieceCard(null, null));
    view.Sources.Select(s => s.Key).Should().Equal("card:fp_plain", "wallet:googlepay:visa", "paynow");

    // the quote shows the breakdown BEFORE confirm: oldest payment first, each labelled
    var (_, pieces, db) = rig.Build();
    WithdrawalQuote quote;
    await using (db) quote = (await pieces.QuoteSource(rig.User, All, 8m, true)).Get();
    quote.Source.Should().Be(new WithdrawalSource(All, WithdrawalSourceKind.Card, new PieceCard(null, null)));
    quote.PayNowLeg.Should().BeNull();
    quote.CardLegs.Select(l => (l.LotId, l.Gross, l.Via, l.PaymentId)).Should().Equal(
      (a.Lot, 5m, (string?)null, a.Payment), (b1.Lot, 3m, "googlepay", b1.Payment));
    quote.CardLegs.Should().OnlyContain(l => l.RefundUntil == l.PieceCreatedAt.AddDays(177));
    // fee (2.5% here) newest leg first; legs add up to the totals
    (quote.TotalGross, quote.TotalFee, quote.TotalNet).Should().Be((8m, 0.20m, 7.80m));
    quote.CardLegs.Select(l => (l.Fee, l.Net)).Should().Equal((0m, 5m), (0.20m, 2.80m));

    var p = await rig.CreateSource(All, 8m);
    var read = await rig.Read(p.Id);
    read.Source.Should().Be(new WithdrawalSource(All, WithdrawalSourceKind.Card, new PieceCard(null, null)));
    read.Legs.Select(l => (l.Rail, l.Slices.Single().LotId, l.Slices.Single().PaymentIntentId, l.Gross, l.Net, l.CardVia)).Should().Equal(
      (WithdrawalLegRail.Card, a.Lot, a.Intent, 5m, 5m, (string?)null),
      (WithdrawalLegRail.Card, b1.Lot, b1.Intent, 3m, 2.80m, "googlepay"));
    read.Legs[0].Card.Should().Be(new PieceCard("visa", "0008"));
    await kit.AssertInvariant(rig.Wallet);

    await rig.ApproveOk(p.Id);
    rig.Gateway.RefundCalls.Select(r => (r.PaymentIntentId, r.Amount)).Should().Equal(new[] { (a.Intent!, 5m), (b1.Intent!, 2.80m) },
      "one refund per payment, each against its OWN intent, never merged");
    (await rig.Sources()).AllCards!.Available.Should().Be(7m);
    await kit.AssertInvariant(rig.Wallet);
    _ = b2;
  }

  [LocalPostgresFact]
  public async Task A_piece_past_its_card_deadline_is_left_out_and_goes_to_PayNow()
  {
    var rig = await NewRig();
    var old = await rig.Card(5m, fingerprint: "fp_old");
    var fresh = await rig.Card(4m, method: "googlepay", fingerprint: "tok_new");
    await using (var raw = pg.Context())
      await raw.Database.ExecuteSqlInterpolatedAsync(
        $"UPDATE \"WalletLots\" SET \"CreatedAt\" = {DateTime.UtcNow.AddDays(-178)} WHERE \"Id\" = {old.Lot}");

    var view = await rig.Sources();
    view.AllCards!.Available.Should().Be(4m, "the too-old piece cannot be refunded to its card any more");
    view.Sources.Single(s => s.Key == WithdrawalSource.PayNowKey).Available.Should().Be(5m);
    view.Sources.Single(s => s.Key == WithdrawalSource.PayNowKey).Reasons.Should().Equal(PieceReason.TooOld);

    var over = await rig.TryCreateSource(All, 5m);
    over.IsFailure().Should().BeTrue();
    ((Domain.Exceptions.WithdrawalPiecesException)over.FailureOrDefault()!).Code.Should().Be(PiecesProblem.AmountExceedsAvailable);

    var p = await rig.CreateSource(All, 4m);
    (await rig.Read(p.Id)).Legs.Select(l => l.Slices.Single().LotId).Should().Equal(fresh.Lot);
    await rig.ApproveOk(p.Id);
    rig.Gateway.RefundCalls.Select(r => r.PaymentIntentId).Should().Equal(fresh.Intent);
    await kit.AssertInvariant(rig.Wallet);
  }

  [LocalPostgresFact]
  public async Task PayNow_and_the_per_card_keys_still_quote_and_create()
  {
    var rig = await NewRig();
    var a = await rig.Card(5m, fingerprint: "fp_one");
    var b = await rig.Card(6m, last4: "0008", fingerprint: "fp_two");
    await rig.PayNow(3m);

    var one = await rig.CreateSource("card:fp_two", 4m);
    (await rig.Read(one.Id)).Legs.Select(l => (l.Slices.Single().PaymentIntentId, l.Gross)).Should().Equal((b.Intent, 4m));
    (await rig.Read(one.Id)).Source!.Key.Should().Be("card:fp_two");

    var pn = await rig.CreateSource(WithdrawalSource.PayNowKey, 3m);
    (await rig.Read(pn.Id)).Legs.Select(l => (l.Rail, l.Gross)).Should().Equal((WithdrawalLegRail.PayNow, 3m));

    var view = await rig.Sources();
    view.AllCards!.Available.Should().Be(7m);
    view.Sources.Select(s => (s.Key, s.Available)).Should().Equal(("card:fp_one", 5m), ("card:fp_two", 2m), ("paynow", 0m));
    await kit.AssertInvariant(rig.Wallet);
    _ = a;
  }

  [LocalPostgresFact]
  public async Task With_no_card_money_back_to_card_is_zero_and_refused()
  {
    var rig = await NewRig();
    await rig.PayNow(5m);
    var view = await rig.Sources();
    (view.AllCards!.Available, view.AllCards.TopUpCount, view.AllCards.AvailableUntil).Should().Be((0m, 0, (DateTime?)null));
    var r = await rig.TryCreateSource(All, 1m);
    ((Domain.Exceptions.WithdrawalPiecesException)r.FailureOrDefault()!).Code.Should().Be(PiecesProblem.SourceNotFound);
  }
}
