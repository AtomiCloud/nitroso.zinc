using App.StartUp.Options;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;
namespace App.Modules.Withdrawals.Data;

// Reads the same startup snapshot (IOptions) as WalletRepository, so the gate and the
// wallet mutation can never disagree after a live config reload.
public class UpgradeCancelGate(IOptions<AppOption> options) : IUpgradeCancelGate
{
  public bool Open => options.Value.WalletPiecesEnabled;
}
