using Microsoft.Extensions.Logging;
using CSharp_Result;
using Domain.Audit;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal.Pieces;

namespace Domain.Withdrawal;

public partial class WithdrawalLegService
{
  public Task<Result<WithdrawalPrincipal>> Cancel(Guid id, string userId, string note) =>
    Restore(id, userId, userId, note, false);

  public Task<Result<WithdrawalPrincipal>> Reject(Guid id, string completerId, string note) =>
    Restore(id, null, completerId, note, true);

  private async Task<Result<WithdrawalPrincipal>> Restore(Guid id, string? userId, string completerId, string note, bool reject)
  {
    var peek = await withdrawals.Get(id, userId).NullToError(id.ToString());
    if (peek.IsFailure()) return peek.FailureOrDefault();
    if (peek.Get().Principal.Complete != null)
      return Problem("withdrawal_in_flight", 409, "This withdrawal already ended; its reserve was settled or released.");
    if (peek.Get().Principal.Legs.Any(l => l.LateSettlementOpen))
      return WithdrawalsFrozen();
    if (peek.Get().Principal.Legs.Any(l => l.ManualClaimed && l.Status == WithdrawalLegStatus.Failed || l.HandHeld))
      return Problem("withdrawal_in_flight", 409, "A part is held for payment by hand (an admin may be paying it now): release the hold first.");
    if (peek.Get().Principal.Legs.Any(l => l.PostSettlementFailure || l.Status is WithdrawalLegStatus.Processing or WithdrawalLegStatus.Completed
      || l.Attempt > 0 && !l.DefinitivelyFailed && l.Status is not (WithdrawalLegStatus.SwitchedToPayNow or WithdrawalLegStatus.ReturnedToWallet)))
      return Problem("withdrawal_in_flight", 409, "The reserve cannot be released while any leg has settled or may still move money.");
    var proven = peek.Get().Principal.Legs.Where(l => l.DefinitivelyFailed).ToArray();
    foreach (var failed in proven)
    {
      var proof = await ProveFailure(failed);
      if (proof.IsFailure()) return proof.FailureOrDefault();
    }
    return await Money<WithdrawalPrincipal>(async () =>
    {
      var read = await legsRepo.Lock(id, userId).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.Get();
      var p = w.Principal;
      if (p.Flow != WithdrawalFlow.Pieces || p.ReserveCollectedAt != null || p.Complete != null
        || p.Legs.Any(l => l.ManualClaimed && l.Status == WithdrawalLegStatus.Failed || l.HandHeld || l.LateSettlementOpen)
        || proven.Any(old => !SameFailedAttempt(old, p.Legs.SingleOrDefault(l => l.Id == old.Id)))
        || p.Legs.Where(l => l.DefinitivelyFailed).Any(current => !proven.Any(old => old.Id == current.Id && SameFailedAttempt(old, current)))
        || (reject ? !(p.Status.Status is WithdrawStatus.Pending or WithdrawStatus.RequireManualIntervention
            || p.Status.Status == WithdrawStatus.Processing && ReturnPending(p, p.Legs)) : p.Status.Status != WithdrawStatus.Pending)
        || p.Legs.Any(l => l.PostSettlementFailure || l.Status is WithdrawalLegStatus.Processing or WithdrawalLegStatus.Completed
          || (l.Attempt > 0 && !l.DefinitivelyFailed && l.Status is not (WithdrawalLegStatus.SwitchedToPayNow or WithdrawalLegStatus.ReturnedToWallet))))
        return Problem("withdrawal_in_flight", 409, "The reserve cannot be released while any leg has settled or may still move money.");
      // Legs already returned to the wallet released their own slices (but for the fair-share fee they
      // hold back, FeeRetained): only the rest is still reserved.
      var reserved = p.Record.Amount - p.Legs.Where(l => l.Status == WithdrawalLegStatus.ReturnedToWallet).Sum(l => l.Gross - l.FeeRetained);
      if (reserved <= 0)
        return Problem("withdrawal_in_flight", 409, "Nothing of this withdrawal is still reserved.");
      var released = p.Record with { Amount = reserved };
      var ledger = (reject ? generator.RejectWithdrawalRequest(released) : generator.CancelWithdrawalRequest(released)) with { WithdrawalId = id };
      var restored = await walletRepo.CancelWithdraw(w.Wallet.Id, reserved,
        new WalletMutation(ledger) { Strict = true }).NullToError(w.Wallet.Id.ToString());
      if (restored.IsFailure()) return restored.FailureOrDefault();
      var recorded = await transactions.Create(w.Wallet.Id, ledger);
      if (recorded.IsFailure()) return recorded.FailureOrDefault();
      var saved = await legsRepo.Save(p with {
        Status = new WithdrawalStatus { Status = reject ? WithdrawStatus.Rejected : WithdrawStatus.Cancel },
        Complete = new WithdrawalComplete { CompletedAt = Now, CompleterId = completerId, Note = note, Receipt = null },
        // a reject/cancel also releases what returned legs still held back as fee
        Legs = p.Legs.Select(l => l.Status is WithdrawalLegStatus.ReturnedToWallet ? l with { FeeRetained = 0 } : l.Status is WithdrawalLegStatus.SwitchedToPayNow ? l
          : l with { Status = WithdrawalLegStatus.Cancelled }).ToArray(), ManualReason = null,
      });
      if (saved.IsFailure()) return saved;
      // reject is always an admin decision; a cancel only when an admin (not the owner) makes it
      return await audit.Pass(saved.Get(), AdminAuditPass.ForWithdrawal(w, reject ? AdminAuditTypes.WithdrawalReject : AdminAuditTypes.WithdrawalCancel,
        reject ? "rejected" : "cancelled", new Dictionary<string, string?> { ["released"] = AdminAuditEntry.Money(reserved) }) with
      {
        LedgerTransactionId = recorded.Get().Id, Reason = note, StaffOnly = !reject, SelfServiceUserId = reject ? null : w.Wallet.UserId,
      });
    });
  }

