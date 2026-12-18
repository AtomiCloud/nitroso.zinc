using App.Modules.Wallets.Data.Lots;
using Domain.Withdrawal;
namespace App.Modules.Withdrawals.Data;

// A fresh DI scope (and so a fresh DbContext) per unit of work.
public class ServiceScopeUpgradeCancelScope(IServiceScopeFactory scopes) : IUpgradeCancelScope
{
  public async Task<T> Run<T>(Func<IWithdrawalService, IWithdrawalEmailService, Task<T>> work)
  {
    using var scope = scopes.CreateScope();
    // strict: any piece problem throws and rolls the cancel back (see PiecesStrictMode)
    using var strict = PiecesStrictMode.Enter();
    return await work(
      scope.ServiceProvider.GetRequiredService<IWithdrawalService>(),
      scope.ServiceProvider.GetRequiredService<IWithdrawalEmailService>());
  }
}
