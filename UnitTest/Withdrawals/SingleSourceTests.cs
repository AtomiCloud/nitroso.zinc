using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Transaction;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals;

// Contract v2.0 (single-source withdrawals), owner-style worked examples on the
// fake-edge harness: the REAL WithdrawalLegService / WithdrawalPiecesService /
// quoter / LotEngine; only gateways, sync and repositories are in-memory. Every
// step asserts the pieces still equal the wallet numbers. Synthetic data only.
public class SingleSourceTests
{
  private const string Fp = "card:fp_A";

  private static string Code<T>(Result<T> r) =>
    r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject.Code;

  private static async Task FailCard(LegWorld w, WithdrawalPrincipal p, int legNo, bool proven = true)
  {
    var leg = w.Now_(p.Id).Legs.Single(l => l.LegNo == legNo);
    var refundId = LegGateway.RefundId(leg.GetRequestId());
    if (proven) w.Gateway.ConfirmFailedRefund(refundId);
    await w.Ok(w.Svc.ObserveRefund(p.Id, legNo, leg.Attempt, refundId, PayoutOutcome.Failed, "FAILED"));
  }

  private static (decimal Usable, decimal Reserve) Wallet(LegWorld w) => (w.State.Balance.Usable, w.State.Balance.WithdrawReserve);

  private static decimal PieceSum(LegWorld w, Func<WalletLot, decimal> container) => w.State.Lots.Sum(container);

  private static void Exact(LegWorld w)
  {
    w.AssertPieces();
    PieceSum(w, l => l.Usable).Should().Be(w.State.Balance.Usable);
    PieceSum(w, l => l.WithdrawReserve).Should().Be(w.State.Balance.WithdrawReserve);
  }

  // ------------------------------------------------------------------ sources

