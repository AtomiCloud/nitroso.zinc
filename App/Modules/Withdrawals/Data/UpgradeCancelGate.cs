using App.StartUp.Options;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;
namespace App.Modules.Withdrawals.Data;

public class UpgradeCancelGate(IOptionsMonitor<AppOption> options) : IUpgradeCancelGate
{
  public bool Open => options.CurrentValue.WalletPiecesEnabled;
}
