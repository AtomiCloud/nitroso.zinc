using Domain.Exceptions;
using Domain.Transaction;
using Domain.Withdrawal;
using UnitTest.Withdrawals.Pieces;
using App.Modules.Withdrawals.API.V1;

namespace UnitTest.Withdrawals;

public class WithdrawalLegIdempotencyTests
{
  [Fact]
  public async Task Retry_replays_before_requote_after_the_original_picks_are_reserved()
  {
    var w = new LegWorld(x => x.Card(1, 20).PayNow(2, 30));
    var picks = LegWorld.Picks((1, 20), (2, 30));
    var quote = await w.Quote(picks);
    var request = new CreatePiecesWithdrawal(picks, quote.QuoteHash, " TAN AH KOW ", "+65 9123 4567", Guid.NewGuid());
    var first = (await w.Svc.CreateWithOutcome(LegWorld.UserId, request)).Get();
    first.Replayed.Should().BeFalse();
    first.Principal.ToRes().ClientRequestId.Should().Be(request.ClientRequestId);
    var retry = (await w.Svc.CreateWithOutcome(LegWorld.UserId, request with {
      Picks = picks.Reverse().ToArray(), QuoteHash = "expired-or-refreshed", PayNowFullName = LegWorld.Name, PayNowPhone = "91234567",
    })).Get();
    retry.Replayed.Should().BeTrue();
    retry.Principal.Should().BeEquivalentTo(first.Principal);
    w.Store.Should().ContainSingle();
    w.Count(TransactionType.WithdrawRequest).Should().Be(1);
    w.State.Balance.WithdrawReserve.Should().Be(50);
    w.AssertPieces();
  }

  [Fact]
  public async Task Reused_key_with_changed_amount_or_beneficiary_conflicts_without_reserving_again()
  {
    var w = new LegWorld(x => x.PayNow(1, 50));
    var picks = LegWorld.Picks((1, 20));
    var quote = await w.Quote(picks);
    var request = new CreatePiecesWithdrawal(picks, quote.QuoteHash, LegWorld.Name, LegWorld.Phone, Guid.NewGuid());
    var original = (await w.Svc.Create(LegWorld.UserId, request)).Get();
    foreach (var changed in new[] {
      request with { Picks = LegWorld.Picks((1, 21)) }, request with { PayNowPhone = "81234567" },
      request with { PayNowFullName = "OTHER PERSON" },
      request with { PayNowFullName = null }, request with { PayNowPhone = "invalid" },
      request with { PayNowFullName = "x" },
    })
    {
      var result = await w.Svc.Create(LegWorld.UserId, changed);
      var problem = result.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject;
      problem.Code.Should().Be("idempotency_conflict");
      problem.WithdrawalId.Should().Be(original.Id);
    }
    w.Count(TransactionType.WithdrawRequest).Should().Be(1);
    w.State.Balance.WithdrawReserve.Should().Be(20);
    w.AssertPieces();
  }

  [Fact]
  public async Task Missing_or_empty_key_never_reserves()
  {
    var w = new LegWorld(x => x.PayNow(1, 20));
    var picks = LegWorld.Picks((1, 10));
    var quote = await w.Quote(picks);
    foreach (var key in new Guid?[] { null, Guid.Empty })
    {
      var result = await w.Svc.Create(LegWorld.UserId, new(picks, quote.QuoteHash, LegWorld.Name, LegWorld.Phone, key));
      result.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Status.Should().Be(400);
    }
    w.Store.Should().BeEmpty(); w.Ledger.Should().BeEmpty();
  }

  [Theory]
  [InlineData(999, 1, "piece_not_found")]
  [InlineData(2, 1, "piece_not_withdrawable")]
  [InlineData(1, 2, "amount_exceeds_available")]
  [InlineData(1, 1, "amount_below_fee")]
  public async Task Piece_eligibility_errors_precede_the_fee_only_check(int lot, decimal amount, string code)
  {
    var w = new LegWorld(x => { x.PayNow(1, 1).Other(2, Domain.Wallet.Lots.LotSource.Promo, 1);
      x.Fees = new Domain.FeeSpec { Percentage = 0, FlatAmount = 5 }; });
    var result = await w.Svc.Create(LegWorld.UserId,
      new(LegWorld.Picks((lot, amount)), "unquotable", null, null, Guid.NewGuid()));
    result.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be(code);
    w.Ledger.Should().BeEmpty(); w.Store.Should().BeEmpty(); w.AssertPieces();
  }

  [Fact]
  public void Executable_set_excludes_confirmed_absorbed_and_expired_legs()
  {
    var now = PieceFixtures.Now;
    var leg = new WithdrawalLeg { Id = Guid.NewGuid(), WithdrawalId = Guid.NewGuid(), LegNo = 1,
      Rail = WithdrawalLegRail.PayNow, Gross = 10, Fee = 1, Net = 9 };
    leg.IsExecutable(now).Should().BeTrue();
    (leg with { AbsorbedByFee = true }).IsExecutable(now).Should().BeFalse();
    leg = leg with { Status = WithdrawalLegStatus.Processing, Attempt = 1,
      Payout = new WithdrawalPayout { Fee = 1, Attempt = 1, ConfirmationNumber = null, RequestedAt = now.AddDays(-5) } };
    leg.RedrivableUntil().Should().Be(now.AddDays(1));
    leg.IsExecutable(now).Should().BeTrue();
    leg.IsExecutable(now.AddDays(1)).Should().BeFalse();
    (leg with { Payout = leg.Payout! with { ConfirmationNumber = "already-submitted" } }).IsExecutable(now).Should().BeFalse();
    (leg with { PostSettlementFailure = true }).IsExecutable(now).Should().BeFalse();
  }
}
