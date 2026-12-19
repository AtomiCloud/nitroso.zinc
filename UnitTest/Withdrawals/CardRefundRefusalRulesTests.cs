using Domain.Transaction;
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

  private static CardRefundRefusal Refusal(string intent, decimal amount, decimal returned, Guid? withdrawal = null, int at = 0) => new()
  {
    Id = Guid.NewGuid(), PaymentIntentId = intent, PaymentId = Guid.NewGuid(), WalletId = Guid.NewGuid(),
    WithdrawalId = withdrawal ?? Guid.NewGuid(), FragmentId = Guid.NewGuid(), Amount = amount, ReturnedAmount = returned,
    GatewayRefundId = $"rfd_{Guid.NewGuid():N}", ProvenAt = T0.AddMinutes(at), Source = CardRefundRefusalSource.Auto,
  };

  private static UsableMove Move(int at, decimal delta, TransactionType type, Guid? withdrawal = null) =>
    new(T0.AddMinutes(at), delta, withdrawal, type);

  private static readonly Dictionary<Guid, decimal> NoShares = new();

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

  [Fact]
  public void A_refusal_is_PayNow_able_once_its_money_is_back()
  {
    var w = Guid.NewGuid();
    var refusal = Refusal("int_a", 3.90m, 4m, w, at: 1);
    // proven at minute 1, the return row lands just after it
    CardRefundRefusalRules.Allowance(20m, [refusal], [Move(2, 4m, TransactionType.WithdrawRejected, w)], NoShares).Should().Be(4m);
    // recorded later by an owner, after an admin reject long before
    CardRefundRefusalRules.Allowance(20m, [refusal with { ProvenAt = T0.AddDays(3) }], [], NoShares).Should().Be(4m);
    CardRefundRefusalRules.Allowance(3m, [refusal with { ProvenAt = T0.AddDays(3) }], [], NoShares).Should().Be(3m, "never more than the wallet holds");
    CardRefundRefusalRules.Allowance(20m, [], [], NoShares).Should().Be(0m);
  }

  [Fact]
  public void The_same_wallet_money_refused_twice_counts_once()
  {
    // review #1: 100 refused (W1), the same 100 reserved again (W2) and refused again
    var w1 = Guid.NewGuid();
    var w2 = Guid.NewGuid();
    var moves = new[]
    {
      Move(1, 100m, TransactionType.WithdrawRejected, w1),
      Move(2, -100m, TransactionType.WithdrawRequest, w2),
      Move(3, 100m, TransactionType.WithdrawRejected, w2),
    };
    var refusals = new[] { Refusal("int_a", 97.5m, 100m, w1, at: 0), Refusal("int_b", 97.5m, 100m, w2, at: 2) };
    CardRefundRefusalRules.Allowance(100m, refusals, moves, NoShares).Should().Be(100m);

    // PayNow carries it, then fresh card money arrives: nothing is revived
    var payNow = Guid.NewGuid();
    var later = moves.Concat([Move(4, -100m, TransactionType.WithdrawRequest, payNow), Move(5, 100m, TransactionType.Deposit)]).ToArray();
    CardRefundRefusalRules.Allowance(100m, refusals, later, new Dictionary<Guid, decimal> { [payNow] = 100m }).Should().Be(0m);
  }

  [Fact]
  public void Spent_refused_money_is_not_revived_by_a_new_deposit()
  {
    // review #2: 100 refused and returned, spent on a booking, then a new card deposit
    var w = Guid.NewGuid();
    var moves = new[]
    {
      Move(1, 100m, TransactionType.WithdrawRejected, w),
      Move(2, -100m, TransactionType.BookingRequest),
      Move(3, 100m, TransactionType.Deposit),
    };
    CardRefundRefusalRules.Allowance(100m, [Refusal("int_a", 97.5m, 100m, w, at: 0)], moves, NoShares).Should().Be(0m);
    // spent only in part: what is left stays PayNow-able
    var partly = new[] { moves[0], Move(2, -30m, TransactionType.BookingRequest), Move(3, 100m, TransactionType.Deposit) };
    CardRefundRefusalRules.Allowance(170m, [Refusal("int_a", 97.5m, 100m, w, at: 0)], partly, NoShares).Should().Be(70m);
  }

  [Fact]
  public void A_cancelled_PayNow_gives_its_share_back()
  {
    var w = Guid.NewGuid();
    var payNow = Guid.NewGuid();
    var moves = new[]
    {
      Move(1, 4m, TransactionType.WithdrawRejected, w),
      Move(2, -4m, TransactionType.WithdrawRequest, payNow),
      Move(3, 4m, TransactionType.WithdrawCancelled, payNow),
    };
    var shares = new Dictionary<Guid, decimal> { [payNow] = 4m };
    CardRefundRefusalRules.Allowance(20m, [Refusal("int_a", 3.9m, 4m, w)], moves[..2], shares).Should().Be(0m);
    CardRefundRefusalRules.Allowance(20m, [Refusal("int_a", 3.9m, 4m, w)], moves, shares).Should().Be(4m);
  }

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
