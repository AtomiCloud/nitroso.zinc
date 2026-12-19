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

  // withdrawal id -> how much of that PayNow withdrawal the refusal allowance
  // carried (Withdrawals.CardRefusalAllowance > 0), whatever its status
  Task<Result<Dictionary<Guid, decimal>>> AllowanceShares(Guid walletId);

  // Stamp how much of a NEW PayNow withdrawal the refusal allowance carries.
  Task<Result<int>> ConsumeAllowance(Guid withdrawalId, decimal amount);

  // The wallet's ledger rows that moved Usable money at or after 'since',
  // oldest first (the allowance replay)
  Task<Result<List<UsableMove>>> ListUsableMoves(Guid walletId, DateTime since);

  // A legacy card withdrawal was parked by a refund failure (not by anything
  // else) in this payout attempt: only such a row is ever auto-returned, so a
  // row parked before this feature, or for another reason, is left to a human.
  Task<Result<int>> MarkParkedByRefusal(Guid withdrawalId, int attempt);
  Task<Result<int?>> ParkedByRefusalAttempt(Guid withdrawalId);
}

// One ledger row that moved Usable money: Delta > 0 credited Usable.
public record UsableMove(DateTime At, decimal Delta, Guid? WithdrawalId, Domain.Transaction.TransactionType Type);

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
  // The customer-facing note on an auto-returned withdrawal. Neutral on WHY:
  // Airwallex FAILED / CANCELLED does not always mean the issuer refused.
  public static string CustomerNote(decimal amount) =>
    $"The refund to your card could not be completed. SGD {amount:0.00} is back in your wallet; you can withdraw it by PayNow.";

  public static IReadOnlyDictionary<string, decimal> RefusedByIntent(IEnumerable<CardRefundRefusal> refusals) =>
    refusals
      .GroupBy(r => r.PaymentIntentId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.Sum(r => r.ReturnedAmount), StringComparer.Ordinal);

  // "refundRejectedByCard": refused money that is still in the wallet and not
  // yet carried by a PayNow withdrawal. Replayed in time order over the
  // wallet's Usable ledger since the first refusal, so it never exceeds the
  // refused money actually left:
  //   - a refusal grants its ReturnedAmount once its money is back (at the
  //     later of its proof and its withdrawal's return row), but never more
  //     than the Usable balance at that moment holds beyond what is already
  //     granted (the same money refused twice counts once);
  //   - after every Usable move the allowance is clamped to the balance: the
  //     refused money that was spent is gone, and a fresh deposit never
  //     revives it;
  //   - a PayNow withdrawal request takes its stamped share; its cancel /
  //     reject gives the share back.
  // Balances are walked back from 'usableNow'.
  public static decimal Allowance(
    decimal usableNow,
    IReadOnlyList<CardRefundRefusal> refusals,
    IReadOnlyList<UsableMove> moves,
    IReadOnlyDictionary<Guid, decimal> payNowShares
  )
  {
    if (refusals.Count == 0)
      return 0m;
    var ordered = moves.OrderBy(m => m.At).ToList();
    var balance = usableNow - ordered.Sum(m => m.Delta);
    var grants = refusals
      .Select(r =>
      {
        var returned = ordered
          .Where(m => m.WithdrawalId == r.WithdrawalId && m.Delta > 0
            && m.Type is Domain.Transaction.TransactionType.WithdrawRejected or Domain.Transaction.TransactionType.WithdrawCancelled)
          .Select(m => (DateTime?)m.At)
          .Max();
        return (At: returned is { } at && at > r.ProvenAt ? at : r.ProvenAt, Amount: r.ReturnedAmount);
      })
      .OrderBy(g => g.At)
      .ToList();
    var allowance = 0m;
    var next = 0;
    void GrantBefore(DateTime instant)
    {
      for (; next < grants.Count && grants[next].At < instant; next++)
        allowance += Math.Max(0m, Math.Min(grants[next].Amount, balance - allowance));
    }
    foreach (var m in ordered)
    {
      GrantBefore(m.At);
      balance += m.Delta;
      if (m.WithdrawalId is { } id && payNowShares.TryGetValue(id, out var share))
      {
        if (m.Type == Domain.Transaction.TransactionType.WithdrawRequest)
          allowance -= share;
        else if (m.Delta > 0)
          allowance += share;
      }
      allowance = Math.Max(0m, Math.Min(allowance, Math.Max(0m, balance)));
    }
    GrantBefore(DateTime.MaxValue);
    return Math.Max(0m, Math.Min(allowance, usableNow));
  }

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
