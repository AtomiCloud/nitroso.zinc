using Domain.Withdrawal;

namespace UnitTest.Withdrawals;

// A Processing part may only be paid by hand a day after Airwallex was asked to move it (WithdrawalLeg.HandPayableFrom):
// before that it may still be paid by Airwallex. The API exposes the time so the screen never offers it early.
public class HandPayableFromTests
{
  private static WithdrawalLeg Leg(WithdrawalLegStatus status, DateTime? requested = null, DateTime? dispatched = null) => new()
  {
    Id = Guid.NewGuid(), WithdrawalId = Guid.NewGuid(), LegNo = 1, Rail = WithdrawalLegRail.PayNow, Gross = 20, Fee = 1.25m, Net = 18.75m,
    Status = status, Attempt = 1, DispatchStartedAt = dispatched,
    Payout = requested == null ? null : new WithdrawalPayout { ConfirmationNumber = null, Fee = 1.25m, Attempt = 1, RequestedAt = requested },
  };

  [Fact]
  public void A_processing_part_is_payable_a_day_after_it_was_sent()
  {
    var sent = new DateTime(2026, 12, 22, 3, 0, 0, DateTimeKind.Utc);
    Leg(WithdrawalLegStatus.Processing, requested: sent).HandPayableFrom().Should().Be(sent.AddHours(24));
    Leg(WithdrawalLegStatus.Processing, dispatched: sent).HandPayableFrom().Should().Be(sent.AddHours(24), "the dispatch time counts when no payout time is stored");
  }

  [Theory]
  [InlineData(WithdrawalLegStatus.Pending)]
  [InlineData(WithdrawalLegStatus.Failed)]
  [InlineData(WithdrawalLegStatus.Completed)]
  public void Only_a_processing_part_has_a_time(WithdrawalLegStatus status) =>
    Leg(status, requested: DateTime.UtcNow).HandPayableFrom().Should().BeNull();

  [Fact]
  public void A_processing_part_with_no_time_to_count_from_is_never_offered() =>
    Leg(WithdrawalLegStatus.Processing).HandPayableFrom().Should().BeNull();

  [Fact]
  public void A_held_part_is_not_executable_so_approve_and_the_screen_skip_it()
  {
    var leg = Leg(WithdrawalLegStatus.Pending);
    leg.IsExecutable(DateTime.UtcNow).Should().BeTrue();
    (leg with { HandHoldBy = "admin-1", HandHoldAt = DateTime.UtcNow }).IsExecutable(DateTime.UtcNow).Should().BeFalse();
  }
}
