using CSharp_Result;

namespace Domain.Withdrawal;

// Persistence port for the card-refund rail: the funding payments a wallet
// may be refunded against, and the refund fragments (evidence rows) created
// against them
public interface IWithdrawalRefundRepository
{
  // round 3 (D): stamp when the watch read these refunds (a default no-op so fakes need no change)
  Task<Result<Unit>> MarkWatchChecked(IReadOnlyCollection<Guid> ids, DateTime at) => Task.FromResult<Result<Unit>>(new Unit());

  // Captured gateway payments of the wallet created at or after `since`, oldest first, ANY method.
  // The service keeps only the card ones (WithdrawalSources.IsCardRefundable, in ComputePool) before it
  // subtracts prior refunds to get the refundable pool
  Task<Result<List<FundingPayment>>> ListFundingPayments(Guid walletId, DateTime since);

  // Non-Failed fragments against these payment ids, across ALL withdrawals.
  // Rows, not a sum: the refundable pool matches each one against the
  // gateway's own refund list (by refund id / request id) so a fragment the
  // gateway already shows is never subtracted twice.
  Task<Result<List<WithdrawalRefundFragment>>> ListActiveRefundsByPayment(
    IEnumerable<Guid> paymentIds
  );

  // All fragments of a withdrawal (every attempt), oldest first
  Task<Result<List<WithdrawalRefundFragment>>> ListByWithdrawal(Guid withdrawalId);

  Task<Result<WithdrawalRefundFragment?>> GetByRequestId(string requestId);

  Task<Result<List<WithdrawalRefundFragment>>> CreateMany(
    IEnumerable<WithdrawalRefundFragment> fragments
  );

  // Settled fragments that hold a gateway refund id but no ARN yet, oldest
  // first, bounded to those created at or after `createdOnOrAfter` — the
  // gateway stops answering for refunds beyond its retention window, so rows
  // older than that are excluded rather than retried forever. `excludeIds`
  // drops fragments this run already asked about and got no ARN for, so one
  // drain never re-reads the same rows batch after batch.
  Task<Result<List<WithdrawalRefundFragment>>> ListSettledMissingArn(
    DateTime createdOnOrAfter,
    IEnumerable<Guid> excludeIds,
    int max
  );

  // Fragments already holding any of these gateway refund ids. The historic
  // reconciliation's idempotency gate: a refund zinc already has evidence for
  // must never gain a second fragment, however the first one got there.
  Task<Result<List<WithdrawalRefundFragment>>> ListByAirwallexRefundIds(
    IEnumerable<string> refundIds
  );

  // Who the given gateway payment intents belong to (absent = zinc has no
  // payment row for that intent, so no withdrawal of ours can own its refund)
  Task<Result<List<PaymentIntentOwner>>> ListPaymentIntentOwners(
    IEnumerable<string> paymentIntentIds
  );

  // Withdrawals of these wallets that could own a historic refund, with their
  // already-attached refund totals. Scoped to the wallets the refunds' intents
  // resolved to, so the candidate set stays small however wide the window is.
  Task<Result<List<WithdrawalCandidate>>> ListCandidatesByWallets(IEnumerable<Guid> walletIds);

  // How many settled fragments still lack an ARN but sit beyond the gateway's
  // retention window — permanently unbackfillable, and reported so the gap in
  // the tax export is visible instead of silent
  Task<Result<int>> CountUnbackfillableArn(DateTime createdBefore);

  // Record why the gateway refused or failed to create this fragment's refund
  // (overwrites any earlier error). Status is untouched: a failed create is
  // ambiguous for the card rail, so the fragment stays Created and keeps its
  // claim; the error only explains the stuck withdrawal to the admin.
  Task<Result<WithdrawalRefundFragment?>> RecordCreateError(Guid id, string error);

  // Record what the gateway last said about this fragment's refund while it
  // is still in flight: its raw status, when it was seen, and the ARN when
  // the network has issued one (a null ARN never erases a stored one).
  // Display-only — never changes Status, so it cannot move money — and a
  // no-op unless the fragment is still Created, so a late in-flight answer
  // can never overwrite a settled/failed fragment. Atomic: must not rewrite
  // any other column.
  Task<Result<WithdrawalRefundFragment?>> RecordGatewayProgress(
    Guid id,
    string gatewayStatus,
    DateTime checkedAt,
    string? acquirerReferenceNumber
  );

  // Partial update: null leaves the field untouched (SettledAt is only
  // written together with a Settled status; a null ARN must never erase a
  // previously-captured one). Storing a refund id also clears LastError: the
  // create finally went through, so an earlier refusal no longer explains
  // anything.
  Task<Result<WithdrawalRefundFragment?>> Update(
    Guid id,
    RefundFragmentStatus? status,
    string? airwallexRefundId,
    DateTime? settledAt,
    string? acquirerReferenceNumber
  );
}
