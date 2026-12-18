using CSharp_Result;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;

namespace UnitTest.Wallets;

// Exact (picked / sliced) withdrawals. Pure engine tests: no database, gateway or secrets.
public class LotExactSliceTests
{
  private static readonly DateTime At = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

  private static LotState Apply(Result<LotChange> result)
  {
    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.Message);
    var change = result.SuccessOrDefault();
    LotEngine.Matches(change.State, change.State.Balance).Should().BeTrue();
    return change.State;
  }

  // card1 (oldest), payNow, card2 (newest), 5 each.
  private static (LotState State, Guid Card1, Guid PayNow, Guid Card2) Example()
  {
    var s = new LotState(Guid.NewGuid());
    var card1 = Guid.NewGuid(); var payNow = Guid.NewGuid(); var card2 = Guid.NewGuid();
    s = Apply(LotEngine.Deposit(s, card1, At, 5, LotSource.Card));
    s = Apply(LotEngine.Deposit(s, payNow, At.AddDays(1), 5, LotSource.PayNow));
    s = Apply(LotEngine.Deposit(s, card2, At.AddDays(2), 5, LotSource.Card));
    return (s, card1, payNow, card2);
  }

  private static void ShouldBeUnchanged(LotState actual, LotState expected)
  {
    actual.Lots.Should().Equal(expected.Lots);
    actual.Balance.Should().Be(expected.Balance);
    actual.Withdrawals.Keys.Should().BeEquivalentTo(expected.Withdrawals.Keys);
    foreach (var (id, slices) in expected.Withdrawals) actual.Withdrawals[id].Should().Equal(slices);
  }

  [Fact]
  public void Explicit_picks_reserve_exactly_the_named_lots_instead_of_fifo()
  {
    var (s, card1, payNow, card2) = Example();
    var wd = Guid.NewGuid();
    var change = LotEngine.PrepareWithdraw(s, Guid.NewGuid(), wd, [new(card2, 4), new(card1, 1)]).SuccessOrDefault();
    change.State.Lots.Single(l => l.Id == card2).WithdrawReserve.Should().Be(4);
    change.State.Lots.Single(l => l.Id == card1).WithdrawReserve.Should().Be(1);
    change.State.Lots.Single(l => l.Id == payNow).WithdrawReserve.Should().Be(0);
    change.State.Withdrawals[wd].Select(x => (x.LotId, x.Amount)).Should().Equal((card2, 4m), (card1, 1m));
    // FIFO over the same state would have drained card1 first.
    LotEngine.PrepareWithdrawFifo(s, Guid.NewGuid(), Guid.NewGuid(), 5).SuccessOrDefault()
      .Movements.Select(m => m.LotId).Should().Equal(card1);
  }

  [Fact]
  public void Net_then_fee_consume_precise_partial_slices_and_keep_the_rest_reserved()
  {
    var (s, card1, payNow, card2) = Example();
    var wd = Guid.NewGuid();
    s = Apply(LotEngine.PrepareWithdraw(s, Guid.NewGuid(), wd, [new(card2, 3.45m), new(payNow, 2m), new(card1, 0.55m)]));
    var beforeNet = s;

    var net = LotEngine.WithdrawSlices(s, Guid.NewGuid(), wd, [new(payNow, 2m), new(card2, 0.55m)]);
    s = Apply(net);
    net.SuccessOrDefault().Movements.Should().OnlyContain(m => m.From == LotContainer.WithdrawReserve && m.To == null);
    net.SuccessOrDefault().Movements.Sum(m => m.Amount).Should().Be(2.55m);
    s.Withdrawals[wd].Select(x => (x.LotId, x.Amount)).Should().Equal((card2, 2.9m), (card1, 0.55m));
    s.Balance.WithdrawReserve.Should().Be(3.45m);
    s.Lots.Single(l => l.Id == payNow).WithdrawReserve.Should().Be(0);
    beforeNet.Withdrawals[wd].Sum(x => x.Amount).Should().Be(6m);

    var fee = LotEngine.WithdrawSlices(s, Guid.NewGuid(), wd, [new(card1, 0.55m), new(card2, 2.9m)]);
    s = Apply(fee);
    s.Withdrawals.Should().NotContainKey(wd);
    s.Balance.WithdrawReserve.Should().Be(0);
    s.Lots.Sum(l => l.WithdrawReserve).Should().Be(0);
    s.Lots.Single(l => l.Id == card2).Usable.Should().Be(1.55m);
    s.Lots.Single(l => l.Id == payNow).Usable.Should().Be(3m);
    s.Lots.Single(l => l.Id == card1).Usable.Should().Be(4.45m);
  }

  [Fact]
  public void Slices_cannot_consume_another_withdrawals_reservation_even_on_the_same_lot()
  {
    var (s, card1, _, _) = Example();
    var first = Guid.NewGuid(); var second = Guid.NewGuid();
    s = Apply(LotEngine.PrepareWithdraw(s, Guid.NewGuid(), first, [new(card1, 2)]));
    s = Apply(LotEngine.PrepareWithdraw(s, Guid.NewGuid(), second, [new(card1, 3)]));
    s.Lots.Single(l => l.Id == card1).WithdrawReserve.Should().Be(5);

    // The lot holds 5 in reserve, but the first withdrawal owns only 2 of it.
    LotEngine.WithdrawSlices(s, Guid.NewGuid(), first, [new(card1, 3)]).IsFailure().Should().BeTrue();
    LotEngine.WithdrawSlices(s, Guid.NewGuid(), Guid.NewGuid(), [new(card1, 1)]).IsFailure().Should().BeTrue();

    var ok = Apply(LotEngine.WithdrawSlices(s, Guid.NewGuid(), first, [new(card1, 2)]));
    ok.Withdrawals.Should().NotContainKey(first);
    ok.Withdrawals[second].Select(x => (x.LotId, x.Amount)).Should().Equal((card1, 3m));
    ok.Lots.Single(l => l.Id == card1).WithdrawReserve.Should().Be(3);
  }

  [Fact]
  public void Slices_owned_by_a_different_lot_are_rejected()
  {
    var (s, card1, payNow, _) = Example();
    var wd = Guid.NewGuid(); var other = Guid.NewGuid();
    s = Apply(LotEngine.PrepareWithdraw(s, Guid.NewGuid(), wd, [new(card1, 2)]));
    s = Apply(LotEngine.PrepareWithdraw(s, Guid.NewGuid(), other, [new(payNow, 2)]));
    LotEngine.WithdrawSlices(s, Guid.NewGuid(), wd, [new(payNow, 2)]).IsFailure().Should().BeTrue();
    LotEngine.WithdrawSlices(s, Guid.NewGuid(), wd, [new(Guid.NewGuid(), 2)]).IsFailure().Should().BeTrue();
  }

  public static TheoryData<string> BadSlices => new() { "duplicate", "negative", "zero", "overdraw", "empty", "split-overdraw" };

  [Theory, MemberData(nameof(BadSlices))]
  public void Invalid_slices_fail_and_leave_the_input_state_untouched(string kind)
  {
    var (s, card1, payNow, _) = Example();
    var wd = Guid.NewGuid();
    s = Apply(LotEngine.PrepareWithdraw(s, Guid.NewGuid(), wd, [new(card1, 3), new(payNow, 2)]));
    var snapshot = s with { };
    LotSlice[] slices = kind switch
    {
      "duplicate" => [new(card1, 1), new(card1, 1)],
      "negative" => [new(card1, 4), new(payNow, -1)],
      "zero" => [new(card1, 1), new(payNow, 0)],
      "overdraw" => [new(payNow, 2.01m)],
      "split-overdraw" => [new(card1, 3), new(payNow, 2), new(Guid.NewGuid(), 0.01m)],
      _ => [],
    };

    LotEngine.WithdrawSlices(s, Guid.NewGuid(), wd, slices).IsFailure().Should().BeTrue();

    ShouldBeUnchanged(s, snapshot);
    s.Withdrawals[wd].Select(x => (x.LotId, x.Amount)).Should().Equal((card1, 3m), (payNow, 2m));
    s.Balance.WithdrawReserve.Should().Be(5);
  }

  [Fact]
  public void Successful_slice_withdrawal_does_not_mutate_its_input()
  {
    var (s, card1, payNow, _) = Example();
    var wd = Guid.NewGuid();
    s = Apply(LotEngine.PrepareWithdraw(s, Guid.NewGuid(), wd, [new(card1, 3), new(payNow, 2)]));
    var snapshot = s with { };
    Apply(LotEngine.WithdrawSlices(s, Guid.NewGuid(), wd, [new(card1, 1)]));
    ShouldBeUnchanged(s, snapshot);
    s.Withdrawals[wd].Select(x => (x.LotId, x.Amount)).Should().Equal((card1, 3m), (payNow, 2m));
  }

  [Fact]
  public void Slices_cannot_be_replayed_once_consumed_and_a_cancel_returns_only_the_remainder()
  {
    var (s, card1, payNow, _) = Example();
    var wd = Guid.NewGuid();
    s = Apply(LotEngine.PrepareWithdraw(s, Guid.NewGuid(), wd, [new(card1, 3), new(payNow, 2)]));
    s = Apply(LotEngine.WithdrawSlices(s, Guid.NewGuid(), wd, [new(card1, 3)]));
    LotEngine.WithdrawSlices(s, Guid.NewGuid(), wd, [new(card1, 3)]).IsFailure().Should().BeTrue();
    s = Apply(LotEngine.CancelWithdraw(s, Guid.NewGuid(), wd));
    s.Lots.Single(l => l.Id == card1).Usable.Should().Be(2);
    s.Lots.Single(l => l.Id == payNow).Usable.Should().Be(5);
  }

  [Theory]
  [InlineData("duplicate")]
  [InlineData("overdraw")]
  [InlineData("negative")]
  [InlineData("promo")]
  public void Invalid_picks_fail_without_changing_the_input(string kind)
  {
    var (s, card1, _, _) = Example();
    var promo = Guid.NewGuid();
    s = Apply(LotEngine.Deposit(s, promo, At.AddDays(3), 5, LotSource.Promo));
    var snapshot = s with { };
    LotPick[] picks = kind switch
    {
      "duplicate" => [new(card1, 1), new(card1, 1)],
      "overdraw" => [new(card1, 5.01m)],
      "negative" => [new(card1, 2), new(card1, -1)],
      _ => [new(promo, 1)],
    };
    LotEngine.PrepareWithdraw(s, Guid.NewGuid(), Guid.NewGuid(), picks).IsFailure().Should().BeTrue();
    ShouldBeUnchanged(s, snapshot);
  }

  [Fact]
  public void WalletMutation_keeps_its_positional_arguments_and_defaults_exact_lists_to_null()
  {
    var ledger = new TransactionRecord { Name = "n", Description = "d", Type = TransactionType.WithdrawRequest, Amount = 1, From = "a", To = "b" };
    var plain = new WalletMutation(ledger, LotSource.Card, Guid.Empty);
    plain.Source.Should().Be(LotSource.Card);
    plain.PaymentId.Should().Be(Guid.Empty);
    plain.Picks.Should().BeNull();
    plain.Slices.Should().BeNull();
    var lot = Guid.NewGuid();
    var exact = new WalletMutation(ledger) { Picks = [new LotPick(lot, 1)], Slices = [new LotSlice(lot, 1)] };
    exact.Picks!.Single().LotId.Should().Be(lot);
    exact.Slices!.Single().Amount.Should().Be(1);
  }
}
