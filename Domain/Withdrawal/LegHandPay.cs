using Microsoft.Extensions.Logging;
using CSharp_Result;
using Domain.Audit;
using Domain.Exceptions;
using Domain.Payment;

namespace Domain.Withdrawal;

// How an admin paid a leg OUTSIDE Airwallex. paynow / bank: the admin paid the customer by PayNow or a bank
// transfer. card_manual_refund: a CARD leg refunded to the same card by hand (the Airwallex dashboard).
public static class HandPaidVia
{
  public const string PayNow = "paynow";
  public const string Bank = "bank";
  public const string CardManualRefund = "card_manual_refund";

  public static string? Normalise(string? via) => via?.Trim().ToLowerInvariant() switch
  {
    PayNow => PayNow, Bank => Bank, CardManualRefund => CardManualRefund, _ => null,
  };
}

// What the admin states when paying a PENDING leg by hand. IsOwner comes from the caller's roles, never the body.
public record HandPayment
{
  public required string PaidVia { get; init; }
  public string? Note { get; init; }
  // a CARD leg paid out as PayNow / bank cash (not refunded to its card): the admin owns the fraud risk
  public bool AcknowledgeCardCashOut { get; init; }
  // card_manual_refund: the Airwallex refund id of the refund the admin made by hand
  public string? RefundId { get; init; }
  public bool IsOwner { get; init; }
}

public partial class WithdrawalLegService
{
  public const int HandPayCardCashOutNoteMin = 10;
  public const int HandPayNoteMax = 500;
  // the request id of a fragment a hand-pay attaches ("hand-<legId N>"): it never parses as a leg request id, so no
  // attempt, re-drive or gateway event ever addresses it (the funding-loss webhook path recognises it by this prefix)
  public const string HandFragmentPrefix = "hand-";

  // Paying a part BY HAND is two steps, like the #13 claim:
  //  1. StartHandPay: BEFORE the admin pays anything. For a stuck or failed part zinc first reads Airwallex ONCE
  //     (paid -> airwallex_already_paid, still moving -> airwallex_in_flight, FAILED / CANCELLED -> allowed; a
  //     Processing part also waits a day, HandPayAfter), then takes a DURABLE hold on the leg (who + when, audited)
  //     under the same wallet + withdrawal lock Approve claims under. While held, Approve, a customer cancel, a
  //     reject, the automatic return, a PayNow-details change and every other admin refuse that leg.
  //  2. PayByHand: uploads the receipt and settles the part exactly like a paid leg (SaveAndRollup: the reserved
  //     money is consumed, never returned to the wallet; the last leg ends the withdrawal and collects it).
  // Only the holder submits; the holder or an owner releases (ReleaseHandPay, audited).
  public async Task<Result<WithdrawalPrincipal>> StartHandPay(Guid id, Guid legId, string adminId)
  {
    var peek = await withdrawals.Get(id, null).NullToError(id.ToString());
    if (peek.IsFailure()) return peek.FailureOrDefault();
    var before = peek.Get().Principal;
    var leg0 = before.Legs.SingleOrDefault(l => l.Id == legId);
    // asking again for a part you already hold answers the same
    if (leg0 is { HandHeld: true } && leg0.HandHoldBy == adminId) return before;
    var early = StartRefusal(before, leg0, adminId, Now);
    if (early != null) return early;
    var attempted = leg0!.Status != WithdrawalLegStatus.Pending;

    // an attempted leg: wait for any send of this withdrawal to finish (the per-withdrawal send lock Approve holds
    // around its POST), then read the gateway BEFORE the money transaction (never a gateway call under a lock)
    await using var held = attempted && payoutLock != null ? await payoutLock.Lock(id) : null;
    if (attempted)
    {
      var proven = await ProveHandAttempt(before, leg0, adminId);
      if (proven.IsFailure()) return proven.FailureOrDefault();
    }

    return await Money<WithdrawalPrincipal>(async () =>
    {
      var read = await legsRepo.Lock(id).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.Get(); var p = w.Principal;
      var leg = p.Legs.SingleOrDefault(l => l.Id == legId);
      if (leg is { HandHeld: true } && leg.HandHoldBy == adminId) return p;
      // re-decided under the lock where Approve's claim also decides: a part Approve claimed meanwhile is Processing
      // and a day has not passed, so it is refused here (hand_pay_too_early) without any gateway proof
      if (StartRefusal(p, leg, adminId, Now) is { } refused) return refused;
      // the leg is exactly the attempt the gateway read proved: a re-drive or a callback that moved it meanwhile makes that proof stale
      if (attempted && !SameHandAttempt(leg0, leg!))
        return Problem("leg_changed", 409, "This part changed while it was being checked. Reload and try again.");
      var wallet = await legsRepo.HasOpenLateSettlement(w.Wallet.Id);
      if (wallet.IsFailure()) return wallet.FailureOrDefault();
      if (wallet.Get()) return WithdrawalsFrozen();
      var entry = LegEntry(w, leg!, AdminAuditTypes.WithdrawalLegHandPayStarted, "hand_pay_started");
      return await Audited(await SaveAndRollup(w, Replace(p.Legs, leg! with { HandHoldBy = adminId, HandHoldAt = Now })), entry with
      {
        Beneficiaries = LegBeneficiary(p, leg!), Details = entry.Details.Append(new("legStatus", leg!.Status.ToString())).ToDictionary(x => x.Key, x => x.Value),
      });
    });
  }

