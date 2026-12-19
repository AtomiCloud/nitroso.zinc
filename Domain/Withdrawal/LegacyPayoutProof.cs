namespace Domain.Withdrawal;

// Legacy stuck-Pending: a LEGACY PayNow withdrawal that is Pending but carries
// payout bookkeeping from an earlier Airwallex send. Older zinc (July 2026 to
// 17 Dec 2026) returned the row to Pending on ANY create failure — a timeout
// included — so an earlier attempt's transfer may exist, be in flight, or even
// be PAID. Nothing may release or re-send that money until zinc PROVES, with
// GET-only lookups, that no transfer of this withdrawal is alive or paid.
//
// Every PayNow transfer zinc ever created for a legacy withdrawal used the
// request id "{withdrawalId}-{attempt}" (attempt minted 1, 2, ... at each claim;
// verified across the whole git history of Service.cs, from the first
// automated payout in dcd6be5 to today). The pieces flow uses
// "{id}-L{leg}-{attempt}", but a legacy row has no legs. Belt and braces, the
// proof also asks for the bare id, "-0", and a margin of attempts above the
// stored counter, in case a counter was ever lost or overwritten.
public static class LegacyPayoutProof
{
  public const int AttemptMargin = 3;

  // A row whose latest attempt was claimed this recently is never proven: a
  // create that was just submitted may still be being accepted by the gateway.
  // (Rows from before 17 Dec 2026 have no RequestedAt; they are months old.)
  public static readonly TimeSpan MinAttemptAge = TimeSpan.FromDays(1);

  private static readonly string[] FailedStatuses = ["FAILED", "CANCELLED", "REJECTED", "RETURNED"];

  public static bool HasTerminalWord(WithdrawalPayout p) =>
    !p.PostSettlementFailure && FailedStatuses.Contains(p.GatewayStatus?.ToUpperInvariant());

  // Definitively failed for EVERY attempt. A terminal GatewayStatus is only ever
  // written for the LATEST attempt (RecordPayoutProgress / FailPayout match the
  // attempt), so on its own it proves nothing about earlier ones: older zinc
  // requeued parked rows without asking the gateway, and an earlier attempt can
  // be in flight or PAID behind a later FAILED one. It is enough only when there
  // never was an earlier attempt, or when the full proof covered this attempt.
  public static bool IsRetired(WithdrawalPayout p) =>
    HasTerminalWord(p) && (p.Attempt <= 1 || p.ProvenAttempt == p.Attempt);

  // The argon-facing "definitively failed" of a legacy payout: the gateway word,
  // and for a stuck-Pending row also IsRetired (so Approve / Reject / Cancel are
  // only offered when zinc will accept them).
  public static bool DefinitivelyFailed(WithdrawalPrincipal w, WithdrawalPayout p) =>
    HasTerminalWord(p) && (!Applies(w) || IsRetired(p));

  // The listing window: explicit, never the gateway's default (the transfers
  // listing without from_created_at only covers the last 30 days). A day of
  // slack before the withdrawal was created; no transfer of it can be older.
  public static DateTime ListingFrom(WithdrawalPrincipal p) => p.CreatedAt.AddDays(-1);

  // Gateway calls made under the send lock are cut off after this long (a
  // cut-off call is simply an unknown answer).
  public static readonly TimeSpan LookupTimeout = TimeSpan.FromSeconds(20);

  // Every request id this withdrawal could ever have used for a PayNow transfer
  public static IReadOnlyList<string> CandidateRequestIds(Guid id, int attempt)
  {
    var top = Math.Max(attempt, 0) + AttemptMargin;
    var ids = new List<string> { id.ToString("D") };
    for (var a = 0; a <= top; a++) ids.Add($"{id:D}-{a}");
    return ids;
  }

  // The rows this proof is about. Anything else is left to the paths that own it.
  public static bool Applies(WithdrawalPrincipal p) =>
    p.Flow == WithdrawalFlow.Legacy
    && p.Status.Status == WithdrawStatus.Pending
    && p.Record.Method == WithdrawalMethod.PayNow
    && p.Payout is { } payout
    // something was sent (or a transfer id is held); attempt 0 never reached the gateway
    && (payout.Attempt > 0 || payout.ConfirmationNumber != null);

