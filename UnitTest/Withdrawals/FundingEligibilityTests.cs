using System.Collections.Immutable;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals;

// Review 2026-12-18 findings #2, #3 and #6 (funding eligibility): money that came from a card, money whose
// origin is unknown, and card money that was refunded or reversed outside zinc must never become PayNow cash.
// Every test drives the REAL quoter, pieces service and leg service (LegWorld); each one reproduces the
// exploit and failed before the fix.
public class FundingEligibilityTests
{
  private static string Code<T>(Result<T> r) =>
    r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject.Code;

  private static async Task<WithdrawablePiece> Piece(LegWorld w, int lot) =>
    (await w.Pieces.Pieces(LegWorld.UserId, true)).Get().Pieces.Single(p => p.LotId == Id(lot));

  private static readonly WithdrawalSettingsRecord CardRefundsOff = WithdrawalSettingsRecord.Default with { CardRefundEnabled = false };

  // ------------------------------------------------------------------ #2 unknown room is not zero room

  [Fact]
  public async Task F2_card_money_whose_gateway_fact_is_missing_is_blocked_never_paynow()
  {
    var w = new LegWorld(x => x.Card(1, 100m));
    w.Unread.Add("int_1"); // timeout / outage / sync budget: the intent was never read

    var piece = await Piece(w, 1);
    (piece.CardAmount, piece.PayNowAmount, piece.BlockedAmount, piece.BlockedReason)
      .Should().Be((0m, 0m, 100m, PieceReason.FundingUnverified));
    Code(await w.Pieces.Quote(LegWorld.UserId, LegWorld.Picks((1, 100m)), true)).Should().Be(PiecesProblem.PieceNotWithdrawable);
  }

  [Fact]
  public async Task F2_quote_and_create_both_missing_the_fact_reserve_nothing()
  {
    var w = new LegWorld(x => x.Card(1, 100m));
    w.Unread.Add("int_1");
    var quote = await w.Pieces.Quote(LegWorld.UserId, LegWorld.Picks((1, 100m)), true);
    var created = await w.Svc.Create(LegWorld.UserId, new CreatePiecesWithdrawal(LegWorld.Picks((1, 100m)),
      quote.IsSuccess() ? quote.Get().QuoteHash : "none", LegWorld.Name, LegWorld.Phone, Guid.NewGuid()));

    created.IsFailure().Should().BeTrue("card money must never reserve a PayNow leg while its funding is unverified");
    w.Store.Should().BeEmpty();
    w.State.Balance.WithdrawReserve.Should().Be(0);
  }

  [Fact]
  public async Task F2_unverified_last_known_fact_never_turns_card_shortfall_into_paynow()
  {
    // card refunds are off, so the card piece would go PayNow, but its fact is only last-known
    var w = new LegWorld(x => { x.Card(1, 50m); x.Settings = CardRefundsOff; })
    {
      SyncVerified = false // last-known, not vouched for
    };
    var piece = await Piece(w, 1);
    (piece.CardAmount, piece.PayNowAmount, piece.BlockedAmount, piece.BlockedReason).Should().Be((0m, 0m, 50m, PieceReason.FundingUnverified));
  }

  [Fact]
  public async Task F2_approve_never_pays_a_card_funded_paynow_leg_without_a_fresh_verified_fact()
  {
    // card refunds switched off: the card piece legitimately goes PayNow, but it is still CARD money
    var w = new LegWorld(x => { x.Card(1, 50m); x.Settings = CardRefundsOff; });
    var p = await w.Create(LegWorld.Picks((1, 50m)));
    p.Legs.Single().Rail.Should().Be(WithdrawalLegRail.PayNow);

    w.Unread.Add("int_1");
    Code(await w.Approve(p.Id)).Should().Be("sync_unverified");
    w.Gateway.PayoutCalls.Should().BeEmpty();
    w.Now_(p.Id).Legs.Single().Verified.Should().BeFalse("the server must not vouch for a PayNow slice it could not check");

    // an admin re-sync that still cannot read the card intent does not mark it verified either
    (await w.Svc.Sync(p.Id)).IsSuccess().Should().BeTrue();
    w.Now_(p.Id).Legs.Single().Verified.Should().BeFalse();
    w.Gateway.PayoutCalls.Should().BeEmpty();

    // once the gateway answers, the same leg is paid
    w.Unread.Clear();
    (await w.Approve(p.Id)).IsSuccess().Should().BeTrue();
    w.Gateway.PayoutCalls.Should().ContainSingle();
  }

