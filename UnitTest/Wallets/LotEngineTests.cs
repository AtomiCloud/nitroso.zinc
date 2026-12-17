using CSharp_Result;
using Domain.Wallet;
using Domain.Wallet.Lots;

namespace UnitTest.Wallets;

public class LotEngineTests
{
  private static readonly DateTime At = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
  private static LotState Apply(Result<LotChange> result)
  {
    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.Message);
    var change = result.SuccessOrDefault();
    LotEngine.Matches(change.State, change.State.Balance).Should().BeTrue();
    return change.State;
  }
  private static (LotState State, Guid Card1, Guid PayNow, Guid Card2) Example()
  {
    var s = new LotState(Guid.NewGuid());
    var card1 = Guid.NewGuid(); var payNow = Guid.NewGuid(); var card2 = Guid.NewGuid();
    s = Apply(LotEngine.Deposit(s, card1, At, 5, LotSource.Card));
    s = Apply(LotEngine.Deposit(s, payNow, At.AddDays(1), 5, LotSource.PayNow));
    s = Apply(LotEngine.Deposit(s, card2, At.AddDays(2), 5, LotSource.Card));
    return (s, card1, payNow, card2);
  }

  [Fact]
  public void Owner_example_spends_oldest_and_withdraws_selected_pieces_or_fifo()
  {
    var (s, card1, payNow, card2) = Example();
    var original = s;
    s = Apply(LotEngine.Collect(s, Guid.NewGuid(), 3));
    s.Lots.Select(l => l.Usable).Should().Equal(2, 5, 5);
    original.Lots.Select(l => l.Usable).Should().Equal(5, 5, 5);
    var all = Apply(LotEngine.PrepareWithdraw(s, Guid.NewGuid(), Guid.NewGuid(), [new(card1, 2), new(card2, 5), new(payNow, 5)]));
    all.Lots.Where(l => l.Source == LotSource.Card).Sum(l => l.WithdrawReserve).Should().Be(7);
    all.Lots.Single(l => l.Id == payNow).WithdrawReserve.Should().Be(5);
    var firstFive = LotEngine.PrepareWithdrawFifo(s, Guid.NewGuid(), Guid.NewGuid(), 5).SuccessOrDefault();
    firstFive.Movements.Select(m => (m.LotId, m.Amount)).Should().Equal((card1, 2m), (payNow, 3m));
  }

  [Fact]
  public void BookEnd_restores_exact_booking_slices_and_termination_restores_newest_collected_slices()
  {
    var (s, card1, payNow, _) = Example();
    var booking = Guid.NewGuid(); var other = Guid.NewGuid();
    s = Apply(LotEngine.BookStart(s, Guid.NewGuid(), booking, 7));
    s = Apply(LotEngine.BookStart(s, Guid.NewGuid(), other, 4));
    s = Apply(LotEngine.BookEnd(s, Guid.NewGuid(), booking, 0, 7));
    s = Apply(LotEngine.Terminate(s, Guid.NewGuid(), booking, 3));
    s.Lots.Single(l => l.Id == card1).Usable.Should().Be(1);
    s.Lots.Single(l => l.Id == payNow).Usable.Should().Be(2);
    s = Apply(LotEngine.BookEnd(s, Guid.NewGuid(), other, 4, 0));
    s.Lots.Select(l => l.Usable).Should().Equal(1, 5, 5);
    // The remaining collected slices cannot be refunded twice.
    LotEngine.Terminate(s, Guid.NewGuid(), booking, 5).IsFailure().Should().BeTrue();
  }

  [Fact]
  public void Partial_booking_settlement_keeps_oldest_and_restores_newest()
  {
    var (s, _, _, _) = Example(); var booking = Guid.NewGuid();
    s = Apply(LotEngine.BookStart(s, Guid.NewGuid(), booking, 7));
    s = Apply(LotEngine.BookEnd(s, Guid.NewGuid(), booking, 3, 4));
    s.Lots.Select(l => l.Usable).Should().Equal(1, 5, 5);
    s.Balance.BookingReserve.Should().Be(0);
  }

  [Fact]
  public void Priority_and_withdrawal_reversals_restore_exact_slices_after_other_spending()
  {
    var (s, _, _, _) = Example(); var priority = Guid.NewGuid(); var wd = Guid.NewGuid();
    s = Apply(LotEngine.ChargePriorityFee(s, Guid.NewGuid(), priority, 7));
    s = Apply(LotEngine.PrepareWithdrawFifo(s, Guid.NewGuid(), wd, 4));
    s = Apply(LotEngine.Collect(s, Guid.NewGuid(), 2));
    s = Apply(LotEngine.RefundPriorityFee(s, Guid.NewGuid(), priority));
    s.Lots.Select(l => l.Usable).Should().Equal(5, 2, 2);
    s = Apply(LotEngine.CancelWithdraw(s, Guid.NewGuid(), wd));
    s.Lots.Select(l => l.Usable).Should().Equal(5, 5, 3);
    LotEngine.CancelWithdraw(s, Guid.NewGuid(), wd).IsFailure().Should().BeTrue();
  }

  [Fact]
  public void Promo_is_not_withdrawable_and_admin_credit_is_withdrawable()
  {
    var s = new LotState(Guid.NewGuid()); var promo = Guid.NewGuid(); var admin = Guid.NewGuid();
    s = Apply(LotEngine.Deposit(s, promo, At, 5, LotSource.Promo));
    s = Apply(LotEngine.Deposit(s, admin, At.AddDays(1), 5, LotSource.AdminCredit));
    LotEngine.Withdrawable(s.Lots[0]).Should().BeFalse();
    LotEngine.Withdrawable(s.Lots[1]).Should().BeTrue();
    LotEngine.PrepareWithdraw(s, Guid.NewGuid(), Guid.NewGuid(), [new(promo, 1)]).IsFailure().Should().BeTrue();
    var reserved = Apply(LotEngine.PrepareWithdrawFifo(s, Guid.NewGuid(), Guid.NewGuid(), 5));
    reserved.Lots[0].Usable.Should().Be(5);
    reserved.Lots[1].WithdrawReserve.Should().Be(5);
  }

  [Fact]
  public void Invalid_operations_are_atomic_and_invariant_mismatches_fail()
  {
    var (s, card1, _, _) = Example();
    LotEngine.Collect(s, Guid.NewGuid(), 16).IsFailure().Should().BeTrue();
    LotEngine.Collect(s, Guid.NewGuid(), -1).IsFailure().Should().BeTrue();
    LotEngine.Deposit(s, card1, At, 1, LotSource.Card).IsFailure().Should().BeTrue();
    LotEngine.PrepareWithdraw(s, Guid.NewGuid(), Guid.NewGuid(), [new(card1, 3), new(card1, 3)]).IsFailure().Should().BeTrue();
    LotEngine.PrepareWithdraw(s, Guid.NewGuid(), Guid.NewGuid(), [new(card1, 6)]).IsFailure().Should().BeTrue();
    LotEngine.Collect(s with { Balance = s.Balance with { Usable = 16 } }, Guid.NewGuid(), 1).IsFailure().Should().BeTrue();
    s.Lots.Select(l => l.Usable).Should().Equal(5, 5, 5);
  }

  [Fact]
  public void Decimal_precision_is_preserved_in_domain()
  {
    var s = Apply(LotEngine.Deposit(new(Guid.NewGuid()), Guid.NewGuid(), At, 1.12345678m, LotSource.Unknown));
    s = Apply(LotEngine.Collect(s, Guid.NewGuid(), 0.00000001m));
    s.Balance.Usable.Should().Be(1.12345677m);
  }
}