  // null = may be proven now; otherwise why not
  public static string? Refusal(WithdrawalPrincipal p, DateTime now)
  {
    var payout = p.Payout!;
    if (payout.PostSettlementFailure)
      return "This payout failed after settlement and requires manual finance reconciliation.";
    if (p.Complete?.Receipt != null)
      return "This withdrawal carries a manual payment receipt.";
    if (payout.RequestedAt is { } at && now - at < MinAttemptAge)
      return "The latest payout attempt is too recent to prove; a submitted transfer may still be accepted. Try again tomorrow.";
    return null;
  }

  public enum Verdict
  {
    // could not get a definite answer for every id: nothing changes
    Unknown = 0,
    // no transfer exists under any id, or every one that exists is terminally failed
    Retired = 1,
    // some transfer is alive (not terminal): money may still move
    Live = 2,
    // some transfer is PAID: the user was already paid
    Paid = 3,
  }

  public record Evidence(Verdict Verdict, IReadOnlyList<GatewayPayout> Found, string? Problem);

  // Pure decision over the lookups. `listings` holds one entry per candidate id
  // (null = that lookup failed or was not definite). `byTransferId` is the
  // lookup of the stored transfer id, when there is one (Missing = 404, Failed =
  // could not ask).
  public static Evidence Decide(
    Guid id,
    IReadOnlyList<string> candidates,
    IReadOnlyDictionary<string, IReadOnlyList<GatewayPayout>?> listings,
    string? storedTransferId,
    (bool Asked, bool Failed, GatewayPayout? Found) byTransferId)
  {
    foreach (var c in candidates)
      if (!listings.TryGetValue(c, out var l) || l == null)
        return new Evidence(Verdict.Unknown, [], $"Airwallex gave no definite answer for request id {c}.");
    var found = new List<GatewayPayout>();
    foreach (var c in candidates)
      foreach (var t in listings[c]!)
      {
        // If the gateway's request_id filter is a prefix match, asking for "{id}" or
        // "{id}-1" also returns "{id}-1x": still this withdrawal's, and judged under its
        // own id. One outside the candidates means more attempts than the counter says,
        // and anything else means the filter was not applied: no proof either way.
        if (!candidates.Contains(t.RequestId, StringComparer.Ordinal))
          return new Evidence(Verdict.Unknown, [], $"Airwallex listed transfer {t.Id} under request id {t.RequestId}, outside the ids checked for {c}.");
        if (found.All(f => f.Id != t.Id)) found.Add(t);
      }
    if (storedTransferId != null)
    {
      if (!byTransferId.Asked || byTransferId.Failed)
        return new Evidence(Verdict.Unknown, [], $"Could not read stored transfer {storedTransferId} from Airwallex.");
      // zinc stored this id from a create response: a 404 for it is not proof of anything
      if (byTransferId.Found is not { } t)
        return new Evidence(Verdict.Unknown, [], $"Airwallex did not find stored transfer {storedTransferId}.");
      if (!candidates.Contains(t.RequestId, StringComparer.Ordinal) || t.Id != storedTransferId)
        return new Evidence(Verdict.Unknown, [], $"Stored transfer {storedTransferId} does not carry one of this withdrawal's request ids.");
      // A free positive control: a transfer that exists must also come back from
      // the listing of its own request id. If it does not, the listing is silently
      // incomplete (window, filter, paging) and its empty answers prove nothing.
      if (listings[t.RequestId]!.All(l => l.Id != t.Id))
        return new Evidence(Verdict.Unknown, [], $"Stored transfer {storedTransferId} exists but the listing of {t.RequestId} did not return it; the listing cannot be trusted.");
      if (found.All(f => f.Id != t.Id)) found.Add(t);
    }
    if (found.Any(t => t.Outcome == PayoutOutcome.Settled))
      return new Evidence(Verdict.Paid, found, null);
    if (found.Any(t => t.Outcome != PayoutOutcome.Failed))
      return new Evidence(Verdict.Live, found, null);
    return new Evidence(Verdict.Retired, found, null);
  }

  public static string Describe(IReadOnlyList<GatewayPayout> found) =>
    found.Count == 0 ? "none" : string.Join(", ", found.Select(t => $"{t.Id} ({t.RequestId}: {t.GatewayStatus ?? "no status"})"));
}
