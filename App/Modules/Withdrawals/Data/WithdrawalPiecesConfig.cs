using App.StartUp.Options;
using Domain.Withdrawal.Pieces;
using Microsoft.Extensions.Options;

namespace App.Modules.Withdrawals.Data;

// App:WalletPiecesEnabled gates everything; the rail window and the sync
// timeout come from Withdrawal:*
public class WithdrawalPiecesConfig(IOptions<AppOption> app, IOptionsSnapshot<WithdrawalOption> withdrawal)
  : IWithdrawalPiecesConfig
{
  public bool Enabled => app.Value.WalletPiecesEnabled;
  public int CardRefundMaxAgeDays => withdrawal.Value.CardRefundMaxAgeDays;
  public int CardRefundSafetyDays => withdrawal.Value.CardRefundSafetyDays;
  public TimeSpan SyncTimeout => TimeSpan.FromSeconds(withdrawal.Value.SyncTimeoutSeconds);
}
