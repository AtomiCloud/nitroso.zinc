using CSharp_Result;
using Domain.Audit;
using Domain.Exceptions;
using Microsoft.Extensions.Logging;

namespace Domain.Withdrawal;

// #14 (abuse review 2026-12-18): a refund observed SETTLED after its leg was returned to the wallet (or
// cancelled with its withdrawal, or paid by hand) means the money left the card AND went to the customer
// another way. That is never a "stale event": it is recorded, the withdrawal parks as a finance incident
// (RequireManualIntervention, late_settlement_after_return), every new withdrawal of that wallet is refused
// until an admin resolves it (ResolveLateSettlement), and reconciliation keeps looking at recently returned
// attempts for a bounded window so an unannounced late settlement is found even when its webhook never arrives.
public partial class WithdrawalLegService
{
  // How long after the money went back to the wallet reconciliation still watches the failed attempt.
  public static readonly TimeSpan LateWatchWindow = TimeSpan.FromDays(14);

  private static WithdrawalPiecesException WithdrawalsFrozen() => Problem("withdrawals_frozen", 409,
    "Withdrawals for this wallet are on hold while finance reviews a card refund that settled after it was returned to the wallet.");

  // A card attempt whose money already reached the customer another way: returned to the wallet, released by a
  // cancel/reject, or paid by hand (receipt). A refund that SETTLES for it means the customer is paid twice.
  private static bool LateTarget(WithdrawalLeg l) =>
    l.Rail == WithdrawalLegRail.Card && l.Attempt > 0
    && (l.Status is WithdrawalLegStatus.ReturnedToWallet or WithdrawalLegStatus.Cancelled
      || l.Status == WithdrawalLegStatus.Completed && l.Receipt != null
      // an admin claimed the failed leg to pay it by hand: a refund that settles anyway is a double payment too
      || l.Status == WithdrawalLegStatus.Failed && l.HeldForManual);

  // Such attempts reconciliation still checks: inside the window, not yet flagged, refund recorded as failed.
  private static bool LateWatched(WithdrawalPrincipal p, WithdrawalLeg l, DateTime now)
  {
    if (!LateTarget(l) || l.LateSettledAt != null || l.Refund?.Status != RefundFragmentStatus.Failed) return false;
    var since = l.Status switch
    {
      WithdrawalLegStatus.ReturnedToWallet => l.ReturnedAt,
      WithdrawalLegStatus.Completed => l.CompletedAt,
      WithdrawalLegStatus.Failed => l.ManualClaimedAt ?? l.HandHoldAt,
      _ => p.Complete?.CompletedAt,
    };
    return since != null && now - since.Value <= LateWatchWindow;
  }