  public async Task<Result<WithdrawalPrincipal>> SetPayNowDetails(Guid id, string userId, string? name, string? phone)
  {
    Result<WithdrawalPrincipal> result;
    await using (var held = payoutLock != null ? await payoutLock.Lock(id) : null)
    {
      result = await Money<WithdrawalPrincipal>(async () =>
    {
      var details = Details(name, phone, true);
      if (details.IsFailure()) return details.FailureOrDefault();
      var read = await legsRepo.Lock(id, userId).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.Get(); var p = w.Principal;
      if (p.Flow != WithdrawalFlow.Pieces || p.Legs.Any(l => l.Rail == WithdrawalLegRail.PayNow && (l.Attempt > 0 || l.Payout != null || l.HandHeld
          || l.Status is WithdrawalLegStatus.Processing or WithdrawalLegStatus.Completed or WithdrawalLegStatus.Failed))
        || !(p.Status.Status == WithdrawStatus.Pending
          || p.Status.Status == WithdrawStatus.RequireManualIntervention && p.ManualReason == "paynow_details_required"))
        return Problem("paynow_details_locked", 409, "PayNow details can only change before submission or while waiting for details.");
      var (legalName, mobile) = details.Get();
      var beforeBeneficiary = new PayNowBeneficiary(p.Record.PayeeName, p.Record.PayNowNumber);
      p = p with { Record = p.Record with { PayeeName = legalName, PayNowNumber = mobile }, ManualReason = null };
      // Submitted beneficiaries live on their own legs and remain immutable.
      // An admin editing a user's PayNow payee is audited (the new beneficiary as a keyed hash only).
      return await Audited(await SaveAndRollup(w with { Principal = p }, p.Legs),
        AdminAuditPass.ForWithdrawal(w, AdminAuditTypes.WithdrawalPayNowDetails, "updated", new Dictionary<string, string?>
        {
          ["hadBeneficiary"] = string.IsNullOrWhiteSpace(beforeBeneficiary.Name) && string.IsNullOrWhiteSpace(beforeBeneficiary.Phone) ? "false" : "true",
        }) with { StaffOnly = true, SelfServiceUserId = w.Wallet.UserId, Beneficiaries = [new PayNowBeneficiary(legalName, mobile)] });
      });
    }
    return await AfterCommit(result);
  }

  // Switching a card part to PayNow turns CARD money into a PayNow payout: OWNER only, with a typed reason (audited).
  public async Task<Result<WithdrawalPrincipal>> SwitchToPayNow(Guid id, Guid legId, bool isOwner, string? note)
  {
    if (!isOwner)
      return Problem("card_cash_out_owner_only", 403, "Only the owner can switch card money to PayNow: it pays card money out as cash.");
    var reason = note?.Trim();
    if ((reason?.Length ?? 0) < HandPayCardCashOutNoteMin || reason!.Length > HandPayNoteMax)
      return Problem("card_cash_out_note_required", 409, $"Write why (at least {HandPayCardCashOutNoteMin} characters) before switching card money to PayNow.");
    var peek = await withdrawals.Get(id, null).NullToError(id.ToString());
    if (peek.IsFailure()) return peek.FailureOrDefault();
    // Contract v2.0: no cross-rail failover for single-source withdrawals (a failed card
    // leg goes back to the wallet instead).
    if (peek.Get().Principal.Source != null) return SingleSourceRefusal();
    var before = peek.Get().Principal.Legs.SingleOrDefault(l => l.Id == legId);
    if (before?.DefinitivelyFailed == true)
    {
      var proof = await ProveFailure(before);
      if (proof.IsFailure()) return proof.FailureOrDefault();
    }
    return await AfterCommit(await Money<WithdrawalPrincipal>(async () =>
    {
      var read = await legsRepo.Lock(id).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.Get(); var p = w.Principal;
      var leg = p.Legs.SingleOrDefault(l => l.Id == legId);
      if (p.Source != null) return SingleSourceRefusal();
      if (leg?.HandHeld == true) return Problem("hand_hold_held", 409, "This part is held for payment by hand: release the hold first.");
      // a part with a hand refund on record (it may still settle) is never switched: a switched part cannot carry a late settlement
      if (leg != null)
      {
        var onRecord = await refunds.ListByWithdrawal(id);
        if (onRecord.IsFailure()) return onRecord.FailureOrDefault();
        if (onRecord.Get().Any(f => HandLegId(f.RequestId) == leg.Id))
          return Problem("hand_refund_on_record", 409, "A refund was made by hand for this part and may still settle: it cannot be switched to PayNow.");
      }
      if (p.Flow != WithdrawalFlow.Pieces || p.ReserveCollectedAt != null || leg == null
        || leg.Rail != WithdrawalLegRail.Card || leg.PostSettlementFailure
        || !(leg.DefinitivelyFailed && before != null && SameFailedAttempt(before, leg)
          || leg.RailChanged && leg.Status == WithdrawalLegStatus.Pending && leg.Attempt == 0 && PayNowEligibleRailChange(leg.RailChangedReason)))
        return Problem("leg_not_failed", 409, "Only a definitively failed card leg or an unsubmitted leg whose card rail closed by policy, age or a failed refund may switch to PayNow.");
      var settings = await settingsRepo.GetCurrent();
      if (settings.IsFailure()) return settings.FailureOrDefault();
      if ((settings.Get()?.Record ?? WithdrawalSettingsRecord.Default).PayNowMode == PayNowMode.Disabled)
        return Problem("piece_not_withdrawable", 400, "PayNow withdrawals are disabled.");
      var netSlices = leg.Slices.Where(s => s.Amount > s.Fee).Select(s => s with { Amount = s.Amount - s.Fee, Fee = 0 }).ToArray();
      if (netSlices.Sum(s => s.Amount) != leg.Net)
        return Problem("pieces_unavailable", 409, "The failed card leg does not match its reserved net slices.");
      var changed = p.Legs.Where(l => l.Id != legId).ToList();
      // Retain the quoted amounts for audit, with only fee money owned here.
      changed.Add(leg with { Status = WithdrawalLegStatus.SwitchedToPayNow,
        Slices = leg.Slices.Where(s => s.Fee > 0).Select(s => s with { Amount = s.Fee }).ToArray() });
      // never onto a part an admin holds to pay by hand: its holder was told how much to pay
      var pending = changed.FirstOrDefault(l => l.Rail == WithdrawalLegRail.PayNow && !l.HandHeld
        && l.Status == WithdrawalLegStatus.Pending && l.Attempt == 0 && l.Payout == null);
      if (pending == null)
        changed.Add(new WithdrawalLeg {
          Id = Guid.NewGuid(), WithdrawalId = id, LegNo = p.Legs.Max(l => l.LegNo) + 1,
          Rail = WithdrawalLegRail.PayNow, Gross = leg.Net, Fee = 0, Net = leg.Net,
          Verified = leg.Verified, Slices = netSlices,
        });
      else
      {
        changed.Remove(pending);
        var slices = pending.Slices.Concat(netSlices).GroupBy(s => s.LotId).Select(g =>
          g.First() with { Amount = g.Sum(s => s.Amount), Fee = g.Sum(s => s.Fee) }).ToArray();
        changed.Add(pending with { Gross = pending.Gross + leg.Net, Net = pending.Net + leg.Net,
          Verified = pending.Verified && leg.Verified, Slices = slices });
      }
      return await Audited(await SaveAndRollup(w, changed.OrderBy(l => l.LegNo).ToArray()),
        LegEntry(w, leg, AdminAuditTypes.WithdrawalLegSwitchToPayNow, "switched") with
        {
          Beneficiaries = [new PayNowBeneficiary(p.Record.PayeeName, p.Record.PayNowNumber)], Reason = reason,
        });
    }));
  }

