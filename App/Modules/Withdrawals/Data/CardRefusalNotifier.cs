using App.StartUp.Database;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Withdrawals.Data;

// After a card refusal is recorded: the "your card refund could not be completed;
// the money is back in your wallet; withdraw it by PayNow" email, once per
// withdrawal (claim column CardRefusalEmailClaimedAt). Follows the user's email opt-out (!A340, 2026-12-22): an
// opted-out customer still sees the return in the app (status, wallet); the claim is never set for them.
// Best effort: the money decision is already committed.
public class CardRefusalNotifier(
  IWithdrawalRepository withdrawals,
  ICardRefundRefusalRepository refusals,
  IWithdrawalEmailService emails,
  MainDbContext db,
  ILogger<CardRefusalNotifier> logger
) : IWithdrawalCardRefusalNotifier
{
  public async Task TryNotify(Guid withdrawalId)
  {
    try
    {
      var read = await withdrawals.Get(withdrawalId, null);
      if (read.IsFailure() || read.SuccessOrDefault() is not { } w)
      {
        logger.LogWarning("Card refusal email: withdrawal {WithdrawalId} could not be read", withdrawalId);
        return;
      }
      var listed = await refusals.ListByWithdrawal(withdrawalId);
      if (listed.IsFailure() || listed.SuccessOrDefault().Count == 0)
        return;
      var facts = listed.SuccessOrDefault();
      var paymentIds = facts.Select(f => f.PaymentId).Distinct().ToArray();
      var cards = await db.Payments.AsNoTracking()
        .Where(p => paymentIds.Contains(p.Id))
        .Select(p => new { p.CardBrand, p.CardLast4 })
        .ToArrayAsync();
      var labels = cards
        .Select(c => WithdrawalCompletedEmailModel.CardLabel(c.CardBrand, c.CardLast4))
        .Distinct()
        .ToArray();
      var label = labels.Length == 0 ? "card" : string.Join(" and ", labels);
      var sent = await emails.SendCardRefundRejected(w, facts.Sum(f => f.ReturnedAmount), label);
      if (sent.IsFailure())
        logger.LogError(sent.FailureOrDefault(), "Card refusal email failed for {WithdrawalId}", withdrawalId);
      else
        logger.LogInformation("Card refusal email for {WithdrawalId}: {Outcome}", withdrawalId, sent.SuccessOrDefault());
    }
    catch (Exception e)
    {
      logger.LogError(e, "Card refusal email failed for {WithdrawalId}", withdrawalId);
    }
  }
}