  // The holder (or an owner) gives the part back: Approve may send it again, a cancel / reject is possible, a failed
  // single-source card part goes back to the wallet by itself. Audited with who released whose hold.
  public Task<Result<WithdrawalPrincipal>> ReleaseHandPay(Guid id, Guid legId, string releasedBy, bool isOwner) =>
    RunWithEffects(id, async () => await Money<WithdrawalPrincipal>(async () =>
    {
      var read = await legsRepo.Lock(id).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.Get(); var p = w.Principal;
      var leg = p.Legs.SingleOrDefault(l => l.Id == legId);
      if (p.Flow != WithdrawalFlow.Pieces || leg is not { HandHeld: true })
        return Problem("hand_hold_not_held", 409, "This part is not held for payment by hand.");
      if (leg.HandHoldBy != releasedBy && !isOwner)
        return Problem("hand_hold_held", 409, "Another admin holds this part. Only that admin (or an owner) can release it.");
      logger?.LogWarning("Hand-pay hold of leg {LegId} on withdrawal {WithdrawalId} (by {HeldBy}) released by {ReleasedBy}", legId, id, leg.HandHoldBy, releasedBy);
      var entry = LegEntry(w, leg, AdminAuditTypes.WithdrawalLegHandPayReleased, "hand_pay_released");
      return await Audited(await SaveAndRollup(w, Replace(p.Legs, leg with { HandHoldBy = null, HandHoldAt = null })), entry with
      {
        Details = entry.Details.Append(new("heldBy", leg.HandHoldBy)).ToDictionary(x => x.Key, x => x.Value),
      });
    }));

