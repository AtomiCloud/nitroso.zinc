using System.Reflection;
using CSharp_Result;
using Domain.Withdrawal;

namespace UnitTest.Withdrawals;

public class WithdrawalLegPokeProxy : DispatchProxy
{
  internal LegWorld World { get; set; } = null!;
  internal List<bool> Rechecks { get; } = [];
  internal static IWithdrawalService Create(LegWorld world)
  {
    var service = DispatchProxy.Create<IWithdrawalService, WithdrawalLegPokeProxy>();
    ((WithdrawalLegPokeProxy)(object)service).World = world; return service;
  }
  protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod!.Name switch {
    nameof(IWithdrawalService.Reconcile) => Reconcile((Guid)args![0]!, (bool)args[1]!),
    nameof(IWithdrawalService.FindIdByTransferId) => Task.FromResult<Result<Guid?>>(World.Store.Values.FirstOrDefault(p =>
      p.Legs.Any(l => l.Rail == WithdrawalLegRail.PayNow && l.Payout?.ConfirmationNumber == (string)args![0]!))?.Id),
    nameof(IWithdrawalService.OpenPayNowPayoutIds) => Task.FromResult<Result<IReadOnlyList<Guid>>>(World.Store.Values
      .Where(p => p.Legs.Any(l => l.Rail == WithdrawalLegRail.PayNow && l.Status == WithdrawalLegStatus.Processing)).Select(p => p.Id).ToArray()),
    _ => throw new InvalidOperationException("Unexpected poke service call: " + targetMethod.Name),
  };
  private Task<Result<WithdrawalPrincipal>> Reconcile(Guid id, bool count)
  {
    Rechecks.Add(count); return World.Svc.Reconcile(id, count);
  }
}