  // #13: in a single-source card withdrawal the SERVICE returns a failed card leg to the wallet, so a manual
  // payment of that same leg would pay it twice (the manual payout is irreversible, the money is also back
  // in the wallet). The only way to take the leg over is a durable manual-resolution claim made BEFORE the
  // external payment; it suppresses the automatic return (see ReturnableLeg) and MarkPaid requires it.
  private static bool ClaimRequired(WithdrawalPrincipal p, WithdrawalLeg leg) =>
    ReturnsFailedCardLegs(p) && leg.Rail == WithdrawalLegRail.Card;

  private static WithdrawalPiecesException ManualClaimRequired() => Problem("manual_claim_required", 409,
    "This failed card leg goes back to the wallet automatically. Claim it for manual resolution before paying it by hand.");

  // A claimed leg is that admin's to pay: no other ADMIN may mark it paid (the claimer releases it first). An OWNER may take
  // it over, finish it or release it: claims only exist to pay card money as cash, which is the owner's call anyway.
  private static WithdrawalPiecesException? ClaimHeldByAnother(WithdrawalLeg leg, string completerId, bool isOwner = false) =>
    leg.ManualClaimed && leg.ManualClaimedBy != completerId && !isOwner
      ? Problem("manual_claim_held", 409,
        "This leg is claimed for manual resolution by another admin. Only that admin can mark it paid, or release the claim first.")
      // a HAND hold is never taken over, not even by an owner (a stale page would pay twice): the owner releases it first (audited)
      : leg.HandHeld && leg.HandHoldBy != completerId
        ? Problem("hand_hold_held", 409, "Another admin holds this part to pay it by hand. Only that admin (or an owner) can release it first.")
        : null;

  // A CARD part (or a PayNow part funded by card money) marked paid is card money paid out as cash: OWNER only + the acknowledgement + a typed reason (cashOut), audited,
  // and recorded like a hand cash-out (HandPaidVia set, so the part shows "Paid by hand"). A PayNow part needs none of it.
  // A part held for a hand payment is paid through that flow, never here.
  public async Task<Result<WithdrawalPrincipal>> MarkPaid(Guid id, Guid legId, string completerId, Stream receipt, HandPayment? cashOut = null)
  {
    var peek = await withdrawals.Get(id, null).NullToError(id.ToString());
    if (peek.IsFailure()) return peek.FailureOrDefault();
    var before = peek.Get().Principal.Legs.SingleOrDefault(l => l.Id == legId);
    if (before?.DefinitivelyFailed != true)
      return Problem("leg_not_failed", 409, "Manual payment requires a definitively failed leg.");
    if (before.LateSettlementOpen) return LateSettlementOpenRefusal();
    if (before.HandHeld) return HeldForHandPay();
    if (ClaimRequired(peek.Get().Principal, before) && !before.ManualClaimed) return ManualClaimRequired();
    if (ClaimHeldByAnother(before, completerId, cashOut?.IsOwner == true) is { } heldEarly) return heldEarly;
    var cashVia = HandPaidVia.Normalise(cashOut?.PaidVia);
    var note = cashOut?.Note?.Trim();
    // card money paid out as cash: a CARD part, or a PayNow part funded by card money (also one a card part was switched onto)
    var cardCashRead = before.Rail == WithdrawalLegRail.Card ? (Result<bool>)true : await CardMoneyOnPayNow(peek.Get(), before);
    if (cardCashRead.IsFailure()) return cardCashRead.FailureOrDefault();
    var cardCash = cardCashRead.Get();
    if (cardCash)
    {
      if (CashOutRefusal(cashOut?.IsOwner == true, cashOut?.AcknowledgeCardCashOut == true, note) is { } notAllowed) return notAllowed;
      if (cashVia is not (HandPaidVia.PayNow or HandPaidVia.Bank))
        return Problem("paid_via_invalid", 400, "A card part paid out as cash is paid by paynow or bank.");
    }
    var proof = await ProveFailure(before);
    if (proof.IsFailure()) return proof.FailureOrDefault();
    return await AfterCommit(await Money<WithdrawalPrincipal>(async () => {
      var read = await legsRepo.Lock(id).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.Get(); var p = w.Principal;
      var leg = p.Legs.SingleOrDefault(l => l.Id == legId);
      if (p.Flow != WithdrawalFlow.Pieces || p.ReserveCollectedAt != null || leg?.DefinitivelyFailed != true
        || !SameFailedAttempt(before, leg))
        return Problem("leg_not_failed", 409, "Manual payment requires a definitively failed leg.");
      if (leg.LateSettlementOpen) return LateSettlementOpenRefusal();
      if (leg.HandHeld) return HeldForHandPay();
      // re-decided under the wallet + withdrawal lock, where the automatic return also decides
      if (ClaimRequired(p, leg) && !leg.ManualClaimed) return ManualClaimRequired();
      if (ClaimHeldByAnother(leg, completerId, cashOut?.IsOwner == true) is { } held) return held;
      // decided again from fresh facts under the lock: a part that turned out to hold card money needs the owner after all
      var cardCashNowRead = leg.Rail == WithdrawalLegRail.Card ? (Result<bool>)true : await CardMoneyOnPayNow(w, leg);
      if (cardCashNowRead.IsFailure()) return cardCashNowRead.FailureOrDefault();
      var cardCashNow = cardCashNowRead.Get();
      if (cardCashNow && !cardCash)
      {
        if (CashOutRefusal(cashOut?.IsOwner == true, cashOut?.AcknowledgeCardCashOut == true, note) is { } lateRefusal) return lateRefusal;
        if (cashVia is not (HandPaidVia.PayNow or HandPaidVia.Bank))
          return Problem("paid_via_invalid", 400, "A part paid out of card money is paid by paynow or bank.");
      }
      var saved = await storage.Save(receipt);
      if (saved.IsFailure()) return saved.FailureOrDefault();
      return await Audited(await SaveAndRollup(w, p.Legs.Select(l => l.Id != legId ? l : l with {
        Status = WithdrawalLegStatus.Completed, CompletedAt = Now, Receipt = saved.Get(), CompleterId = completerId, HandHoldBy = null, HandHoldAt = null,
        HandPaidVia = cardCashNow ? cashVia : null,
      }).ToArray()), CashOutEntry(LegEntry(w, leg, AdminAuditTypes.WithdrawalLegMarkPaid, "paid"), cardCashNow, cashVia, note) with
      {
        Direction = AdminAuditDirections.Debit, Beneficiaries = LegBeneficiary(p, leg),
      });
    }));
  }

