using CSharp_Result;
using Domain;
using Domain.Exceptions;

using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals.Pieces;

// The pure rail rules and quote (Domain/Withdrawal/Pieces/WithdrawalQuoter.cs)
public class WithdrawalQuoterTests
{
  private static WithdrawalPiecesException Problem<T>(Result<T> r)
  {
    r.IsFailure().Should().BeTrue();
    return (WithdrawalPiecesException)r.FailureOrDefault()!;
  }

  private static decimal Fee(decimal gross, decimal pct = 2.5m) =>
    Math.Round(gross * pct / 100m, 2, MidpointRounding.ToEven);

  // ----------------------------------------------------- the owner's example

  [Fact]
  public void Owner_example_deposit_paynow_50_then_card_50_spend_60_leaves_40_on_the_card_piece()
  {
    var payNowTx = Id(1);
    var cardTx = Id(2);
    var state = new LotState(WalletId0);
    state = LotEngine.Deposit(state, payNowTx, Now.AddDays(-2), 50m, LotSource.PayNow).Get().State;
    state = LotEngine.Deposit(state, cardTx, Now.AddDays(-1), 50m, LotSource.Card, Id(1002)).Get().State;
    state = LotEngine.Collect(state, Id(3), 60m).Get().State; // FIFO: PayNow 50 first, then 10 of the card piece

    var inputs = state.Lots.Select(l => l.Source == LotSource.Card
      ? new PieceInput { Lot = l, Card = new("visa", "4242"), RefundRoom = 50m }
      : new PieceInput { Lot = l }).ToArray();
    var pieces = WithdrawalQuoter.Pieces(inputs, Defaults, Now);

    pieces.Where(p => p.Available > 0).Should().ContainSingle()
      .Which.Should().Match<WithdrawablePiece>(p => p.Source == LotSource.Card && p.Available == 40m
        && p.CardAmount == 40m && p.PayNowAmount == 0m && p.BlockedAmount == 0m);

    var cardPiece = pieces.Single(p => p.Source == LotSource.Card);
    var fee = Fee(40m); // 1.00 at 2.5%
    var quote = WithdrawalQuoter.Quote(Input(pieces, fee, new QuotePick(cardPiece.LotId, 40m))).Get();

    quote.CardLegs.Should().ContainSingle();
    quote.CardLegs[0].Gross.Should().Be(40m);
    quote.CardLegs[0].Fee.Should().Be(1.00m); // no PayNow leg: the whole fee comes off the card leg
    quote.CardLegs[0].Net.Should().Be(39.00m);
    quote.CardLegs[0].AbsorbedByFee.Should().BeFalse();
    quote.PayNowLeg.Should().BeNull();
    quote.NeedsPayNowDetails.Should().BeFalse();
    (quote.TotalGross, quote.TotalFee, quote.TotalNet).Should().Be((40m, 1.00m, 39.00m));
  }

  // ------------------------------------------------------------- rail rules

  [Fact]
  public void Sources_map_to_their_rails()
  {
    var pieces = Build(null,
      Plain(1, LotSource.PayNow, 10m),
      Plain(2, LotSource.AdminCredit, 10m),
      Plain(3, LotSource.Unknown, 10m),
      Plain(4, LotSource.Promo, 10m));
    pieces.Select(p => (p.PayNowAmount, p.PayNowReason, p.BlockedAmount, p.BlockedReason)).Should().Equal(
      (10m, "paynow_deposit", 0m, null),
      (10m, "admin_credit", 0m, null),
      (0m, null, 10m, "unknown_source"), // review #6: unclassified funding is not cash
      (0m, null, 10m, "promo"));
    pieces.Should().OnlyContain(p => p.Card == null && p.CardRailUntil == null);
  }

