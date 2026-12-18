using Domain.Exceptions;
using Domain.Withdrawal;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals;

public class WithdrawalLegFreshnessTests
{
  [Fact]
  public async Task A_previously_verified_fact_that_aged_out_before_claim_blocks_only_its_legs()
  {
    var w = new LegWorld(x => x.Card(1, 10).Card(2, 10));
    var p = await w.Create(LegWorld.Picks((1, 10), (2, 10)), null, null);
    var original = w.Sync.Answer!;
    w.Sync.Answer = intents => original(intents) with { FetchedAt = intents.ToDictionary(i => i,
      i => i == "int_1" ? Now.AddSeconds(-61) : Now.AddSeconds(-20)) };
    var result = await w.Approve(p.Id);
    result.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be("sync_unverified");
    var legs = w.Now_(p.Id).Legs.OrderBy(l => l.LegNo).ToArray();
    legs[0].Verified.Should().BeFalse(); legs[1].Verified.Should().BeTrue();
    w.Gateway.RefundCalls.Should().BeEmpty(); w.Fragments.Should().BeEmpty();
    w.Sync.Answer = original;
    await w.Ok(w.Approve(p.Id)); w.Gateway.RefundCalls.Should().HaveCount(2);
  }
}
