using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal;

namespace UnitTest.Wallets;

public class LedgerReplayTests
{
  internal sealed class Ledger(int seed = 1)
  {
    private int sequence;
    public Guid WalletId { get; } = new(seed, 0, 0, new byte[8]);
    public List<LedgerRow> Rows { get; } = [];
    public Dictionary<Guid, PaymentSource> Payments { get; } = [];
    public WalletRecord Balance { get; private set; } = new() { Usable = 0, BookingReserve = 0, WithdrawReserve = 0 };
    public LedgerRow Add(TransactionType type, decimal amount, string key = "A", bool inflow = false, Guid? withdrawalId = null, byte? withdrawalStatus = null)
    {
      var (from, to) = type switch
      {
        TransactionType.Deposit or TransactionType.Promotional => (Accounts.BunnyBooker.DisplayName, Accounts.Usable.DisplayName),
        TransactionType.BookingRequest => (Accounts.Usable.DisplayName, Accounts.BookingReserve.DisplayName),
        TransactionType.BookingComplete => (Accounts.BookingReserve.DisplayName, Accounts.BunnyBooker.DisplayName),
        TransactionType.BookingRefund or TransactionType.BookingCancel or TransactionType.BookingDuplicate => (Accounts.BookingReserve.DisplayName, Accounts.Usable.DisplayName),
        TransactionType.BookingTerminated => (Accounts.BunnyBooker.DisplayName, Accounts.Usable.DisplayName),
        TransactionType.WithdrawRequest => (Accounts.Usable.DisplayName, Accounts.WithdrawReserve.DisplayName),
        TransactionType.WithdrawComplete or TransactionType.WithdrawFee => (Accounts.WithdrawReserve.DisplayName, Accounts.BunnyBooker.DisplayName),
        TransactionType.WithdrawRejected or TransactionType.WithdrawCancelled or TransactionType.WithdrawReturned => (Accounts.WithdrawReserve.DisplayName, Accounts.Usable.DisplayName),
        _ => inflow ? (Accounts.BunnyBooker.DisplayName, Accounts.Usable.DisplayName) : (Accounts.Usable.DisplayName, Accounts.BunnyBooker.DisplayName),
      };
      var id = new Guid(seed, 1, 0, BitConverter.GetBytes((long)++sequence));
      var row = new LedgerRow(id, type, amount, from, to, $"direction '{key}' on 01 January 2026 at 05:00 AM", null,
        new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(sequence), WithdrawalId: withdrawalId, WithdrawalStatus: withdrawalStatus);
      Rows.Add(row);
      decimal Delta(string account) => (to == account ? amount : 0) - (from == account ? amount : 0);
      Balance = new() { Usable = Balance.Usable + Delta(Accounts.Usable.DisplayName), BookingReserve = Balance.BookingReserve + Delta(Accounts.BookingReserve.DisplayName), WithdrawReserve = Balance.WithdrawReserve + Delta(Accounts.WithdrawReserve.DisplayName) };
      return row;
    }
    public Guid Deposit(decimal amount, string? method)
    {
      var row = Add(TransactionType.Deposit, amount);
      Payments[row.Id] = PaymentSource.FromMethod(method, "synthetic-intent");
      Rows[^1] = row with { PaymentId = row.Id };
      return row.Id;
    }
    public ReplayReport Replay() => LedgerReplay.Replay(WalletId, Rows, Payments);
  }

  // Contract v2.0: a single-source card leg whose refund failed went back to Usable
  // (WithdrawReturned). A re-backfill of the ledger must replay it, not break the wallet.
  [Fact]
  public void A_withdrawal_return_replays_as_a_partial_release_and_the_rest_completes_or_rejects()
  {
    var f = new Ledger(); f.Deposit(20, "card"); f.Deposit(30, "card");
    var paid = Guid.NewGuid(); var rejected = Guid.NewGuid();
    f.Add(TransactionType.WithdrawRequest, 40, withdrawalId: paid, withdrawalStatus: 1);
    f.Add(TransactionType.WithdrawReturned, 15, withdrawalId: paid);
    f.Add(TransactionType.WithdrawComplete, 24, withdrawalId: paid, withdrawalStatus: 1);
    f.Add(TransactionType.WithdrawFee, 1, withdrawalId: paid, withdrawalStatus: 1);
    f.Add(TransactionType.WithdrawRequest, 10, withdrawalId: rejected, withdrawalStatus: 2);
    f.Add(TransactionType.WithdrawReturned, 4, withdrawalId: rejected);
    f.Add(TransactionType.WithdrawRejected, 6, withdrawalId: rejected, withdrawalStatus: 2);
    var replay = f.Replay();
    replay.Succeeded.Should().BeTrue(string.Join("; ", replay.Issues.Select(i => i.Reason)));
    replay.Issues.Should().BeEmpty();
    LotEngine.Matches(replay.State, f.Balance).Should().BeTrue();
    (f.Balance.Usable, f.Balance.WithdrawReserve).Should().Be((25m, 0m));
    replay.State.Withdrawals.Should().BeEmpty();
  }