  [Fact]
  public void Unknown_source_turns_paynow_at_the_same_age_a_card_piece_does()
  {
    // payments whose gateway intent is gone (Airwallex 404) can never be classified: once even card money
    // would leave by PayNow, the unknown method no longer matters (nobody is locked out of their money)
    var pieces = Build(null,
      Plain(1, LotSource.Unknown, 10m, createdAt: Now.AddDays(-176.9)),
      Plain(2, LotSource.Unknown, 10m, createdAt: Now.AddDays(-177)),
      Plain(3, LotSource.Unknown, 10m, createdAt: Now.AddDays(-400)),
      Card(4, 10m, 10m, createdAt: Now.AddDays(-177)));
    pieces.Select(p => (p.LotId, p.CardAmount, p.PayNowAmount, p.PayNowReason, p.BlockedAmount, p.BlockedReason)).Should().Equal(
      (Id(3), 0m, 10m, "unknown_source", 0m, null),
      (Id(2), 0m, 10m, "unknown_source", 0m, null),
      (Id(4), 0m, 10m, "too_old", 0m, null),
      (Id(1), 0m, 0m, null, 10m, "unknown_source")); // younger: may be card money that must go back to its card
    pieces.Where(p => p.Source == LotSource.Unknown).Should().OnlyContain(p => p.Card == null && p.CardRailUntil == null && p.PaymentId == null);
  }

  [Fact]
  public void Unknown_source_age_follows_the_config_and_the_paynow_switch()
  {
    var s = new PieceSettings { CardRefundMaxAgeDays = 30, CardRefundSafetyDays = 5 };
    Build(s, Plain(1, LotSource.Unknown, 10m, createdAt: Now.AddDays(-24.9))).Single().BlockedReason.Should().Be("unknown_source");
    Build(s, Plain(2, LotSource.Unknown, 10m, createdAt: Now.AddDays(-25))).Single().PayNowAmount.Should().Be(10m);

    var off = Build(Defaults with { PayNowMode = PayNowMode.Disabled }, Plain(3, LotSource.Unknown, 10m, createdAt: Now.AddDays(-200))).Single();
    (off.PayNowAmount, off.BlockedAmount, off.BlockedReason).Should().Be((0m, 10m, "paynow_disabled"));
  }

  [Fact]
  public void An_old_unknown_piece_quotes_a_paynow_leg_and_shows_in_the_paynow_source()
  {
    var pieces = Build(null, Plain(1, LotSource.Unknown, 40m, createdAt: Now.AddDays(-200)), Plain(2, LotSource.PayNow, 10m));
    var quote = WithdrawalQuoter.Quote(Input(pieces, Fee(40m), new QuotePick(Id(1), 40m))).Get();
    quote.CardLegs.Should().BeEmpty();
    quote.PayNowLeg!.Parts.Should().Equal(new QuotePayNowPart(Id(1), 40m, "unknown_source"));
    quote.NeedsPayNowDetails.Should().BeTrue();

    var payNow = WithdrawalSources.Rows(pieces).Single(r => r.Kind == WithdrawalSourceKind.PayNow);
    (payNow.Available, payNow.Reasons).Should().BeEquivalentTo((50m, new[] { "paynow_deposit", "unknown_source" }));
    WithdrawalSources.Allocate(pieces, WithdrawalSource.PayNowKey, 50m).Get().Picks.Select(p => p.LotId).Should().Equal(Id(1), Id(2));
  }

  [Fact]
  public void A_young_unknown_piece_still_cannot_be_quoted()
  {
    var pieces = Build(null, Plain(1, LotSource.Unknown, 40m));
    Problem(WithdrawalQuoter.Quote(Input(pieces, Fee(40m), new QuotePick(Id(1), 40m)))).Code.Should().Be(PiecesProblem.PieceNotWithdrawable);
  }

  [Fact]
  public void Refund_room_smaller_than_available_splits_the_piece()
  {
    var p = Build(null, Card(1, 30m, room: 12.5m)).Single();
    // review #3: the card intent backs only 12.5; the rest is quarantined, never PayNow
    (p.CardAmount, p.PayNowAmount, p.BlockedAmount).Should().Be((12.5m, 0m, 17.5m));
    (p.PayNowReason, p.BlockedReason).Should().Be(((string?)null, "funding_reversed"));
    p.Card.Should().Be(new PieceCard("visa", "4242"));
  }

  [Fact]
  public void Refund_room_larger_than_available_is_capped_and_a_negative_room_is_none()
  {
    Build(null, Card(1, 30m, room: 99m)).Single().CardAmount.Should().Be(30m);
    var p = Build(null, Card(1, 30m, room: -5m)).Single();
    (p.CardAmount, p.PayNowAmount, p.BlockedAmount, p.BlockedReason).Should().Be((0m, 0m, 30m, "funding_reversed"));
  }

