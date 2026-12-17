using Domain.Payment;
using FluentAssertions;

namespace UnitTest.Payments;

// Gateway webhooks arrive at-least-once and out of order. Replaying event
// sequences through the guard must end on the payment's true final state:
// a captured payment is never regressed to an earlier status / lower
// captured amount (prod had 137 credited deposits overwritten back to
// REQUIRES_PAYMENT_METHOD with CapturedAmount 0).
public class PaymentStatusGuardTests
{
  private static (string Status, decimal Captured) Replay(
    params (string Status, decimal Captured)[] events
  )
  {
    var state = ("REQUIRES_PAYMENT_METHOD", 0m);
    foreach (var e in events)
      if (PaymentStatusGuard.ShouldApply(state.Item1, state.Item2, e.Status, e.Captured))
        state = (e.Status, e.Captured);
    return state;
  }

  [Fact]
  public void In_order_sequence_ends_succeeded()
  {
    Replay(("REQUIRES_CUSTOMER_ACTION", 0m), ("SUCCEEDED", 20m))
      .Should()
      .Be(("SUCCEEDED", 20m));
  }

  [Theory]
  [InlineData("REQUIRES_PAYMENT_METHOD")]
  [InlineData("REQUIRES_CUSTOMER_ACTION")]
  [InlineData("REQUIRES_CAPTURE")]
  [InlineData("PENDING")]
  [InlineData("CANCELLED")]
  public void Stale_event_after_succeeded_is_ignored(string stale)
  {
    Replay(("SUCCEEDED", 20m), (stale, 0m)).Should().Be(("SUCCEEDED", 20m));
  }

  [Fact]
  public void Prod_shape_3ds_bounce_then_late_events_keeps_succeeded()
  {
    // the exact interleaving seen in prod: a 3DS retry loop, success, then
    // the earlier attempts' events delivered late
    Replay(
        ("REQUIRES_CUSTOMER_ACTION", 0m),
        ("REQUIRES_PAYMENT_METHOD", 0m),
        ("REQUIRES_CUSTOMER_ACTION", 0m),
        ("SUCCEEDED", 40m),
        ("REQUIRES_PAYMENT_METHOD", 0m),
        ("REQUIRES_CUSTOMER_ACTION", 0m)
      )
      .Should()
      .Be(("SUCCEEDED", 40m));
  }

  [Fact]
  public void Succeeded_with_lower_captured_is_ignored()
  {
    Replay(("SUCCEEDED", 20m), ("SUCCEEDED", 0m)).Should().Be(("SUCCEEDED", 20m));
  }

  // the wallet was credited at the first captured amount; a different
  // restated amount must not silently change the refundable funding
  [Fact]
  public void Succeeded_with_higher_captured_is_ignored_and_flagged()
  {
    Replay(("SUCCEEDED", 20m), ("SUCCEEDED", 40m)).Should().Be(("SUCCEEDED", 20m));
    PaymentStatusGuard.IsCapturedRestatement("SUCCEEDED", 20m, "SUCCEEDED", 40m).Should().BeTrue();
    PaymentStatusGuard.IsCapturedRestatement("SUCCEEDED", 20m, "SUCCEEDED", 20m).Should().BeFalse();
  }

  [Fact]
  public void Duplicate_succeeded_restating_amount_is_applied()
  {
    PaymentStatusGuard.ShouldApply("SUCCEEDED", 20m, "SUCCEEDED", 20m).Should().BeTrue();
  }

  [Fact]
  public void Cancelled_yields_only_to_succeeded()
  {
    Replay(("CANCELLED", 0m), ("REQUIRES_PAYMENT_METHOD", 0m)).Should().Be(("CANCELLED", 0m));
    Replay(("CANCELLED", 0m), ("SUCCEEDED", 15m)).Should().Be(("SUCCEEDED", 15m));
  }

  [Fact]
  public void Non_terminal_statuses_move_freely()
  {
    Replay(("REQUIRES_CUSTOMER_ACTION", 0m), ("REQUIRES_PAYMENT_METHOD", 0m))
      .Should()
      .Be(("REQUIRES_PAYMENT_METHOD", 0m));
  }

  [Fact]
  public void Status_comparison_is_case_insensitive()
  {
    PaymentStatusGuard.ShouldApply("succeeded", 20m, "requires_payment_method", 0m)
      .Should()
      .BeFalse();
  }
}