  // a part with an open late settlement (a refund of it settled after the money reached the customer another way) is never paid or claimed by hand
  private static WithdrawalPiecesException LateSettlementOpenRefusal() => Problem("late_settlement_open", 409,
    "A refund of this part settled after the customer was paid another way. Resolve the late settlement first.");

  private static WithdrawalPiecesException HeldForHandPay() => Problem("hand_hold_held", 409,
    "This part is held for payment by hand: pay it with Pay by hand, or release the hold first.");

  // a card part marked paid is a cash-out of card money: say who acknowledged it, how it was paid, and why
  private static AdminAuditEntry CashOutEntry(AdminAuditEntry entry, bool cardCash, string? via, string? note)
  {
    if (!cardCash) return entry;
    var details = entry.Details.ToDictionary(x => x.Key, x => x.Value);
    details["paidVia"] = via; details["cardCashOutAcknowledged"] = "true"; details["actorRole"] = "owner";
    return entry with { Reason = note, Details = details };
  }

  // Review #3: a card leg whose card rail closed only because its intent no longer backs it (no_refund_room:
  // refunded, reversed or not captured outside zinc) must never become PayNow cash. Only policy, age or a
  // failed card refund open the PayNow rail for card money.
  private static bool PayNowEligibleRailChange(string? reason) =>
    reason is PieceReason.CardRefundDisabled or PieceReason.TooOld or PieceReason.CardRefundFailed;
  // ---------------------------------------------------------------- #13 manual-resolution claim

  // An admin durably takes a FAILED card leg of a single-source card withdrawal over, BEFORE paying it by hand.
  // Decided under the same wallet + withdrawal lock as the automatic return: exactly one of {claim, return}
  // wins. Claim first: the return refuses the leg (the withdrawal parks as manual_resolution_claimed) and
  // MarkPaid becomes possible. Return first: the money is already back in the wallet and the claim is refused,
  // so nobody pays it by hand on top.
  // A claim only exists to pay a failed CARD part by hand, as cash: OWNER only (a plain admin could claim a part and then not be
  // allowed to record the payment, and releasing it would send the money back to the wallet on top of the cash).
  public async Task<Result<WithdrawalPrincipal>> ClaimManualResolution(Guid id, Guid legId, string claimedBy, string note, bool isOwner)
  {
    if (!isOwner)
      return Problem("card_cash_out_owner_only", 403, "Only the owner can claim a failed card part: claiming exists to pay card money out as cash.");
    var reason = note?.Trim();
    if (string.IsNullOrWhiteSpace(claimedBy) || string.IsNullOrEmpty(reason) || reason.Length > 500)
      return Problem("manual_claim_note_required", 400, "A claim needs the admin and a short reason (up to 500 characters).");
    var peek = await PeekPieces(id);
    if (peek.IsFailure()) return peek.FailureOrDefault();
    var before = peek.Get().Principal.Legs.SingleOrDefault(l => l.Id == legId);
    var early = ClaimRefusal(peek.Get().Principal, before, claimedBy);
    if (early != null) return early.Value.Held ? peek.Get().Principal : early.Value.Problem;
    // review #3: no money leaves a wallet with an unresolved refund / dispute zinc did not make, by hand either
    // (checked before the gateway proof, again under the lock)
    var lossFrozen = await LossFrozen(peek.Get().Wallet.Id);
    if (lossFrozen != null) return lossFrozen;
    var proof = await ProveFailure(before!);
    if (proof.IsFailure()) return proof.FailureOrDefault();
    return await AfterCommit(await Money<WithdrawalPrincipal>(async () =>
    {
      var read = await legsRepo.Lock(id).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.Get(); var p = w.Principal;
      var leg = p.Legs.SingleOrDefault(l => l.Id == legId);
      var refusal = ClaimRefusal(p, leg, claimedBy);
      if (refusal != null) return refusal.Value.Held ? p : refusal.Value.Problem;
      if (!SameFailedAttempt(before!, leg)) return Problem("leg_not_failed", 409, "The failed attempt changed. Reload and try again.");
      if (await LossFrozen(w.Wallet.Id) is { } frozenNow) return frozenNow;
      return await Audited(await SaveAndRollup(w, Replace(p.Legs, leg! with { ManualClaimedBy = claimedBy, ManualClaimedAt = Now, ManualClaimNote = reason })),
        LegEntry(w, leg!, AdminAuditTypes.WithdrawalLegClaimManual, "claimed") with { Reason = reason });
    }));
  }

