using App.StartUp.Options;
using Domain.Withdrawal.Pieces;
using Microsoft.Extensions.Options;

namespace App.Modules.Withdrawals.Data;

// App:WalletPiecesEnabled gates everything; the rail window and the sync
// timeout come from Withdrawal:*
public class WithdrawalPiecesConfig(
  IOptions<AppOption> app,
  IOptionsSnapshot<WithdrawalOption> withdrawal,
  IOptions<EncryptionOption> encryption
) : IWithdrawalPiecesConfig
{
  public bool Enabled => app.Value.WalletPiecesEnabled;
  public bool PayByHandEnabled => app.Value.PayByHand.Enabled;
  public int CardRefundMaxAgeDays => withdrawal.Value.CardRefundMaxAgeDays;
  public int CardRefundSafetyDays => withdrawal.Value.CardRefundSafetyDays;
  public decimal MinWithdrawalAmount => withdrawal.Value.MinWithdrawalAmount;
  public TimeSpan SyncTimeout => TimeSpan.FromSeconds(withdrawal.Value.SyncTimeoutSeconds);

  // domain-separated from every other use of the app's encryption secret
  public byte[] QuoteKey =>
    global::System.Security.Cryptography.HMACSHA256.HashData(
      global::System.Text.Encoding.UTF8.GetBytes(encryption.Value.Secret ?? string.Empty),
      global::System.Text.Encoding.UTF8.GetBytes("zinc:withdrawal-quote:v1")
    );
}