  public async Task<Result<WithdrawalPrincipal>> PayByHand(Guid id, Guid legId, string adminId, HandPayment payment, Stream receipt)
  {
    var via = HandPaidVia.Normalise(payment.PaidVia);
    if (via == null)
      return Problem("paid_via_invalid", 400, "paidVia must be paynow, bank or card_manual_refund.");
    var note = payment.Note?.Trim();
    if (note is { Length: > HandPayNoteMax })
      return Problem("hand_pay_note_too_long", 400, $"The note is at most {HandPayNoteMax} characters.");
    if (receipt.Length == 0)
      return Problem("receipt_required", 400, "Upload the receipt (proof of payment) of this part.");
    var refundId = payment.RefundId?.Trim();

    var peek = await withdrawals.Get(id, null).NullToError(id.ToString());
    if (peek.IsFailure()) return peek.FailureOrDefault();
    var before = peek.Get().Principal;
    var leg0 = before.Legs.SingleOrDefault(l => l.Id == legId);
    var early = SubmitRefusal(before, leg0, via, note, refundId, payment, adminId);
    if (early != null) return early;
    var wid = before.Id;

    // ONE Airwallex GET, outside every lock, for a card refund made by hand
    RefundStatus? seen = null;
    if (via == HandPaidVia.CardManualRefund)
    {
      var verified = await VerifyHandRefund(leg0!, refundId!, before.CreatedAt);
      if (verified.IsFailure()) return verified.FailureOrDefault();
      seen = verified.Get();
    }

    return await AfterCommit(await Money<WithdrawalPrincipal>(async () =>
    {
      var read = await legsRepo.Lock(id).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.Get(); var p = w.Principal;
      var leg = p.Legs.SingleOrDefault(l => l.Id == legId);
      // re-decided under the lock where Approve's claim also decides
      if (SubmitRefusal(p, leg, via, note, refundId, payment, adminId) is { } refused) return refused;
      var attempted = leg.Attempt > 0 && leg.Status != WithdrawalLegStatus.Pending;
      var now = Now;
      // a card attempt's own fragment that is still open (the gateway proved it failed): close it, whatever the way
      // of paying, so a later event of the dead refund can never be mistaken for a live one
      if (leg.Rail == WithdrawalLegRail.Card && leg.Refund is { Status: RefundFragmentStatus.Created } stale)
      {
        var closed = await refunds.Update(stale.Id, RefundFragmentStatus.Failed, null, null, null);
        if (closed.IsFailure()) return closed.FailureOrDefault();
      }
      WithdrawalRefundFragment? fragment = null;
      Guid? resolvedLoss = null;
      if (via == HandPaidVia.CardManualRefund)
      {
        var linked = await refunds.ListByAirwallexRefundIds([refundId!]);
        if (linked.IsFailure()) return linked.FailureOrDefault();
        if (linked.Get().Count > 0)
          return Problem("refund_already_linked", 409, "This refund id already belongs to a withdrawal leg.");
        // a refund zinc itself created (for another withdrawal, or one whose id is not stored yet) is that withdrawal's
        if (await ZincOwnsRefund(seen!.RequestId) is { } owned) return owned;
        var slice = leg.Slices.Single();
        var settled = seen.Outcome == PayoutOutcome.Settled;
        fragment = new WithdrawalRefundFragment
        {
          Id = Guid.NewGuid(), WithdrawalId = id, PaymentId = slice.PaymentId!.Value, PaymentIntentId = slice.PaymentIntentId!,
          AirwallexRefundId = refundId, AcquirerReferenceNumber = seen.AcquirerReferenceNumber, RequestId = HandFragmentPrefix + leg.Id.ToString("N"),
          Amount = leg.Net, Status = settled ? RefundFragmentStatus.Settled : RefundFragmentStatus.Created, CreatedAt = now,
          SettledAt = settled ? now : null, GatewayStatus = seen.GatewayStatus, GatewayCheckedAt = now,
        };
        var created = await refunds.CreateMany([fragment]);
        if (created.IsFailure()) return created.FailureOrDefault();
        fragment = created.Get().Single();
        // the webhook of a refund the admin made on the dashboard usually landed FIRST and froze the wallet: this
        // refund is now this leg's own, so its funding-loss row is closed here, in the same transaction (audited
        // by the repository). Without a row there is nothing to do; a later webhook finds the fragment instead.
        if (fundingLoss != null)
        {
          var loss = await fundingLoss.Find(FundingLossKind.Refund, refundId!);
          if (loss.IsFailure()) return loss.FailureOrDefault();
          if (loss.Get() is { ResolvedAt: null } row)
          {
            // a row for THIS refund that names another payment or amount is not this leg's refund
            if (row.PaymentIntentId != fragment.PaymentIntentId || row.Amount != fragment.Amount) return FundingFrozen();
            var resolved = await fundingLoss.Resolve(row.Id, adminId,
              $"Attached to leg {leg.LegNo} of withdrawal {id} by hand-pay (same refund, same intent and amount).");
            if (resolved.IsFailure()) return resolved.FailureOrDefault();
            resolvedLoss = row.Id;
          }
        }
      }
      // no money leaves a wallet with an unresolved refund / dispute zinc did not make (a verified refund made by hand
      // moves no new money: another part's dashboard refund must not block this one, so it skips this wallet-wide freeze)
      if (via != HandPaidVia.CardManualRefund && await LossFrozen(w.Wallet.Id) is { } frozen) return frozen;
      var wallet = await legsRepo.HasOpenLateSettlement(w.Wallet.Id);
      if (wallet.IsFailure()) return wallet.FailureOrDefault();
      if (wallet.Get()) return WithdrawalsFrozen();
      var saved = await storage.Save(receipt);
      if (saved.IsFailure()) return saved.FailureOrDefault();
      // a part with an attempt keeps that attempt's (failed) fragment on the leg, so the late-settlement watch and the
      // gateway events of the ORIGINAL refund still find it; the hand refund is a fragment of the withdrawal
      var link = fragment != null && !attempted;
      var paid = leg with
      {
        Status = WithdrawalLegStatus.Completed, CompletedAt = now, Receipt = saved.Get(), CompleterId = adminId, HandPaidVia = via,
        HandHoldBy = null, HandHoldAt = null,
        RefundFragmentId = link ? fragment!.Id : leg.RefundFragmentId, Refund = link ? fragment : leg.Refund,
      };
      var entry = LegEntry(w, leg, AdminAuditTypes.WithdrawalLegPaidByHand, "paid_by_hand");
      var details = entry.Details.ToDictionary(x => x.Key, x => x.Value);
      details["paidVia"] = via;
      details["heldAt"] = leg.HandHoldAt?.ToString("O");
      // a card leg paid out as cash: who acknowledged it (the note is the entry's Reason)
      if (leg.Rail == WithdrawalLegRail.Card && via != HandPaidVia.CardManualRefund)
      {
        details["cardCashOutAcknowledged"] = "true"; details["actorRole"] = "owner";
      }
      if (fragment != null) { details["refundId"] = fragment.AirwallexRefundId; details["fundingLossResolved"] = resolvedLoss?.ToString(); }
      return await Audited(await SaveAndRollup(w, Replace(p.Legs, paid)), entry with
      {
        Direction = AdminAuditDirections.Debit, Beneficiaries = LegBeneficiary(p, leg), Reason = note, Details = details,
        SubjectId = fragment?.Id, SubjectKind = fragment == null ? null : "refund_fragment",
      });
    }));
  }