  [Fact]
  public void A_withdrawal_return_never_releases_more_than_is_reserved_or_without_its_withdrawal()
  {
    var over = new Ledger(); over.Deposit(20, "card"); var w = Guid.NewGuid();
    over.Add(TransactionType.WithdrawRequest, 10, withdrawalId: w);
    over.Add(TransactionType.WithdrawReturned, 11, withdrawalId: w);
    var r = over.Replay();
    r.Issues.Should().Contain(i => i.Reason.Contains("Unmatched withdrawal return"));
    r.State.Withdrawals[w].Sum(s => s.Amount).Should().Be(10m, "an unmatched return never touches the reservation");

    var unlinked = new Ledger(); unlinked.Deposit(20, "card");
    unlinked.Add(TransactionType.WithdrawRequest, 10, withdrawalId: Guid.NewGuid());
    unlinked.Add(TransactionType.WithdrawReturned, 5);
    unlinked.Replay().Issues.Should().Contain(i => i.Reason.Contains("Unmatched withdrawal return"));
  }

  [Theory]
  [InlineData(TransactionType.BookingRefund)]
  [InlineData(TransactionType.BookingCancel)]
  [InlineData(TransactionType.BookingDuplicate)]
  public void Booking_reversals_restore_the_matching_key_before_amount_fallback(TransactionType reversal)
  {
    var f = new Ledger(); var card = f.Deposit(5, "card"); var payNow = f.Deposit(5, "pay_now");
    var requestA = f.Add(TransactionType.BookingRequest, 5, "A");
    f.Add(TransactionType.BookingRequest, 5, "B");
    var reverse = f.Add(reversal, 5, "A");
    var replay = f.Replay();
    replay.Succeeded.Should().BeTrue();
    replay.State.Lots.Single(l => l.Id == card).Usable.Should().Be(5);
    replay.State.Lots.Single(l => l.Id == payNow).BookingReserve.Should().Be(5);
    replay.Links.Single(l => l.TransactionId == reverse.Id).ReversesTransactionId.Should().Be(requestA.Id);
    LotEngine.Matches(replay.State, f.Balance).Should().BeTrue();
  }

  [Fact]
  public void Termination_refunds_newest_slices_and_priority_refund_restores_its_charge()
  {
    var f = new Ledger(); f.Deposit(5, "card"); f.Deposit(5, "pay_now");
    f.Add(TransactionType.BookingRequest, 7, "A"); f.Add(TransactionType.BookingComplete, 7, "A");
    f.Add(TransactionType.PriorityFee, 2, "B"); f.Add(TransactionType.BookingTerminated, 3, "A");
    f.Add(TransactionType.PriorityFee, 2, "B", inflow: true);
    var replay = f.Replay();
    replay.Succeeded.Should().BeTrue();
    replay.State.Lots.Select(l => l.Usable).Should().Equal(1, 5);
    LotEngine.Matches(replay.State, f.Balance).Should().BeTrue();
  }

  [Theory]
  [InlineData(TransactionType.WithdrawRejected)]
  [InlineData(TransactionType.WithdrawCancelled)]
  public void Withdrawal_reversals_restore_the_reserve_slices(TransactionType reverse)
  {
    var f = new Ledger(); f.Deposit(5, "card"); f.Deposit(5, "pay_now");
    var original = f.Replay().State.Lots;
    f.Add(TransactionType.WithdrawRequest, 7); f.Add(TransactionType.Transfer, 1);
    f.Add(reverse, 7);
    var replay = f.Replay();
    replay.Succeeded.Should().BeTrue();
    replay.State.Lots.Select(l => l.Usable).Should().Equal(5, 4);
    replay.State.Lots.Select(l => (l.Id, l.Source, l.CreatedAt, l.Original))
      .Should().Equal(original.Select(l => (l.Id, l.Source, l.CreatedAt, l.Original)));
    LotEngine.Matches(replay.State, f.Balance).Should().BeTrue();
  }

