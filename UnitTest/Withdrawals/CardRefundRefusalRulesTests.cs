using Domain.Withdrawal;

namespace UnitTest.Withdrawals;

// Pure rules of "refund rejected by card": the refused money leaves exactly its
// own intent's room, becomes PayNow-able up to what the wallet holds, and the
// returned shares of one withdrawal add up to exactly its gross.
public class CardRefundRefusalRulesTests
{
  private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

  private static FundingPayment Pay(string intent, decimal captured, int minutes) => new()
  {
    PaymentId = Guid.NewGuid(), PaymentIntentId = intent, CreatedAt = T0.AddMinutes(minutes), CapturedAmount = captured,
  };

  private static CardRefundRefusal Refusal(string intent, decimal amount, decimal returned) => new()
  {
    Id = Guid.NewGuid(), PaymentIntentId = intent, PaymentId = Guid.NewGuid(), WalletId = Guid.NewGuid(),
    WithdrawalId = Guid.NewGuid(), FragmentId = Guid.NewGuid(), Amount = amount, ReturnedAmount = returned,
    GatewayRefundId = $"rfd_{Guid.NewGuid():N}", ProvenAt = T0, Source = CardRefundRefusalSource.Auto,
  };

  [Fact]
  public void The_pool_drops_only_the_refused_money_of_the_refusing_intent()
  {
    var a = Pay("int_a", 10m, 0);
    var b = Pay("int_b", 10m, 1);
    var refused = CardRefundRefusalRules.RefusedByIntent([Refusal("int_a", 3.90m, 4m)]);

    var pool = RefundPool.Compute([a, b], [], new Dictionary<string, List<GatewayRefund>>(), refused);

    pool.Should().HaveCount(2);
    pool.Single(p => p.PaymentIntentId == "int_a").Refundable.Should().Be(6m);
    pool.Single(p => p.PaymentIntentId == "int_b").Refundable.Should().Be(10m, "no other card money is touched");
  }

  [Fact]
  public void Without_refusals_the_pool_is_unchanged()
  {
    var a = Pay("int_a", 10m, 0);
    var b = Pay("int_b", 7m, 1);
    var empty = new Dictionary<string, List<GatewayRefund>>();
    RefundPool.Compute([a, b], [], empty, new Dictionary<string, decimal>())
      .Should().BeEquivalentTo(RefundPool.Compute([a, b], [], empty));
  }

  [Fact]
  public void A_refusal_larger_than_one_payment_spills_to_the_next_payment_of_the_same_intent_only()
  {
    var a1 = Pay("int_a", 3m, 0);
    var a2 = Pay("int_a", 5m, 1);
    var b = Pay("int_b", 5m, 2);
    var pool = RefundPool.Compute([a1, a2, b], [], new Dictionary<string, List<GatewayRefund>>(),
      new Dictionary<string, decimal> { ["int_a"] = 4m });
    pool.Should().HaveCount(2, "the first payment of the intent is fully refused");
    pool.Single(p => p.PaymentId == a2.PaymentId).Refundable.Should().Be(4m);
    pool.Single(p => p.PaymentId == b.PaymentId).Refundable.Should().Be(5m);
  }

  [Theory]
  [InlineData(20, 0, 4)]
  [InlineData(3, 0, 3)] // never more than the wallet can spend now
  [InlineData(20, 4, 0)] // already carried by a PayNow withdrawal
  [InlineData(20, 1.5, 2.5)]
  [InlineData(20, 9, 0)] // never negative
  public void The_PayNow_allowance_is_the_unused_refused_money_capped_by_usable(decimal usable, decimal used, decimal expected) =>
    CardRefundRefusalRules.Allowance(usable, [Refusal("int_a", 3.90m, 4m)], used).Should().Be(expected);

  [Fact]
  public void Returned_shares_add_up_to_exactly_the_gross()
  {
    CardRefundRefusalRules.ReturnedShares([3.90m], 4m).Should().Equal(4m);
    var shares = CardRefundRefusalRules.ReturnedShares([60m, 37.50m], 100m);
    shares.Sum().Should().Be(100m);
    shares[0].Should().Be(61.53m);
    CardRefundRefusalRules.ReturnedShares([1m, 1m, 1m], 3.10m).Sum().Should().Be(3.10m);
  }

  [Fact]
  public void The_allowance_carried_by_a_PayNow_withdrawal_never_exceeds_it() =>
    (CardRefundRefusalRules.Consumed(10m, 4m), CardRefundRefusalRules.Consumed(2m, 4m), CardRefundRefusalRules.Consumed(2m, 0m))
      .Should().Be((4m, 2m, 0m));

  [Fact]
  public void The_named_ledger_is_a_whole_reject_the_replay_already_understands()
  {
    var record = new WithdrawalRecord { Amount = 4m, Method = WithdrawalMethod.CardRefund, PayNowNumber = null };
    var ledger = new Domain.Transaction.TransactionGenerator().RefundRejectedByCard(record);
    ledger.Name.Should().Be("Refund rejected by card");
    ledger.Type.Should().Be(Domain.Transaction.TransactionType.WithdrawRejected);
    ledger.Amount.Should().Be(4m);
    ledger.Description.Should().ContainEquivalentOf("withdrawal request of SGD 4.00");
  }
}