  // null = the wallet has no unresolved funding loss (review #3); a read error fails closed.
  private async Task<Exception?> LossFrozen(Guid walletId)
  {
    if (fundingLoss == null) return null;
    var frozen = await fundingLoss.IsWalletFrozen(walletId);
    if (frozen.IsFailure()) return frozen.FailureOrDefault();
    return frozen.Get() ? FundingFrozen() : null;
  }

  // null = claimable. Held = already claimed by this admin (idempotent success).
  private static (WithdrawalPiecesException Problem, bool Held)? ClaimRefusal(WithdrawalPrincipal p, WithdrawalLeg? leg, string claimedBy)
  {
    if (leg == null || p.Flow != WithdrawalFlow.Pieces || p.ReserveCollectedAt != null || !ClaimRequired(p, leg))
    {
      if (leg?.Status == WithdrawalLegStatus.ReturnedToWallet)
        return (Problem("leg_already_returned", 409, "The money of this leg is already back in the wallet; there is nothing to pay by hand."), false);
      return (Problem("manual_claim_not_applicable", 409, "Only a failed card leg of an unsettled single-source card withdrawal can be claimed."), false);
    }
    if (leg.LateSettlementOpen) return (LateSettlementOpenRefusal(), false);
    if (leg.HandHeld) return (Problem("hand_hold_held", 409, "This part is held for payment by hand: release the hold first."), false);
    if (leg.ManualClaimed)
      return leg.ManualClaimedBy == claimedBy && leg.Status == WithdrawalLegStatus.Failed
        ? (Problem("manual_claim_held", 409, "Already claimed."), true)
        : (Problem("manual_claim_held", 409, "This leg is already claimed for manual resolution by another admin."), false);
    if (!leg.DefinitivelyFailed) return (Problem("leg_not_failed", 409, "Only a definitively failed leg can be claimed."), false);
    return null;
  }

  // Gives the leg back to the automatic return (the withdrawal goes back to Processing and the return runs now).
  public Task<Result<WithdrawalPrincipal>> ReleaseManualResolution(Guid id, Guid legId, string releasedBy, bool isOwner = false) =>
    RunWithEffects(id, async () => await Money<WithdrawalPrincipal>(async () =>
    {
      var read = await legsRepo.Lock(id).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.Get(); var p = w.Principal;
      var leg = p.Legs.SingleOrDefault(l => l.Id == legId);
      if (p.Flow != WithdrawalFlow.Pieces || p.ReserveCollectedAt != null || leg is not { ManualClaimed: true, Status: WithdrawalLegStatus.Failed } || leg.Receipt != null)
        return Problem("manual_claim_not_held", 409, "This leg is not held for manual resolution.");
      // a refund that settled while the leg was claimed is a double-payment incident: the claim record stays until finance resolves it
      if (leg.LateSettlementOpen)
        return Problem("late_settlement_open", 409, "A refund of this leg settled while it was claimed; resolve the late settlement first.");
      // only the admin who claimed it may give it back: the claimer may already have paid it by hand
      if (leg.ManualClaimedBy != releasedBy && !isOwner)
        return Problem("manual_claim_held", 409, "Only the admin who claimed this leg (or an owner) can release it or mark it paid.");
      logger?.LogWarning("Manual-resolution claim of leg {LegId} on withdrawal {WithdrawalId} (by {ClaimedBy}) released by {ReleasedBy}", legId, id, leg.ManualClaimedBy, releasedBy);
      return await Audited(await SaveAndRollup(w, Replace(p.Legs, leg with { ManualClaimedBy = null, ManualClaimedAt = null, ManualClaimNote = null })),
        LegEntry(w, leg, AdminAuditTypes.WithdrawalLegReleaseManual, "released"));
    }));

  // ---------------------------------------------------------------- #14 late settlement after return