  [Fact]
  public void Card_age_boundary_is_177_days_with_the_defaults()
  {
    var young = Build(null, Card(1, 10m, 10m, createdAt: Now.AddDays(-176.9))).Single();
    (young.CardAmount, young.PayNowAmount).Should().Be((10m, 0m));

    var old = Build(null, Card(2, 10m, 10m, createdAt: Now.AddDays(-177))).Single();
    (old.CardAmount, old.PayNowAmount, old.PayNowReason).Should().Be((0m, 10m, "too_old"));
    old.CardRailUntil.Should().Be(Now); // created + (180 - 3) days
  }

  [Fact]
  public void Age_window_follows_the_config()
  {
    var s = new PieceSettings { CardRefundMaxAgeDays = 30, CardRefundSafetyDays = 5 };
    Build(s, Card(1, 10m, 10m, createdAt: Now.AddDays(-24.9))).Single().CardAmount.Should().Be(10m);
    Build(s, Card(2, 10m, 10m, createdAt: Now.AddDays(-25))).Single().PayNowReason.Should().Be("too_old");
  }

  [Fact]
  public void A_prior_failed_card_leg_moves_the_whole_piece_to_paynow()
  {
    var p = Build(null, Card(1, 10m, 10m, failed: true)).Single();
    (p.CardAmount, p.PayNowAmount, p.PayNowReason).Should().Be((0m, 10m, "card_refund_failed"));
  }

  [Fact]
  public void Card_refunds_disabled_moves_card_parts_to_paynow()
  {
    var p = Build(new PieceSettings { CardRefundEnabled = false }, Card(1, 10m, 10m)).Single();
    (p.CardAmount, p.PayNowAmount, p.PayNowReason).Should().Be((0m, 10m, "card_refund_disabled"));
  }