  // The LIVE refund of a part that was flagged late (its failed hand refund settled while Approve had re-claimed the part): the flag made the part
  // Failed, but the new refund can still settle or fail. Its final state is stored on the part, and if BOTH refunds settled the
  // double payment is audited once, so finance always sees whether the customer got both.
  // Final review: the refund made by hand keeps its id in Payout.ConfirmationNumber, the live refund keeps its own in Refund; BOTH ids and BOTH
  // outcomes are on the leg's text and in the audit row. A Created live refund settles or fails once; a FAILED one that is later
  // authoritatively SETTLED (fresh read) becomes both-settled too. A SETTLED live refund is never believed without the fresh read (the `verified` fence is
  // re-checked here, under the lock: a part flagged between the unlocked pre-check and the row lock still needs the proof).
  private async Task<Result<WithdrawalPrincipal>> RecordLiveAfterLate(Withdrawal w, WithdrawalLeg leg, WithdrawalRefundFragment fragment,
    PayoutOutcome outcome, string refundId, string? arn, DateTime now, bool verified)
  {
    var p = w.Principal;
    if (outcome is not (PayoutOutcome.Settled or PayoutOutcome.Failed)) return p;
    var settled = outcome == PayoutOutcome.Settled;
    // final already (Settled), or already recorded Failed and failing again: nothing to record; Failed -> Settled and Created -> either are recorded
    if (fragment.Status == RefundFragmentStatus.Settled || fragment.Status == RefundFragmentStatus.Failed && !settled) return p;
    if (fragment.Status is not (RefundFragmentStatus.Created or RefundFragmentStatus.Failed)) return p;
    if (settled && !verified)
      return Problem("late_unverified", 409, "The settled event must be verified against the gateway first. Retry.");
    var updated = await refunds.Update(fragment.Id, settled ? RefundFragmentStatus.Settled : RefundFragmentStatus.Failed, refundId, settled ? now : null, arn);
    if (updated.IsFailure()) return updated.FailureOrDefault();
    var fresh = updated.Get() ?? fragment with { Status = settled ? RefundFragmentStatus.Settled : RefundFragmentStatus.Failed, AirwallexRefundId = refundId };
    var handRefundId = leg.Payout?.ConfirmationNumber;
    // round 6 (B2): the incident was RESOLVED already (an owner override, or finance): a later FAILED is audited once on its own row; a later SETTLED re-opens it
    var resolved = leg.LateResolvedAt != null;
    if (resolved && !settled)
    {
      var failedEntry = LegEntry(w, leg, AdminAuditTypes.WithdrawalLegRefundFoundAfterOverride, "refund_found_after_override");
      var failedDetails = failedEntry.Details.ToDictionary(x => x.Key, x => x.Value);
      failedDetails["liveRefundId"] = refundId; failedDetails["liveRefundOutcome"] = "failed"; failedDetails["requestKey"] = fragment.RequestId;
      failedDetails["afterResolve"] = "true"; failedDetails["partId"] = leg.Id.ToString();
      return await Audited(p, failedEntry with { Details = failedDetails });
    }
    var next = leg with
    {
      LateResolvedAt = resolved && settled ? null : leg.LateResolvedAt, LateResolvedBy = resolved && settled ? null : leg.LateResolvedBy,
      LateResolutionNote = resolved && settled ? null : leg.LateResolutionNote,
      Refund = fresh,
      Payout = (leg.Payout ?? NewPayout(leg, leg.Attempt, now)) with { ConfirmationNumber = handRefundId ?? refundId, GatewayStatus = settled ? "SETTLED" : "FAILED", GatewayCheckedAt = now,
        LastError = Clip(settled
          ? $"DOUBLE PAYMENT: the refund made by hand ('{handRefundId}') AND the refund zinc sent ('{refundId}') both settled. Funds and ledger require manual finance reconciliation."
          : $"The refund zinc sent ('{refundId}') FAILED: only the refund made by hand ('{handRefundId}') reached the card. Finance confirms.") },
    };
    var legs = Replace(p.Legs, next);
    var saved = p.Complete == null ? await SaveAndRollup(w, legs)
      : resolved && settled ? await legsRepo.Save(p with { Legs = legs, Status = new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention }, ManualReason = "late_settlement_after_return" })
      : await legsRepo.Save(p with { Legs = legs });
    if (!settled) return saved;
    logger?.LogError("Both the hand refund {HandRefundId} and the live refund {RefundId} of withdrawal {WithdrawalId} leg {LegNo} settled: parked for finance", handRefundId, refundId, p.Id, leg.LegNo);
    var entry = LegEntry(w, leg, AdminAuditTypes.WithdrawalLegBothRefundsSettled, "both_refunds_settled");
    var details = entry.Details.ToDictionary(x => x.Key, x => x.Value);
    details["refundId"] = refundId; details["handRefundId"] = handRefundId; details["liveRefundId"] = refundId;
    details["handRefundOutcome"] = "settled"; details["liveRefundOutcome"] = "settled";
    if (resolved) details["incidentReopened"] = "true";
    return await Audited(saved, entry with { Details = details });
  }

  private static WithdrawalPiecesException RefundOutcomePending() => Problem("refund_outcome_pending", 409,
    "A refund tied to this part has not finished yet. Wait until Airwallex shows it as settled or failed, then resolve again.");

  private static WithdrawalPiecesException RefundOutcomeChanged() => Problem("refund_outcome_changed", 409,
    "A refund of this part changed state while resolving. Reload, check the audit and Airwallex, then resolve again.");

  private static WithdrawalPiecesException RefundOutcomeUnknown(string requestKey) => Problem("refund_outcome_unknown", 409,
    $"zinc cannot tell whether the refund with request key '{requestKey}' exists at Airwallex: it was asked for, but none is listed. It stays under watch. Check the Airwallex dashboard; only the owner can resolve this part without an answer.");

  // Round 3 (lead decision A): ABSENCE IS NEVER A RESULT. A refund created without a gateway id is looked up read-only in the COMPLETE fresh list
  // of its payment intent, matched on the exact request key (like RecoverLostRefundId). A unique match is bound and its final outcome recorded
  // (a refund that SETTLED after the part was resolved is audited, below). NO match is only "not listed yet": it stays UNKNOWN and is looked up
  // again by every watch tick, reconcile and resolve; it is never marked Failed. Several matches, a mismatching one or an unreadable list stay
  // PENDING (not overridable). Never creates a refund. Unknown = the list was read completely and held no such refund.
  private async Task<(Exception? Refusal, bool Unknown)> RecoverLateLiveRefund(Guid id, string userId, WithdrawalLeg leg, WithdrawalRefundFragment fragment)
  {
    var listed = await Metered(() => refundGateway.ListRefundsByPaymentIntent(fragment.PaymentIntentId));
    if (listed.IsFailure()) return (RefundOutcomePending(), false);
    var matches = listed.Get().Where(r => string.Equals(r.RequestId, fragment.RequestId, StringComparison.Ordinal)).ToArray();
    if (matches.Length > 1) return (RefundOutcomePending(), false);
    if (matches.Length == 0) return (RefundOutcomeUnknown(fragment.RequestId), true);
    var match = matches[0];
    if (string.IsNullOrWhiteSpace(match.Id) || match.PaymentIntentId != fragment.PaymentIntentId || match.Amount != fragment.Amount) return (RefundOutcomePending(), false);
    var bound = await Locked<WithdrawalPrincipal>(id, userId, async w =>
    {
      var current = await refunds.GetByRequestId(fragment.RequestId);
      if (current.IsFailure()) return current.FailureOrDefault();
      if (current.Get() is not { Status: RefundFragmentStatus.Created or RefundFragmentStatus.Failed } f || f.Id != fragment.Id) return w.Principal;
      if (!string.IsNullOrWhiteSpace(f.AirwallexRefundId) && f.AirwallexRefundId != match.Id) return RefundOutcomePending();
      var updated = await refunds.Update(f.Id, null, match.Id, null, null);
      return updated.IsFailure() ? updated.FailureOrDefault() : w.Principal;
    });
    if (bound.IsFailure()) return (bound.FailureOrDefault(), false);
    return (await RecordLiveOutcome(id, userId, leg, fragment, match), false);
  }

  // The FINAL outcome of a retained live refund of a late-flagged part, read fresh from Airwallex (found by request key or read by its bound id).
  // Not final yet = nothing to record. An incident already RESOLVED (an owner override said no refund existed): recorded and audited on its own
  // (settled re-opens the incident; failed writes its own audit row). An open incident goes through the guarded observer.
  private async Task<Exception?> RecordLiveOutcome(Guid id, string userId, WithdrawalLeg leg, WithdrawalRefundFragment fragment, GatewayRefund match)
  {
    if (match.Outcome is not (PayoutOutcome.Settled or PayoutOutcome.Failed)) return null;
    if (leg.LateResolvedAt != null) return await RecordFoundAfterResolve(id, userId, leg, fragment, match);
    var recorded = await ObserveRefundGuarded(id, leg.LegNo, leg.Attempt, match.Id, match.Outcome, null, match.AcquirerReferenceNumber, verified: true);
    return recorded.IsFailure() && recorded.FailureOrDefault() is not StalePayoutEventException ? recorded.FailureOrDefault() : null;
  }

  // Round 4 (3): a retained live refund that is BOUND (it has its gateway id) but still in flight on a late-flagged part, resolved or not: one fresh
  // read by id (the same proof rule as the other reads: the answer must carry that exact id), then the same recording path. Never creates a refund.
  private async Task<Exception?> ReadBoundLiveRefund(Guid id, string userId, WithdrawalLeg leg, WithdrawalRefundFragment fragment)
  {
    var read = await Metered(() => refundGateway.GetRefundStatus(fragment.AirwallexRefundId!));
    if (read.IsFailure()) return RefundOutcomePending();
    var seen = read.Get();
    if (!string.Equals(seen.ConfirmationNumber, fragment.AirwallexRefundId, StringComparison.Ordinal)) return RefundOutcomePending();
    if (seen.Outcome is not (PayoutOutcome.Settled or PayoutOutcome.Failed)) return null;
    var match = new GatewayRefund
    {
      Id = fragment.AirwallexRefundId!, PaymentIntentId = fragment.PaymentIntentId, Amount = fragment.Amount, Outcome = seen.Outcome,
      AcquirerReferenceNumber = seen.AcquirerReferenceNumber, CreatedAt = null, UpdatedAt = null, RequestId = fragment.RequestId,
    };
    return await RecordLiveOutcome(id, userId, leg, fragment, match);
  }

  // A refund that turned up at Airwallex AFTER an owner resolved the part on "no refund exists": its authoritative status is stored on the
  // fragment (conditionally: still Created). FAILED / returned = recorded and audited only. SETTLED = the customer was paid by hand AND by it:
  // lead decision, the incident is RE-OPENED (the wallet's withdrawals freeze again until it is resolved) and audited ONCE as both_refunds_settled
  // (afterOwnerOverride, incidentReopened). No money moves.
  private async Task<Exception?> RecordFoundAfterResolve(Guid id, string userId, WithdrawalLeg leg, WithdrawalRefundFragment fragment, GatewayRefund match)
  {
    var settled = match.Outcome == PayoutOutcome.Settled;
    var result = await Locked<WithdrawalPrincipal>(id, userId, async w =>
    {
      var current = await refunds.GetByRequestId(fragment.RequestId);
      if (current.IsFailure()) return current.FailureOrDefault();
      if (current.Get() is not { } f || f.Id != fragment.Id || !(f.Status == RefundFragmentStatus.Created || f.Status == RefundFragmentStatus.Failed && settled)) return w.Principal;
      var updated = await refunds.Update(f.Id, settled ? RefundFragmentStatus.Settled : RefundFragmentStatus.Failed, match.Id, settled ? Now : null, match.AcquirerReferenceNumber);
      if (updated.IsFailure()) return updated.FailureOrDefault();
      if (!settled)
      {
        // round 4 (1): FAILED = the customer was not paid twice. The fragment update is not an audit record: its own row, in this same transaction
        if (w.Principal.Legs.SingleOrDefault(l => l.Id == leg.Id) is not { } failedLeg) return w.Principal;
        var failedEntry = LegEntry(w, failedLeg, AdminAuditTypes.WithdrawalLegRefundFoundAfterOverride, "refund_found_after_override");
        var failedDetails = failedEntry.Details.ToDictionary(x => x.Key, x => x.Value);
        failedDetails["liveRefundId"] = match.Id; failedDetails["liveRefundOutcome"] = "failed"; failedDetails["requestKey"] = fragment.RequestId;
        failedDetails["afterOwnerOverride"] = "true"; failedDetails["partId"] = failedLeg.Id.ToString();
        return await Audited(w.Principal, failedEntry with { Details = failedDetails });
      }
      if (w.Principal.Legs.SingleOrDefault(l => l.Id == leg.Id) is not { } current2) return w.Principal;
      logger?.LogError("Refund {RefundId} of withdrawal {WithdrawalId} leg {LegNo} turned up and SETTLED after an owner resolved the part on 'no refund exists': incident re-opened", match.Id, w.Principal.Id, current2.LegNo);
      var p = w.Principal;
      var details0 = LegEntry(w, current2, AdminAuditTypes.WithdrawalLegBothRefundsSettled, "both_refunds_settled");
      // re-open: the resolution is cleared (LateSettledAt stays), so LateSettlementOpen is true again and the wallet's withdrawals freeze
      var reopened = Replace(p.Legs, current2 with { LateResolvedAt = null, LateResolvedBy = null, LateResolutionNote = null });
      var saved = p.Complete == null
        ? await SaveAndRollup(w, reopened)
        : await legsRepo.Save(p with { Legs = reopened, Status = new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention }, ManualReason = "late_settlement_after_return" });
      if (saved.IsFailure()) return saved.FailureOrDefault();
      var details = details0.Details.ToDictionary(x => x.Key, x => x.Value);
      details["liveRefundId"] = match.Id; details["liveRefundOutcome"] = "settled"; details["requestKey"] = fragment.RequestId;
      details["afterOwnerOverride"] = "true"; details["incidentReopened"] = "true"; details["handRefundId"] = current2.Payout?.ConfirmationNumber;
      return await Audited(saved.Get(), details0 with { Details = details });
    });
    return result.IsFailure() ? result.FailureOrDefault() : null;
  }

  // A hand refund's fresh read, recorded CONDITIONALLY under the lock: only if the row still holds the status that was read (a concurrent
  // reconcile or webhook may have decided it meanwhile and a stale FAILED never overwrites a SETTLED). A hand refund that settled although the
  // part is already flagged is a second payment: audited once as both_refunds_settled.
  private async Task<Exception?> RecordHandRefundRead(Guid id, string userId, Guid legId, WithdrawalRefundFragment fragment, RefundStatus seen)
  {
    var settled = seen.Outcome == PayoutOutcome.Settled;
    var result = await Locked<WithdrawalPrincipal>(id, userId, async w =>
    {
      var current = await refunds.GetByRequestId(fragment.RequestId);
      if (current.IsFailure()) return current.FailureOrDefault();
      if (current.Get() is not { } f || f.Id != fragment.Id || f.Status != fragment.Status) return w.Principal;
      var updated = await refunds.Update(f.Id, settled ? RefundFragmentStatus.Settled : RefundFragmentStatus.Failed, fragment.AirwallexRefundId, settled ? Now : null, seen.AcquirerReferenceNumber);
      if (updated.IsFailure()) return updated.FailureOrDefault();
      if (!settled || w.Principal.Legs.SingleOrDefault(l => l.Id == legId) is not { } leg) return w.Principal;
      var entry = LegEntry(w, leg, AdminAuditTypes.WithdrawalLegBothRefundsSettled, "both_refunds_settled");
      var details = entry.Details.ToDictionary(x => x.Key, x => x.Value);
      details["handRefundId"] = leg.Payout?.ConfirmationNumber; details["secondHandRefundId"] = fragment.AirwallexRefundId;
      details["handRefundOutcome"] = "settled"; details["secondHandRefundOutcome"] = "settled";
      return await Audited(w.Principal, entry with { Details = details });
    });
    return result.IsFailure() ? result.FailureOrDefault() : null;
  }

  // Final review round 2 (lead decision): an incident is resolved only when EVERY refund tied to the part is final, on FRESH evidence. ONE
  // Airwallex read (outside every lock) of EVERY retained refund of the part: the live refund and every hand refund, Created AND locally
  // Failed. A Created one that is final is recorded; one that is still moving (or cannot be read) refuses the resolve (refund_outcome_pending);
  // a locally FAILED one that Airwallex now says SETTLED is recorded and audited once (both settled), the incident STAYS OPEN and the resolve is
  // refused (refund_outcome_changed): no money moves. A live refund with no gateway id is looked up by its request key first.
  // Returns the reads as text for the resolve audit row (ids + fresh outcomes).
  // Round 3: (B) an owner may resolve past a retained refund that is UNKNOWN (asked for, no gateway id, none listed): overrideKey = its request key,
  // typed by the owner; (C) the returned Evidence is the identity + status of EVERY refund tied to the part as it stands AFTER these reads,
  // exactly what the audit row holds, and what the locked decision re-checks.
  private static string EvidenceOf(IEnumerable<WithdrawalRefundFragment> all, WithdrawalLeg leg) => string.Join("; ", all
    .Where(f => f.Id == leg.RefundFragmentId || leg.Attempt > 0 && f.RequestId == leg.GetRequestId()
      || f.RequestId.StartsWith(HandFragmentPrefix, StringComparison.Ordinal) && HandLegId(f.RequestId) == leg.Id)
    .OrderBy(f => f.RequestId, StringComparer.Ordinal)
    .Select(f => $"{f.Id}|{f.RequestId}|{f.AirwallexRefundId ?? "-"}|{f.Status}|{f.SettledAt?.Ticks.ToString() ?? "-"}"));

  private async Task<(Exception? Refusal, string Reads, string Evidence, bool Overridden)> SettleOpenRefunds(Guid id, string userId, WithdrawalLeg leg, string? overrideKey = null)
  {
    var overridden = false;
    var reads = new List<string>();
    var candidates = new List<(WithdrawalRefundFragment Fragment, bool Live)>();
    if (leg.Refund is { Status: RefundFragmentStatus.Created or RefundFragmentStatus.Failed } live) candidates.Add((live, true));
    var listed = await refunds.ListByWithdrawal(id);
    if (listed.IsFailure()) return (RefundOutcomePending(), "", "", overridden);
    foreach (var f in listed.Get().Where(f => f.Status is RefundFragmentStatus.Created or RefundFragmentStatus.Failed
      && f.RequestId.StartsWith(HandFragmentPrefix, StringComparison.Ordinal) && HandLegId(f.RequestId) == leg.Id)) candidates.Add((f, false));
    var changed = false;
    foreach (var (first, isLive) in candidates)
    {
      var fragment = first;
      // round 6 (B3): a retained refund recorded FAILED with no gateway id gets the same exact-request, read-only identity recovery as a Created one
      if (isLive && fragment.Status is RefundFragmentStatus.Created or RefundFragmentStatus.Failed && string.IsNullOrWhiteSpace(fragment.AirwallexRefundId))
      {
        var (recovered, unknown) = await RecoverLateLiveRefund(id, userId, leg, fragment);
        if (unknown)
        {
          // decision B: unknown stays unknown. Only an owner who typed this exact request key resolves past it, and the audit says so
          if (overrideKey == null) return (recovered, string.Join("; ", reads), "", overridden);
          if (!string.Equals(overrideKey, fragment.RequestId, StringComparison.Ordinal))
            return (Problem("override_key_mismatch", 409, "The request key typed does not match the refund that is unknown. Reload and check the key."), string.Join("; ", reads), "", overridden);
          reads.Add($"live:{fragment.RequestId}:unknown-at-airwallex(complete list of the payment intent read, no refund with this request key):owner-override");
          overridden = true;
          continue;
        }
        if (recovered != null) return (recovered, string.Join("; ", reads), "", overridden);
        var fresh = await refunds.GetByRequestId(fragment.RequestId);
        if (fresh.IsFailure() || fresh.Get() == null) return (RefundOutcomePending(), string.Join("; ", reads), "", overridden);
        fragment = fresh.Get()!;
        if (string.IsNullOrWhiteSpace(fragment.AirwallexRefundId))
        {
          if (fragment.Status != RefundFragmentStatus.Failed) return (RefundOutcomePending(), string.Join("; ", reads), "", overridden);
          reads.Add($"live:none-at-airwallex:failed");
          continue;
        }
        if (fragment.Status != RefundFragmentStatus.Created)
        {
          reads.Add($"live:{fragment.AirwallexRefundId}:{fragment.Status.ToString().ToLowerInvariant()}");   // the lookup already recorded its final outcome
          continue;
        }
      }
      if (string.IsNullOrWhiteSpace(fragment.AirwallexRefundId)) return (RefundOutcomePending(), string.Join("; ", reads), "", overridden);
      var local = fragment.Status;
      var read = await Metered(() => refundGateway.GetRefundStatus(fragment.AirwallexRefundId));
      if (read.IsFailure()) return (RefundOutcomePending(), string.Join("; ", reads), "", overridden);
      var seen = read.Get();
      if (local == RefundFragmentStatus.Failed && seen.Outcome == PayoutOutcome.NotFound)
      {
        reads.Add($"{(isLive ? "live" : "hand")}:{fragment.AirwallexRefundId}:failed(unknown-to-airwallex)");
        continue;
      }
      if (!string.Equals(seen.ConfirmationNumber, fragment.AirwallexRefundId, StringComparison.Ordinal)
        || seen.Outcome is not (PayoutOutcome.Settled or PayoutOutcome.Failed))
        return (RefundOutcomePending(), string.Join("; ", reads), "", overridden);
      reads.Add($"{(isLive ? "live" : "hand")}:{fragment.AirwallexRefundId}:{(seen.Outcome == PayoutOutcome.Settled ? "settled" : "failed")}");
      if (local == RefundFragmentStatus.Failed && seen.Outcome == PayoutOutcome.Failed) continue;
      Exception? problem;
      if (isLive)
      {
        var recorded = await ObserveRefundGuarded(id, leg.LegNo, leg.Attempt, fragment.AirwallexRefundId, seen.Outcome, seen.GatewayStatus, seen.AcquirerReferenceNumber, verified: true);
        problem = recorded.IsFailure() && recorded.FailureOrDefault() is not StalePayoutEventException ? recorded.FailureOrDefault() : null;
      }
      else problem = await RecordHandRefundRead(id, userId, leg.Id, fragment, seen);
      if (problem != null) return (problem, string.Join("; ", reads), "", overridden);
      if (local == RefundFragmentStatus.Failed && seen.Outcome == PayoutOutcome.Settled) changed = true;
    }
    // an override typed for a refund that is no longer unknown (it turned up, or was resolved meanwhile): nothing is resolved on a stale view
    if (overrideKey != null && !overridden) return (RefundOutcomeChanged(), string.Join("; ", reads), "", false);
    var after = await refunds.ListByWithdrawal(id);
    if (after.IsFailure()) return (RefundOutcomePending(), string.Join("; ", reads), "", overridden);
    return (changed ? RefundOutcomeChanged() : null, string.Join("; ", reads), EvidenceOf(after.Get(), leg), overridden);
  }

  // Lead decision: a PayNow part completed BY HAND (hand-pay, or the old mark-paid: both leave a receipt) that had an Airwallex transfer id may
  // still be PAID by Airwallex. It is watched for LateWatchWindow after the hand completion; a PAID raises the late-settlement incident once.
  private static bool PayNowLateTarget(WithdrawalLeg l) =>
    l.Rail == WithdrawalLegRail.PayNow && l.Status == WithdrawalLegStatus.Completed && l.Receipt != null
    && l.Payout?.ConfirmationNumber != null && !l.PostSettlementFailure && l.LateSettledAt == null;

  private static bool PayNowLateWatched(WithdrawalLeg l, DateTime now) =>
    PayNowLateTarget(l) && l.CompletedAt != null && now - l.CompletedAt.Value <= LateWatchWindow;

  // ONE fresh read of the exact transfer; only a proven PAID raises the incident (never a gateway failure, never a foreign transfer id)
  // fromEvent: a PAID event that cannot be checked is NOT consumed: the read failure is returned so the gateway sends it again (the watch
  // only covers the 14 days after the hand completion)
  private async Task<Result<WithdrawalPrincipal>> ReconcilePayNowLate(Guid id, WithdrawalLeg leg, bool fromEvent = false)
  {
    var read = await Metered(() => payoutGateway.GetPayoutStatus(leg.GetRequestId(), leg.Payout?.ConfirmationNumber));
    if (read.IsFailure()) return fromEvent ? read.FailureOrDefault()! : await Current(id);
    var status = read.Get();
    if (status.Outcome != PayoutOutcome.Settled || !string.Equals(status.ConfirmationNumber, leg.Payout!.ConfirmationNumber, StringComparison.Ordinal))
      return await Current(id);
    var peek = await PeekPieces(id);
    if (peek.IsFailure()) return peek.FailureOrDefault();
    return await Locked<WithdrawalPrincipal>(id, peek.Get().Wallet.UserId, async w =>
    {
      var p = w.Principal;
      var current = p.Legs.SingleOrDefault(l => l.Id == leg.Id);
      if (current == null || !PayNowLateTarget(current) || current.Payout!.ConfirmationNumber != leg.Payout!.ConfirmationNumber) return p;   // already recorded / changed: a no-op
      var now = Now;
      var flagged = current with
      {
        LateSettledAt = now,
        Payout = current.Payout with { GatewayStatus = "PAID", GatewayCheckedAt = now,
          LastError = Clip($"LATE PAYMENT: Airwallex PAID transfer '{current.Payout.ConfirmationNumber}' after an admin had already paid this part by hand. The customer was paid twice: funds and ledger require manual finance reconciliation.") },
      };
      var legs = Replace(p.Legs, flagged);
      logger?.LogError("Transfer {TransferId} of withdrawal {WithdrawalId} leg {LegNo} was PAID after the part was paid by hand: parked for finance", current.Payout.ConfirmationNumber, p.Id, current.LegNo);
      var saved = p.Complete == null
        ? await SaveAndRollup(w, legs)
        : await legsRepo.Save(p with { Legs = legs, Status = new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention }, ManualReason = "late_settlement_after_return" });
      var entry = LegEntry(w, current, AdminAuditTypes.WithdrawalLegPaidAfterHandPayment, "paid_after_hand_payment");
      var details = entry.Details.ToDictionary(x => x.Key, x => x.Value);
      details["transferId"] = current.Payout.ConfirmationNumber; details["handCompletedAt"] = current.CompletedAt?.ToString("O");
      return await Audited(saved, entry with { Details = details, Beneficiaries = LegBeneficiary(p, current) });
    });
  }

  // round 5 (1b ii): a part an admin holds to pay by hand may ALREADY have been paid in cash: the incident says who holds it and how they declared to pay
  private static string HoldNote(WithdrawalLeg leg) => leg.HandHeld
    ? $" A hand payment is in progress: held by {leg.HandHoldBy} since {leg.HandHoldAt:O}, declared method {leg.HandHoldPaidVia ?? "unknown"}. If that admin already paid, the customer was paid twice: do not pay again."
    : string.Empty;

  private async Task<Result<(WithdrawalPrincipal Principal, Exception? Late)>> RecordLateSettlement(Withdrawal w, WithdrawalLeg leg,
    WithdrawalRefundFragment fragment, string refundId, string? arn, DateTime now, bool keepRefund = false)
  {
    var p = w.Principal;
    if (leg.LateSettledAt != null) return (p, null); // already recorded (or resolved): replays are no-ops
    var settled = fragment;
    if (fragment.Status != RefundFragmentStatus.Settled)
    {
      var recorded = await refunds.Update(fragment.Id, RefundFragmentStatus.Settled, refundId, now, arn);
      if (recorded.IsFailure()) return recorded.FailureOrDefault();
      settled = recorded.Get() ?? fragment with { Status = RefundFragmentStatus.Settled, AirwallexRefundId = refundId, SettledAt = now };
    }
    var flagged = leg with
    {
      LateSettledAt = now, Refund = keepRefund ? leg.Refund : settled,
      Payout = (leg.Payout ?? NewPayout(leg, leg.Attempt, now)) with { ConfirmationNumber = refundId, GatewayStatus = "SETTLED", GatewayCheckedAt = now,
        LastError = Clip($"LATE SETTLEMENT: refund '{refundId}' settled after this leg's money already reached the customer another way. Funds and ledger require manual finance reconciliation.{HoldNote(leg)}") },
    };
    var legs = Replace(p.Legs, flagged);
    logger?.LogError("Refund {RefundId} of withdrawal {WithdrawalId} leg {LegNo} settled AFTER the leg went back to the wallet or was paid by hand: parked for finance", refundId, p.Id, leg.LegNo);
    // a withdrawal that already ended (Complete is set by a collect, a reject or a cancel) is never re-rolled: it
    // only parks (its reserve was settled or released already); otherwise the normal rollup keeps it parked
    var saved = p.Complete == null
      ? await SaveAndRollup(w, legs)
      : await legsRepo.Save(p with { Legs = legs, Status = new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention }, ManualReason = "late_settlement_after_return" });
    return saved.IsFailure() ? saved.FailureOrDefault() : (saved.Get(), null);
  }

  // One fresh gateway read of the exact refund of a late target. Success(null) = conclusively NOT settled;
  // Success(settled refund) = it settled; failure = inconclusive (the gateway could not tell).
  private async Task<Result<LateProbe?>> Probe(WithdrawalLeg leg)
  {
    var fragmentR = await refunds.GetByRequestId(leg.GetRequestId());
    if (fragmentR.IsFailure()) return fragmentR.FailureOrDefault()!;
    var fragment = fragmentR.Get();
    var refundId = fragment?.AirwallexRefundId ?? leg.Refund?.AirwallexRefundId ?? leg.Payout?.ConfirmationNumber;
    string? arn = null;
    if (refundId == null)
    {
      // the failure was proven by an intent listing: find the refund by its exact request key the same way
      if (fragment == null) return (LateProbe?)null;
      var listed = await Paced(() => refundGateway.ListRefundsByPaymentIntent(fragment.PaymentIntentId));
      if (listed.IsFailure()) return listed.FailureOrDefault()!;
      var matches = listed.Get().Where(r => r.RequestId == fragment.RequestId).ToArray();
      if (matches.Length == 0) return (LateProbe?)null;
      if (matches.Length != 1 || matches[0].PaymentIntentId != fragment.PaymentIntentId || matches[0].Amount != fragment.Amount
        || string.IsNullOrWhiteSpace(matches[0].Id))
        return Problem("late_probe_ambiguous", 409, "The gateway listing of this refund request is ambiguous.");
      if (matches[0].Outcome != PayoutOutcome.Settled) return (LateProbe?)null;
      refundId = matches[0].Id;
      arn = matches[0].AcquirerReferenceNumber;
    }
    var lookup = await Paced(() => refundGateway.GetRefundStatus(refundId));
    if (lookup.IsFailure()) return lookup.FailureOrDefault()!;
    var status = lookup.Get();
    if (status.Outcome == PayoutOutcome.NotFound) return (LateProbe?)null;
    if (!string.Equals(status.ConfirmationNumber, refundId, StringComparison.Ordinal))
      return Problem("late_probe_ambiguous", 409, "The gateway answered about a different refund.");
    return status.Outcome != PayoutOutcome.Settled ? (LateProbe?)null
      : new LateProbe(refundId, status.GatewayStatus ?? "SETTLED", status.AcquirerReferenceNumber ?? arn);
  }

  // a background run hands in a pacer: spacing between reads, 429 backoff, fail fast once exhausted (as on main: the late probes below)
  private Task<Result<T>> Paced<T>(Func<Task<Result<T>>> call) => pacer == null ? call() : pacer.Call(call);

  // follow-up 3: the reconcile reads the late-settlement WATCH makes are metered (the pacer counts them, spaces and retries them, and gives up when Airwallex keeps
  // answering 429). Outside the watch this is a plain call, byte-identical to main: the pacer of a request scope never touches them. A read the pacer gave up on is
  // marked Deferred so that no strike and no state change is made from it.
  private async Task<Result<T>> Metered<T>(Func<Task<Result<T>>> call)
  {
    if (pacer == null || Domain.Payment.WatchMetering.Current is not { } meter) return await call();
    meter.Deferred = false;
    var result = await pacer.Call(call);
    if (result.IsFailure() && Domain.Payment.GatewayRateLimit.IsRateLimited(result.FailureOrDefault())) meter.Deferred = true;
    return result;
  }

  private sealed record LateProbe(string RefundId, string GatewayStatus, string? Arn);

  // Reads the exact refund of a recently returned attempt; only a proven SETTLED answer matters.
  private async Task<Result<WithdrawalPrincipal>> ReconcileLate(Guid id, WithdrawalLeg leg)
  {
    var probe = await Probe(leg);
    if (probe.IsFailure() || probe.Get() is not { } settled) return await Current(id);
    return await ObserveRefundGuarded(id, leg.LegNo, leg.Attempt, settled.RefundId, PayoutOutcome.Settled, settled.GatewayStatus, settled.Arn, verified: true);
  }

  // Before money leaves the wallet: every recently returned attempt of THIS wallet that is not flagged yet is
  // read once. A settled one is parked (and the wallet frozen) right here; one the gateway cannot answer for
  // blocks the approval instead of being guessed, so an approval can never race ahead of an undetected late settlement.
  // `evidence` (follow-up 1, round 2): the rows this probe actually READ, per candidate, taken before its gateway calls (a row the probe itself changed by
  // parking a late settlement is re-read right after that write), so a Start binds the verified state and not a later re-read.
  private async Task<Result<IReadOnlySet<Guid>>> ProbeWalletReturns(Withdrawal before, Dictionary<Guid, string>? evidence = null)
  {
    if (lateWatch == null) return new Result<IReadOnlySet<Guid>>(new HashSet<Guid>());
    var listed = await lateWatch.RecentlyReturnedWithdrawalIdsOfWallet(before.Wallet.Id, Now - LateWatchWindow, 20);
    if (listed.IsFailure()) return listed.FailureOrDefault()!;
    foreach (var otherId in listed.Get())
    {
      var read = await withdrawals.Get(otherId, null);
      if (read.IsFailure()) return read.FailureOrDefault()!;
      if (read.Get() is not { } other) { if (evidence != null) evidence[otherId] = ReturnFingerprint(otherId, null); continue; }
      if (evidence != null) evidence[otherId] = ReturnFingerprint(otherId, other);
      foreach (var leg in other.Principal.Legs.Where(l => LateWatched(other.Principal, l, Now)))
      {
        var probe = await Probe(leg);
        if (probe.IsFailure())
          return Problem("late_check_unavailable", 409, "The card refund history of this wallet could not be checked right now. Try again shortly.");
        if (probe.Get() is { } settled)
        {
          var observed = await ObserveRefundGuarded(otherId, leg.LegNo, leg.Attempt, settled.RefundId, PayoutOutcome.Settled, settled.GatewayStatus, settled.Arn, verified: true);
          if (observed.IsFailure() && observed.FailureOrDefault() is not StalePayoutEventException) return observed.FailureOrDefault()!;
          if (evidence != null)
          {
            var after = await withdrawals.Get(otherId, null);
            if (after.IsFailure()) return after.FailureOrDefault()!;
            evidence[otherId] = ReturnFingerprint(otherId, after.Get());
          }
        }
      }
    }
    return new Result<IReadOnlySet<Guid>>(listed.Get().ToHashSet());
  }
}

// Which ended withdrawals still have a returned / cancelled / hand-paid card attempt inside the late-settlement
// watch window. Read-only, no lock: the reconcile it feeds is the authority.
public interface ILateSettlementWatch
{
  // newest first, so the riskiest (just returned) attempts are never starved by older ones; also withdrawals
  // already parked by a late settlement that still have a card leg moving (tin's sweep no longer lists those)
  Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIds(DateTime since, int limit);
  Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIdsOfWallet(Guid walletId, DateTime since, int limit);
  // round 3 (D) + round 5 (3): stamp the withdrawals the watch actually READ at the gateway (never ones deferred by the tick budget), so the next run takes the least recently looked-at first (a default no-op for fakes)
  Task<Result<Unit>> MarkChecked(IReadOnlyCollection<Guid> ids, DateTime at) => Task.FromResult<Result<Unit>>(new Unit());
}
