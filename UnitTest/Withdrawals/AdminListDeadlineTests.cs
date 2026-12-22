using Domain.Withdrawal;

namespace UnitTest.Withdrawals;

// The card window the admin withdrawals list shows. Pure; synthetic dates.
public class AdminListDeadlineTests
{
  private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
  private static DateTime Ago(double days) => Now.AddDays(-days);

  private static WithdrawalLeg CardLeg(double topUpDaysAgo, WithdrawalLegStatus status = WithdrawalLegStatus.Pending,
    bool railChanged = false, bool absorbed = false) => new()
  {
    Id = Guid.NewGuid(), WithdrawalId = Guid.NewGuid(), Rail = WithdrawalLegRail.Card, Gross = 10, Fee = 0, Net = 10,
    Status = status, RailChanged = railChanged, AbsorbedByFee = absorbed,
    Slices = [new WithdrawalLegSlice(Guid.NewGuid(), 10, 0, Domain.Wallet.Lots.LotSource.Card, Ago(topUpDaysAgo))],
  };

  private static WithdrawalPrincipal Pieces(params WithdrawalLeg[] legs) => new()
  {
    Id = Guid.NewGuid(), Flow = WithdrawalFlow.Pieces, Legs = legs,
    Record = new WithdrawalRecord { Amount = 10, Method = WithdrawalMethod.PayNow, PayNowNumber = null }, Payout = null, Status = new WithdrawalStatus { Status = WithdrawStatus.Pending },
    Complete = new WithdrawalComplete { CompletedAt = Now, CompleterId = null, Note = null, Receipt = null }, CreatedAt = Now,
  };

  [Fact]
  public void The_oldest_top_up_decides_and_the_window_is_177_days_for_pieces()
  {
    var d = AdminListDeadline.ForPieces(Pieces(CardLeg(100), CardLeg(170)), 177, Now)!;
    d.DaysLeft.Should().Be(7);
    d.Urgent.Should().BeFalse();
    d.At.Should().Be(Ago(170).AddDays(177));
    d.Basis.Should().Be("pieces");
  }

  [Theory]
  [InlineData(171, 6, true, false)]
  [InlineData(173, 4, true, false)]
  [InlineData(177, 0, true, true)]
  [InlineData(200, -23, true, true)]
  [InlineData(10, 167, false, false)]
  public void Urgent_below_7_days_closed_at_the_deadline(double ago, int daysLeft, bool urgent, bool closed)
  {
    var d = AdminListDeadline.ForPieces(Pieces(CardLeg(ago)), 177, Now)!;
    (d.DaysLeft, d.Urgent, d.Closed).Should().Be((daysLeft, urgent, closed));
  }

  [Fact]
  public void Urgency_is_judged_on_the_unrounded_time()
  {
    // 6.5 days left rounds up to 7 but is still urgent; exactly 7 days is not
    var six = AdminListDeadline.Compute([Ago(177 - 6.5)], 177, Now, "x")!;
    (six.DaysLeft, six.Urgent).Should().Be((7, true));
    var seven = AdminListDeadline.Compute([Ago(177 - 7)], 177, Now, "x")!;
    (seven.DaysLeft, seven.Urgent).Should().Be((7, false));
  }

  [Fact]
  public void Only_Pending_non_absorbed_card_legs_count_whatever_the_withdrawal_status()
  {
    AdminListDeadline.ForPieces(Pieces(CardLeg(173, WithdrawalLegStatus.Completed)), 177, Now).Should().BeNull();
    AdminListDeadline.ForPieces(Pieces(CardLeg(173, absorbed: true)), 177, Now).Should().BeNull();
    AdminListDeadline.ForPieces(Pieces(), 177, Now).Should().BeNull();
    var processing = Pieces(CardLeg(173)) with { Status = new WithdrawalStatus { Status = WithdrawStatus.Processing } };
    AdminListDeadline.ForPieces(processing, 177, Now)!.DaysLeft.Should().Be(4);
    AdminListDeadline.ForPieces(Pieces(CardLeg(173)) with { Flow = WithdrawalFlow.Legacy }, 177, Now).Should().BeNull();
  }

  [Fact]
  public void A_leg_that_left_the_card_rail_counts_as_closed()
  {
    var d = AdminListDeadline.ForPieces(Pieces(CardLeg(10, railChanged: true)), 177, Now)!;
    (d.Closed, d.Urgent).Should().Be((true, true));
  }

  [Fact]
  public void An_old_style_card_refund_uses_the_180_day_refund_window()
  {
    var d = AdminListDeadline.ForLegacyCard([Ago(176), Ago(10)], 180, Now)!;
    (d.DaysLeft, d.Urgent, d.Basis, d.WindowDays).Should().Be((4, true, "legacy", 180));
    AdminListDeadline.ForLegacyCard([], 180, Now).Should().BeNull();
  }
}