  // A refund an admin made by hand FAILED at Airwallex after the part was settled: the customer was NOT paid and the
  // reserve is gone. Like a refund Airwallex sent that settles and then fails, the part is parked as a post-settlement
  // failure (finance reconciles); the withdrawal needs attention instead of reading "paid" for good.
  public async Task<Result<WithdrawalPrincipal>> FailHandRefund(Guid id, Guid legId, string refundId, string? gatewayStatus)
  {
    var peek = await PeekPieces(id);
    if (peek.IsFailure()) return peek.FailureOrDefault();
    return await Locked<WithdrawalPrincipal>(id, peek.Get().Wallet.UserId, async w =>
    {
      var p = w.Principal;
      var leg = p.Legs.SingleOrDefault(l => l.Id == legId);
      if (leg == null || leg.HandPaidVia != HandPaidVia.CardManualRefund)
        return StaleEvent<WithdrawalPrincipal>($"failed hand refund '{refundId}' does not belong to a hand-paid leg");
      var found = await refunds.ListByAirwallexRefundIds([refundId]);
      if (found.IsFailure()) return found.FailureOrDefault();
      var fragment = found.Get().FirstOrDefault(f => f.WithdrawalId == id && f.RequestId.StartsWith(HandFragmentPrefix, StringComparison.Ordinal));
      if (fragment == null) return StaleEvent<WithdrawalPrincipal>($"failed refund '{refundId}' is not a hand refund of withdrawal '{id}'");
      if (fragment.Status == RefundFragmentStatus.Settled) return p;   // a settled refund is never undone by an old FAILED event
      if (leg.PostSettlementFailure) return p;
      var failed = fragment.Status == RefundFragmentStatus.Failed ? fragment : (await refunds.Update(fragment.Id, RefundFragmentStatus.Failed, refundId, null, null)).Get() ?? fragment;
      var now = Now;
      var reason = Clip($"POST-SETTLEMENT FAILURE: the refund '{refundId}' made by hand {gatewayStatus?.ToUpperInvariant() ?? "FAILED"} at Airwallex. The card was NOT refunded; funds and ledger require manual finance reconciliation.");
      var parked = leg with
      {
        Status = WithdrawalLegStatus.Failed, PostSettlementFailure = true,
        Refund = leg.RefundFragmentId == fragment.Id ? failed : leg.Refund,
        Payout = (leg.Payout ?? NewPayout(leg, Math.Max(leg.Attempt, 1), now)) with { PostSettlementFailure = true, GatewayStatus = "FAILED", GatewayCheckedAt = now, LastError = reason },
      };
      var legs = Replace(p.Legs, parked);
      logger?.LogError("Hand refund {RefundId} of withdrawal {WithdrawalId} leg {LegNo} FAILED after it was recorded as paid: parked for finance", refundId, id, leg.LegNo);
      // a withdrawal that already ended is never re-rolled (its reserve was settled): it only parks
      return p.Complete == null
        ? await SaveAndRollup(w, legs)
        : await legsRepo.Save(p with { Legs = legs, Status = new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention }, ManualReason = "post_settlement_failure" });
    });
  }

  private async Task<WithdrawalPiecesException?> ZincOwnsRefund(string? requestId)
  {
    if (string.IsNullOrWhiteSpace(requestId)) return null;
    if (WithdrawalLegRequestId.TryParse(requestId, out _, out _, out _) || requestId.Contains("-recon-", StringComparison.Ordinal)
      || requestId.StartsWith(HandFragmentPrefix, StringComparison.Ordinal))
      return Problem("refund_already_linked", 409, "zinc made this refund itself for a withdrawal. It cannot pay a part by hand.");
    var known = await refunds.GetByRequestId(requestId);
    return known.IsSuccess() && known.Get() != null
      ? Problem("refund_already_linked", 409, "This refund already belongs to a withdrawal.")
      : null;
  }

  // null = this part may be taken by hand now. Pure over what the lock just read, so the same rule decides both
  // before and under the lock.
  private static WithdrawalPiecesException? StartRefusal(WithdrawalPrincipal p, WithdrawalLeg? leg, string adminId, DateTime now)
  {
    if (leg == null) return Problem("leg_not_found", 404, "This withdrawal has no such leg.");
    if (p.Flow != WithdrawalFlow.Pieces) return Problem("pieces_required", 409, "This operation requires a pieces withdrawal.");
    if (leg.AbsorbedByFee || leg.Status is not (WithdrawalLegStatus.Pending or WithdrawalLegStatus.Processing or WithdrawalLegStatus.Failed))
      return Problem("leg_not_pending", 409, "This part is not waiting for payment (it may already be paid).");
    if (p.Complete != null || p.ReserveCollectedAt != null
      || p.Status.Status is WithdrawStatus.Completed or WithdrawStatus.Rejected or WithdrawStatus.Cancel)
      return Problem("withdrawal_not_pending", 409, "This withdrawal already ended.");
    if (p.Legs.Any(l => l.LateSettlementOpen)) return WithdrawalsFrozen();
    if (ClaimHeldByAnother(leg, adminId) is { } held) return held;
    if (leg.Status != WithdrawalLegStatus.Pending)
    {
      // an attempted leg: failed or stuck. Finance incidents are not for a hand payment.
      if (leg.PostSettlementFailure || leg.Payout?.PostSettlementFailure == true || leg.Attempt == 0)
        return Problem("leg_not_payable", 409, "This part needs finance to look at it first (it may have settled and failed afterwards).");
      // Airwallex may still pay a part it was asked to send less than a day ago: never offered before that
      if (leg.Status == WithdrawalLegStatus.Processing && !(leg.HandPayableFrom() is { } from && now >= from))
        return Problem("hand_pay_too_early", 409, "Airwallex was asked to pay this part less than a day ago, so it may still pay it. Wait, or cancel it in the Airwallex dashboard and try again tomorrow.");
      return null;
    }
    if (p.Status.Status != WithdrawStatus.Pending)
      return Problem("withdrawal_not_pending", 409, "Only a Pending withdrawal can have an untouched part paid by hand.");
    if (HandPayTouched(leg) || p.Legs.Any(l => l.Id != leg.Id && !l.HandPaid && !l.HandHeld && HandPayTouched(l)))
      return Problem("approve_started", 409, "An approval of this withdrawal has started (or sent something). It can no longer be paid by hand.");
    return null;
  }

  // null = the holder may submit this part now (step 2). Rail rules never depend on state.
  private static WithdrawalPiecesException? SubmitRefusal(WithdrawalPrincipal p, WithdrawalLeg? leg, string via,
    string? note, string? refundId, HandPayment payment, string adminId)
  {
    if (leg == null) return Problem("leg_not_found", 404, "This withdrawal has no such leg.");
    if (p.Flow != WithdrawalFlow.Pieces) return Problem("pieces_required", 409, "This operation requires a pieces withdrawal.");
    if (leg.Rail == WithdrawalLegRail.PayNow)
    {
      if (via is not (HandPaidVia.PayNow or HandPaidVia.Bank))
        return Problem("paid_via_invalid", 400, "A PayNow part is paid by hand with paynow or bank.");
    }
    else if (via == HandPaidVia.CardManualRefund)
    {
      if (string.IsNullOrWhiteSpace(refundId))
        return Problem("refund_id_required", 409, "Enter the Airwallex refund id of the refund you made by hand.");
    }
    else
    {
      // card money paid out as cash: the stolen-card cash-out risk, owner only (never a plain admin)
      if (!payment.IsOwner)
        return Problem("card_cash_out_owner_only", 403, "Only the owner can pay card money out by PayNow or bank. Refund the card by hand instead.");
      if (!payment.AcknowledgeCardCashOut)
        return Problem("card_cash_out_ack_required", 409, "Tick the acknowledgement: this pays card money out as cash instead of refunding the card.");
      if ((note?.Length ?? 0) < HandPayCardCashOutNoteMin)
        return Problem("card_cash_out_note_required", 409, $"Write why (at least {HandPayCardCashOutNoteMin} characters) before paying card money out as cash.");
    }
    // a repeat of a settled call answers the same on every retry
    if (leg.AbsorbedByFee || leg.Status is not (WithdrawalLegStatus.Pending or WithdrawalLegStatus.Processing or WithdrawalLegStatus.Failed))
      return Problem("leg_not_pending", 409, "This part is not waiting for payment (it may already be paid).");
    if (p.Complete != null || p.ReserveCollectedAt != null
      || p.Status.Status is WithdrawStatus.Completed or WithdrawStatus.Rejected or WithdrawStatus.Cancel)
      return Problem("withdrawal_not_pending", 409, "This withdrawal already ended.");
    if (p.Legs.Any(l => l.LateSettlementOpen)) return WithdrawalsFrozen();
    if (!leg.HandHeld)
      return Problem("hand_hold_required", 409, "Start paying this part by hand first: it must be held for you before you pay it.");
    if (leg.HandHoldBy != adminId)
      return Problem("hand_hold_held", 409, "Another admin holds this part to pay it by hand. Only that admin (or an owner) can release it first.");
    if (leg.PostSettlementFailure || leg.Payout?.PostSettlementFailure == true)
      return Problem("leg_not_payable", 409, "This part needs finance to look at it first (it may have settled and failed afterwards).");
    return null;
  }

  // anything Approve (or a gateway) did to a leg: an attempt, a transfer / refund, a dispatch, a failure, a switch
  private static bool HandPayTouched(WithdrawalLeg l) =>
    l.Attempt > 0 || l.Payout != null || l.Refund != null || l.RefundFragmentId != null || l.DispatchStartedAt != null
    || l.PostSettlementFailure || l.CreateRefused || l.ManualClaimed
    || l.Status is WithdrawalLegStatus.Processing or WithdrawalLegStatus.Completed or WithdrawalLegStatus.Failed
      or WithdrawalLegStatus.SwitchedToPayNow or WithdrawalLegStatus.ReturnedToWallet or WithdrawalLegStatus.Cancelled;

  private static bool SameHandAttempt(WithdrawalLeg a, WithdrawalLeg b) =>
    a.Status == b.Status && a.Attempt == b.Attempt && a.DispatchStartedAt == b.DispatchStartedAt && a.CreateRefused == b.CreateRefused
    && a.RefundFragmentId == b.RefundFragmentId && a.Refund?.AirwallexRefundId == b.Refund?.AirwallexRefundId
    && a.Payout?.ConfirmationNumber == b.Payout?.ConfirmationNumber && a.ManualClaimedBy == b.ManualClaimedBy;

  // A failed or stuck leg may be held for a hand payment only when the gateway proves it is NOT paid and will not be.
  private async Task<Result<Unit>> ProveHandAttempt(WithdrawalPrincipal p, WithdrawalLeg leg, string adminId)
  {
    if (leg.Status == WithdrawalLegStatus.Failed)
    {
      // the existing proof of a definitive failure. A single-source failed card leg needs no #13 claim: the hold this
      // call is about to take suppresses the automatic return in the same way
      return await ProveFailure(leg);
    }
    var read = await ReadLegGateway(leg);
    if (read.IsFailure()) return read.FailureOrDefault();
    return read.Get() switch
    {
      HandGatewayState.NotPaid => new Unit(),
      HandGatewayState.Paid => Problem("airwallex_already_paid", 409, "Airwallex already paid this part. Nothing to pay by hand."),
      HandGatewayState.InFlight => Problem("airwallex_in_flight", 409, "This part is still moving at Airwallex. Cancel it in the Airwallex dashboard first, then try again."),
      _ => Problem("airwallex_unconfirmed", 409, "Airwallex could not confirm that this part was not paid. Check the Airwallex dashboard first."),
    };
  }

  private enum HandGatewayState { NotPaid, Paid, InFlight, Unknown }

  // ONE gateway read of a Processing leg's own transfer / refund. NotPaid = FAILED / CANCELLED, or nothing was ever
  // sent (no dispatch recorded, nothing at the gateway).
  private async Task<Result<HandGatewayState>> ReadLegGateway(WithdrawalLeg leg)
  {
    var neverSent = leg.DispatchStartedAt == null;
    Exception Unreadable() => Problem("leg_unverified", 502, "Airwallex could not be read right now. Try again.");
    if (leg.Rail == WithdrawalLegRail.PayNow)
    {
      var read = await payoutGateway.GetPayoutStatus(leg.GetRequestId(), leg.Payout?.ConfirmationNumber);
      if (read.IsFailure()) return Unreadable();
      var status = read.Get();
      var known = leg.Payout?.ConfirmationNumber;
      return status.Outcome switch
      {
        PayoutOutcome.Settled => HandGatewayState.Paid,
        PayoutOutcome.InFlight => HandGatewayState.InFlight,
        PayoutOutcome.Failed => known == null || status.ConfirmationNumber == known ? HandGatewayState.NotPaid : HandGatewayState.Unknown,
        _ => neverSent && known == null ? HandGatewayState.NotPaid : HandGatewayState.Unknown,
      };
    }
    var refundId = leg.Refund?.AirwallexRefundId ?? leg.Payout?.ConfirmationNumber;
    if (refundId != null)
    {
      var read = await refundGateway.GetRefundStatus(refundId);
      if (read.IsFailure()) return Unreadable();
      var status = read.Get();
      if (status.Outcome != PayoutOutcome.NotFound && status.ConfirmationNumber != refundId) return HandGatewayState.Unknown;
      return status.Outcome switch
      {
        PayoutOutcome.Settled => HandGatewayState.Paid,
        PayoutOutcome.InFlight => HandGatewayState.InFlight,
        PayoutOutcome.Failed => HandGatewayState.NotPaid,
        _ => HandGatewayState.Unknown,
      };
    }
    // no refund id was ever bound: the refund can only be found by its request key on the payment intent
    if (leg.Refund is not { } fragment) return neverSent ? HandGatewayState.NotPaid : HandGatewayState.Unknown;
    var listed = await refundGateway.ListRefundsByPaymentIntent(fragment.PaymentIntentId);
    if (listed.IsFailure()) return Unreadable();
    var matches = listed.Get().Where(r => r.RequestId == fragment.RequestId).ToArray();
    if (matches.Length == 0) return neverSent ? HandGatewayState.NotPaid : HandGatewayState.Unknown;
    if (matches.Length > 1) return HandGatewayState.Unknown;
    return matches[0].Outcome switch
    {
      PayoutOutcome.Settled => HandGatewayState.Paid,
      PayoutOutcome.InFlight => HandGatewayState.InFlight,
      PayoutOutcome.Failed => HandGatewayState.NotPaid,
      _ => HandGatewayState.Unknown,
    };
  }

  // ONE Airwallex GET: the refund exists, is on THIS leg's payment intent for exactly its net, and did not fail
  private async Task<Result<RefundStatus>> VerifyHandRefund(WithdrawalLeg leg, string refundId, DateTime withdrawalCreatedAt)
  {
    var slice = leg.Slices.SingleOrDefault();
    if (slice?.PaymentId == null || string.IsNullOrWhiteSpace(slice.PaymentIntentId))
      return Problem("refund_mismatch", 409, "This leg has no single card payment to match the refund to.");
    var read = await refundGateway.GetRefundStatus(refundId);
    if (read.IsFailure())
      return Problem("refund_unverified", 502, "Airwallex could not confirm this refund right now. Try again.");
    var got = read.Get();
    if (got.Outcome == PayoutOutcome.NotFound || !string.Equals(got.ConfirmationNumber, refundId, StringComparison.Ordinal))
      return Problem("refund_not_found", 409, "Airwallex does not know this refund id.");
    if (got.Outcome == PayoutOutcome.Failed)
      return Problem("refund_failed", 409, "This refund failed or was cancelled at Airwallex: no money reached the card.");
    if (got.PaymentIntentId != slice.PaymentIntentId || got.Amount != leg.Net)
      return Problem("refund_mismatch", 409, "This refund is not for this leg's payment and amount.");
    // a refund older than the withdrawal paid something else (an old, already-accounted refund of the same amount)
    if (got.CreatedAt is { } made && made < withdrawalCreatedAt)
      return Problem("refund_too_old", 409, "This refund was made before this withdrawal was requested, so it cannot pay it.");
    return got;
  }
}