  [Fact]
  public void Legacy_withdrawals_include_promo_and_completion_and_fee_consume_reserve()
  {
    var f = new Ledger(); f.Add(TransactionType.Promotional, 5);
    f.Add(TransactionType.WithdrawRequest, 5);
    f.Add(TransactionType.WithdrawComplete, 4.8m); f.Add(TransactionType.WithdrawFee, 0.2m);
    var replay = f.Replay();
    replay.Succeeded.Should().BeTrue();
    replay.State.Lots.Single().Source.Should().Be(LotSource.Promo);
    replay.State.Lots.Single().WithdrawReserve.Should().Be(0);
    replay.Movements.Sum(m => m.From == LotContainer.WithdrawReserve && m.To == null ? m.Amount : 0).Should().Be(5);
    LotEngine.Matches(replay.State, f.Balance).Should().BeTrue();
  }

  [Fact]
  public void Rejection_prefers_matching_rejected_withdrawal_over_other_same_amount_requests()
  {
    var f = new Ledger(); f.Deposit(5, "card"); f.Deposit(5, "pay_now");
    f.Add(TransactionType.WithdrawRequest, 5, withdrawalStatus: 0);
    f.Add(TransactionType.WithdrawRequest, 5, withdrawalStatus: 2);
    f.Add(TransactionType.WithdrawRejected, 5);
    var replay = f.Replay();
    replay.State.Lots.Select(l => l.Usable).Should().Equal(0, 5);
  }

  [Fact]
  public void Completion_and_fee_consume_the_completed_request_leaving_pending_slices_reserved()
  {
    var f = new Ledger(); f.Deposit(5, "card"); f.Deposit(5, "pay_now");
    f.Add(TransactionType.WithdrawRequest, 5, withdrawalStatus: 0);
    f.Add(TransactionType.WithdrawRequest, 5, withdrawalStatus: 1);
    f.Add(TransactionType.WithdrawComplete, 4.8m);
    f.Add(TransactionType.WithdrawFee, 0.2m);
    var replay = f.Replay();
    replay.Succeeded.Should().BeTrue();
    replay.State.Lots.Select(l => l.WithdrawReserve).Should().Equal(5, 0);
    LotEngine.Matches(replay.State, f.Balance).Should().BeTrue();
  }

  [Theory]
  [InlineData("5.123")]
  [InlineData("5.125")]
  public void Display_rounded_withdrawal_descriptions_preserve_exact_decimal_amounts(string exact)
  {
    var amount = decimal.Parse(exact, System.Globalization.CultureInfo.InvariantCulture);
    var withdrawal = new WithdrawalRecord { Amount = amount, Method = WithdrawalMethod.CardRefund, PayNowNumber = null };
    var generator = new TransactionGenerator();
    var f = new Ledger(); f.Deposit(10, "card");
    f.Add(TransactionType.WithdrawRequest, amount);
    var net = f.Add(TransactionType.WithdrawComplete, amount - 0.1m);
    f.Rows[^1] = net with { Description = generator.CompleteWithdrawalRequest(withdrawal, 0.1m).Description };
    var fee = f.Add(TransactionType.WithdrawFee, 0.1m);
    f.Rows[^1] = fee with { Description = generator.WithdrawalFeeCharge(withdrawal, 0.1m).Description };
    var replay = f.Replay();
    replay.Succeeded.Should().BeTrue();
    replay.State.Balance.Usable.Should().Be(10 - amount);
    LotEngine.Matches(replay.State, f.Balance).Should().BeTrue();
  }

  [Fact]
  public void Ambiguous_withdrawal_outcomes_are_reported_and_cannot_be_applied()
  {
    var f = new Ledger(); f.Deposit(10, "card");
    f.Add(TransactionType.WithdrawRequest, 5, withdrawalStatus: 1);
    f.Add(TransactionType.WithdrawRequest, 5, withdrawalStatus: 1);
    f.Add(TransactionType.WithdrawComplete, 5);
    var replay = f.Replay();
    replay.Succeeded.Should().BeFalse();
    replay.Issues.Should().Contain(i => i.Reason.Contains("Ambiguous withdrawal"));
  }

