using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;
using static UnitTest.Withdrawals.Pieces.PieceWorld;

namespace UnitTest.Withdrawals.Pieces;

public class WithdrawalPiecesServiceTests
{
  // a refund zinc itself made (a fragment the gateway lists by id): it shrinks the room, it is no loss
  private static readonly WithdrawalRefundFragment Ours30 = Fragment(1, 30m, "wd-old-0", RefundFragmentStatus.Settled, "rf_ours");

  private static WalletLot CardLot(int n, decimal usable, DateTime? at = null) =>
    new(Id(n), WalletId0, LotSource.Card, Id(1000 + n), at ?? Now.AddDays(-2), usable, usable, 0, 0);

  private static WithdrawalPiecesException Problem<T>(Result<T> r)
  {
    r.IsFailure().Should().BeTrue();
    return (WithdrawalPiecesException)r.FailureOrDefault()!;
  }

  [Fact]
  public async Task Disabled_flag_answers_pieces_not_enabled_and_touches_nothing()
  {
    var repo = new FakePiecesRepo(Snapshot([CardLot(1, 10m)], Payment(1, 10m)));
    var sync = new FakePiecesSync(Synced(true));
    var svc = Service(null, sync, new FakePiecesConfig { Enabled = false }, repo: repo);

    foreach (var e in new[]
    {
      Problem(await svc.Pieces("u")),
      Problem(await svc.Quote("u", [new QuotePick(Id(1), 1m)])),
      Problem(await svc.BuildQuoteInput("u", [new QuotePick(Id(1), 1m)])),
      Problem(await svc.Quote("u", [])), // not even the amount_invalid shape error: disabled wins
    })
      (e.Code, e.Status).Should().Be(("pieces_not_enabled", 400));
    repo.Loads.Should().Be(0);
    sync.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task Refund_room_is_per_intent_never_pooled()
  {
    var snap = Snapshot([CardLot(1, 50m, Now.AddDays(-3)), CardLot(2, 50m, Now.AddDays(-2))], Payment(1, 50m), Payment(2, 50m));
    var sync = new FakePiecesSync(Synced(true,
      Fact("int_1", 50m, true, new GatewayRefundFact { Amount = 30m, Status = "SETTLED" }),
      Fact("int_2", 50m)));
    var view = (await Service(snap, sync).Pieces("u")).Get();

    view.Pieces.Select(p => (p.CardAmount, p.PayNowAmount, p.PayNowReason)).Should().Equal(
      (0m, 0m, null), // intent 1 lost 30 outside zinc: its whole piece is quarantined (review #3)
      (50m, 0m, null)); // intent 2 is untouched: rooms are never pooled
    view.Pieces[0].Should().Match<WithdrawablePiece>(p => p.BlockedAmount == 50m && p.BlockedReason == "funding_reversed");
    view.Totals.Should().Be(new PieceTotals(100m, 50m, 0m, 50m));
    view.Verified.Should().BeTrue();
    view.SyncedAt.Should().Be(Now.AddSeconds(-20));
    sync.Calls.Should().ContainSingle().Which.Should().BeEquivalentTo("int_1", "int_2");
  }

  [Fact]
  public async Task A_refund_the_gateway_lists_is_not_counted_twice_but_one_it_does_not_list_is()
  {
    var listed = Fragment(1, 10m, "wd-1-0", refundId: "rf_1");
    var unlisted = Fragment(1, 5m, "wd-2-0");
    var snap = Snapshot([CardLot(1, 50m)], Payment(1, 50m, listed, unlisted));
    var sync = new FakePiecesSync(Synced(true,
      Fact("int_1", 50m, true, new GatewayRefundFact { Amount = 10m, Status = "ACCEPTED", Id = "rf_1", RequestId = "wd-1-0" },
        new GatewayRefundFact { Amount = 99m, Status = "FAILED", Id = "rf_x" })));
    var p = (await Service(snap, sync).Pieces("u")).Get().Pieces.Single();
    p.CardAmount.Should().Be(35m); // 50 - 10 (gateway, counted once) - 5 (zinc, unlisted); a FAILED gateway refund claims nothing
  }

  [Fact]
  public async Task A_prior_failed_refund_on_the_intent_sends_the_piece_to_paynow()
  {
    var snap = Snapshot([CardLot(1, 20m)], Payment(1, 20m, Fragment(1, 20m, "wd-1-0", RefundFragmentStatus.Failed)));
    var p = (await Service(snap, new FakePiecesSync(Synced(true, Fact("int_1", 20m)))).Pieces("u")).Get().Pieces.Single();
    (p.CardAmount, p.PayNowAmount, p.PayNowReason).Should().Be((0m, 20m, "card_refund_failed"));
  }

  [Fact]
  public async Task Money_the_gateway_does_not_show_has_no_card_room()
  {
    var snap = Snapshot([CardLot(1, 20m)], Payment(1, 20m));
    var notPaid = new GatewayIntentFact { IntentId = "int_1", Status = "REQUIRES_PAYMENT_METHOD", CapturedAmount = 0m, Verified = true };
    var p = (await Service(snap, new FakePiecesSync(Synced(true, notPaid))).Pieces("u")).Get().Pieces.Single();
    // review #3: money the gateway says it never captured is quarantined, not cash
    (p.CardAmount, p.PayNowAmount, p.BlockedAmount, p.BlockedReason).Should().Be((0m, 0m, 20m, "funding_reversed"));
  }

  [Fact]
  public async Task Unverified_or_unread_intents_make_the_view_and_quote_unverified()
  {
    var snap = Snapshot([CardLot(1, 20m, Now.AddDays(-3)), CardLot(2, 20m, Now.AddDays(-2))], Payment(1, 20m), Payment(2, 20m));
    // int_1 last-known (unverified); int_2 never read: no card room at all
    var sync = new FakePiecesSync(Synced(false, Fact("int_1", 20m, verified: false)));
    var svc = Service(snap, sync);
    var view = (await svc.Pieces("u")).Get();
    view.Verified.Should().BeFalse();
    view.Pieces.Should().OnlyContain(p => !p.Verified);
    // int_1: its last-known room may still use the card rail; int_2 (never read): blocked, never PayNow (review #2)
    view.Pieces.Select(p => (p.CardAmount, p.PayNowAmount, p.BlockedAmount)).Should().Equal((20m, 0m, 0m), (0m, 0m, 20m));

    var q = (await svc.Quote("u", [new QuotePick(Id(1), 20m)])).Get();
    q.Verified.Should().BeFalse();
    q.CardLegs.Single().Verified.Should().BeFalse();
  }

  [Fact]
  public async Task Only_payments_behind_card_pieces_with_money_are_synced()
  {
    var lots = new[]
    {
      CardLot(1, 0m), CardLot(2, 5m),
      Lot(3, LotSource.PayNow, 5m), Lot(4, LotSource.Promo, 5m),
    };
    var sync = new FakePiecesSync(Synced(true, Fact("int_2", 5m)));
    await Service(Snapshot(lots, Payment(1, 5m), Payment(2, 5m)), sync).Pieces("u");
    sync.Calls.Should().ContainSingle().Which.Should().Equal("int_2");

    var none = new FakePiecesSync(Synced(false));
    var view = (await Service(Snapshot([Lot(3, LotSource.PayNow, 5m)]), none).Pieces("u")).Get();
    none.Calls.Should().BeEmpty();
    view.Verified.Should().BeTrue(); // nothing needs the gateway
  }

  [Fact]
  public async Task Pieces_with_nothing_available_are_omitted_and_order_is_oldest_first()
  {
    var lots = new[] { Lot(1, LotSource.PayNow, 0m), Lot(2, LotSource.PayNow, 3m, Now.AddDays(-1)), Lot(3, LotSource.Promo, 4m, Now.AddDays(-5)) };
    var view = (await Service(Snapshot(lots), new FakePiecesSync(Synced(true))).Pieces("u")).Get();
    view.Pieces.Select(p => p.LotId).Should().Equal(Id(3), Id(2));
    view.Totals.Should().Be(new PieceTotals(7m, 0m, 3m, 4m));
  }

  [Fact]
  public async Task Withdrawal_settings_shape_the_rails()
  {
    var snap = Snapshot([CardLot(1, 10m, Now.AddDays(-3)), Lot(2, LotSource.PayNow, 10m, Now.AddDays(-2))], Payment(1, 10m));
    static FakePiecesSync sync() => new(Synced(true, Fact("int_1", 10m)));

    var noCard = (await Service(snap, sync(), settings: new() { CardRefundEnabled = false, PayNowMode = PayNowMode.Enabled, SweepEnabled = false }).Pieces("u")).Get();
    noCard.Pieces[0].PayNowReason.Should().Be("card_refund_disabled");

    var noPayNow = (await Service(snap, sync(), settings: new() { CardRefundEnabled = true, PayNowMode = PayNowMode.Disabled, SweepEnabled = false }).Pieces("u")).Get();
    noPayNow.Pieces[1].Should().Match<WithdrawablePiece>(p => p.BlockedAmount == 10m && p.BlockedReason == "paynow_disabled");

    // FallbackOnly (the default) behaves as Enabled in this flow
    var fallback = (await Service(snap, sync()).Pieces("u")).Get();
    fallback.Totals.Should().Be(new PieceTotals(20m, 10m, 10m, 0m));
  }

  [Fact]
  public async Task Config_age_window_is_applied()
  {
    var snap = Snapshot([CardLot(1, 10m, Now.AddDays(-30))], Payment(1, 10m));
    var cfg = new FakePiecesConfig { CardRefundMaxAgeDays = 40, CardRefundSafetyDays = 10 };
    var p = (await Service(snap, new FakePiecesSync(Synced(true, Fact("int_1", 10m))), cfg).Pieces("u")).Get().Pieces.Single();
    (p.CardAmount, p.PayNowReason).Should().Be((0m, "too_old"));
  }

  [Fact]
  public async Task Quote_uses_the_fee_calculator_on_the_picked_total()
  {
    var snap = Snapshot([CardLot(1, 40m), Lot(2, LotSource.PayNow, 26m, Now.AddDays(-5))], Payment(1, 40m));
    var svc = Service(snap, new FakePiecesSync(Synced(true, Fact("int_1", 40m))));
    var q = (await svc.Quote("u", [new QuotePick(Id(1), 20m), new QuotePick(Id(2), 26m)])).Get();
    q.FeeSpec.Should().Be(TwoAndHalf);
    (q.TotalGross, q.TotalFee, q.TotalNet).Should().Be((46m, 1.15m, 44.85m));
    q.PayNowLeg!.Fee.Should().Be(1.15m);
    q.CardLegs.Single().Fee.Should().Be(0m);
    q.IssuedAt.Should().Be(Now);
    q.ExpiresAt.Should().Be(Now.AddMinutes(10));
    q.SyncedAt.Should().Be(Now.AddSeconds(-20));

    // the same inputs always give the same quoteHash
    (await svc.Quote("u", [new QuotePick(Id(2), 26m), new QuotePick(Id(1), 20m)])).Get().QuoteHash.Should().Be(q.QuoteHash);
  }

  [Fact]
  public async Task BuildQuoteInput_feeds_Check_for_a_later_create()
  {
    var snap = Snapshot([Lot(1, LotSource.PayNow, 26m)]);
    var svc = Service(snap, new FakePiecesSync(Synced(true)));
    var picks = new[] { new QuotePick(Id(1), 26m) };
    var token = (await svc.Quote("u", picks)).Get().QuoteHash;
    var input = (await svc.BuildQuoteInput("u", picks)).Get();
    WithdrawalQuoter.Check(token, input, Now.AddMinutes(1), out _).Should().Be(QuoteTokenCheck.Valid);
  }

  [Fact]
  public async Task Quote_problems_flow_through()
  {
    var svc = Service(Snapshot([Lot(1, LotSource.PayNow, 5m)]), new FakePiecesSync(Synced(true)));
    Problem(await svc.Quote("u", [new QuotePick(Id(1), 5.01m)])).Code.Should().Be("amount_exceeds_available");
    Problem(await svc.Quote("u", [new QuotePick(Id(7), 1m)])).Code.Should().Be("piece_not_found");
    Problem(await svc.Quote("u", [new QuotePick(Id(1), 1.234m)])).Code.Should().Be("amount_invalid");

    // no wallet: nothing to pick from
    var empty = Service(null, new FakePiecesSync(Synced(true)));
    (await empty.Pieces("u")).Get().Pieces.Should().BeEmpty();
    Problem(await empty.Quote("u", [new QuotePick(Id(1), 1m)])).Code.Should().Be("piece_not_found");
  }

  [Fact]
  public async Task Lots_hanging_off_one_intent_share_its_room_never_one_budget_each()
  {
    var snap = Snapshot([
      new WalletLot(Id(1), WalletId0, LotSource.Card, Id(1001), Now.AddDays(-3), 30m, 30m, 0, 0),
      new WalletLot(Id(2), WalletId0, LotSource.Card, Id(1001), Now.AddDays(-2), 30m, 30m, 0, 0),
    ], Payment(1, 60m, Ours30));
    var sync = new FakePiecesSync(Synced(true, Fact("int_1", 60m, true, new GatewayRefundFact { Amount = 30m, Status = "SETTLED", Id = "rf_ours", RequestId = "wd-old-0" })));
    var view = (await Service(snap, sync).Pieces("u")).Get();
    view.Pieces.Sum(p => p.CardAmount).Should().Be(30m); // the intent has 30 left, in total
    view.Pieces.Select(p => p.CardAmount).Should().Equal(30m, 0m);
  }

  [Fact]
  public async Task Gateway_capture_is_capped_by_the_stored_one_and_an_ambiguous_one_is_unverified()
  {
    var snap = Snapshot([CardLot(1, 50m)], Payment(1, 40m));
    var p = (await Service(snap, new FakePiecesSync(Synced(true, Fact("int_1", 50m)))).Pieces("u")).Get().Pieces.Single();
    p.CardAmount.Should().Be(40m); // never more than the stored (credited) capture

    // two attempts took money: the gateway's own figure is ambiguous
    var doubled = new GatewayIntentFact
    {
      IntentId = "int_1", Status = "SUCCEEDED", CapturedAmount = 0m, Verified = true,
      Attempts = [new() { Status = "PAID", CapturedAmount = 40m }, new() { Status = "PAID", CapturedAmount = 40m }],
    };
    var view = (await Service(snap, new FakePiecesSync(Synced(true, doubled))).Pieces("u")).Get();
    view.Verified.Should().BeFalse();
    view.Pieces.Single().Verified.Should().BeFalse();
  }

  [Fact]
  public async Task A_failed_gateway_refund_that_is_ours_flags_the_intent_before_zinc_records_it()
  {
    var ours = Fragment(1, 20m, "wd-1-0"); // still Created in zinc
    var snap = Snapshot([CardLot(1, 20m)], Payment(1, 40m, ours)); // the 20 refund is reserved off the piece
    var sync = new FakePiecesSync(Synced(true, Fact("int_1", 40m, true,
      new GatewayRefundFact { Amount = 20m, Status = "FAILED", Id = "rf_1", RequestId = "wd-1-0" })));
    var p = (await Service(snap, sync).Pieces("u")).Get().Pieces.Single();
    (p.CardAmount, p.PayNowAmount, p.PayNowReason).Should().Be((0m, 20m, "card_refund_failed"));

    // a failed refund that is NOT ours (someone's dashboard attempt) does not flag it
    var other = new FakePiecesSync(Synced(true, Fact("int_1", 40m, true,
      new GatewayRefundFact { Amount = 20m, Status = "FAILED", Id = "rf_9", RequestId = "manual" })));
    (await Service(Snapshot([CardLot(1, 40m)], Payment(1, 40m)), other).Pieces("u")).Get().Pieces.Single().CardAmount.Should().Be(40m);
  }

  [Fact]
  public async Task The_fee_is_read_after_the_gateway_sync_not_before()
  {
    var order = new List<string>();
    var sync = new FakePiecesSync(Synced(true, Fact("int_1", 10m)))
    {
      Answer = _ => { order.Add("sync"); return Synced(true, Fact("int_1", 10m)); }
    };
    var svc = new WithdrawalPiecesService(
      new FakePiecesRepo(Snapshot([CardLot(1, 10m)], Payment(1, 10m))), sync, new FakeWithdrawalSettingsRepository(null),
      new OrderedFees(order), new FakePiecesConfig(), new FixedClock(Now));
    await svc.Pieces("u");
    order.Should().Equal("sync", "fee");
  }

  private sealed class OrderedFees(List<string> order) : Domain.IFeeCalculator
  {
    public Task<CSharp_Result.Result<Domain.FeeSpec>> Current(Domain.FeeType type)
    {
      order.Add("fee");
      return Task.FromResult<CSharp_Result.Result<Domain.FeeSpec>>(TwoAndHalf);
    }
    public Task<CSharp_Result.Result<decimal>> Compute(Domain.FeeType type, decimal amount) => throw new NotSupportedException();
  }

  [Fact]
  public async Task Quote_fee_and_fee_spec_come_from_one_read()
  {
    var spec = new Domain.FeeSpec { Percentage = 2.5m, FlatAmount = 0.30m, Cap = 1m };
    var svc = Service(Snapshot([Lot(1, LotSource.PayNow, 100m)]), new FakePiecesSync(Synced(true)), fee: spec);
    var q = (await svc.Quote("u", [new QuotePick(Id(1), 100m)])).Get();
    q.FeeSpec.Should().Be(spec);
    q.TotalFee.Should().Be(spec.Fee(100m)).And.Be(1m);
  }

  [Fact]
  public async Task Two_payment_rows_on_one_intent_share_one_room()
  {
    var snap = Snapshot([CardLot(1, 30m, Now.AddDays(-3)), CardLot(2, 30m, Now.AddDays(-2))],
      Payment(1, 60m, Ours30), Payment(2, 60m) with { IntentId = "int_1" });
    var sync = new FakePiecesSync(Synced(true, Fact("int_1", 60m, true, new GatewayRefundFact { Amount = 30m, Status = "SETTLED", Id = "rf_ours", RequestId = "wd-old-0" })));
    var view = (await Service(snap, sync).Pieces("u")).Get();
    view.Pieces.Sum(p => p.CardAmount).Should().Be(30m);
    sync.Calls.Should().ContainSingle().Which.Should().Equal("int_1");
  }

  [Fact]
  public async Task A_lot_that_cannot_use_the_card_does_not_eat_the_intents_room()
  {
    var old = CardLot(1, 30m, Now.AddDays(-200)); // too old: all PayNow
    var young = CardLot(2, 30m, Now.AddDays(-2));
    var snap = Snapshot([old, young], Payment(1, 60m, Ours30), Payment(2, 60m) with { IntentId = "int_1" });
    var sync = new FakePiecesSync(Synced(true, Fact("int_1", 60m, true, new GatewayRefundFact { Amount = 30m, Status = "SETTLED", Id = "rf_ours", RequestId = "wd-old-0" })));
    var view = (await Service(snap, sync, settings: new() { CardRefundEnabled = true, PayNowMode = PayNowMode.Disabled, SweepEnabled = false }).Pieces("u")).Get();
    view.Pieces.Single(p => p.LotId == Id(2)).CardAmount.Should().Be(30m);
    view.Pieces.Single(p => p.LotId == Id(1)).Should().Match<WithdrawablePiece>(p => p.CardAmount == 0m && p.BlockedAmount == 30m);
  }

  [Fact]
  public async Task A_sibling_payment_row_with_a_used_up_lot_still_claims_its_fragments()
  {
    var open = Fragment(2, 30m, "wd-9-0"); // reserved on the sibling row, not yet listed by the gateway
    var snap = Snapshot([CardLot(1, 30m), new WalletLot(Id(2), WalletId0, LotSource.Card, Id(1002), Now.AddDays(-4), 30m, 0m, 0, 30m)],
      Payment(1, 50m), Payment(2, 50m, open) with { IntentId = "int_1" });
    var p = (await Service(snap, new FakePiecesSync(Synced(true, Fact("int_1", 50m)))).Pieces("u")).Get().Pieces.Single();
    p.CardAmount.Should().Be(20m); // 50 - 30 reserved elsewhere on the same intent
  }

  [Fact]
  public async Task A_lot_less_duplicate_row_that_never_captured_does_not_zero_the_room()
  {
    var ghost = Payment(2, 50m) with { Status = "REQUIRES_PAYMENT_METHOD", CapturedAmount = 0m, IntentId = "int_1" };
    var snap = Snapshot([CardLot(1, 30m)], Payment(1, 50m), ghost);
    var p = (await Service(snap, new FakePiecesSync(Synced(true, Fact("int_1", 50m)))).Pieces("u")).Get().Pieces.Single();
    p.CardAmount.Should().Be(30m);
  }

  [Fact]
  public async Task An_ambiguous_gateway_capture_is_still_bounded_by_what_the_gateway_states()
  {
    var snap = Snapshot([CardLot(1, 50m)], Payment(1, 50m));
    var doubled = new GatewayIntentFact
    {
      IntentId = "int_1", Status = "SUCCEEDED", CapturedAmount = 0m, Verified = true,
      Attempts = [new() { Status = "PAID", CapturedAmount = 10m }, new() { Status = "PAID", CapturedAmount = 10m }],
    };
    var p = (await Service(snap, new FakePiecesSync(Synced(true, doubled))).Pieces("u")).Get().Pieces.Single();
    (p.CardAmount, p.Verified).Should().Be((0m, false)); // 50 stored, but the paid attempts sum to 20: the 30 gap is quarantined (review #3)
    (p.BlockedAmount, p.BlockedReason).Should().Be((50m, "funding_reversed"));
  }

  [Fact]
  public async Task Every_figure_the_gateway_states_bounds_the_capture_and_none_means_no_room()
  {
    var snap = Snapshot([CardLot(1, 50m)], Payment(1, 50m));
    GatewayIntentFact F(decimal intent, params decimal[] attempts) => new()
    {
      IntentId = "int_1", Status = "SUCCEEDED", CapturedAmount = intent, Verified = true,
      Attempts = attempts.Select(a => new GatewayAttemptFact { Status = "PAID", CapturedAmount = a }).ToArray(),
    };
    async Task<decimal> Card(GatewayIntentFact f) =>
      (await Service(snap, new FakePiecesSync(Synced(true, f))).Pieces("u")).Get().Pieces.Single().CardAmount;

    // review #3: a gateway figure below the 50 zinc credited means money left outside zinc: quarantined
    (await Card(F(20m, 50m))).Should().Be(0m); // one attempt says 50, the intent says 20
    (await Card(F(50m, 20m))).Should().Be(0m); // the attempt says 20, the intent 50
    (await Card(F(0m, 0m, 0m))).Should().Be(0m); // nothing positive stated: nothing to vouch for
    (await Card(F(50m, 50m))).Should().Be(50m);
  }

  [Fact]
  public async Task Quote_below_the_fee_is_amount_below_fee()
  {
    var svc = Service(Snapshot([Lot(1, LotSource.PayNow, 1m)]), new FakePiecesSync(Synced(true)),
      fee: new Domain.FeeSpec { Percentage = 0m, FlatAmount = 5m });
    var e = Problem(await svc.Quote("u", [new QuotePick(Id(1), 1m)]));
    (e.Code, e.Status).Should().Be(("amount_below_fee", 400));
  }

  [Fact]
  public async Task A_card_lot_without_an_airwallex_payment_is_blocked_with_nothing_to_verify()
  {
    var snap = Snapshot([new WalletLot(Id(1), WalletId0, LotSource.Card, null, Now.AddDays(-2), 10m, 10m, 0, 0)]);
    var sync = new FakePiecesSync(Synced(true));
    var view = (await Service(snap, sync).Pieces("u")).Get();
    var p = view.Pieces.Single();
    // review #6: card money whose funding can never be proven is not cash
    (p.CardAmount, p.PayNowAmount, p.BlockedAmount, p.BlockedReason, p.Verified).Should().Be((0m, 0m, 10m, "funding_unverified", true));
    sync.Calls.Should().BeEmpty();
  }

  [Fact]
  public async Task With_no_gateway_history_at_all_nothing_is_offered()
  {
    var snap = Snapshot([CardLot(1, 30m)], Payment(1, 30m));
    var view = (await Service(snap, new FakePiecesSync(Synced(false))).Pieces("u")).Get();
    view.Verified.Should().BeFalse();
    var p = view.Pieces.Single();
    // review #2: unknown room is not zero room: blocked, never PayNow
    (p.CardAmount, p.PayNowAmount, p.BlockedAmount, p.BlockedReason, p.Verified).Should().Be((0m, 0m, 30m, "funding_unverified", false));
  }

  [Fact]
  public async Task Broken_pieces_surface_as_pieces_unavailable()
  {
    var failure = new WithdrawalPiecesException("pieces_unavailable", 409, "not ready");
    var svc = Service(null, new FakePiecesSync(Synced(true)), repo: new FakePiecesRepo(null, failure));
    var e = Problem(await svc.Pieces("u"));
    (e.Code, e.Status).Should().Be(("pieces_unavailable", 409));
  }
}
