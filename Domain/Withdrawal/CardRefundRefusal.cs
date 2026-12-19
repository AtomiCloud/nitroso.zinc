using CSharp_Result;

namespace Domain.Withdrawal;

// Who proved a card refusal: zinc itself when a legacy card withdrawal's refunds
// all failed (auto-return), or an owner re-checking a withdrawal that was
// already rejected / cancelled by hand (POST admin/card-refund-refusals).
public static class CardRefundRefusalSource
{
  public const string Auto = "auto";
  public const string Admin = "admin";
}

// Owner ruling: "if the card refuses the refund, move the money to 'rejected'
// and it can be withdrawn by PayNow". One row = one legacy card refund the card
// side refused, PROVEN by a fresh gateway GET of that exact refund answering
// FAILED / CANCELLED. Written only once the refused money is back in the wallet
// (the withdrawal ended Rejected / Cancelled). It does two things, both legacy
// only:
//   - the refundable pool stops offering that money to the same card again
//     (RefundPool.Compute subtracts it from the intent's room);
//   - that amount becomes PayNow-able even under PayNowMode.FallbackOnly
//     (CardRefundRefusalRules.Allowance), until a PayNow withdrawal uses it.
// Unique per (payment intent, gateway refund id): proving it twice is a no-op.
public record CardRefundRefusal
{
  public required Guid Id { get; init; }
  public required string PaymentIntentId { get; init; }
  public required Guid PaymentId { get; init; }
  public required Guid WalletId { get; init; }
  public required Guid WithdrawalId { get; init; }
  public required Guid FragmentId { get; init; }
  // what the gateway refused (the fragment amount)
  public required decimal Amount { get; init; }
  // what went back to the wallet on its account: the refused amount plus its
  // share of the withdrawal fee that was never charged (the shares of one
  // withdrawal add up to exactly its gross amount). This is the money that
  // leaves the pool and becomes PayNow-able.
  public required decimal ReturnedAmount { get; init; }
  public required string GatewayRefundId { get; init; }
  public required DateTime ProvenAt { get; init; }
  public required string Source { get; init; }
}

public interface ICardRefundRefusalRepository
{
  Task<Result<List<CardRefundRefusal>>> ListByWallet(Guid walletId);

  Task<Result<List<CardRefundRefusal>>> ListByWithdrawal(Guid withdrawalId);

  // Inserts the refusals; a (payment intent, gateway refund id) pair that is
  // already recorded is left exactly as it is. Returns the rows that were new.
  Task<Result<List<CardRefundRefusal>>> Record(IReadOnlyCollection<CardRefundRefusal> refusals);

  // How much of the wallet's refusal allowance PayNow withdrawals already
  // carry: the CardRefusalAllowance of its withdrawals that are not Cancelled
  // or Rejected (a cancelled / rejected PayNow gives its share back).
  Task<Result<decimal>> AllowanceUsed(Guid walletId);

  // Stamp how much of a NEW PayNow withdrawal the refusal allowance carries.
  Task<Result<int>> ConsumeAllowance(Guid withdrawalId, decimal amount);
}

// After a refusal is recorded: tell the customer once (opt-out respected) that
// the money is back in their wallet and can be withdrawn by PayNow. Best effort,
// never fails the money path; the once-only claim lives on the withdrawal row.
public interface IWithdrawalCardRefusalNotifier
{
  Task TryNotify(Guid withdrawalId);
}

// TODO(audit-trail): the admin money audit trail (AdminAuditEvents, branch
// feat/admin-money-audit-trail) was not on main when this was written. Once it
// is, implement this port with it (actor "system" for the auto-return, the
// owner's id for the admin endpoint) and register it; until then the default
// (null) writes nothing.
public interface ICardRefusalAudit
{
  // the withdrawal's reserve went back to the wallet because every refund of
  // its current attempt was refused by the card (auto-return)
  Task RefundRejectedByCard(Withdrawal withdrawal, decimal returned, IReadOnlyList<CardRefundRefusal> refusals);

  // one refusal fact recorded (auto-return or admin endpoint)
  Task RefusalRecorded(CardRefundRefusal refusal, string actor);
}

public static class CardRefundRefusalRules
{
  // the customer-facing note on an auto-returned withdrawal
  public static string CustomerNote(decimal amount) =>
    $"Your card issuer declined the refund. SGD {amount:0.00} is back in your wallet; you can withdraw it by PayNow.";

  public static IReadOnlyDictionary<string, decimal> RefusedByIntent(IEnumerable<CardRefundRefusal> refusals) =>
    refusals
      .GroupBy(r => r.PaymentIntentId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.Sum(r => r.ReturnedAmount), StringComparer.Ordinal);

  // "refundRejectedByCard": refused money not yet carried by a PayNow
  // withdrawal, never more than the wallet can actually spend right now
  public static decimal Allowance(decimal usable, IEnumerable<CardRefundRefusal> refusals, decimal used) =>
    Math.Max(0m, Math.Min(usable, refusals.Sum(r => r.ReturnedAmount) - used));

  // The gross amount that went back to the wallet, spread over the refused
  // refunds in proportion to their amounts (whole cents, the last one takes the
  // remainder), so the shares add up to exactly the gross.
  public static IReadOnlyList<decimal> ReturnedShares(IReadOnlyList<decimal> refused, decimal gross)
  {
    var total = refused.Sum();
    if (refused.Count == 0 || total <= 0m)
      return refused.Select(_ => 0m).ToArray();
    var shares = new decimal[refused.Count];
    var given = 0m;
    for (var i = 0; i < refused.Count - 1; i++)
    {
      shares[i] = Math.Round(gross * refused[i] / total, 2, MidpointRounding.ToZero);
      given += shares[i];
    }
    shares[^1] = gross - given;
    return shares;
  }

  // How much of a new PayNow withdrawal of `amount` the allowance carries.
  public static decimal Consumed(decimal amount, decimal allowance) => Math.Max(0m, Math.Min(amount, allowance));
}

// What POST admin/card-refund-refusals did: every refusal the withdrawal now
// carries, and how many of them this call recorded (0 on a repeat).
public record CardRefundRefusalOutcome
{
  public required WithdrawalPrincipal Withdrawal { get; init; }
  public required IReadOnlyList<CardRefundRefusal> Refusals { get; init; }
  public required int Recorded { get; init; }
  public required bool NotificationRequested { get; init; }
}