  // An admin confirms finance has dealt with a refund that settled after its leg went back to the wallet
  // (debit / recovery booked elsewhere). Until then the wallet stays frozen for new withdrawals.
  public async Task<Result<WithdrawalPrincipal>> ResolveLateSettlement(Guid id, Guid legId, string resolvedBy, string note, bool isOwner = false, string? overrideRequestKey = null)
  {
    var reason = note?.Trim();
    if (string.IsNullOrWhiteSpace(resolvedBy) || string.IsNullOrEmpty(reason) || reason.Length > 500)
      return Problem("late_resolution_note_required", 400, "Resolving needs the admin and a short note (up to 500 characters).");
    // the owner's override of an UNKNOWN refund (decision B): owner only, the exact request key typed, a real reason
    var overrideKey = string.IsNullOrWhiteSpace(overrideRequestKey) ? null : overrideRequestKey.Trim();
    if (overrideKey != null && !isOwner)
      return Problem("owner_only", 403, "Only the owner can resolve a part whose refund Airwallex cannot confirm.");
    if (overrideKey != null && reason.Length < 10)
      return Problem("override_reason_required", 400, "State what you checked at Airwallex (at least 10 characters).");
    var peek = await PeekPieces(id);
    if (peek.IsFailure()) return peek.FailureOrDefault();
    // every refund tied to a card part must be final first (one fresh read of each retained one, outside every lock)
    var freshReads = ""; var evidence = ""; var overridden = false;
    if (peek.Get().Principal.Legs.SingleOrDefault(l => l.Id == legId) is { LateSettlementOpen: true, Rail: WithdrawalLegRail.Card } cardPart)
    {
      var (refusal, reads, seenEvidence, wasOverridden) = await SettleOpenRefunds(id, peek.Get().Wallet.UserId, cardPart, overrideKey);
      if (refusal != null) return refusal;
      freshReads = reads; evidence = seenEvidence; overridden = wasOverridden;
    }
    else if (overrideKey != null) return Problem("late_settlement_not_open", 409, "This leg has no open late-settlement incident.");
    return await AfterCommit(await Locked<WithdrawalPrincipal>(id, peek.Get().Wallet.UserId, async w =>
    {
      var p = w.Principal;
      var leg = p.Legs.SingleOrDefault(l => l.Id == legId);
      if (leg is not { LateSettlementOpen: true })
        return Problem("late_settlement_not_open", 409, "This leg has no open late-settlement incident.");
      // re-decided under the lock: a refund still open (a new one appeared, or one was not final) keeps the incident open
      if (leg.Rail == WithdrawalLegRail.Card)
      {
        // decision C: exactly the evidence the audit holds is re-checked under the lock; anything that moved since it was read refuses, nothing is written
        var nowListed = await refunds.ListByWithdrawal(id);
        if (nowListed.IsFailure()) return RefundOutcomePending();
        if (EvidenceOf(nowListed.Get(), leg) != evidence) return RefundOutcomeChanged();
        if (leg.Refund is { Status: RefundFragmentStatus.Created } && !(overridden && leg.Refund.RequestId == overrideKey)) return RefundOutcomePending();
        var openHand = await refunds.ListByWithdrawal(id);
        if (openHand.IsFailure()) return RefundOutcomePending();
        if (openHand.Get().Any(f => f.Status == RefundFragmentStatus.Created && f.RequestId.StartsWith(HandFragmentPrefix, StringComparison.Ordinal) && HandLegId(f.RequestId) == leg.Id))
          return RefundOutcomePending();
      }
      // a claimed failed leg whose refund settled anyway really was paid by that refund: it ends Completed
      var legs = Replace(p.Legs, leg with { LateResolvedAt = Now, LateResolvedBy = resolvedBy, LateResolutionNote = reason,
        Status = leg.Status == WithdrawalLegStatus.Failed ? WithdrawalLegStatus.Completed : leg.Status,
        CompletedAt = leg.Status == WithdrawalLegStatus.Failed ? leg.LateSettledAt : leg.CompletedAt,
        // a part that really was paid by the late refund is no longer held for a hand payment
        HandHoldBy = leg.Status == WithdrawalLegStatus.Failed ? null : leg.HandHoldBy, HandHoldAt = leg.Status == WithdrawalLegStatus.Failed ? null : leg.HandHoldAt });
      var entry = LegEntry(w, leg, AdminAuditTypes.WithdrawalLegResolveLateSettlement, "resolved") with { Reason = reason };
      // the audit row holds every refund of the part with its outcome (what finance reconciled against)
      var resolvedDetails = entry.Details.ToDictionary(x => x.Key, x => x.Value);
      resolvedDetails["lateRefundId"] = leg.Payout?.ConfirmationNumber;
      if (freshReads.Length > 0) resolvedDetails["refundReads"] = freshReads;
      if (evidence.Length > 0) resolvedDetails["refundEvidence"] = evidence;
      if (overridden)
      {
        // decision B: what the owner stated and what zinc saw, so finance can follow it
        resolvedDetails["ownerOverride"] = "no_refund_for_request_key"; resolvedDetails["overrideRequestKey"] = overrideKey;
        resolvedDetails["overrideLookup"] = "complete refund list of the payment intent read: no refund with this request key";
        resolvedDetails["overrideBy"] = resolvedBy; resolvedDetails["overridePartId"] = leg.Id.ToString(); resolvedDetails["overrideReason"] = reason;
      }
      if (leg.Refund != null) { resolvedDetails["liveRefundId"] = leg.Refund.AirwallexRefundId; resolvedDetails["liveRefundOutcome"] = leg.Refund.Status.ToString(); }
      entry = entry with { Details = resolvedDetails };
      if (p.Complete == null) return await Audited(await SaveAndRollup(w, legs), entry);
      // the withdrawal had already ended (collected, rejected or cancelled): back to its terminal state, unless
      // another incident is still open. It is never re-rolled: its reserve was settled or released already.
      var postFailure = legs.Any(l => l.PostSettlementFailure || l.Payout?.PostSettlementFailure == true);
      var lateOpen = legs.Any(l => l.LateSettlementOpen);
      // collected: all legs returned = Rejected, else Completed; released by a reject (no collect) = Rejected
      var terminal = p.ReserveCollectedAt == null
        ? (p.Complete?.CompleterId == w.Wallet.UserId ? WithdrawStatus.Cancel : WithdrawStatus.Rejected) // Restore: cancel by the owner, reject by an admin
        : legs.All(l => l.Status is WithdrawalLegStatus.ReturnedToWallet or WithdrawalLegStatus.Cancelled) ? WithdrawStatus.Rejected : WithdrawStatus.Completed;
      return await Audited(await legsRepo.Save(p with { Legs = legs,
        Status = new WithdrawalStatus { Status = postFailure || lateOpen ? WithdrawStatus.RequireManualIntervention : terminal },
        ManualReason = postFailure ? "post_settlement_failure" : lateOpen ? "late_settlement_after_return" : null }), entry);
    }), id);
  }

  private static WithdrawalPiecesException SingleSourceRefusal() => Problem(PiecesProblem.NotSupportedForSingleSource, 400,
    "Single-source withdrawals never switch rails: a failed card refund returns to the wallet.");

  private static bool SameFailedAttempt(WithdrawalLeg before, WithdrawalLeg? current) =>
    current?.DefinitivelyFailed == true && current.Attempt == before.Attempt
      && current.CreateRefused == before.CreateRefused
      && current.RefundFragmentId == before.RefundFragmentId && current.Refund?.AirwallexRefundId == before.Refund?.AirwallexRefundId
      && current.Payout?.ConfirmationNumber == before.Payout?.ConfirmationNumber;

