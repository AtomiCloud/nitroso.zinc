using CSharp_Result;
using Domain.Withdrawal;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals;

public class WithdrawalLegRedriveTests
{
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task Lost_create_response_redrives_the_same_attempt_payload_and_gateway_key(bool card)
  {
    var w = World(card);
    var created = await w.Create(LegWorld.Picks((1, 10)));
    FailCreate(w, card);
    (await w.Svc.Approve(created.Id)).IsFailure().Should().BeTrue();
    var first = w.Now_(created.Id).Legs.Single();
    first.Status.Should().Be(WithdrawalLegStatus.Processing);
    first.Attempt.Should().Be(1);
    RecoverCreate(w);
    (await w.Svc.Approve(created.Id)).IsSuccess().Should().BeTrue();
    var current = w.Now_(created.Id).Legs.Single();
    current.Attempt.Should().Be(first.Attempt);
    current.RequestId.Should().Be(first.RequestId);
    if (card)
    {
      w.Fragments.Should().ContainSingle();
      w.Gateway.RefundCalls.Should().HaveCount(2);
      w.Gateway.RefundCalls[1].Should().BeEquivalentTo(w.Gateway.RefundCalls[0]);
    }
    else
    {
      w.Gateway.PayoutCalls.Should().HaveCount(2);
      w.Gateway.PayoutCalls[1].Should().BeEquivalentTo(w.Gateway.PayoutCalls[0]);
    }
    w.State.Balance.WithdrawReserve.Should().Be(10);
    w.AssertPieces();
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task Unknown_create_attempt_older_than_six_days_cannot_be_resubmitted(bool card)
  {
    var w = World(card);
    var created = await w.Create(LegWorld.Picks((1, 10)));
    FailCreate(w, card);
    (await w.Svc.Approve(created.Id)).IsFailure().Should().BeTrue();
    var p = w.Store[created.Id];
    w.Store[created.Id] = p with { Legs = p.Legs.Select(l => l with {
      Payout = l.Payout! with { RequestedAt = Now.AddDays(-6) },
    }).ToArray() };
    RecoverCreate(w);
    (await w.Svc.Approve(created.Id)).IsFailure().Should().BeTrue();
    (w.Gateway.RefundCalls.Count + w.Gateway.PayoutCalls.Count).Should().Be(1);
    w.State.Balance.WithdrawReserve.Should().Be(10);
    w.Now_(created.Id).Legs.Single().Attempt.Should().Be(1);
    w.AssertPieces();
  }

  [Fact]
  public async Task Card_redrive_still_requires_a_fresh_verified_sync()
  {
    var w = World(true);
    var p = await w.Create(LegWorld.Picks((1, 10)));
    FailCreate(w, true);
    (await w.Svc.Approve(p.Id)).IsFailure().Should().BeTrue();
    RecoverCreate(w);
    w.SyncVerified = false;
    var refused = await w.Svc.Approve(p.Id);
    refused.FailureOrDefault().Should().BeOfType<Domain.Exceptions.WithdrawalPiecesException>()
      .Which.Code.Should().Be("sync_unverified");
    w.Gateway.RefundCalls.Should().ContainSingle();
    w.State.Balance.WithdrawReserve.Should().Be(10);
    w.AssertPieces();
  }

  private static LegWorld World(bool card) => new(w => { if (card) w.Card(1, 10); else w.PayNow(1, 10); });
  private static void FailCreate(LegWorld w, bool card)
  {
    if (card) w.Gateway.RefundBehavior = _ => new TimeoutException("Synthetic lost refund response");
    else w.Gateway.PayoutBehavior = _ => new TimeoutException("Synthetic lost transfer response");
  }
  private static void RecoverCreate(LegWorld w) { w.Gateway.RefundBehavior = null; w.Gateway.PayoutBehavior = null; }
}
