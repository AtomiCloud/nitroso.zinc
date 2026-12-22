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
  // the request id of a fragment a hand-pay attaches: it never parses as a leg request id, so no attempt, re-drive
  // or gateway event ever addresses it (the funding-loss webhook path recognises it by this prefix)
  public const string HandFragmentPrefix = "hand-";

  // Pays ONE leg outside Airwallex and settles it exactly like a paid leg (SaveAndRollup: the reserved money is
  // consumed, never returned to the wallet; the last leg ends the withdrawal and collects it).
  //
  // Two kinds of leg may be paid by hand:
  //  - a PENDING leg of a Pending withdrawal that nothing has touched (nothing was approved);
  //  - a leg that was ATTEMPTED and failed or is stuck (Failed, or Processing): first ONE Airwallex GET of its
  //    transfer / refund. Paid -> airwallex_already_paid; still moving -> airwallex_in_flight (cancel it in the
  //    dashboard first); proven not paid (FAILED / CANCELLED, or never sent) -> allowed. Nothing ever pays twice.
  //
  // Mutually exclusive with Approve, per leg: both decide under the SAME wallet + withdrawal lock (legsRepo.Lock).
  // Approve's claim moves a leg to Processing with Attempt >= 1 and commits BEFORE any gateway call, so a leg (or
  // a withdrawal) Approve has touched is refused here (approve_started). A leg hand-paid here is Completed, so
  // Approve's claim neither sees it as pending nor accepts a review that still listed it (legs_changed).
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
    var early = HandPayRefusal(before, before.Legs.SingleOrDefault(l => l.Id == legId), via, note, refundId, payment);
    if (early != null) return early;
    var leg0 = before.Legs.Single(l => l.Id == legId);
    var attempted = leg0.Status != WithdrawalLegStatus.Pending;

    // an attempted leg: wait for any send of this withdrawal to finish (the per-withdrawal send lock Approve holds
    // around its POST), then read the gateway BEFORE the money transaction (never a gateway call under a lock)
    await using var held = attempted && payoutLock != null ? await payoutLock.Lock(id) : null;
    if (attempted)
    {
      var proven = await ProveHandAttempt(before, leg0, adminId);
      if (proven.IsFailure()) return proven.FailureOrDefault();
    }

    // ONE Airwallex GET, outside every lock, for a card refund made by hand
    RefundStatus? seen = null;
    if (via == HandPaidVia.CardManualRefund)
    {
      var verified = await VerifyHandRefund(leg0, refundId!);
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
      if (HandPayRefusal(p, leg, via, note, refundId, payment) is { } refused) return refused;
      // the leg is exactly the attempt the gateway read proved: a re-drive or a callback that moved it meanwhile
      // makes that proof stale
      // an untouched part Approve claimed meanwhile is no longer "untouched": it needs the gateway proof first
      if (!attempted && leg!.Status != WithdrawalLegStatus.Pending)
        return Problem("leg_not_pending", 409, "This part is no longer waiting for payment: an approval started. Reload and check it.");
      if (attempted && !SameHandAttempt(leg0, leg!))
        return Problem("leg_changed", 409, "This part changed while it was being checked. Reload and try again.");
      if (attempted && leg!.Status == WithdrawalLegStatus.Failed
        && (ClaimRequired(p, leg) && !leg.ManualClaimed ? ManualClaimRequired() : ClaimHeldByAnother(leg, adminId)) is { } claim)
        return claim;
      var now = Now;
      WithdrawalRefundFragment? fragment = null;
      Guid? resolvedLoss = null;
      if (via == HandPaidVia.CardManualRefund)
      {
        var linked = await refunds.ListByAirwallexRefundIds([refundId!]);
        if (linked.IsFailure()) return linked.FailureOrDefault();
        if (linked.Get().Count > 0)
          return Problem("refund_already_linked", 409, "This refund id already belongs to a withdrawal leg.");
        var slice = leg!.Slices.Single();
        var settled = seen!.Outcome == PayoutOutcome.Settled;
        fragment = new WithdrawalRefundFragment
        {
          Id = Guid.NewGuid(), WithdrawalId = id, PaymentId = slice.PaymentId!.Value, PaymentIntentId = slice.PaymentIntentId!,
          AirwallexRefundId = refundId, AcquirerReferenceNumber = seen.AcquirerReferenceNumber, RequestId = HandFragmentPrefix + leg.Id.ToString("N"),
          Amount = leg.Net, Status = settled ? RefundFragmentStatus.Settled : RefundFragmentStatus.Created, CreatedAt = now,
          SettledAt = settled ? now : null, GatewayStatus = seen.GatewayStatus, GatewayCheckedAt = now,
        };
        // a card attempt the gateway proved failed leaves its fragment open: close it, the hand refund replaces it
        if (attempted && leg.Refund is { Status: RefundFragmentStatus.Created } stale)
        {
          var closed = await refunds.Update(stale.Id, RefundFragmentStatus.Failed, null, null, null);
          if (closed.IsFailure()) return closed.FailureOrDefault();
        }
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
          if (loss.Get() is { ResolvedAt: null } row && row.PaymentIntentId == fragment.PaymentIntentId && row.Amount == fragment.Amount)
          {
            var resolved = await fundingLoss.Resolve(row.Id, adminId,
              $"Attached to leg {leg.LegNo} of withdrawal {id} by hand-pay (same refund, same intent and amount).");
            if (resolved.IsFailure()) return resolved.FailureOrDefault();
            resolvedLoss = row.Id;
          }
        }
      }
      // no money leaves a wallet with an unresolved refund / dispute zinc did not make (the row above is no longer one)
      if (await LossFrozen(w.Wallet.Id) is { } frozen) return frozen;
      var wallet = await legsRepo.HasOpenLateSettlement(w.Wallet.Id);
      if (wallet.IsFailure()) return wallet.FailureOrDefault();
      if (wallet.Get()) return WithdrawalsFrozen();
      var saved = await storage.Save(receipt);
      if (saved.IsFailure()) return saved.FailureOrDefault();
      var paid = leg! with
      {
        Status = WithdrawalLegStatus.Completed, CompletedAt = now, Receipt = saved.Get(), CompleterId = adminId, HandPaidVia = via,
        RefundFragmentId = fragment?.Id ?? leg.RefundFragmentId, Refund = fragment ?? leg.Refund,
      };
      var entry = LegEntry(w, leg, AdminAuditTypes.WithdrawalLegPaidByHand, "paid_by_hand");
      var details = entry.Details.ToDictionary(x => x.Key, x => x.Value);
      details["paidVia"] = via;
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

  // null = this leg may be paid by hand now. Pure over what the lock just read, so the same rule decides both
  // before and under the lock.
  private static WithdrawalPiecesException? HandPayRefusal(WithdrawalPrincipal p, WithdrawalLeg? leg, string via,
    string? note, string? refundId, HandPayment payment)
  {
    if (leg == null) return Problem("leg_not_found", 404, "This withdrawal has no such leg.");
    if (p.Flow != WithdrawalFlow.Pieces) return Problem("pieces_required", 409, "This operation requires a pieces withdrawal.");
    // the rail's own rules first: they never depend on state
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
    if (leg.Status != WithdrawalLegStatus.Pending)
    {
      // an attempted leg: failed or stuck. Finance incidents are not for a hand payment.
      if (leg.PostSettlementFailure || leg.Payout?.PostSettlementFailure == true || leg.Attempt == 0)
        return Problem("leg_not_payable", 409, "This part needs finance to look at it first (it may have settled and failed afterwards).");
      return null;
    }
    if (p.Status.Status != WithdrawStatus.Pending)
      return Problem("withdrawal_not_pending", 409, "Only a Pending withdrawal can have an untouched part paid by hand.");
    if (HandPayTouched(leg) || p.Legs.Any(l => l.Id != leg.Id && !l.HandPaid && HandPayTouched(l)))
      return Problem("approve_started", 409, "An approval of this withdrawal has started (or sent something). It can no longer be paid by hand.");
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

  // A failed or stuck leg may be paid by hand only when the gateway proves it is NOT paid and will not be.
  private async Task<Result<Unit>> ProveHandAttempt(WithdrawalPrincipal p, WithdrawalLeg leg, string adminId)
  {
    if (leg.Status == WithdrawalLegStatus.Failed)
    {
      // the existing proof of a definitive failure (and, for a single-source card leg, the manual-resolution claim)
      if (ClaimRequired(p, leg) && !leg.ManualClaimed) return ManualClaimRequired();
      if (ClaimHeldByAnother(leg, adminId) is { } held) return held;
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
  private async Task<Result<RefundStatus>> VerifyHandRefund(WithdrawalLeg leg, string refundId)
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
    return got;
  }
}