  [Fact]
  public async Task F2_approve_refuses_a_card_funded_paynow_leg_when_the_card_rail_became_viable()
  {
    var w = new LegWorld(x => { x.Card(1, 50m); x.Settings = CardRefundsOff; });
    var p = await w.Create(LegWorld.Picks((1, 50m)));
    w.Settings = WithdrawalSettingsRecord.Default; // card refunds back on: the money must go back to the card

    Code(await w.Approve(p.Id)).Should().Be("leg_rail_changed");
    w.Gateway.PayoutCalls.Should().BeEmpty();
    w.Now_(p.Id).Legs.Single().RailChangedReason.Should().Be(PieceReason.CardRailAvailable);
  }

  // ------------------------------------------------------------------ #3 reversed funding is quarantined

  [Fact]
  public async Task F3_card_money_refunded_by_hand_on_the_dashboard_is_quarantined_not_paynow()
  {
    var w = new LegWorld(x => { x.Card(1, 100m); x.ExternalRefundIntent = "int_1"; x.ExternalRefunded = 100m; });
    var piece = await Piece(w, 1);
    (piece.CardAmount, piece.PayNowAmount, piece.BlockedAmount, piece.BlockedReason)
      .Should().Be((0m, 0m, 100m, PieceReason.FundingReversed));
    Code(await w.Pieces.Quote(LegWorld.UserId, LegWorld.Picks((1, 100m)), true)).Should().Be(PiecesProblem.PieceNotWithdrawable);
  }

  [Fact]
  public async Task F3_partly_refunded_card_money_quarantines_everything_left_on_that_intent()
  {
    // the 20 left outside zinc, so the balance overstates what this card funded: nothing of it may leave,
    // not even by card (the customer would get the 20 twice)
    var w = new LegWorld(x => { x.Card(1, 50m).PayNow(2, 10m); x.ExternalRefundIntent = "int_1"; x.ExternalRefunded = 20m; });
    var piece = await Piece(w, 1);
    (piece.CardAmount, piece.PayNowAmount, piece.BlockedAmount, piece.BlockedReason)
      .Should().Be((0m, 0m, 50m, PieceReason.FundingReversed));
    (await Piece(w, 2)).PayNowAmount.Should().Be(10m, "other funding is untouched");
  }

  [Fact]
  public async Task F3_old_card_money_refunded_outside_zinc_is_quarantined_too()
  {
    // past the card window card money legitimately goes PayNow, but not once money left the intent outside zinc
    var w = new LegWorld(x => { x.Card(1, 100m, ageDays: 200); x.ExternalRefundIntent = "int_1"; x.ExternalRefunded = 40m; });
    var piece = await Piece(w, 1);
    (piece.CardAmount, piece.PayNowAmount, piece.PayNowReason, piece.BlockedAmount, piece.BlockedReason)
      .Should().Be((0m, 0m, (string?)null, 100m, PieceReason.FundingReversed));
  }

  [Fact]
  public async Task F3_approve_refuses_a_paynow_leg_whose_card_funding_was_refunded_after_create()
  {
    var w = new LegWorld(x => x.Card(1, 100m, ageDays: 200));
    var p = await w.Create(LegWorld.Picks((1, 100m)));
    p.Legs.Single().Rail.Should().Be(WithdrawalLegRail.PayNow);

    w.ExternalRefundIntent = "int_1"; w.ExternalRefunded = 100m; // support refunds the deposit on the dashboard
    Code(await w.Approve(p.Id)).Should().Be("leg_rail_changed");
    w.Gateway.PayoutCalls.Should().BeEmpty();
    w.Now_(p.Id).Legs.Single().RailChangedReason.Should().Be(PieceReason.FundingReversed);
  }

  [Fact]
  public async Task F3_a_card_leg_that_lost_its_refund_room_cannot_be_switched_to_paynow()
  {
    var w = new LegWorld(x => x.Card(1, 50m));
    var p = await w.Create(LegWorld.Picks((1, 50m)));
    w.ExternalRefundIntent = "int_1"; w.ExternalRefunded = 50m;
    Code(await w.Approve(p.Id)).Should().Be("leg_rail_changed");
    var leg = w.Now_(p.Id).Legs.Single();
    leg.RailChangedReason.Should().Be(PieceReason.FundingReversed);

    Code(await w.Svc.SwitchToPayNow(p.Id, leg.Id, true, "owner switches the card money")).Should().Be("leg_not_failed");
    w.Gateway.PayoutCalls.Should().BeEmpty();
    w.Now_(p.Id).Legs.Should().OnlyContain(l => l.Rail == WithdrawalLegRail.Card);
  }

