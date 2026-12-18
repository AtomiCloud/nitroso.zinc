using Domain.Payment;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using static UnitTest.Withdrawals.Pieces.PieceWorld;

namespace UnitTest.Withdrawals.Pieces;

// The shared pure per-intent room rule (also used by Z6 approve under the wallet lock)
public class IntentRoomTests
{
  private static IntentRoomResult Eval(GatewayIntentFact? fact, params PiecePayment[] rows) =>
    IntentRoom.Evaluate("int_1", rows.Select(r => r with { IntentId = "int_1" }),
      fact == null ? Synced(true) : Synced(fact.Verified, fact));

  [Fact]
  public void No_fact_means_no_room_and_unverified()
  {
    var r = Eval(null, Payment(1, 50m));
    (r.Room, r.Verified).Should().Be((0m, false));
  }

  [Fact]
  public void Room_is_capture_minus_gateway_refunds_minus_unlisted_fragments()
  {
    var f = Fragment(1, 5m, "wd-1-0");
    var r = Eval(Fact("int_1", 50m, true, new GatewayRefundFact { Amount = 10m, Status = "SETTLED" }), Payment(1, 50m, f));
    (r.Room, r.Verified, r.CardRefundFailed).Should().Be((35m, true, false));
  }

  [Fact]
  public void Smallest_positive_stored_capture_meets_every_positive_gateway_figure()
  {
    Eval(Fact("int_1", 30m), Payment(1, 50m), Payment(2, 40m)).Room.Should().Be(30m);
    Eval(Fact("int_1", 50m), Payment(1, 50m), Payment(2, 40m)).Room.Should().Be(40m);
    // a row that never captured says nothing
    Eval(Fact("int_1", 50m), Payment(1, 50m), Payment(2, 0m) with { Status = "REQUIRES_PAYMENT_METHOD" }).Room.Should().Be(50m);
    // no SUCCEEDED row with money: nothing is refundable
    Eval(Fact("int_1", 50m), Payment(1, 50m) with { Status = "CANCELLED" }).Room.Should().Be(0m);
  }

  [Fact]
  public void Sibling_rows_all_claim_the_same_room()
  {
    var a = Fragment(1, 20m, "wd-1-0");
    var b = Fragment(2, 10m, "wd-2-0");
    Eval(Fact("int_1", 50m), Payment(1, 50m, a), Payment(2, 50m, b)).Room.Should().Be(20m);
    // the same fragment listed under two rows counts once
    Eval(Fact("int_1", 50m), Payment(1, 50m, a), Payment(2, 50m, a)).Room.Should().Be(30m);
  }

  [Fact]
  public void An_ambiguous_capture_is_unverified_and_bounded()
  {
    var doubled = new GatewayIntentFact
    {
      IntentId = "int_1", Status = "SUCCEEDED", CapturedAmount = 0m, Verified = true,
      Attempts = [new() { Status = "PAID", CapturedAmount = 10m }, new() { Status = "PAID", CapturedAmount = 10m }],
    };
    var r = Eval(doubled, Payment(1, 50m));
    (r.Room, r.Verified).Should().Be((20m, false));
  }

  [Fact]
  public void A_failed_refund_of_ours_is_a_card_refund_failure_even_before_zinc_records_it()
  {
    var ours = Fragment(1, 5m, "wd-1-0");
    var stranger = new GatewayRefundFact { Amount = 5m, Status = "FAILED", Id = "rf_9", RequestId = "manual" };
    var mine = new GatewayRefundFact { Amount = 5m, Status = "FAILED", Id = "rf_1", RequestId = "wd-1-0" };
    Eval(Fact("int_1", 50m, true, mine), Payment(1, 50m, ours)).CardRefundFailed.Should().BeTrue();
    Eval(Fact("int_1", 50m, true, stranger), Payment(1, 50m, ours)).CardRefundFailed.Should().BeFalse();
    Eval(Fact("int_1", 50m), Payment(1, 50m, Fragment(1, 5m, "wd-3-0", RefundFragmentStatus.Failed))).CardRefundFailed.Should().BeTrue();
  }

  [Fact]
  public void Unverified_last_known_facts_give_an_unverified_room()
  {
    var r = Eval(Fact("int_1", 50m, verified: false), Payment(1, 50m));
    (r.Room, r.Verified).Should().Be((50m, false));
  }

  [Fact]
  public void Failed_and_cancelled_gateway_refunds_hold_no_money_like_the_refund_adapter_says()
  {
    foreach (var status in new[] { "FAILED", "CANCELLED", "cancelled" })
      Eval(Fact("int_1", 100m, true, new GatewayRefundFact { Amount = 30m, Status = status }), Payment(1, 100m)).Room.Should().Be(100m);
    Eval(Fact("int_1", 100m, true, new GatewayRefundFact { Amount = 30m, Status = "ACCEPTED" }), Payment(1, 100m)).Room.Should().Be(70m);
  }

  [Fact]
  public void Money_the_gateway_does_not_show_is_no_room()
  {
    var notPaid = new GatewayIntentFact { IntentId = "int_1", Status = "REQUIRES_PAYMENT_METHOD", CapturedAmount = 0m, Verified = true };
    Eval(notPaid, Payment(1, 50m)).Room.Should().Be(0m);
  }
}