  private async Task<Result<Unit>> ProveFailure(WithdrawalLeg leg)
  {
    var refuse = Problem("leg_not_failed", 409, "The gateway must confirm this exact attempt is no longer moving money.");
    if (!leg.DefinitivelyFailed) return refuse;
    if (leg.Rail == WithdrawalLegRail.PayNow)
    {
      var proof = await payoutGateway.GetPayoutStatus(leg.GetRequestId(), leg.Payout?.ConfirmationNumber);
      return proof.IsSuccess() && proof.Get().Outcome == PayoutOutcome.Failed
        && (leg.Payout?.ConfirmationNumber == null || proof.Get().ConfirmationNumber == leg.Payout.ConfirmationNumber)
        || proof.IsSuccess() && proof.Get().Outcome == PayoutOutcome.NotFound && leg.CreateRefused && leg.DispatchStartedAt != null && leg.Payout?.ConfirmationNumber == null
        ? new Unit() : refuse;
    }
    if (leg.Refund is not { Status: RefundFragmentStatus.Failed } fragment) return refuse;
    if (fragment.AirwallexRefundId is { } refundId)
    {
      var proof = await refundGateway.GetRefundStatus(refundId);
      return proof.IsSuccess() && proof.Get().Outcome == PayoutOutcome.Failed && proof.Get().ConfirmationNumber == refundId
        ? new Unit() : refuse;
    }
    // A definitively refused create may never have obtained a refund id. A
    // fresh intent listing must still rule out a delayed accepted request.
    var listed = await refundGateway.ListRefundsByPaymentIntent(fragment.PaymentIntentId);
    if (listed.IsFailure()) return refuse;
    var matches = listed.Get().Where(r => r.RequestId == fragment.RequestId).ToArray();
    if (matches.Length > 1 || matches.Any(r => string.IsNullOrWhiteSpace(r.Id) || r.PaymentIntentId != fragment.PaymentIntentId
      || r.Amount != fragment.Amount || r.Outcome != PayoutOutcome.Failed)) return refuse;
    return new Unit();
  }

  // the admin audit row of a committed leg decision, in the same transaction (a failed record fails it)
  private async Task<Result<WithdrawalPrincipal>> Audited(Result<WithdrawalPrincipal> saved, AdminAuditEntry entry) =>
    saved.IsFailure() ? saved : await audit.Pass(saved.Get(), entry);

  private static AdminAuditEntry LegEntry(Withdrawal w, WithdrawalLeg leg, string type, string outcome) =>
    AdminAuditPass.ForWithdrawal(w, type, outcome, new Dictionary<string, string?>
    {
      ["legNo"] = leg.LegNo.ToString(), ["rail"] = leg.Rail.ToString(), ["legStatusBefore"] = leg.Status.ToString(),
      ["legAttempt"] = leg.Attempt.ToString(), ["withdrawalAmount"] = AdminAuditEntry.Money(w.Principal.Record.Amount),
      ["net"] = AdminAuditEntry.Money(leg.Net),
    }) with { LegId = leg.Id, Amount = leg.Gross, Fee = leg.Fee };

  private static IReadOnlyList<PayNowBeneficiary> LegBeneficiary(WithdrawalPrincipal p, WithdrawalLeg leg) =>
    leg.Rail == WithdrawalLegRail.PayNow
      ? [new PayNowBeneficiary(leg.PayNowFullName ?? p.Record.PayeeName, leg.PayNowPhone ?? p.Record.PayNowNumber)] : [];