  [Fact]
  public async Task F3_money_refunded_outside_zinc_after_it_was_partly_spent_is_still_quarantined()
  {
    // review of the fix: 100 by card (old: PayNow rail), 50 spent on tickets, support refunds 50 by hand.
    // Room 50 == the 50 left, so comparing room to the money left hides the loss; the foreign refund is
    // measured directly instead.
    var w = new LegWorld(x => x.Card(1, 100m, ageDays: 200));
    w.State = LotEngine.Collect(w.State, Guid.NewGuid(), 50m).Get().State;
    w.ExternalRefundIntent = "int_1"; w.ExternalRefunded = 50m;
    var piece = await Piece(w, 1);
    (piece.PayNowAmount, piece.BlockedAmount, piece.BlockedReason).Should().Be((0m, 50m, PieceReason.FundingReversed));
  }

  [Fact]
  public async Task F3_a_paynow_leg_is_refused_when_its_intent_lost_money_outside_zinc_even_if_the_room_still_covers_it()
  {
    var w = new LegWorld(x => x.Card(1, 100m, ageDays: 200));
    var p = await w.Create(LegWorld.Picks((1, 50m))); // PayNow (too old); 50 stays usable
    w.State = LotEngine.Collect(w.State, Guid.NewGuid(), 50m).Get().State; // the other 50 is spent
    w.ExternalRefundIntent = "int_1"; w.ExternalRefunded = 50m; // room 50 still "covers" the 50 slice
    Code(await w.Approve(p.Id)).Should().Be("leg_rail_changed");
    w.Now_(p.Id).Legs.Single().RailChangedReason.Should().Be(PieceReason.FundingReversed);
    w.Gateway.PayoutCalls.Should().BeEmpty();
  }

  [Theory]
  [InlineData(true)]   // the card intent was refunded by hand after the claim
  [InlineData(false)]  // the card intent can no longer be read
  public async Task F2_F3_a_paynow_re_drive_of_card_money_needs_eligible_funding_now(bool reversed)
  {
    var w = new LegWorld(x => { x.Card(1, 50m); x.Settings = CardRefundsOff; });
    var p = await w.Create(LegWorld.Picks((1, 50m)));
    w.Gateway.PayoutBehavior = _ => new TimeoutException("Synthetic lost transfer response");
    (await w.Approve(p.Id)).IsFailure().Should().BeTrue();
    w.Now_(p.Id).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Processing); // claimed, outcome unknown
    w.Gateway.PayoutBehavior = null;

    if (reversed) { w.ExternalRefundIntent = "int_1"; w.ExternalRefunded = 50m; }
    else w.Unread.Add("int_1");
    Code(await w.Approve(p.Id)).Should().Be(reversed ? "leg_rail_changed" : "sync_unverified");
    w.Gateway.PayoutCalls.Should().HaveCount(1, "the re-drive could be the first real send of card money");