  [Fact]
  public void Completion_time_disambiguates_same_gross_withdrawals()
  {
    var f = new Ledger(); f.Deposit(5, "card"); f.Deposit(5, "pay_now");
    var later = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
    var first = f.Add(TransactionType.WithdrawRequest, 5, withdrawalStatus: 1);
    f.Rows[^1] = first with { WithdrawalCompletedAt = later.AddMinutes(-1) };
    var second = f.Add(TransactionType.WithdrawRequest, 5, withdrawalStatus: 1);
    f.Rows[^1] = second with { WithdrawalCompletedAt = later };
    var complete = f.Add(TransactionType.WithdrawComplete, 4.8m);
    f.Rows[^1] = complete with { CreatedAt = later };
    var fee = f.Add(TransactionType.WithdrawFee, 0.2m);
    // The fee remains bound to the reserve used for the preceding net debit.
    f.Rows[^1] = fee with { CreatedAt = later.AddMinutes(1) };
    var replay = f.Replay();
    replay.Succeeded.Should().BeTrue();
    replay.State.Lots.Select(l => l.WithdrawReserve).Should().Equal(5, 0);
  }

  [Fact]
  public void Audit_fifo_for_ambiguous_bookings_does_not_persist_guessed_booking_lineage()
  {
    var f = new Ledger(); f.Deposit(5, "card"); f.Deposit(5, "pay_now");
    var first = f.Add(TransactionType.BookingRequest, 5);
    f.Rows[^1] = first with { BookingId = Guid.NewGuid() };
    var second = f.Add(TransactionType.BookingRequest, 5);
    f.Rows[^1] = second with { BookingId = Guid.NewGuid() };
    f.Add(TransactionType.BookingComplete, 5);
    f.Add(TransactionType.BookingTerminated, 2);
    var replay = f.Replay();
    replay.Succeeded.Should().BeTrue();
    replay.State.Lots.Select(l => l.Usable).Should().Equal(2, 0);
    replay.Links.Should().BeEmpty();
    replay.Issues.Should().Contain(i => i.Reason.Contains("Ambiguous booking"));
  }

  [Theory]
  [InlineData(TransactionType.BookingCancel)]
  [InlineData(TransactionType.BookingComplete)]
  public void Ambiguous_completion_also_taints_lineage_of_other_candidate_requests(TransactionType next)
  {
    var f = new Ledger(); f.Deposit(10, "card");
    var first = f.Add(TransactionType.BookingRequest, 5);
    f.Rows[^1] = first with { BookingId = Guid.NewGuid() };
    var second = f.Add(TransactionType.BookingRequest, 5);
    f.Rows[^1] = second with { BookingId = Guid.NewGuid() };
    f.Add(TransactionType.BookingComplete, 5);
    f.Add(next, 5);
    var replay = f.Replay();
    replay.Succeeded.Should().BeTrue();
    replay.Links.Should().BeEmpty();
    LotEngine.Matches(replay.State, f.Balance).Should().BeTrue();
  }

  [Theory]
  [InlineData(TransactionType.PriorityFee)]
  [InlineData(TransactionType.WithdrawCancelled)]
  public void Explicit_reversals_with_wrong_amount_are_unknown_credit_instead_of_restoring_full_charge(TransactionType type)
  {
    var f = new Ledger(); f.Deposit(10, "card");
    var original = f.Add(type == TransactionType.PriorityFee ? type : TransactionType.WithdrawRequest, 2);
    var reverse = f.Add(type, 1, inflow: true);
    f.Rows[^1] = reverse with { ReversesTransactionId = original.Id };
    var replay = f.Replay();
    replay.Succeeded.Should().BeTrue();
    replay.State.Lots.Last().Source.Should().Be(LotSource.Unknown);
    replay.State.Lots.Last().Usable.Should().Be(1);
    replay.Issues.Should().ContainSingle();
  }

  [Fact]
  public void Termination_can_explicitly_reverse_the_completion_transaction()
  {
    var f = new Ledger(); f.Deposit(5, "card"); f.Deposit(5, "pay_now");
    f.Add(TransactionType.BookingRequest, 7);
    var completion = f.Add(TransactionType.BookingComplete, 7);
    var reversal = f.Add(TransactionType.BookingTerminated, 3);
    f.Rows[^1] = reversal with { ReversesTransactionId = completion.Id };
    var replay = f.Replay();
    replay.Succeeded.Should().BeTrue();
    replay.Issues.Should().BeEmpty();
    replay.State.Lots.Select(l => l.Usable).Should().Equal(1, 5);
  }

  [Theory]
  [InlineData(TransactionType.BookingRefund)]
  [InlineData(TransactionType.BookingCancel)]
  [InlineData(TransactionType.BookingDuplicate)]
  [InlineData(TransactionType.BookingTerminated)]
  [InlineData(TransactionType.PriorityFee)]
  [InlineData(TransactionType.WithdrawRejected)]
  [InlineData(TransactionType.WithdrawCancelled)]
  public void Unmatched_reversals_create_reported_unknown_credit(TransactionType reversal)
  {
    var f = new Ledger(); f.Add(reversal, 2, inflow: true);
    var replay = f.Replay();
    replay.Succeeded.Should().BeTrue();
    replay.State.Lots.Single().Source.Should().Be(LotSource.Unknown);
    replay.State.Balance.Usable.Should().Be(2);
    replay.Issues.Should().ContainSingle();
  }