  [Fact]
  public void Paynow_mode_disabled_blocks_every_paynow_part()
  {
    var s = new PieceSettings { PayNowMode = PayNowMode.Disabled };
    var pieces = Build(s, Plain(1, LotSource.PayNow, 10m), Card(2, 30m, room: 20m), Card(3, 5m, 5m, failed: true));
    pieces[0].Should().Match<WithdrawablePiece>(p => p.PayNowAmount == 0 && p.BlockedAmount == 10m && p.BlockedReason == "paynow_disabled" && p.PayNowReason == null);
    pieces[1].Should().Match<WithdrawablePiece>(p => p.CardAmount == 20m && p.PayNowAmount == 0 && p.BlockedAmount == 10m && p.BlockedReason == "funding_reversed");
    pieces[2].Should().Match<WithdrawablePiece>(p => p.CardAmount == 0 && p.BlockedAmount == 5m);

    // the card part is still withdrawable, the blocked rest is not
    var ok = WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(pieces[1].LotId, 20m)));
    ok.IsSuccess().Should().BeTrue();
    Problem(WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(pieces[1].LotId, 25m)))).Code
      .Should().Be("piece_not_withdrawable");
    Problem(WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(pieces[0].LotId, 1m)))).Code
      .Should().Be("piece_not_withdrawable");
  }

  [Fact]
  public void Settings_precedence_disabled_then_too_old_then_failed()
  {
    var old = Now.AddDays(-200);
    Build(new PieceSettings { CardRefundEnabled = false }, Card(1, 1m, 1m, old, failed: true)).Single()
      .PayNowReason.Should().Be("card_refund_disabled");
    Build(null, Card(2, 1m, 1m, old, failed: true)).Single().PayNowReason.Should().Be("too_old");
  }

  [Fact]
  public void Rails_always_add_up_to_available()
  {
    var pieces = Build(new PieceSettings { PayNowMode = PayNowMode.Disabled },
      Card(1, 33.33m, 10m), Plain(2, LotSource.Promo, 4m), Plain(3, LotSource.PayNow, 2.5m));
    pieces.Should().OnlyContain(p => p.CardAmount + p.PayNowAmount + p.BlockedAmount == p.Available);
  }

  // ------------------------------------------------------------- the quote

  [Fact]
  public void Partial_pick_inside_a_piece_uses_the_card_part_and_never_spills_into_quarantine()
  {
    var pieces = Build(null, Card(1, 50m, room: 25m));
    // review #3: the 25 the intent no longer backs is blocked, not PayNow
    Problem(WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), 40m)))).Code.Should().Be("piece_not_withdrawable");
    var q = WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), 25m))).Get();
    q.CardLegs.Should().ContainSingle().Which.Gross.Should().Be(25m);
    q.PayNowLeg.Should().BeNull();

    // a pick inside the card part never touches PayNow
    var small = WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), 10m))).Get();
    small.CardLegs.Single().Gross.Should().Be(10m);
    small.PayNowLeg.Should().BeNull();
  }

  [Fact]
  public void One_card_leg_per_picked_card_piece_and_one_paynow_leg_with_parts()
  {
    var pieces = Build(null, Card(1, 10m, 10m, Now.AddDays(-3)), Card(2, 10m, 10m, Now.AddDays(-2)),
      Plain(3, LotSource.PayNow, 7m, Now.AddDays(-4)), Plain(4, LotSource.AdminCredit, 3m, Now.AddDays(-1)));
    var q = WithdrawalQuoter.Quote(Input(pieces, 0m,
      new QuotePick(Id(4), 3m), new QuotePick(Id(2), 10m), new QuotePick(Id(1), 4m), new QuotePick(Id(3), 7m))).Get();
    q.CardLegs.Select(l => (l.LotId, l.Gross)).Should().Equal((Id(1), 4m), (Id(2), 10m)); // createdAt asc
    q.PayNowLeg!.Gross.Should().Be(10m);
    q.PayNowLeg.Parts.Select(p => (p.LotId, p.Amount, p.Reason)).Should().Equal(
      (Id(3), 7m, "paynow_deposit"), (Id(4), 3m, "admin_credit"));
    q.TotalGross.Should().Be(24m);
  }

  [Fact]
  public void Fee_comes_off_the_paynow_leg_first()
  {
    var pieces = Build(null, Card(1, 20m, 20m), Plain(2, LotSource.PayNow, 26m));
    var q = WithdrawalQuoter.Quote(Input(pieces, 1.15m, new QuotePick(Id(1), 20m), new QuotePick(Id(2), 26m))).Get();
    q.PayNowLeg!.Should().Match<QuotePayNowLeg>(l => l.Gross == 26m && l.Fee == 1.15m && l.Net == 24.85m && !l.AbsorbedByFee);
    q.CardLegs.Single().Should().Match<QuoteCardLeg>(l => l.Fee == 0m && l.Net == 20m);
    (q.TotalGross, q.TotalFee, q.TotalNet).Should().Be((46m, 1.15m, 44.85m));
    q.NeedsPayNowDetails.Should().BeTrue();
  }

  [Fact]
  public void A_fee_bigger_than_the_paynow_leg_spills_onto_the_newest_card_leg_first()
  {
    var pieces = Build(null,
      Card(1, 10m, 10m, Now.AddDays(-5)), Card(2, 10m, 10m, Now.AddDays(-1)), Plain(3, LotSource.PayNow, 1m, Now.AddDays(-9)));
    var q = WithdrawalQuoter.Quote(Input(pieces, 3m,
      new QuotePick(Id(1), 10m), new QuotePick(Id(2), 10m), new QuotePick(Id(3), 1m))).Get();
    q.PayNowLeg!.Should().Match<QuotePayNowLeg>(l => l.Fee == 1m && l.Net == 0m && l.AbsorbedByFee);
    q.CardLegs.Single(l => l.LotId == Id(2)).Fee.Should().Be(2m); // newest piece first
    q.CardLegs.Single(l => l.LotId == Id(1)).Fee.Should().Be(0m);
    q.TotalFee.Should().Be(3m);
    q.NeedsPayNowDetails.Should().BeFalse(); // the only PayNow leg is absorbed
  }

  [Fact]
  public void Fee_overflow_moves_to_the_next_newest_card_leg()
  {
    var pieces = Build(null, Card(1, 10m, 10m, Now.AddDays(-5)), Card(2, 1m, 1m, Now.AddDays(-1)));
    var q = WithdrawalQuoter.Quote(Input(pieces, 2.5m, new QuotePick(Id(1), 10m), new QuotePick(Id(2), 1m))).Get();
    q.CardLegs.Single(l => l.LotId == Id(2)).Should().Match<QuoteCardLeg>(l => l.Fee == 1m && l.Net == 0m && l.AbsorbedByFee);
    q.CardLegs.Single(l => l.LotId == Id(1)).Should().Match<QuoteCardLeg>(l => l.Fee == 1.5m && l.Net == 8.5m && !l.AbsorbedByFee);
  }

  [Fact]
  public void A_leg_reduced_to_zero_is_absorbed_by_the_fee_while_the_whole_still_nets_something()
  {
    var pieces = Build(null, Card(1, 1m, 1m), Plain(2, LotSource.PayNow, 5m));
    var q = WithdrawalQuoter.Quote(Input(pieces, 1m, new QuotePick(Id(1), 1m), new QuotePick(Id(2), 5m))).Get();
    q.PayNowLeg!.Fee.Should().Be(1m);
    var cardPieces = Build(null, Card(1, 1m, 1m), Plain(2, LotSource.PayNow, 1m, Now.AddDays(-9)));
    var spill = WithdrawalQuoter.Quote(Input(cardPieces, 1.5m, new QuotePick(Id(1), 1m), new QuotePick(Id(2), 1m))).Get();
    spill.PayNowLeg.Should().Match<QuotePayNowLeg>(l => l.Net == 0m && l.AbsorbedByFee);
    spill.CardLegs.Single().Net.Should().Be(0.5m);
    spill.NeedsPayNowDetails.Should().BeFalse();
  }

  [Fact]
  public void A_fee_that_eats_the_whole_withdrawal_is_amount_below_fee()
  {
    var pieces = Build(null, Card(1, 1m, 1m));
    var e = Problem(WithdrawalQuoter.Quote(Input(pieces, 1m, new QuotePick(Id(1), 1m))));
    (e.Code, e.Status).Should().Be(("amount_below_fee", 400));
  }

  [Fact]
  public void Each_leg_fee_is_consistent_gross_minus_fee_is_net()
  {
    var pieces = Build(null, Card(1, 30m, 30m), Plain(2, LotSource.PayNow, 5m));
    var q = WithdrawalQuoter.Quote(Input(pieces, 3.75m, new QuotePick(Id(1), 30m), new QuotePick(Id(2), 5m))).Get();
    q.CardLegs.Should().OnlyContain(l => l.Gross - l.Fee == l.Net);
    (q.PayNowLeg!.Gross - q.PayNowLeg.Fee).Should().Be(q.PayNowLeg.Net);
    (q.CardLegs.Sum(l => l.Fee) + q.PayNowLeg.Fee).Should().Be(3.75m);
  }

  // --------------------------------------------------------- pick problems

  [Fact]
  public void Promo_pick_is_not_withdrawable()
  {
    var pieces = Build(null, Plain(1, LotSource.Promo, 10m));
    var e = Problem(WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), 5m))));
    (e.Code, e.Status).Should().Be(("piece_not_withdrawable", 400));
  }

  [Fact]
  public void Pick_above_available_is_rejected_with_the_lot_in_the_detail()
  {
    var pieces = Build(null, Plain(1, LotSource.PayNow, 10m));
    var e = Problem(WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), 10.01m))));
    (e.Code, e.Status).Should().Be(("amount_exceeds_available", 400));
    e.Message.Should().Contain(Id(1).ToString());
  }

  [Fact]
  public void Promo_pick_above_available_is_reported_as_exceeding_not_as_blocked()
  {
    var pieces = Build(null, Plain(1, LotSource.Promo, 10m));
    Problem(WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), 11m)))).Code.Should().Be("amount_exceeds_available");
  }

  [Fact]
  public void Unknown_piece_is_404()
  {
    var pieces = Build(null, Plain(1, LotSource.PayNow, 10m));
    var e = Problem(WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(9), 1m))));
    (e.Code, e.Status).Should().Be(("piece_not_found", 404));
  }

  [Theory]
  [InlineData("0")]
  [InlineData("-1")]
  [InlineData("1.001")]
  [InlineData("0.005")]
  public void Bad_amounts_are_invalid(string amount)
  {
    var pieces = Build(null, Plain(1, LotSource.PayNow, 10m));
    var e = Problem(WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)))));
    (e.Code, e.Status).Should().Be(("amount_invalid", 400));
  }

  [Fact]
  public void Two_decimals_and_trailing_zeros_are_valid()
  {
    var pieces = Build(null, Plain(1, LotSource.PayNow, 10m));
    WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), 1.10m))).IsSuccess().Should().BeTrue();
    WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), 1.100m))).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public void Duplicate_lot_and_empty_picks_are_invalid()
  {
    var pieces = Build(null, Plain(1, LotSource.PayNow, 10m));
    Problem(WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), 1m), new QuotePick(Id(1), 2m)))).Code
      .Should().Be("amount_invalid");
    Problem(WithdrawalQuoter.Quote(Input(pieces, 0m))).Code.Should().Be("amount_invalid");
    Problem(WithdrawalQuoter.NormalisePicks(null)).Code.Should().Be("amount_invalid");
  }

  [Fact]
  public void A_fee_above_the_total_is_refused()
  {
    var pieces = Build(null, Plain(1, LotSource.PayNow, 10m));
    Problem(WithdrawalQuoter.Quote(Input(pieces, 10.01m, new QuotePick(Id(1), 10m)))).Code.Should().Be("amount_invalid");
  }

  // -------------------------------------------------- verified flag + hash

  [Fact]
  public void Unverified_picked_piece_makes_the_quote_and_its_leg_unverified()
  {
    var pieces = Build(null, Card(1, 10m, 10m, verified: false), Card(2, 10m, 10m), Plain(3, LotSource.PayNow, 1m));
    var q = WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), 10m), new QuotePick(Id(2), 10m))).Get();
    q.Verified.Should().BeFalse();
    q.CardLegs.Single(l => l.LotId == Id(1)).Verified.Should().BeFalse();
    q.CardLegs.Single(l => l.LotId == Id(2)).Verified.Should().BeTrue();

    // an unverified piece that is NOT picked does not taint the quote
    WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(2), 10m), new QuotePick(Id(3), 1m))).Get().Verified.Should().BeTrue();
  }

  [Fact]
  public void Hash_is_stable_for_equal_inputs_and_independent_of_pick_order_and_synced_at()
  {
    var pieces = Build(null, Card(1, 20m, 20m), Plain(2, LotSource.PayNow, 26m));
    var a = WithdrawalQuoter.Quote(Input(pieces, 1.15m, new QuotePick(Id(1), 20m), new QuotePick(Id(2), 26m))).Get();
    var b = WithdrawalQuoter.Quote(Input(pieces, 1.15m, new QuotePick(Id(2), 26m), new QuotePick(Id(1), 20m)) with { SyncedAt = Now.AddSeconds(30) }).Get();
    b.QuoteHash.Should().Be(a.QuoteHash);
    a.QuoteHash.Should().MatchRegex("^[A-Za-z0-9_-]+$");
  }

  [Fact]
  public void Hash_changes_when_any_leg_or_input_changes()
  {
    var pieces = Build(null, Card(1, 20m, 20m), Plain(2, LotSource.PayNow, 26m));
    static string H(IReadOnlyList<WithdrawablePiece> p, decimal fee, string user = "user-1", FeeSpec? spec = null, params QuotePick[] picks) =>
      WithdrawalQuoter.Quote((Input(p, fee, picks) with { UserId = user, FeeSpec = spec ?? TwoAndHalf })).Get().QuoteHash;
    var picks = new[] { new QuotePick(Id(1), 20m), new QuotePick(Id(2), 26m) };
    var baseline = H(pieces, 1.15m, picks: picks);

    var variants = new List<string>
    {
      H(pieces, 1.16m, picks: picks), // a fee
      H(pieces, 1.15m, picks: [new(Id(1), 19.99m), new(Id(2), 26m)]), // a card leg
      H(pieces, 1.15m, picks: [new(Id(1), 20m), new(Id(2), 25.99m)]), // the paynow leg
      H(pieces, 1.15m, user: "user-2", picks: picks),
      H(pieces, 1.15m, spec: new FeeSpec { Percentage = 2.5m, FlatAmount = 0m, Cap = 5m }, picks: picks),
      H(Build(null, Card(1, 20m, 20m, failed: true), Plain(2, LotSource.PayNow, 26m)), 1.15m, picks: picks), // rails of a picked piece
      H(Build(null, Card(1, 21m, 21m), Plain(2, LotSource.PayNow, 26m)), 1.15m, picks: picks), // available of a picked piece
      H(Build(null, Card(1, 20m, 20m, verified: false), Plain(2, LotSource.PayNow, 26m)), 1.15m, picks: picks), // verified flag
    };
    variants.Should().OnlyHaveUniqueItems().And.NotContain(baseline);

    // a piece the quote does not pick is not part of its hash
    var withExtra = Build(null, Card(1, 20m, 20m), Plain(2, LotSource.PayNow, 26m), Plain(3, LotSource.PayNow, 5m));
    H(withExtra, 1.15m, picks: picks).Should().Be(baseline);
  }

  // ------------------------------------------------ whole cents, bounds, key

  [Fact]
  public void Availability_is_rounded_down_to_cents_so_the_wire_is_exact_and_always_pickable()
  {
    var lots = new[]
    {
      new PieceInput { Lot = Lot(1, LotSource.PayNow, 0.015m) },
      new PieceInput { Lot = Lot(2, LotSource.PayNow, 0.015m, Now.AddDays(-2)) },
      new PieceInput { Lot = Lot(3, LotSource.PayNow, 0.009m) },
    };
    var pieces = WithdrawalQuoter.Pieces(lots, Defaults, Now);
    pieces.Select(p => p.Available).Should().Equal(0.01m, 0.01m, 0m);
    pieces.Should().OnlyContain(p => p.CardAmount + p.PayNowAmount + p.BlockedAmount == p.Available);
    // the picks the customer can see are exactly the picks that quote
    WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), 0.01m), new QuotePick(Id(2), 0.01m))).Get().TotalGross.Should().Be(0.02m);
    Problem(WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), 0.02m)))).Code.Should().Be("amount_exceeds_available");
  }

  [Fact]
  public void Card_room_is_floored_too()
  {
    var p = Build(null, Card(1, 10m, room: 4.999m)).Single();
    (p.CardAmount, p.PayNowAmount, p.BlockedAmount).Should().Be((4.99m, 0m, 5.01m));
  }

  [Fact]
  public void An_absurd_pick_is_exceeds_available_never_an_overflow()
  {
    var pieces = Build(null, Plain(1, LotSource.PayNow, 10m), Plain(2, LotSource.PayNow, 10m));
    var big = decimal.MaxValue;
    var e = Problem(WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), big), new QuotePick(Id(2), big))));
    (e.Code, e.Status).Should().Be(("amount_exceeds_available", 400));
    Problem(WithdrawalQuoter.NormalisePicks([new QuotePick(Id(1), WithdrawalQuoter.MaxPick + 0.01m)])).Code.Should().Be("amount_exceeds_available");
    WithdrawalQuoter.NormalisePicks([new QuotePick(Id(1), WithdrawalQuoter.MaxPick)]).IsSuccess().Should().BeTrue();
  }

  [Fact]
  public void The_hash_is_keyed_a_token_from_another_key_never_verifies()
  {
    var pieces = Build(null, Card(1, 20m, 20m));
    var input = Input(pieces, 0.5m, new QuotePick(Id(1), 20m));
    var token = WithdrawalQuoter.Quote(input).Get().QuoteHash;
    var other = input with { Key = System.Text.Encoding.UTF8.GetBytes("another-quote-signing-key-xxxxxxxxx") };
    WithdrawalQuoter.Quote(other).Get().QuoteHash.Should().NotBe(token);
    WithdrawalQuoter.Check(token, other, Now, out _).Should().Be(QuoteTokenCheck.Changed);
    WithdrawalQuoter.Check(token, input, Now, out _).Should().Be(QuoteTokenCheck.Valid);
    // no key, no quote
    WithdrawalQuoter.Quote(input with { Key = [] }).IsFailure().Should().BeTrue();
  }

  [Fact]
  public void An_expired_token_cannot_be_re_dated_without_the_key()
  {
    var pieces = Build(null, Card(1, 20m, 20m));
    var input = Input(pieces, 0.5m, new QuotePick(Id(1), 20m));
    var token = WithdrawalQuoter.Quote(input).Get().QuoteHash;
    QuoteToken.TryParse(token, out _, out var mac).Should().BeTrue();
    var later = Now.AddMinutes(20);
    var redated = QuoteToken.Encode(later, mac);
    WithdrawalQuoter.Check(redated, input, later, out _).Should().Be(QuoteTokenCheck.Changed);
    WithdrawalQuoter.Check(token, input, later, out _).Should().Be(QuoteTokenCheck.Expired);
  }

  // -------------------------------------------------------- expiry / token

  [Fact]
  public void Quote_expires_ten_minutes_after_issue_and_the_token_carries_the_issue_time()
  {
    var pieces = Build(null, Plain(1, LotSource.PayNow, 10m));
    var q = WithdrawalQuoter.Quote(Input(pieces, 0m, new QuotePick(Id(1), 1m)) with { IssuedAt = Now.AddMilliseconds(789) }).Get();
    q.IssuedAt.Should().Be(Now); // whole seconds
    q.ExpiresAt.Should().Be(Now.AddMinutes(10));
    QuoteToken.TryParse(q.QuoteHash, out var issued, out var hash).Should().BeTrue();
    issued.Should().Be(Now);
    hash.Should().NotBeNullOrEmpty();
  }

  [Fact]
  public void Check_valid_expired_changed_malformed()
  {
    var pieces = Build(null, Card(1, 20m, 20m));
    var input = Input(pieces, 0.5m, new QuotePick(Id(1), 20m));
    var token = WithdrawalQuoter.Quote(input).Get().QuoteHash;

    WithdrawalQuoter.Check(token, input, Now.AddMinutes(9), out var fresh).Should().Be(QuoteTokenCheck.Valid);
    fresh!.QuoteHash.Should().Be(token);
    // a replacement for a changed/expired quote is issued NOW, never with the old token's time
    var later = Now.AddMinutes(11);
    WithdrawalQuoter.Check(token, input, later, out var replacement).Should().Be(QuoteTokenCheck.Expired);
    replacement!.IssuedAt.Should().Be(later);
    replacement.ExpiresAt.Should().Be(later.AddMinutes(10));
    var changedInput = Input(Build(null, Card(1, 20m, 20m, failed: true)), 0.5m, new QuotePick(Id(1), 20m));
    WithdrawalQuoter.Check(token, changedInput, Now.AddMinutes(1), out var changedQuote).Should().Be(QuoteTokenCheck.Changed);
    changedQuote!.IssuedAt.Should().Be(Now.AddMinutes(1));
    WithdrawalQuoter.Check("junk", input, Now, out var none).Should().Be(QuoteTokenCheck.Malformed);
    none.Should().BeNull();
    WithdrawalQuoter.Check(token, input with { IssuedAt = Now.AddMinutes(9) }, Now.AddMinutes(9), out _)
      .Should().Be(QuoteTokenCheck.Valid); // the token's issue time wins, not the request's
    WithdrawalQuoter.Check(token, input, Now.AddMinutes(10).AddSeconds(1), out _).Should().Be(QuoteTokenCheck.Expired);
    WithdrawalQuoter.Check(token, input, Now.AddMinutes(-5), out _).Should().Be(QuoteTokenCheck.Expired); // from the future
    WithdrawalQuoter.Check("not-a-token", input, Now, out _).Should().Be(QuoteTokenCheck.Malformed);
    WithdrawalQuoter.Check(null, input, Now, out _).Should().Be(QuoteTokenCheck.Malformed);

    // money changed since the quote
    var changed = Build(null, Card(1, 20m, 20m, failed: true));
    WithdrawalQuoter.Check(token, Input(changed, 0.5m, new QuotePick(Id(1), 20m)), Now, out _).Should().Be(QuoteTokenCheck.Changed);
    WithdrawalQuoter.Check(token, input with { Fee = 0.6m }, Now, out _).Should().Be(QuoteTokenCheck.Changed);
  }

  [Fact]
  public void A_client_cannot_extend_a_quote_by_editing_the_issue_time()
  {
    var pieces = Build(null, Card(1, 20m, 20m));
    var input = Input(pieces, 0.5m, new QuotePick(Id(1), 20m));
    var token = WithdrawalQuoter.Quote(input).Get().QuoteHash;
    QuoteToken.TryParse(token, out _, out var hash).Should().BeTrue();
    var forged = QuoteToken.Encode(Now.AddMinutes(30), hash);
    WithdrawalQuoter.Check(forged, input, Now.AddMinutes(31), out _).Should().Be(QuoteTokenCheck.Changed);
  }

  [Fact]
  public void Pieces_are_ordered_by_creation_then_id()
  {
    var pieces = Build(null, Plain(3, LotSource.PayNow, 1m, Now.AddDays(-1)), Plain(2, LotSource.PayNow, 1m, Now.AddDays(-2)),
      Plain(1, LotSource.PayNow, 1m, Now.AddDays(-1)));
    pieces.Select(p => p.LotId).Should().Equal(Id(2), Id(1), Id(3));
  }
}