    // funding proven again: the SAME request is re-sent (idempotent at the gateway)
    w.ExternalRefunded = 0m; w.Unread.Clear();
    (await w.Approve(p.Id)).IsSuccess().Should().BeTrue();
    w.Gateway.PayoutCalls.Should().HaveCount(2);
    w.Gateway.PayoutCalls[1].Should().BeEquivalentTo(w.Gateway.PayoutCalls[0]);
  }

  [Theory]
  [InlineData(true)]   // the card slice comes first
  [InlineData(false)]  // the card slice comes last
  public async Task F2_F6_a_reopened_card_rail_never_waves_through_the_other_slices_of_a_re_drive(bool cardFirst)
  {
    // one claimed PayNow leg, two slices: card money (refunds off) and PayNow money
    var w = new LegWorld(x => { x.Card(1, 50m); x.PayNow(2, 30m); x.Settings = CardRefundsOff; });
    var p = await w.Create(LegWorld.Picks((1, 50m), (2, 30m)));
    var leg = p.Legs.Single();
    leg.Rail.Should().Be(WithdrawalLegRail.PayNow);
    leg.Slices.Should().HaveCount(2);
    w.Store[p.Id] = w.Store[p.Id] with {
      Legs = w.Store[p.Id].Legs.Select(l => l with {
        Slices = (cardFirst ? l.Slices.OrderBy(s => s.LotId == Id(1) ? 0 : 1) : l.Slices.OrderBy(s => s.LotId == Id(1) ? 1 : 0)).ToArray(),
      }).ToArray(),
    };
    w.Gateway.PayoutBehavior = _ => new TimeoutException("Synthetic lost transfer response");
    (await w.Approve(p.Id)).IsFailure().Should().BeTrue();
    w.Now_(p.Id).Legs.Single().Status.Should().Be(WithdrawalLegStatus.Processing);
    w.Gateway.PayoutBehavior = null;

    // the card rail reopens (soft: a claimed send may be repeated) while the OTHER slice's lot turns out
    // to be of unknown origin (hard: it is not cash)
    w.Settings = WithdrawalSettingsRecord.Default;
    w.State = w.State with { Lots = w.State.Lots.Select(l => l.Id == Id(2) ? l with { Source = LotSource.Unknown } : l).ToImmutableArray() };

    Code(await w.Approve(p.Id)).Should().Be("leg_rail_changed");
    w.Gateway.PayoutCalls.Should().HaveCount(1, "the re-drive must not re-send cash for a slice that is not eligible");
  }

  [Fact]
  public async Task F3_only_consistent_zinc_evidence_explains_a_gateway_refund()
  {
    PiecesSyncResult Facts(params GatewayRefundFact[] r) => UnitTest.Withdrawals.Pieces.PieceWorld.Synced(true,
      UnitTest.Withdrawals.Pieces.PieceWorld.Fact("int_1", 50m, true, r));
    WithdrawalRefundFragment Frag(decimal amount, RefundFragmentStatus status, string? refundId = "rf_1") =>
      UnitTest.Withdrawals.Pieces.PieceWorld.Fragment(1, amount, "wd-1-L1-1", status, refundId);
    PiecePayment Pay(params WithdrawalRefundFragment[] f) => UnitTest.Withdrawals.Pieces.PieceWorld.Payment(1, 50m, f);
    decimal Loss(PiecePayment pay, GatewayRefundFact r) => IntentRoom.Evaluate("int_1", [pay], Facts(r)).ForeignLoss;

    var settled = new GatewayRefundFact { Amount = 20m, Status = "SETTLED", Id = "rf_1", RequestId = "wd-1-L1-1" };
    Loss(Pay(Frag(20m, RefundFragmentStatus.Settled)), settled).Should().Be(0m);                                  // id + request + amount
    Loss(Pay(Frag(20m, RefundFragmentStatus.Created, null)), settled with { Id = "rf_x" }).Should().Be(0m);      // request id only
    Loss(Pay(Frag(20m, RefundFragmentStatus.Settled)), settled with { RequestId = null }).Should().Be(0m);       // refund id only (reconciled)
    Loss(Pay(Frag(15m, RefundFragmentStatus.Settled)), settled).Should().Be(20m, "the amounts disagree");
    Loss(Pay(Frag(20m, RefundFragmentStatus.Failed)), settled).Should().Be(20m, "zinc says it failed, the gateway says it moved money");
    Loss(Pay(), settled with { Status = "FAILED" }).Should().Be(0m, "a failed refund moved no money");
    Loss(Pay(), settled with { Status = "CANCELLED" }).Should().Be(0m);
    Loss(Pay(), settled).Should().Be(20m);
  }

  // ------------------------------------------------------------------ #6 unclassified money is not cash

  [Fact]
  public async Task F6_unknown_funding_is_not_withdrawable_until_classified()
  {
    var w = new LegWorld(x => x.Other(1, LotSource.Unknown, 40m));
    var piece = await Piece(w, 1);
    (piece.PayNowAmount, piece.BlockedAmount, piece.BlockedReason).Should().Be((0m, 40m, PieceReason.UnknownSource));
    Code(await w.Pieces.Quote(LegWorld.UserId, LegWorld.Picks((1, 40m)), true)).Should().Be(PiecesProblem.PieceNotWithdrawable);
  }

  [Fact]
  public async Task F6_unknown_funding_past_the_card_window_is_paid_by_paynow()
  {
    // the Night 2 rehearsal: 728 top-ups whose Airwallex intent answers 404 stay Method NULL for good
    var w = new LegWorld(x => x.Other(1, LotSource.Unknown, 40m, ageDays: 200));
    var piece = await Piece(w, 1);
    (piece.PayNowAmount, piece.PayNowReason, piece.BlockedAmount).Should().Be((40m, PieceReason.UnknownSource, 0m));

    var p = await w.Create(LegWorld.Picks((1, 40m)));
    p.Legs.Single().Rail.Should().Be(WithdrawalLegRail.PayNow);
    p.Legs.Single().Slices.Single().Source.Should().Be(LotSource.Unknown);
    (await w.Approve(p.Id)).IsSuccess().Should().BeTrue();
    w.Gateway.PayoutCalls.Should().HaveCount(1);
    w.Now_(p.Id).Legs.Single().RailChangedReason.Should().BeNull();
  }

  [Fact]
  public async Task F6_a_young_unknown_lot_is_still_refused_at_the_window_edge()
  {
    // one day short of the card window (177 days with the defaults): could still be card money
    var w = new LegWorld(x => x.Other(1, LotSource.Unknown, 40m, ageDays: 176));
    var piece = await Piece(w, 1);
    (piece.PayNowAmount, piece.BlockedAmount, piece.BlockedReason).Should().Be((0m, 40m, PieceReason.UnknownSource));
    Code(await w.Pieces.Quote(LegWorld.UserId, LegWorld.Picks((1, 40m)), true)).Should().Be(PiecesProblem.PieceNotWithdrawable);
  }

  [Fact]
  public async Task F6_approve_pays_a_pending_paynow_leg_whose_old_lot_turned_unknown()
  {
    // reserved as PayNow money; the lot is then found to be of unknown origin, but it is past the card window
    var w = new LegWorld(x => x.PayNow(1, 40m, ageDays: 200));
    var p = await w.Create(LegWorld.Picks((1, 40m)));
    w.State = w.State with { Lots = w.State.Lots.Select(l => l with { Source = LotSource.Unknown }).ToImmutableArray() };
    w.Store[p.Id] = w.Store[p.Id] with {
      Legs = w.Store[p.Id].Legs.Select(l => l with { Slices = l.Slices.Select(s => s with { Source = LotSource.Unknown }).ToArray() }).ToArray(),
    };

    (await w.Approve(p.Id)).IsSuccess().Should().BeTrue();
    w.Gateway.PayoutCalls.Should().HaveCount(1);
    w.Now_(p.Id).Legs.Single().RailChangedReason.Should().BeNull();
  }

  [Fact]
  public async Task F6_a_card_lot_with_no_gateway_payment_is_not_cash()
  {
    var w = new LegWorld(x => x.Card(1, 40m));
    w.Payments.Clear(); // the lot claims a card payment zinc cannot find
    var piece = await Piece(w, 1);
    (piece.PayNowAmount, piece.BlockedAmount, piece.BlockedReason).Should().Be((0m, 40m, PieceReason.FundingUnverified));
  }

  [Fact]
  public async Task F6_approve_refuses_a_pending_paynow_leg_built_on_unknown_funding()
  {
    // a leg reserved before this fix from a lot whose origin is unknown
    var w = new LegWorld(x => x.PayNow(1, 40m));
    var p = await w.Create(LegWorld.Picks((1, 40m)));
    w.State = w.State with { Lots = w.State.Lots.Select(l => l with { Source = LotSource.Unknown }).ToImmutableArray() };
    w.Store[p.Id] = w.Store[p.Id] with {
      Legs = w.Store[p.Id].Legs.Select(l => l with { Slices = l.Slices.Select(s => s with { Source = LotSource.Unknown }).ToArray() }).ToArray(),
    };

    Code(await w.Approve(p.Id)).Should().Be("leg_rail_changed");
    w.Gateway.PayoutCalls.Should().BeEmpty();
    w.Now_(p.Id).Legs.Single().RailChangedReason.Should().Be(PieceReason.UnknownSource);
  }

  [Fact]
  public async Task F6_a_lot_reclassified_to_card_after_create_is_judged_by_the_card_rules_at_approve()
  {
    // reserved as PayNow while the lot looked like PayNow money; the method backfill then says it was a card
    var w = new LegWorld(x => { x.Card(1, 50m); x.Settings = CardRefundsOff; });
    var p = await w.Create(LegWorld.Picks((1, 50m)));
    w.Store[p.Id] = w.Store[p.Id] with {
      Legs = w.Store[p.Id].Legs.Select(l => l with { Slices = l.Slices.Select(s => s with { Source = LotSource.Unknown }).ToArray() }).ToArray(),
    };
    w.Settings = WithdrawalSettingsRecord.Default;
    Code(await w.Approve(p.Id)).Should().Be("leg_rail_changed");
    w.Now_(p.Id).Legs.Single().RailChangedReason.Should().Be(PieceReason.CardRailAvailable);
    w.Gateway.PayoutCalls.Should().BeEmpty();
  }
}