  private async Task<Result<WithdrawalPrincipal>> SaveAndRollup(Withdrawal w, IReadOnlyList<WithdrawalLeg> legs)
  {
    var p = w.Principal;
    if (p.Flow != WithdrawalFlow.Pieces) return Problem("pieces_required", 409, "This operation requires a pieces withdrawal.");
    var postFailure = legs.Any(l => l.PostSettlementFailure || l.Payout?.PostSettlementFailure == true);
    var needsDetails = legs.Any(l => l.Rail == WithdrawalLegRail.PayNow && !l.AbsorbedByFee
        && l.Status == WithdrawalLegStatus.Pending) &&
      (string.IsNullOrWhiteSpace(p.Record.PayeeName) || string.IsNullOrWhiteSpace(p.Record.PayNowNumber));
    static bool Returned(WithdrawalLeg l) => l.Status == WithdrawalLegStatus.ReturnedToWallet;
    // Single-source: every leg went back to the wallet (absorbed ones too); nothing is paid.
    var allReturned = legs.Count > 0 && legs.All(Returned);
    var allFinal = !allReturned && legs.Any(l => !l.AbsorbedByFee && !Returned(l)) && legs.All(l => l.AbsorbedByFee || Returned(l)
      || l.Status is WithdrawalLegStatus.Completed or WithdrawalLegStatus.SwitchedToPayNow);
    var unknown = p.ManualReason == "payout_unknown" && legs.Any(l => l.Status == WithdrawalLegStatus.Processing && l.Payout?.ReconcileAttempts >= 8);
    // Single-source: a failed card leg is waiting to go back to the wallet (gateway proof
    // pending). The withdrawal stays Processing so the periodic reconcile sweep (tin lists
    // Processing withdrawals and POSTs .../reconcile) retries the return; only when that
    // has not succeeded for ReturnStuckAfter is it parked for a human.
    var returning = ReturnPending(p, legs);
    var returnStuck = returning && ReturnStuck(p, legs);
    // Same conditions as ReturnPending: only a leg that WILL go back to the wallet is not
    // a human's problem (yet).
    var otherFailed = legs.Any(l => l.Status == WithdrawalLegStatus.Failed && !(ReturnsFailedCardLegs(p) && ReturnableLeg(l)));
    // #14: a refund that settled after its leg went back to the wallet is a finance incident until resolved
    var lateOpen = legs.Any(l => l.LateSettlementOpen);
    var claimed = legs.Any(l => l.HeldForManual && l.Status == WithdrawalLegStatus.Failed);
    var status = lateOpen ? WithdrawStatus.RequireManualIntervention : allReturned ? WithdrawStatus.Rejected
      : postFailure || needsDetails || unknown || otherFailed || returnStuck
      ? WithdrawStatus.RequireManualIntervention
      : returning ? WithdrawStatus.Processing
      : allFinal ? WithdrawStatus.Completed
      : legs.Any(l => l.Status == WithdrawalLegStatus.Processing) ? WithdrawStatus.Processing : WithdrawStatus.Pending;
    var reason = postFailure ? "post_settlement_failure" : lateOpen ? "late_settlement_after_return" : allReturned ? null
      : needsDetails ? "paynow_details_required" : unknown ? "payout_unknown" : claimed ? "manual_resolution_claimed" : otherFailed ? "leg_failed"
      : returnStuck ? "card_refund_return_stuck" : returning ? "card_refund_returning" : null;
    if (p.ReserveCollectedAt == null && allReturned)
    {
      // every returned leg gave back what it held: nothing may still be reserved as fee
      if (legs.Sum(l => l.Gross) != p.Record.Amount || legs.Any(l => l.FeeRetained != 0))
        return Problem("pieces_unavailable", 409, "Returned legs do not match the withdrawal.");
      // Accounting fence: the whole reserve went back to the wallet, leg by leg.
      p = p with { ReserveCollectedAt = Now, Complete = new WithdrawalComplete {
        CompletedAt = Now, CompleterId = null, Receipt = null,
        Note = "The card refund could not go through. The money is back in your wallet; you can withdraw it by PayNow.",
      } };
    }
    if (p.ReserveCollectedAt == null && status == WithdrawStatus.Completed)
    {
      // Legs returned to the wallet already released their own gross, except what they hold back
      // as fair-share fee (FeeRetained, see LegReturn): that is still reserved.
      var kept = legs.Where(l => !Returned(l)).ToArray();
      var returned = legs.Where(Returned).Sum(l => l.Gross);
      var holders = NewestFirst(legs.Where(l => Returned(l) && l.FeeRetained > 0)).ToArray();
      var retained = holders.Sum(l => l.FeeRetained);
      var quotedFee = kept.Sum(l => l.Fee);
      var totalNet = kept.Where(l => l.Status != WithdrawalLegStatus.SwitchedToPayNow).Sum(l => l.Net);
      // Fair share: the configured rate of what was actually paid out (kept legs, absorbed ones
      // included, so all-succeed charges exactly the quote). A withdrawal without a persisted spec
      // (created before the fair-share fee) collects its quoted fees as they are.
      var totalFee = p.FeeSpec is { } spec && legs.Any(Returned) ? spec.Fee(kept.Sum(l => l.Gross)) : quotedFee;
      var excess = quotedFee + retained - totalFee; // reserved for fee, but not due
      var netSlices = SumSlices(kept.SelectMany(l => l.Slices).Select(s => new LotSlice(s.LotId, s.Amount - s.Fee)));
      // the fee money: held-back slices first (newest leg first), then the kept legs' own fee slices
      var feePool = holders.SelectMany(RetainedSlices)
        .Concat(kept.SelectMany(l => l.Slices).OrderByDescending(s => s.PieceCreatedAt).ThenBy(s => s.LotId)
          .Select(s => new LotSlice(s.LotId, s.Fee)).Where(s => s.Amount > 0)).ToArray();
      if (excess < 0 || quotedFee + totalNet + returned != p.Record.Amount
        || netSlices.Sum(s => s.Amount) != totalNet || feePool.Sum(s => s.Amount) != quotedFee + retained)
        return Problem("pieces_unavailable", 409, "Leg amounts and reserved funding slices do not match the withdrawal.");
      // the surplus goes back to the wallet first, from the front of the pool; the rest is the fee
      var surplus = new List<LotSlice>();
      var feeParts = new List<LotSlice>();
      var toRelease = excess;
      foreach (var s in feePool)
      {
        var back = Math.Min(toRelease, s.Amount);
        if (back > 0) surplus.Add(new LotSlice(s.LotId, back));
        toRelease -= back;
        if (s.Amount - back > 0) feeParts.Add(new LotSlice(s.LotId, s.Amount - back));
      }
      var collectedRecord = p.Record with { Amount = totalNet + totalFee };
      if (excess > 0)
      {
        var ledger = generator.ReturnWithdrawalFeeAdjustment(p.Record, excess) with { WithdrawalId = p.Id };
        var released = await walletRepo.CancelWithdraw(w.Wallet.Id, excess, new WalletMutation(ledger) { Slices = SumSlices(surplus) }).NullToError(w.Wallet.Id.ToString());
        if (released.IsFailure()) return released.FailureOrDefault();
        var recorded = await transactions.Create(w.Wallet.Id, ledger);
        if (recorded.IsFailure()) return recorded.FailureOrDefault();
      }
      if (totalNet > 0)
      {
        var ledger = generator.CompleteWithdrawalRequest(collectedRecord, totalFee) with { WithdrawalId = p.Id };
        var collected = await walletRepo.Withdraw(w.Wallet.Id, totalNet, new WalletMutation(ledger) { Slices = netSlices }).NullToError(w.Wallet.Id.ToString());
        if (collected.IsFailure()) return collected.FailureOrDefault();
        var recorded = await transactions.Create(w.Wallet.Id, ledger);
        if (recorded.IsFailure()) return recorded.FailureOrDefault();
      }
      if (totalFee > 0)
      {
        var ledger = generator.WithdrawalFeeCharge(collectedRecord, totalFee) with { WithdrawalId = p.Id };
        var collected = await walletRepo.Withdraw(w.Wallet.Id, totalFee, new WalletMutation(ledger) { Slices = SumSlices(feeParts) }).NullToError(w.Wallet.Id.ToString());
        if (collected.IsFailure()) return collected.FailureOrDefault();
        var recorded = await transactions.Create(w.Wallet.Id, ledger);
        if (recorded.IsFailure()) return recorded.FailureOrDefault();
      }
      // a returned leg's FeeRetained ends as the part of it that was kept as fee
      var giveBack = Math.Min(excess, retained);
      var left = new Dictionary<Guid, decimal>();
      foreach (var l in holders) { var back = Math.Min(giveBack, l.FeeRetained); left[l.Id] = l.FeeRetained - back; giveBack -= back; }
      legs = legs.Select(l => left.TryGetValue(l.Id, out var kept0) ? l with { FeeRetained = kept0 } : l).ToArray();
      p = p with { ReserveCollectedAt = Now, FinalFee = totalFee, Complete = new WithdrawalComplete {
        CompletedAt = Now, CompleterId = null, Note = "All withdrawal legs completed.", Receipt = null,
      } };
    }
    return await legsRepo.Save(p with { Legs = legs, Status = new WithdrawalStatus { Status = status }, ManualReason = reason,
      Verified = legs.Where(l => !l.AbsorbedByFee && l.Status is not (WithdrawalLegStatus.SwitchedToPayNow or WithdrawalLegStatus.ReturnedToWallet)).All(l => l.Verified) });
  }

  private static IReadOnlyList<LotSlice> SumSlices(IEnumerable<LotSlice> slices) =>
    slices.GroupBy(s => s.LotId).Select(g => new LotSlice(g.Key, g.Sum(s => s.Amount))).Where(s => s.Amount > 0).ToArray();
}
