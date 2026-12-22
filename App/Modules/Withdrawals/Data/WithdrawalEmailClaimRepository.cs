using App.StartUp.Database;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
namespace App.Modules.Withdrawals.Data;

public interface IWithdrawalEmailClaimRepository
{
  // Commit the at-most-once claim BEFORE sending (SMTP has no idempotency
  // protocol: an uncertain delivery must never trigger an automatic
  // duplicate). One conditional UPDATE: true only for the single caller that
  // flipped the column from null while the withdrawal is in the right status.
  Task<bool> Claim(Guid id, WithdrawalEmailKind kind);

  // Per-leg claim (CardRefundReturned): true only for the single caller that flipped
  // the leg's claim column while the leg is ReturnedToWallet.
  Task<bool> ClaimLeg(Guid withdrawalId, Guid legId, WithdrawalEmailKind kind);
}

public class WithdrawalEmailClaimRepository(MainDbContext db) : IWithdrawalEmailClaimRepository
{
  public async Task<bool> Claim(Guid id, WithdrawalEmailKind kind)
  {
    var now = DateTime.UtcNow;
    var changed = kind switch
    {
      // reuses the #87 column: one completed email per withdrawal, ever
      WithdrawalEmailKind.Completed => await db.Withdrawals
        .Where(x => x.Id == id && x.PayoutEmailClaimedAt == null && x.Status == (byte)WithdrawStatus.Completed
          // a legacy card refund row is only ever emailed when ITS completion transition stamped the marker:
          // rows completed before the email existed have none and can never be claimed, by any caller
          && (x.Method != (byte)WithdrawalMethod.CardRefund || x.CardRefundEmailDueAt != null))
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.PayoutEmailClaimedAt, now)),
      WithdrawalEmailKind.PayNowDetailsRequired => await db.Withdrawals
        .Where(x => x.Id == id && x.PayNowDetailsEmailClaimedAt == null
          && x.Status == (byte)WithdrawStatus.RequireManualIntervention
          && x.ManualReason == "paynow_details_required")
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.PayNowDetailsEmailClaimedAt, now)),
      WithdrawalEmailKind.CancelledUpgrade => await db.Withdrawals
        .Where(x => x.Id == id && x.UpgradeCancelEmailClaimedAt == null && x.Status == (byte)WithdrawStatus.Cancel)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.UpgradeCancelEmailClaimedAt, now)),
      // the re-made notice: once per ORIGINAL withdrawal, which must be the one this tool cancelled
      WithdrawalEmailKind.Remade => await db.Withdrawals
        .Where(x => x.Id == id && x.RemadeEmailClaimedAt == null && x.Status == (byte)WithdrawStatus.Cancel)
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.RemadeEmailClaimedAt, now)),
      // legacy card withdrawal whose money came back because the card refused it
      WithdrawalEmailKind.CardRefundRejected => await db.Withdrawals
        .Where(x => x.Id == id && x.CardRefusalEmailClaimedAt == null && x.Method == (byte)WithdrawalMethod.CardRefund
          && (x.Status == (byte)WithdrawStatus.Rejected || x.Status == (byte)WithdrawStatus.Cancel))
        .ExecuteUpdateAsync(s => s.SetProperty(x => x.CardRefusalEmailClaimedAt, now)),
      _ => 0,
    };
    // The claim is committed: whatever happens next, the caller must learn it won. Syncing the
    // tracked copy is best effort (a failure here must not turn a won claim into a lost email).
    try
    {
      var tracked = db.ChangeTracker.Entries<WithdrawalData>().FirstOrDefault(x => x.Entity.Id == id);
      if (tracked != null) await tracked.ReloadAsync();
    }
    catch (Exception) { /* detached next to the claim: nothing else reads this tracked row */ }
    return changed == 1;
  }

  public async Task<bool> ClaimLeg(Guid withdrawalId, Guid legId, WithdrawalEmailKind kind)
  {
    if (kind != WithdrawalEmailKind.CardRefundReturned) return false;
    var now = DateTime.UtcNow;
    var changed = await db.WithdrawalLegs
      .Where(x => x.Id == legId && x.WithdrawalId == withdrawalId && x.ReturnEmailClaimedAt == null
        && x.Status == (byte)WithdrawalLegStatus.ReturnedToWallet && x.Rail == (byte)WithdrawalLegRail.Card && !x.AbsorbedByFee)
      .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReturnEmailClaimedAt, now));
    return changed == 1;
  }
}
