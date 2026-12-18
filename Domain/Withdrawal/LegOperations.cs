using CSharp_Result;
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
      if (p.Flow != WithdrawalFlow.Pieces || p.ReserveCollectedAt != null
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
      return await legsRepo.Save(p with {
        Status = new WithdrawalStatus { Status = reject ? WithdrawStatus.Rejected : WithdrawStatus.Cancel },
        Complete = new WithdrawalComplete { CompletedAt = Now, CompleterId = completerId, Note = note, Receipt = null },
        // a reject/cancel also releases what returned legs still held back as fee
        Legs = p.Legs.Select(l => l.Status is WithdrawalLegStatus.ReturnedToWallet ? l with { FeeRetained = 0 } : l.Status is WithdrawalLegStatus.SwitchedToPayNow ? l
          : l with { Status = WithdrawalLegStatus.Cancelled }).ToArray(), ManualReason = null,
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
      if (p.Flow != WithdrawalFlow.Pieces || p.Legs.Any(l => l.Rail == WithdrawalLegRail.PayNow && (l.Attempt > 0 || l.Payout != null
          || l.Status is WithdrawalLegStatus.Processing or WithdrawalLegStatus.Completed or WithdrawalLegStatus.Failed))
        || !(p.Status.Status == WithdrawStatus.Pending
          || p.Status.Status == WithdrawStatus.RequireManualIntervention && p.ManualReason == "paynow_details_required"))
        return Problem("paynow_details_locked", 409, "PayNow details can only change before submission or while waiting for details.");
      var (legalName, mobile) = details.Get();
      p = p with { Record = p.Record with { PayeeName = legalName, PayNowNumber = mobile }, ManualReason = null };
      // Submitted beneficiaries live on their own legs and remain immutable.
      return await SaveAndRollup(w with { Principal = p }, p.Legs);
      });
    }
    return await AfterCommit(result);
  }

  public async Task<Result<WithdrawalPrincipal>> SwitchToPayNow(Guid id, Guid legId)
  {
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
      var pending = changed.FirstOrDefault(l => l.Rail == WithdrawalLegRail.PayNow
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
      return await SaveAndRollup(w, changed.OrderBy(l => l.LegNo).ToArray());
    }));
  }

  public async Task<Result<WithdrawalPrincipal>> MarkPaid(Guid id, Guid legId, string completerId, Stream receipt)
  {
    var peek = await withdrawals.Get(id, null).NullToError(id.ToString());
    if (peek.IsFailure()) return peek.FailureOrDefault();
    var before = peek.Get().Principal.Legs.SingleOrDefault(l => l.Id == legId);
    if (before?.DefinitivelyFailed != true)
      return Problem("leg_not_failed", 409, "Manual payment requires a definitively failed leg.");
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
      var saved = await storage.Save(receipt);
      if (saved.IsFailure()) return saved.FailureOrDefault();
      return await SaveAndRollup(w, p.Legs.Select(l => l.Id != legId ? l : l with {
        Status = WithdrawalLegStatus.Completed, CompletedAt = Now, Receipt = saved.Get(), CompleterId = completerId,
      }).ToArray());
    }));
  }

  // Review #3: a card leg whose card rail closed only because its intent no longer backs it (no_refund_room:
  // refunded, reversed or not captured outside zinc) must never become PayNow cash. Only policy, age or a
  // failed card refund open the PayNow rail for card money.
  private static bool PayNowEligibleRailChange(string? reason) =>
    reason is PieceReason.CardRefundDisabled or PieceReason.TooOld or PieceReason.CardRefundFailed;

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
    if (matches.Length > 1 || matches.Any(r => r.PaymentIntentId != fragment.PaymentIntentId
      || r.Amount != fragment.Amount || r.Outcome != PayoutOutcome.Failed)) return refuse;
    return new Unit();
  }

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
    var status = allReturned ? WithdrawStatus.Rejected
      : postFailure || needsDetails || unknown || otherFailed || returnStuck
      ? WithdrawStatus.RequireManualIntervention
      : returning ? WithdrawStatus.Processing
      : allFinal ? WithdrawStatus.Completed
      : legs.Any(l => l.Status == WithdrawalLegStatus.Processing) ? WithdrawStatus.Processing : WithdrawStatus.Pending;
    var reason = allReturned ? null : postFailure ? "post_settlement_failure" : needsDetails ? "paynow_details_required"
      : unknown ? "payout_unknown" : otherFailed ? "leg_failed"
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
