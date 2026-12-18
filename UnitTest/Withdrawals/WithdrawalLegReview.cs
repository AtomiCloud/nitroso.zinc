using CSharp_Result;
using Domain.Withdrawal;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals;

// Test clicks explicitly carry the state the synthetic approver just reviewed.
internal static class WithdrawalLegReview
{
  public static ExpectedWithdrawalLeg[] Review(this WithdrawalPrincipal p, DateTime now) =>
    p.Legs.Where(l => l.IsExecutable(now)).Select(l => new ExpectedWithdrawalLeg(l.Id, l.Status, l.Gross, l.Net,
      l.Rail == WithdrawalLegRail.PayNow ? new ExpectedPayNow(l.PayNowFullName ?? p.Record.PayeeName!, l.PayNowPhone ?? p.Record.PayNowNumber!) : null)).ToArray();

  public static Task<Result<WithdrawalPrincipal>> Approve(this LegWorld world, Guid id, string? name = null) =>
    world.Svc.Approve(id, name, world.Now_(id).Review(Now));
}