  [Fact]
  public async Task One_card_paid_twice_is_one_source_and_withdraws_as_two_card_legs_oldest_first()
  {
    var w = new LegWorld(x => x.Card(1, 20m, ageDays: 10, fingerprint: "fp_A").Card(2, 30m, ageDays: 2, fingerprint: "fp_A"));
    var sources = await w.Sources();
    sources.Sources.Select(s => (s.Key, s.Kind, s.Available)).Should().Equal(
      (Fp, WithdrawalSourceKind.Card, 50m), ("paynow", WithdrawalSourceKind.PayNow, 0m));
    sources.Sources[0].AvailableUntil.Should().Be(Now.AddDays(-10).AddDays(177), "the oldest part turns PayNow first");

    var quote = (await w.TryQuoteSource(Fp, 40m)).Get();
    quote.Source.Should().Be(new WithdrawalSource(Fp, WithdrawalSourceKind.Card, new PieceCard("visa", "4242")));
    quote.PayNowLeg.Should().BeNull();
    quote.NeedsPayNowDetails.Should().BeFalse();
    quote.CardLegs.Select(l => (l.LotId, l.Gross, l.Fee, l.Net)).Should().Equal(
      (Id(1), 20m, 0m, 20m), (Id(2), 20m, 1.00m, 19.00m)); // oldest first; the fee comes off the newest leg
    (quote.TotalGross, quote.TotalFee, quote.TotalNet).Should().Be((40m, 1.00m, 39.00m));

    var p = await w.CreateSource(Fp, 40m);
    p.Source!.Key.Should().Be(Fp);
    p.Legs.Select(l => (l.LegNo, l.Rail, l.Slices.Single().LotId, l.Gross, l.Net)).Should().Equal(
      (1, WithdrawalLegRail.Card, Id(1), 20m, 20m), (2, WithdrawalLegRail.Card, Id(2), 20m, 19m));
    p.Record.PayeeName.Should().BeNull("a card source takes no PayNow details");
    Wallet(w).Should().Be((10m, 40m));
    (w.Lot(1).Usable, w.Lot(2).Usable).Should().Be((0m, 10m));

    await w.Ok(w.Approve(p.Id));
    w.Gateway.RefundCalls.Select(r => (r.PaymentIntentId, r.Amount)).Should().Equal(("int_1", 20m), ("int_2", 19m));
    await w.Settle(p, 1);
    await w.Settle(p, 2);
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Completed);
    (w.Sum(TransactionType.WithdrawComplete), w.Sum(TransactionType.WithdrawFee)).Should().Be((39m, 1m));
    Wallet(w).Should().Be((10m, 0m));
    Exact(w);
  }

  [Fact]
  public async Task Card_source_reports_the_first_and_last_top_up_of_its_one_piece()
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 4, fingerprint: "fp_A"));
    var card = (await w.Sources()).Sources.First(s => s.Key == Fp);
    card.FirstTopUpAt.Should().Be(Now.AddDays(-4));
    card.LastTopUpAt.Should().Be(Now.AddDays(-4));
  }

  [Fact]
  public async Task Card_source_reports_the_earliest_and_latest_top_up_across_several_days_and_ignores_other_cards()
  {
    var w = new LegWorld(x => x.Card(1, 10m, ageDays: 3, fingerprint: "fp_A").Card(2, 20m, ageDays: 40, fingerprint: "fp_A")
      .Card(3, 5m, ageDays: 9, fingerprint: "fp_A").Card(4, 7m, ageDays: 100, fingerprint: "fp_B").PayNow(5, 6m, ageDays: 200));
    var sources = (await w.Sources()).Sources;
    var a = sources.Single(s => s.Key == Fp);
    (a.FirstTopUpAt, a.LastTopUpAt).Should().Be((Now.AddDays(-40), Now.AddDays(-3)), "only fp_A pieces count, PayNow money never does");
    var b = sources.Single(s => s.Key == "card:fp_B");
    (b.FirstTopUpAt, b.LastTopUpAt).Should().Be((Now.AddDays(-100), Now.AddDays(-100)));
  }

  [Fact]
  public async Task A_fully_spent_card_piece_no_longer_counts_towards_the_top_up_dates()
  {
    var w = new LegWorld(x => x.Card(1, 20m, ageDays: 10, fingerprint: "fp_A").Card(2, 30m, ageDays: 2, fingerprint: "fp_A"));
    var before = (await w.Sources()).Sources.Single(s => s.Key == Fp);
    (before.FirstTopUpAt, before.LastTopUpAt).Should().Be((Now.AddDays(-10), Now.AddDays(-2)));

    await w.CreateSource(Fp, 20m); // oldest first: the whole 10-day-old piece is taken
    var after = (await w.Sources()).Sources.Single(s => s.Key == Fp);
    after.Available.Should().Be(30m);
    (after.FirstTopUpAt, after.LastTopUpAt).Should().Be((Now.AddDays(-2), Now.AddDays(-2)), "the spent piece is ignored");
    after.AvailableUntil.Should().Be(Now.AddDays(-2).AddDays(177), "the existing field follows the same remaining pieces");
  }

  [Fact]
  public async Task A_partly_spent_card_piece_still_counts_towards_the_top_up_dates()
  {
    var w = new LegWorld(x => x.Card(1, 20m, ageDays: 10, fingerprint: "fp_A").Card(2, 30m, ageDays: 2, fingerprint: "fp_A"));
    await w.CreateSource(Fp, 5m); // takes 5 of the 20 in the oldest piece
    var card = (await w.Sources()).Sources.Single(s => s.Key == Fp);
    card.Available.Should().Be(45m);
    (card.FirstTopUpAt, card.LastTopUpAt).Should().Be((Now.AddDays(-10), Now.AddDays(-2)), "15 still remains in the oldest piece");
  }

  [Fact]
  public async Task PayNow_source_has_no_top_up_dates()
  {
    var w = new LegWorld(x => x.Card(1, 20m, ageDays: 10, fingerprint: "fp_A").PayNow(2, 16m, ageDays: 9));
    var payNow = (await w.Sources()).Sources.Single(s => s.Key == "paynow");
    (payNow.FirstTopUpAt, payNow.LastTopUpAt).Should().Be((null, null));
  }

  [Fact]
  public async Task Cards_without_a_fingerprint_group_by_brand_and_last4_and_differ_by_card()
  {
    var w = new LegWorld(x => x.Card(1, 10m, ageDays: 5).Card(2, 12m, ageDays: 4, brand: "Mastercard", last4: "1111").Card(3, 8m, ageDays: 3));
    var sources = (await w.Sources()).Sources;
    sources.Select(s => (s.Key, s.Available)).Should().Equal(
      ("card:visa-4242", 18m), ("card:mastercard-1111", 12m), ("paynow", 0m));
    sources[1].Card.Should().Be(new PieceCard("Mastercard", "1111"));
    WithdrawalSources.CardKey(null, null, null, "int_9").Should().Be("intent:int_9");
    WithdrawalSources.CardKey("  fp_Z ", "visa", "4242", "int_9").Should().Be("card:fp_Z");
  }

  // ----- wallet (Google Pay / Apple Pay) sources
  // A phone wallet hands the gateway a fresh device token per payment (own last4 + fingerprint),
  // so three Google Pay top-ups with one real Visa looked like three cards. They are ONE source
  // now; every leg still refunds its own payment intent.

  private const string GPayVisa = "wallet:googlepay:visa";

  [Fact]
  public async Task Three_Google_Pay_visa_top_ups_are_one_source_and_withdraw_across_their_own_payments()
  {
    var w = new LegWorld(x => x
      .Card(1, 5m, ageDays: 3, fingerprint: "tok_A", last4: "2267", method: "googlepay")
      .Card(2, 5m, ageDays: 2, fingerprint: "tok_B", last4: "1041", method: "googlepay")
      .Card(3, 5m, ageDays: 1, fingerprint: "tok_C", last4: "2246", method: "googlepay"));
    var sources = (await w.Sources()).Sources;
    sources.Select(s => (s.Key, s.Available)).Should().Equal((GPayVisa, 15m), ("paynow", 0m));
    var box = sources[0];
    box.Card.Should().Be(new PieceCard("visa", null), "a device token's last4 is not the card's");
    (box.Via, box.TopUpCount, box.AfterAvailableUntil).Should().Be(("googlepay", 3, "paynow"));
    (box.FirstTopUpAt, box.LastTopUpAt).Should().Be((Now.AddDays(-3), Now.AddDays(-1)));
    box.AvailableUntil.Should().Be(Now.AddDays(-3).AddDays(177), "the earliest refund deadline");
    sources[1].Via.Should().BeNull();

    var quote = (await w.TryQuoteSource(GPayVisa, 12m)).Get();
    quote.Source.Should().Be(new WithdrawalSource(GPayVisa, WithdrawalSourceKind.Card, new PieceCard("visa", null)));
    quote.PayNowLeg.Should().BeNull();
    quote.CardLegs.Select(l => (l.LotId, l.Gross)).Should().Equal((Id(1), 5m), (Id(2), 5m), (Id(3), 2m));
    quote.CardLegs.Sum(l => l.Gross).Should().Be(12m);
    quote.CardLegs.Sum(l => l.Fee).Should().Be(quote.TotalFee);
    (quote.TotalGross, quote.TotalFee, quote.TotalNet).Should().Be((12m, 0.30m, 11.70m)); // 2.5%, unchanged

    var p = await w.CreateSource(GPayVisa, 12m);
    p.Source!.Key.Should().Be(GPayVisa);
    p.Legs.Should().HaveCount(3).And.OnlyContain(l => l.Rail == WithdrawalLegRail.Card);
    (p.Legs.Sum(l => l.Gross), p.Legs.Sum(l => l.Fee), p.Legs.Sum(l => l.Net)).Should().Be((12m, 0.30m, 11.70m));
    await w.Ok(w.Approve(p.Id));
    // each refund goes to ITS OWN payment intent (the card that funded that top-up)
    w.Gateway.RefundCalls.Select(r => r.PaymentIntentId).Should().Equal("int_1", "int_2", "int_3");
    w.Gateway.RefundCalls.Sum(r => r.Amount).Should().Be(11.70m);
    Wallet(w).Should().Be((3m, 12m));
    Exact(w);
  }

  [Fact]
  public async Task Plain_cards_with_different_fingerprints_stay_separate_sources()
  {
    var w = new LegWorld(x => x.Card(1, 5m, ageDays: 3, fingerprint: "fp_A").Card(2, 7m, ageDays: 2, fingerprint: "fp_B"));
    var sources = (await w.Sources()).Sources;
    sources.Select(s => (s.Key, s.Available, s.Via, s.TopUpCount)).Should().Equal(
      ("card:fp_A", 5m, null, 1), ("card:fp_B", 7m, null, 1), ("paynow", 0m, null, 0));
    sources[0].Card.Should().Be(new PieceCard("visa", "4242"));
    Code(await w.TryQuoteSource("card:fp_A", 6m)).Should().Be("amount_exceeds_available");
  }

  [Fact]
  public async Task Google_Pay_mastercard_and_visa_are_two_sources_and_a_plain_card_is_its_own()
  {
    var w = new LegWorld(x => x
      .Card(1, 5m, ageDays: 4, fingerprint: "tok_A", brand: "mastercard", last4: "1111", method: "googlepay")
      .Card(2, 6m, ageDays: 3, fingerprint: "tok_B", last4: "2267", method: "googlepay")
      .Card(3, 7m, ageDays: 2, fingerprint: "tok_C", last4: "1041", method: "googlepay")
      .Card(4, 8m, ageDays: 1, fingerprint: "fp_real", last4: "0008"));
    var sources = (await w.Sources()).Sources;
    sources.Select(s => (s.Key, s.Available, s.TopUpCount)).Should().Equal(
      ("wallet:googlepay:mastercard", 5m, 1), (GPayVisa, 13m, 2), ("card:fp_real", 8m, 1), ("paynow", 0m, 0));
    sources[2].Card.Should().Be(new PieceCard("visa", "0008"));
  }

  [Fact]
  public async Task Wallet_source_refund_deadline_is_the_earliest_of_its_top_ups()
  {
    var w = new LegWorld(x => x
      .Card(1, 5m, ageDays: 1, fingerprint: "tok_A", method: "googlepay")
      .Card(2, 5m, ageDays: 40, fingerprint: "tok_B", method: "googlepay")
      .Card(3, 5m, ageDays: 9, fingerprint: "tok_C", method: "googlepay"));
    var box = (await w.Sources()).Sources[0];
    box.AvailableUntil.Should().Be(Now.AddDays(-40).AddDays(177));
    (box.FirstTopUpAt, box.LastTopUpAt).Should().Be((Now.AddDays(-40), Now.AddDays(-1)));
  }

  [Fact]
  public void Card_keys_group_wallets_by_method_and_brand_only()
  {
    WithdrawalSources.CardKey("tok_1", "Visa", "2267", "int_1", "googlepay").Should().Be(GPayVisa);
    WithdrawalSources.CardKey("tok_2", "visa", "1041", "int_2", " GooglePay ").Should().Be(GPayVisa);
    WithdrawalSources.CardKey("tok_3", "visa", "1041", "int_3", "applepay").Should().Be("wallet:applepay:visa");
    WithdrawalSources.CardKey(null, null, null, "int_4", "googlepay").Should().Be("wallet:googlepay");
    WithdrawalSources.CardKey("fp_A", "visa", "4242", "int_5", "card").Should().Be("card:fp_A");
    WithdrawalSources.CardKey("fp_A", "visa", "4242", "int_5").Should().Be("card:fp_A");
    WithdrawalSources.WalletVia(GPayVisa).Should().Be("googlepay");
    WithdrawalSources.WalletVia("wallet:googlepay").Should().Be("googlepay");
    WithdrawalSources.WalletVia("card:fp_A").Should().BeNull();
    // the source echo on quotes / withdrawals carries via (additive) for a wallet source only
    App.Modules.Withdrawals.API.V1.WithdrawalPiecesMapper.ToRes(new WithdrawalSource(GPayVisa, WithdrawalSourceKind.Card, new PieceCard("visa", null)))!
      .Via.Should().Be("googlepay");
    App.Modules.Withdrawals.API.V1.WithdrawalPiecesMapper.ToRes(new WithdrawalSource("card:fp_A", WithdrawalSourceKind.Card, new PieceCard("visa", "4242")))!
      .Via.Should().BeNull();
  }

  [Fact]
  public async Task PayNow_only_wallet_withdraws_as_exactly_one_PayNow_leg_and_needs_details()
  {
    var w = new LegWorld(x => x.PayNow(1, 16m, ageDays: 9).PayNow(2, 10m, ageDays: 3));
    var sources = (await w.Sources()).Sources;
    sources.Should().ContainSingle().Which.Should().Match<WithdrawalSourceRow>(s =>
      s.Key == "paynow" && s.Available == 26m && s.Reasons.SequenceEqual(new[] { "paynow_deposit" }));

    Code(await w.TryCreateSource("paynow", 26m, name: null, phone: null)).Should().Be("paynow_details_required");
    var p = await w.CreateSource("paynow", 26m, name: "  TAN AH KOW ", phone: "91234567");
    var leg = p.Legs.Should().ContainSingle().Subject;
    (leg.Rail, leg.Gross, leg.Fee, leg.Net).Should().Be((WithdrawalLegRail.PayNow, 26m, 0.65m, 25.35m));
    leg.Slices.Select(s => (s.LotId, s.Amount)).Should().BeEquivalentTo(new[] { (Id(1), 16m), (Id(2), 10m) });
    (p.Record.PayeeName, p.Record.PayNowNumber).Should().Be(("TAN AH KOW", "+65-91234567"));
    p.Source.Should().Be(new WithdrawalSource("paynow", WithdrawalSourceKind.PayNow));
    Exact(w);
  }

  [Fact]
  public async Task Mixed_wallet_card_source_never_takes_PayNow_money_and_PayNow_never_takes_card_money()
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 20, fingerprint: "fp_A").PayNow(2, 26m, ageDays: 10)
      .Other(3, LotSource.AdminCredit, 10m, ageDays: 5).Other(4, LotSource.Promo, 5m, ageDays: 1));
    var sources = (await w.Sources()).Sources;
    sources.Select(s => (s.Key, s.Available)).Should().Equal((Fp, 30m), ("paynow", 36m));
    sources[1].Reasons.Should().Equal("paynow_deposit", "admin_credit"); // promo is never listed

    var over = await w.TryQuoteSource(Fp, 31m);
    Code(over).Should().Be("amount_exceeds_available");
    ((WithdrawalPiecesException)over.FailureOrDefault()!).Available.Should().Be(30m);
    Code(await w.TryQuoteSource("paynow", 36.01m)).Should().Be("amount_exceeds_available");
    Code(await w.TryQuoteSource("card:fp_unknown", 1m)).Should().Be("source_not_found");

    var card = await w.CreateSource(Fp, 30m);
    card.Legs.Should().OnlyContain(l => l.Rail == WithdrawalLegRail.Card);
    (w.Lot(1).WithdrawReserve, w.Lot(2).Usable, w.Lot(3).Usable, w.Lot(4).Usable).Should().Be((30m, 26m, 10m, 5m));

    var payNow = await w.CreateSource("paynow", 36m);
    payNow.Legs.Should().ContainSingle().Which.Slices.Select(s => s.LotId).Should().BeEquivalentTo(new[] { Id(2), Id(3) });
    (w.Lot(2).WithdrawReserve, w.Lot(3).WithdrawReserve, w.Lot(4).Usable).Should().Be((26m, 10m, 5m));
    Wallet(w).Should().Be((5m, 66m));
    (await w.Sources()).Sources.Should().ContainSingle(s => s.Key == "paynow" && s.Available == 0m);
    Exact(w);
  }

  [Fact]
  public async Task Card_money_older_than_the_card_window_is_listed_and_paid_under_PayNow()
  {
    var w = new LegWorld(x => x.Card(1, 40m, ageDays: 200, fingerprint: "fp_A").Card(2, 10m, ageDays: 5, fingerprint: "fp_A"));
    var sources = (await w.Sources()).Sources;
    sources.Select(s => (s.Key, s.Available)).Should().Equal((Fp, 10m), ("paynow", 40m));
    sources[1].Reasons.Should().Equal("too_old");
    Code(await w.TryQuoteSource(Fp, 10.01m)).Should().Be("amount_exceeds_available");

    var p = await w.CreateSource("paynow", 40m);
    var leg = p.Legs.Should().ContainSingle().Subject;
    leg.Rail.Should().Be(WithdrawalLegRail.PayNow);
    leg.Slices.Should().ContainSingle().Which.Should().Match<WithdrawalLegSlice>(s => s.LotId == Id(1) && s.Amount == 40m && s.Source == LotSource.Card);
    (w.Lot(1).Usable, w.Lot(2).Usable).Should().Be((0m, 10m), "the young card money stays on the card rail");
    Exact(w);
  }

  [Fact]
  public async Task Card_money_refunded_by_hand_is_neither_a_PayNow_source_nor_a_card_source()
  {
    // 50 paid by card, 20 of it already refunded by hand on the dashboard: the whole piece is quarantined
    // (review #3: it was once offered as PayNow cash, which paid the customer twice)
    var w = new LegWorld(x => { x.Card(1, 50m, ageDays: 3, fingerprint: "fp_A"); x.ExternalRefunded = 20m; x.ExternalRefundIntent = "int_1"; });
    (await w.Sources()).Sources.Should().OnlyContain(s => s.Available == 0m);
    (await w.TryQuoteSource("paynow", 20m)).IsFailure().Should().BeTrue();
    (await w.TryQuoteSource(Fp, 30m)).IsFailure().Should().BeTrue("the card would pay the 20 back a second time");
  }

  // ------------------------------------------------------- card refund failed

  [Fact]
  public async Task A_failed_card_refund_goes_back_to_the_wallet_on_the_same_piece_and_moves_to_the_PayNow_source()
  {
    var w = new LegWorld(x => x.Card(1, 20m, ageDays: 10, fingerprint: "fp_A").Card(2, 30m, ageDays: 2, fingerprint: "fp_A").PayNow(3, 5m));
    Wallet(w).Should().Be((55m, 0m));
    var p = await w.CreateSource(Fp, 50m);
    p.Legs.Select(l => (l.Gross, l.Fee, l.Net)).Should().Equal((20m, 0m, 20m), (30m, 1.25m, 28.75m));
    Wallet(w).Should().Be((5m, 50m));
    await w.Ok(w.Approve(p.Id));
    await w.Settle(p, 1);

    await FailCard(w, p, 2);

    var after = w.Now_(p.Id);
    var returned = after.Legs.Single(l => l.LegNo == 2);
    returned.Status.Should().Be(WithdrawalLegStatus.ReturnedToWallet);
    returned.ReturnedAt.Should().Be(Now);
    returned.DefinitivelyFailed.Should().BeFalse("a returned leg is terminal; there is nothing left to mark paid");
    after.Status.Status.Should().Be(WithdrawStatus.Completed, "leg 1 was paid; leg 2 is back in the wallet");
    // exact money (fair-share fee): 20 paid by card; the fee is 2.5% of the 20 that was paid (0.50), held
    // back from the failed 30, so 29.50 is back on piece 2
    (w.Sum(TransactionType.WithdrawComplete), w.Sum(TransactionType.WithdrawFee), w.Sum(TransactionType.WithdrawReturned))
      .Should().Be((20m, 0.50m, 29.50m));
    Wallet(w).Should().Be((34.50m, 0m));
    (w.Lot(1).Usable, w.Lot(2).Usable, w.Lot(3).Usable).Should().Be((0m, 29.50m, 5m));
    w.State.Lots.Should().OnlyContain(l => l.WithdrawReserve == 0m);
    Exact(w);

    var sources = (await w.Sources()).Sources;
    sources.Select(s => (s.Key, s.Available)).Should().Equal(("paynow", 34.50m));
    sources[0].Reasons.Should().Equal("paynow_deposit", "card_refund_failed");
    var pieces = (await w.Pieces.Pieces(LegWorld.UserId, true)).Get();
    pieces.Pieces.Single(x => x.LotId == Id(2)).PayNowReason.Should().Be("card_refund_failed");

    // the returned money is withdrawable again, by PayNow only
    var again = await w.CreateSource("paynow", 34.50m);
    again.Legs.Single().Slices.Select(s => s.LotId).Should().BeEquivalentTo(new[] { Id(2), Id(3) });
    Exact(w);
  }

  [Fact]
  public async Task When_every_card_leg_fails_the_whole_withdrawal_returns_and_no_fee_is_charged()
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 4, fingerprint: "fp_A"));
    var p = await w.CreateSource(Fp, 30m);
    await w.Ok(w.Approve(p.Id));
    await FailCard(w, p, 1);

    var after = w.Now_(p.Id);
    after.Status.Status.Should().Be(WithdrawStatus.Rejected);
    after.ReserveCollectedAt.Should().Be(Now, "the accounting fence is closed");
    after.Complete!.Note.Should().Contain("back in your wallet");
    after.Legs.Single().Status.Should().Be(WithdrawalLegStatus.ReturnedToWallet);
    (w.Count(TransactionType.WithdrawComplete), w.Count(TransactionType.WithdrawFee), w.Sum(TransactionType.WithdrawReturned))
      .Should().Be((0, 0, 30m));
    Wallet(w).Should().Be((30m, 0m));
    Exact(w);

    // nothing more happens to it
    (await w.Approve(p.Id)).FailureOrDefault().Should().BeOfType<InvalidWithdrawalOperationException>();
    (await w.Svc.Sync(p.Id)).IsSuccess().Should().BeTrue();
    Wallet(w).Should().Be((30m, 0m));
  }

  [Fact]
  public async Task A_returned_withdrawal_also_returns_its_fee_absorbed_leg()
  {
    var w = new LegWorld(x => { x.Fees = new FeeSpec { Percentage = 0m, FlatAmount = 1.00m }; x.Card(1, 10m, ageDays: 9, fingerprint: "fp_A").Card(2, 0.50m, ageDays: 2, fingerprint: "fp_A"); });
    var p = await w.CreateSource(Fp, 10.50m);
    p.Legs.Select(l => (l.Gross, l.Fee, l.Net, l.AbsorbedByFee, l.Status)).Should().Equal(
      (10m, 0.50m, 9.50m, false, WithdrawalLegStatus.Pending), (0.50m, 0.50m, 0m, true, WithdrawalLegStatus.Skipped));
    await w.Ok(w.Approve(p.Id));
    w.Gateway.RefundCalls.Should().ContainSingle("the absorbed leg is never executed");
    await FailCard(w, p, 1);
    w.Now_(p.Id).Legs.Should().OnlyContain(l => l.Status == WithdrawalLegStatus.ReturnedToWallet);
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Rejected);
    w.Sum(TransactionType.WithdrawReturned).Should().Be(10.50m);
    w.Count(TransactionType.WithdrawFee).Should().Be(0);
    Wallet(w).Should().Be((10.50m, 0m));
    Exact(w);
  }

  [Fact]
  public async Task The_fee_is_absorbed_by_a_tiny_newest_card_leg()
  {
    var w = new LegWorld(x => { x.Fees = new FeeSpec { Percentage = 0m, FlatAmount = 1.00m }; x.Card(1, 10m, ageDays: 9, fingerprint: "fp_A").Card(2, 0.50m, ageDays: 2, fingerprint: "fp_A"); });
    var q = (await w.TryQuoteSource(Fp, 10.50m)).Get();
    q.CardLegs.Select(l => (l.LotId, l.Gross, l.Fee, l.Net, l.AbsorbedByFee)).Should().Equal(
      (Id(1), 10m, 0.50m, 9.50m, false), (Id(2), 0.50m, 0.50m, 0m, true));
    var p = await w.CreateSource(Fp, 10.50m);
    await w.Ok(w.Approve(p.Id));
    w.Gateway.RefundCalls.Should().ContainSingle().Which.Amount.Should().Be(9.50m);
    await w.Settle(p, 1);
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Completed);
    (w.Sum(TransactionType.WithdrawComplete), w.Sum(TransactionType.WithdrawFee)).Should().Be((9.50m, 1.00m));
    Exact(w);
  }

  [Fact]
  public async Task An_unproven_failure_keeps_the_money_reserved_until_a_later_sync_proves_it()
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 4, fingerprint: "fp_A"));
    var p = await w.CreateSource(Fp, 30m);
    await w.Ok(w.Approve(p.Id));
    await FailCard(w, p, 1, proven: false); // the gateway read says "in flight": no proof

    var failed = w.Now_(p.Id);
    failed.Legs.Single().Status.Should().Be(WithdrawalLegStatus.Failed);
    failed.Status.Status.Should().Be(WithdrawStatus.Processing, "the periodic reconcile sweep (Processing) retries the return");
    failed.ManualReason.Should().Be("card_refund_returning");
    Wallet(w).Should().Be((0m, 30m), "money never returns without gateway proof");

    w.Gateway.ConfirmFailedRefund(LegGateway.RefundId(failed.Legs.Single().GetRequestId()));
    await w.Ok(w.Svc.Sync(p.Id));
    w.Now_(p.Id).Legs.Single().Status.Should().Be(WithdrawalLegStatus.ReturnedToWallet);
    Wallet(w).Should().Be((30m, 0m));
    w.Sum(TransactionType.WithdrawReturned).Should().Be(30m);

    // replaying the failure event and re-syncing never returns it twice
    var leg = w.Now_(p.Id).Legs.Single();
    await w.Svc.ObserveRefund(p.Id, 1, leg.Attempt, LegGateway.RefundId(leg.GetRequestId()), PayoutOutcome.Failed, "FAILED");
    await w.Svc.Sync(p.Id);
    w.Count(TransactionType.WithdrawReturned).Should().Be(1);
    Wallet(w).Should().Be((30m, 0m));
    Exact(w);
  }

  [Fact]
  public async Task Rejecting_after_a_partial_return_releases_only_what_is_still_reserved()
  {
    var w = new LegWorld(x => x.Card(1, 20m, ageDays: 10, fingerprint: "fp_A").Card(2, 30m, ageDays: 2, fingerprint: "fp_A"));
    var p = await w.CreateSource(Fp, 50m);
    await w.Ok(w.Approve(p.Id));
    await FailCard(w, p, 1);              // proven: returned
    await FailCard(w, p, 2, proven: false); // unproven: stays Failed
    Wallet(w).Should().Be((20m, 30m));
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Processing);

    w.Gateway.RefundStatusAnswer = id => id.Contains("-L2-")
      ? Task.FromResult<Result<RefundStatus>>(new RefundStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = id, AcquirerReferenceNumber = null })
      : Task.FromResult<Result<RefundStatus>>(new RefundStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = id, AcquirerReferenceNumber = null });
    // the reject's own proof succeeds; it must release exactly the 30 still reserved
    var rejected = await w.Ok(w.Svc.Reject(p.Id, "admin", "card refund failed"));
    rejected.Status.Status.Should().BeOneOf(WithdrawStatus.Rejected);
    Wallet(w).Should().Be((50m, 0m));
    (w.Sum(TransactionType.WithdrawReturned) + w.Sum(TransactionType.WithdrawRejected)).Should().Be(50m);
    Exact(w);
  }

  // ------------------------------------------------- failover is not allowed

  [Fact]
  public async Task Switch_to_PayNow_is_refused_for_single_source_withdrawals()
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 4, fingerprint: "fp_A"));
    var p = await w.CreateSource(Fp, 30m);
    await w.Ok(w.Approve(p.Id));
    await FailCard(w, p, 1, proven: false);
    var leg = w.Now_(p.Id).Legs.Single();
    Code(await w.Svc.SwitchToPayNow(p.Id, leg.Id, true, "owner switches the card money")).Should().Be("not_supported_for_single_source");
    w.Now_(p.Id).Legs.Should().ContainSingle("no PayNow leg is ever added");
    w.Gateway.PayoutCalls.Should().BeEmpty();
  }

  [Fact]
  public async Task A_failed_PayNow_transfer_can_still_be_marked_paid()
  {
    var w = new LegWorld(x => x.PayNow(1, 26m));
    var p = await w.CreateSource("paynow", 26m);
    await w.Ok(w.Approve(p.Id));
    var leg = w.Now_(p.Id).Legs.Single();
    var transfer = LegGateway.TransferId(leg.GetRequestId());
    w.Gateway.PayoutStatuses[leg.GetRequestId()] = new PayoutStatus { Outcome = PayoutOutcome.Failed, ConfirmationNumber = transfer, GatewayStatus = "FAILED" };
    await w.Ok(w.Svc.ObservePayout(p.Id, 1, leg.Attempt, transfer, PayoutOutcome.Failed, "FAILED", "synthetic"));
    w.Now_(p.Id).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Failed, "PayNow failures are never returned automatically");
    Wallet(w).Should().Be((0m, 26m));
    var paid = await w.Ok(w.Svc.MarkPaid(p.Id, leg.Id, "admin", new MemoryStream([1, 2, 3]), HandPayments.CashOut));
    paid.Status.Status.Should().Be(WithdrawStatus.Completed);
    (w.Sum(TransactionType.WithdrawComplete), w.Sum(TransactionType.WithdrawFee)).Should().Be((25.35m, 0.65m));
    Exact(w);
  }

  // ------------------------------------------------------------ create rules

  [Fact]
  public async Task Create_replays_by_client_request_id_with_source_amount_and_normalised_details()
  {
    var w = new LegWorld(x => x.PayNow(1, 26m));
    var key = Guid.NewGuid();
    var first = await w.TryCreateSource("paynow", 20m, " TAN AH KOW ", "+65 9123 4567", key);
    first.IsSuccess().Should().BeTrue(first.FailureOrDefault()?.ToString());
    Wallet(w).Should().Be((6m, 20m));

    // same body, refreshed quote, differently written name/phone: the original, no second reserve
    var outcome = await w.Svc.CreateWithOutcome(LegWorld.UserId, CreatePiecesWithdrawal.FromSource(
      "paynow", 20.00m, "stale-or-fresh-hash-is-not-part-of-the-key", "TAN AH KOW", "91234567", key));
    outcome.Get().Replayed.Should().BeTrue();
    outcome.Get().Principal.Id.Should().Be(first.Get().Id);
    Wallet(w).Should().Be((6m, 20m));

    var conflict = await w.Svc.Create(LegWorld.UserId, CreatePiecesWithdrawal.FromSource("paynow", 21m, null, "TAN AH KOW", "91234567", key));
    Code(conflict).Should().Be("idempotency_conflict");
    ((WithdrawalPiecesException)conflict.FailureOrDefault()!).WithdrawalId.Should().Be(first.Get().Id);
    w.Store.Should().ContainSingle();
    Exact(w);
  }

  [Fact]
  public async Task A_changed_allocation_answers_quote_changed_with_the_fresh_quote()
  {
    var w = new LegWorld(x => x.PayNow(1, 10m, ageDays: 1));
    var quote = (await w.TryQuoteSource("paynow", 10m)).Get();
    w.PayNow(2, 10m, ageDays: 5); // older money arrives: oldest-first now picks it
    var r = await w.Svc.Create(LegWorld.UserId, CreatePiecesWithdrawal.FromSource("paynow", 10m, quote.QuoteHash, LegWorld.Name, LegWorld.Phone, Guid.NewGuid()));
    Code(r).Should().Be("quote_changed");
    var fresh = ((WithdrawalPiecesException)r.FailureOrDefault()!).Quote!;
    fresh.PayNowLeg!.Parts.Single().LotId.Should().Be(Id(2));
    fresh.Source!.Key.Should().Be("paynow");
    w.Store.Should().BeEmpty();
    Wallet(w).Should().Be((20m, 0m));
  }

  [Fact]
  public async Task A_v1_picks_create_whose_answer_was_lost_replays_on_retry_but_never_creates()
  {
    var w = new LegWorld(x => x.PayNow(1, 26m));
    var picks = LegWorld.Picks((1, 10m));
    var original = await w.Create(picks); // created before the upgrade (v1 picks)
    var key = original.ClientRequestId!.Value;
    static CreatePiecesWithdrawal Retry(Guid k, IReadOnlyList<QuotePick> p) =>
      new(p, "any-hash", LegWorld.Name, LegWorld.Phone, k) { ReplayOnly = true };

    var replay = await w.Svc.CreateWithOutcome(LegWorld.UserId, Retry(key, picks));
    replay.Get().Replayed.Should().BeTrue();
    replay.Get().Principal.Id.Should().Be(original.Id);
    Code(await w.Svc.Create(LegWorld.UserId, Retry(key, LegWorld.Picks((1, 11m))))).Should().Be("idempotency_conflict");
    Code(await w.Svc.Create(LegWorld.UserId, Retry(Guid.NewGuid(), picks))).Should().Be("use_sources");
    w.Store.Should().ContainSingle();
    Wallet(w).Should().Be((16m, 10m));
  }

  [Fact]
  public async Task A_return_whose_proof_keeps_failing_is_parked_for_a_human_after_the_retry_window()
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 4, fingerprint: "fp_A"));
    var p = await w.CreateSource(Fp, 30m);
    await w.Ok(w.Approve(p.Id));
    await FailCard(w, p, 1, proven: false);
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Processing);
    // the gateway cannot be read (timeouts): no proof, and no revive either
    w.Gateway.RefundStatusAnswer = _ => Task.FromResult<Result<RefundStatus>>(new TimeoutException("synthetic gateway timeout"));
    await w.Ok(w.Svc.Reconcile(p.Id)); // the sweep retries; still no proof, still inside the window
    w.Now_(p.Id).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Failed);
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Processing);

    // the failure was recorded more than ReturnStuckAfter ago
    var stored = w.Store[p.Id];
    w.Store[p.Id] = stored with { Legs = stored.Legs.Select(l => l with {
      Payout = l.Payout! with { GatewayCheckedAt = Now - WithdrawalLegService.ReturnStuckAfter } }).ToArray() };
    await w.Svc.Reconcile(p.Id);
    var parked = w.Now_(p.Id);
    parked.Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    parked.ManualReason.Should().Be("card_refund_return_stuck");
    Wallet(w).Should().Be((0m, 30m), "still reserved: nothing moves without proof");

    // a human-triggered sync with proof still returns it
    w.Gateway.RefundStatusAnswer = null;
    w.Gateway.ConfirmFailedRefund(LegGateway.RefundId(parked.Legs.Single().GetRequestId()));
    await w.Ok(w.Svc.Sync(p.Id));
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Rejected);
    Wallet(w).Should().Be((30m, 0m));
    Exact(w);
  }

  // Re-review: the park must not depend on WHY the return did not complete. Here the gateway
  // proof succeeds every time but the money move is refused (slices do not add up to the leg,
  // or name a piece this withdrawal never reserved): Processing inside the window, then
  // RequireManualIntervention / card_refund_return_stuck, and no money ever moves.
  [Theory]
  [InlineData("slice_sum_mismatch")]
  [InlineData("slice_not_reserved")]
  public async Task A_proven_return_whose_money_move_keeps_failing_is_parked_after_the_window_and_moves_nothing(string corruption)
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 4, fingerprint: "fp_A"));
    var p = await w.CreateSource(Fp, 30m);
    await w.Ok(w.Approve(p.Id));
    var reserved = w.State;
    var stored = w.Store[p.Id];
    w.Store[p.Id] = stored with { Legs = stored.Legs.Select(l => l with { Slices = l.Slices.Select(s => corruption == "slice_sum_mismatch"
      ? s with { Amount = s.Amount - 1m } : s with { LotId = Guid.NewGuid() }).ToArray() }).ToArray() };

    await FailCard(w, p, 1, proven: true); // proof succeeds, the return is refused
    var waiting = w.Now_(p.Id);
    (waiting.Status.Status, waiting.ManualReason).Should().Be((WithdrawStatus.Processing, "card_refund_returning"));
    waiting.Legs.Single().Status.Should().Be(WithdrawalLegStatus.Failed);
    await w.Svc.Reconcile(p.Id); // sweep retry inside the window: still refused, still Processing
    w.Now_(p.Id).Status.Status.Should().Be(WithdrawStatus.Processing);

    var failed = w.Store[p.Id];
    w.Store[p.Id] = failed with { Legs = failed.Legs.Select(l => l with {
      Payout = l.Payout! with { GatewayCheckedAt = Now - WithdrawalLegService.ReturnStuckAfter } }).ToArray() };
    await w.Svc.Reconcile(p.Id);
    var parked = w.Now_(p.Id);
    (parked.Status.Status, parked.ManualReason).Should().Be((WithdrawStatus.RequireManualIntervention, "card_refund_return_stuck"));
    parked.Legs.Single().Status.Should().Be(WithdrawalLegStatus.Failed);
    parked.ReserveCollectedAt.Should().BeNull();
    Wallet(w).Should().Be((0m, 30m), "no money moved");
    w.State.Should().BeEquivalentTo(reserved, "the pieces are exactly as reserved");
    w.Ledger.Should().NotContain(t => t.Type == TransactionType.WithdrawReturned);
  }

  [Fact]
  public async Task A_picks_body_is_refused_for_new_withdrawals()
  {
    var w = new LegWorld(x => x.PayNow(1, 26m));
    var r = await w.Svc.Create(LegWorld.UserId, new CreatePiecesWithdrawal([new QuotePick(Id(1), 5m)], null,
      LegWorld.Name, LegWorld.Phone, Guid.NewGuid(), "paynow", 5m));
    Code(r).Should().Be("use_sources");
    w.Store.Should().BeEmpty();
  }

  [Fact]
  public async Task The_flag_is_checked_first_even_for_replays()
  {
    var w = new LegWorld(x => x.PayNow(1, 26m));
    var key = Guid.NewGuid();
    (await w.TryCreateSource("paynow", 5m, key: key)).IsSuccess().Should().BeTrue();
    w.Config.Enabled = false;
    Code(await w.Svc.Create(LegWorld.UserId, CreatePiecesWithdrawal.FromSource("paynow", 5m, null, LegWorld.Name, LegWorld.Phone, key)))
      .Should().Be("pieces_not_enabled");
    Code(await w.Pieces.Sources(LegWorld.UserId)).Should().Be("pieces_not_enabled");
    Code(await w.Pieces.QuoteSource(LegWorld.UserId, "paynow", 5m)).Should().Be("pieces_not_enabled");
  }

  [Fact]
  public async Task Card_details_sent_with_a_card_source_are_ignored()
  {
    var w = new LegWorld(x => x.Card(1, 30m, ageDays: 4, fingerprint: "fp_A"));
    var p = await w.CreateSource(Fp, 10m, name: "x", phone: "not-a-phone");
    (p.Record.PayeeName, p.Record.PayNowNumber).Should().Be((null, null));
  }
}
