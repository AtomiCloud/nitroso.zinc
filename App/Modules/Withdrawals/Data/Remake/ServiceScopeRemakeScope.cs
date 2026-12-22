using App.Modules.Wallets.Data.Lots;
using App.StartUp.Database;
using Domain.Payment;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.Extensions.Logging;

namespace App.Modules.Withdrawals.Data;

// A fresh DI scope (and so a fresh DbContext) per step. Strict pieces mode: any piece problem throws and
// rolls the money step back instead of marking the wallet broken (see PiecesStrictMode).
public class ServiceScopeRemakeScope(IServiceScopeFactory scopes) : IRemakeScope
{
  public async Task<T> Run<T>(Func<IRemakeUnit, Task<T>> work)
  {
    using var scope = scopes.CreateScope();
    using var strict = PiecesStrictMode.Enter();
    var sp = scope.ServiceProvider;
    var db = sp.GetRequiredService<MainDbContext>();
    // reads only: the settler (which can activate or mark a wallet) is deliberately NOT given
    var readOnly = new WithdrawalPiecesRepository(db, sp.GetRequiredService<ILogger<WithdrawalPiecesRepository>>());
    IWithdrawalPiecesService Over(IWithdrawalPiecesRepository repo) => new WithdrawalPiecesService(
      repo,
      sp.GetRequiredService<IWithdrawalPiecesSync>(),
      sp.GetRequiredService<IWithdrawalSettingsRepository>(),
      sp.GetRequiredService<Domain.IFeeCalculator>(),
      sp.GetRequiredService<IWithdrawalPiecesConfig>(),
      fundingLoss: sp.GetRequiredService<IFundingLossRepository>());
    return await work(new RemakeUnit(
      db,
      sp.GetRequiredService<IWithdrawalService>(),
      sp.GetRequiredService<IWithdrawalLegService>(),
      sp.GetRequiredService<IWithdrawalEmailService>(),
      readOnly,
      Over));
  }
}