  [Theory]
  [InlineData("card", LotSource.Card)]
  [InlineData("googlepay", LotSource.Card)]
  [InlineData("airi", LotSource.Card)]
  [InlineData("pay_now", LotSource.PayNow)]
  [InlineData(null, LotSource.Unknown)]
  public void Deposit_source_comes_from_linked_payment_method(string? method, LotSource source)
  {
    var f = new Ledger(); f.Deposit(5, method);
    f.Replay().State.Lots.Single().Source.Should().Be(source);
  }

  [Fact]
  public void Shortfalls_fail_and_are_reported_instead_of_inventing_funding()
  {
    var f = new Ledger(); f.Add(TransactionType.BookingRequest, 3);
    var replay = f.Replay();
    replay.Succeeded.Should().BeFalse(); replay.Issues.Should().ContainSingle();
    replay.State.Lots.Should().BeEmpty();
  }

  [Fact]
  public void Seeded_prod_shaped_ten_thousand_wallets_match_all_three_independent_ledger_balances()
  {
    var random = new Random(30261217);
    var remainingDepositLots = 0;
    for (var wallet = 1; wallet <= 10_000; wallet++)
    {
      var f = new Ledger(wallet);
      // Historical exhausted deposits make these full ledgers, not just current
      // balances. 83% / 15% / 2% retain 1 / 2 / 3 deposit pieces (~1.19).
      for (var old = 0; old < random.Next(0, 5); old++)
      {
        f.Deposit(5, old % 2 == 0 ? "googlepay" : "pay_now");
        f.Add(TransactionType.BookingRequest, 5, $"old-{old}");
        f.Add(TransactionType.BookingComplete, 5, $"old-{old}");
      }
      var distribution = random.Next(100);
      var deposits = distribution < 83 ? 1 : distribution < 98 ? 2 : 3;
      string[] methods = ["card", "pay_now", "googlepay", "airi", "unknown"];
      for (var d = 0; d < deposits; d++) f.Deposit(random.Next(10, 31), methods[random.Next(methods.Length)]);
      f.Add(TransactionType.DepositFee, 0.2m);
      if (wallet % 4 == 0) f.Add(TransactionType.Promotional, 0.7m);
      if (wallet % 3 == 0) f.Add(TransactionType.Transfer, 1, inflow: true);
      if (wallet % 5 == 0) f.Add(TransactionType.Transfer, 0.5m);
      f.Add(TransactionType.PriorityFee, 0.4m, "active");
      f.Add(TransactionType.BookingRequest, 3, "active");
      var outcome = wallet % 5;
      f.Add(outcome switch { 0 => TransactionType.BookingRefund, 1 => TransactionType.BookingCancel, 2 => TransactionType.BookingDuplicate, _ => TransactionType.BookingComplete }, 3, "active");
      if (outcome < 3) f.Add(TransactionType.PriorityFee, 0.4m, "active", inflow: true);
      if (outcome == 4) f.Add(TransactionType.BookingTerminated, 1.8m, "active");
      f.Add(TransactionType.WithdrawRequest, 2);
      switch (wallet % 4)
      {
        case 0: f.Add(TransactionType.WithdrawComplete, 1.92m); f.Add(TransactionType.WithdrawFee, 0.08m); break;
        case 1: f.Add(TransactionType.WithdrawRejected, 2); break;
        case 2: f.Add(TransactionType.WithdrawCancelled, 2); break;
      }
      if (wallet % 7 == 0) f.Add(TransactionType.BookingRequest, 0.5m, "pending");
      var replay = f.Replay();
      replay.Succeeded.Should().BeTrue($"synthetic wallet {wallet}");
      replay.Issues.Should().BeEmpty($"synthetic wallet {wallet}");
      LotEngine.Matches(replay.State, f.Balance).Should().BeTrue($"synthetic wallet {wallet}");
      replay.State.Balance.Should().BeEquivalentTo(f.Balance);
      remainingDepositLots += replay.State.Lots.Count(l => l.PaymentId != null && l.Usable + l.BookingReserve + l.WithdrawReserve > 0);
    }
    ((decimal)remainingDepositLots / 10_000).Should().BeInRange(1.15m, 1.23m);
  }
}
