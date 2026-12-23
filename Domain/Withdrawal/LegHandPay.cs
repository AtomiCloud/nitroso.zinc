using Microsoft.Extensions.Logging;
using CSharp_Result;
using Domain.Audit;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Wallet.Lots;
using Domain.Withdrawal.Pieces;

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

// What the admin states when taking a part to pay it by hand. IsOwner comes from the caller's roles, never the body.
public record HandStart
{
  // required: paynow | bank | card_manual_refund
  public string? PaidVia { get; init; }
  // a cash-out of card money: the red warning ticked + a typed reason (10-500 characters)
  public bool AcknowledgeCardCashOut { get; init; }
  public string? Note { get; init; }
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
  // Round 4 (8): the METHOD and its owner gate are decided HERE, before anything is paid. paidVia is required (paynow | bank | card_manual_refund). A cash-out of
  // card money (a card part paid as PayNow / bank, or a PayNow part funded by card money) needs an owner, the acknowledgement and a typed reason in THIS request;
  // the method is kept in the hold and the submit must use the same one. Every path decides it: a repeat ask for a part you already hold included.
  // Round 4 (6): the wallet's recently returned card refunds are read first (like Approve), so a late settlement freezes the wallet before a hold.
  // Round 4 (7): a cash-out of card money first proves, from a FRESH read of Airwallex, that the card payment still backs it.
  public async Task<Result<WithdrawalPrincipal>> StartHandPay(Guid id, Guid legId, string adminId, HandStart start)
  {
    if (!config.PayByHandEnabled) return PayByHandDisabled();
    var isOwner = start.IsOwner;
    if (string.IsNullOrWhiteSpace(start.PaidVia))
      return Problem("paid_via_required", 400, "Say how you will pay this part: paynow, bank or card_manual_refund.");
    var intended = HandPaidVia.Normalise(start.PaidVia);
    if (intended == null) return Problem("paid_via_invalid", 400, "paidVia must be paynow, bank or card_manual_refund.");
    var note = start.Note?.Trim();
    if (note is { Length: > HandPayNoteMax }) return Problem("hand_pay_note_too_long", 400, $"The note is at most {HandPayNoteMax} characters.");
    var peek = await withdrawals.Get(id, null).NullToError(id.ToString());
    if (peek.IsFailure()) return peek.FailureOrDefault();
    var before = peek.Get().Principal;
    var leg0 = before.Legs.SingleOrDefault(l => l.Id == legId);
    if (leg0 is { Rail: WithdrawalLegRail.PayNow } && intended == HandPaidVia.CardManualRefund)
      return Problem("paid_via_invalid", 400, "A PayNow part is paid by hand with paynow or bank.");
    // asking again for a part you already hold answers the same: but never around the gates (the method, the owner, the acknowledgement, the reason)
    if (leg0 is { HandHeld: true } && leg0.HandHoldBy == adminId)
    {
      if (MethodDiffers(leg0.HandHoldPaidVia, intended))
        return Problem("hand_hold_paid_via_differs", 409, $"You already hold this part to pay it by {leg0.HandHoldPaidVia}. Release it first to pay another way.");
      var again = await CashOutGate(peek.Get(), leg0, intended, start, note, leg0.HandHoldCardMoney);
      return again != null ? again : before;
    }
    var early = StartRefusal(before, leg0, adminId, Now, isOwner);
    if (early != null) return early;
    // a PayNow part funded by card money is a cash-out of card money: decided HERE from fresh facts, owner only (never after the admin paid)
    var cashOutRead = await IsCashOut(peek.Get(), leg0!, intended, null);
    if (cashOutRead.IsFailure()) return cashOutRead.FailureOrDefault();
    var cardCashOut = cashOutRead.Get();
    if (cardCashOut && CashOutRefusal(isOwner, start.AcknowledgeCardCashOut, note) is { } notAllowed) return notAllowed;
    // no money leaves a frozen wallet: say so BEFORE the admin pays (the submit checks again, but then the cash is gone)
    if (MoneyLeavesWallet(leg0!, intended) && await LossFrozen(peek.Get().Wallet.Id) is { } frozenEarly) return frozenEarly;
    // #14 like Approve: the wallet's recently returned card refunds are read BEFORE the hold, outside every lock; a late settlement found
    // freezes the wallet right here (the lock below then refuses this Start: withdrawals_frozen)
    var probedEvidence = new Dictionary<Guid, string>();
    var walletProbe = await ProbeWalletReturns(peek.Get(), probedEvidence);
    if (walletProbe.IsFailure()) return walletProbe.FailureOrDefault();
    var returnEvidence = string.Join("|", walletProbe.Get().OrderBy(x => x).Select(c => probedEvidence.TryGetValue(c, out var e) ? e : ReturnFingerprint(c, null)));
    BackingRead? backing = null;
    if (cardCashOut)
    {
      backing = await HandCardBacking(peek.Get(), leg0!);
      if (backing.Refusal is { } unbacked) return unbacked;
    }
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
      if (leg is { HandHeld: true } && leg.HandHoldBy == adminId)
      {
        if (MethodDiffers(leg.HandHoldPaidVia, intended))
          return Problem("hand_hold_paid_via_differs", 409, $"You already hold this part to pay it by {leg.HandHoldPaidVia}. Release it first to pay another way.");
        var againNow = await CashOutGate(w, leg, intended, start, note, leg.HandHoldCardMoney);
        if (againNow != null) return againNow;
        return p;
      }
      // re-decided under the lock where Approve's claim also decides: a part Approve claimed meanwhile is Processing
      // and a day has not passed, so it is refused here (hand_pay_too_early) without any gateway proof
      if (StartRefusal(p, leg, adminId, Now, isOwner) is { } refused) return refused;
      if (await ReturnEvidenceStillHolds(w, walletProbe.Get(), returnEvidence) is { } returnMoved) return returnMoved;
      bool? cardMoneyHeld = null;
      if (leg!.Rail == WithdrawalLegRail.PayNow)
      {
        var cardLock = await CardMoneyOnPayNow(w, leg);
        if (cardLock.IsFailure()) return cardLock.FailureOrDefault();
        cardMoneyHeld = cardLock.Get();
      }
      // the same gate again on what the lock just read (a lot reclassified meanwhile is still the owner's call)
      if (IsCardCashOut(leg, intended, cardMoneyHeld == true) && CashOutRefusal(isOwner, start.AcknowledgeCardCashOut, note) is { } cashOutNow) return cashOutNow;
      // round 5 (1a): the money facts the fresh read proved must still be the ones under this lock (no cash-out without that read either)
      if (IsCardCashOut(leg, intended, cardMoneyHeld == true) && await BackingStillHolds(w, leg!, backing) is { } evidenceMoved) return evidenceMoved;
      // the leg is exactly the attempt the gateway read proved: a re-drive or a callback that moved it meanwhile makes that proof stale
      if (attempted && !SameHandAttempt(leg0, leg!))
        return Problem("leg_changed", 409, "This part changed while it was being checked. Reload and try again.");
      var wallet = await legsRepo.HasOpenLateSettlement(w.Wallet.Id);
      if (wallet.IsFailure()) return wallet.FailureOrDefault();
      if (wallet.Get()) return WithdrawalsFrozen();
      if (MoneyLeavesWallet(leg!, intended) && await LossFrozen(w.Wallet.Id) is { } frozenNow) return frozenNow;
      var held = leg!;
      // The gateway proved this Processing part is NOT paid and will not be: write that first (leg and fragment Failed),
      // THEN the hold, so a late settle of the original raises the late-settlement incident like any held Failed part.
      // a PayNow part that was never sent (no dispatch, no transfer) stays Processing: nothing can ever settle it, and a Failed part
      // with no gateway failure on record could not be proven again after a release
      if (attempted && leg!.Status == WithdrawalLegStatus.Processing && !(leg.Rail == WithdrawalLegRail.PayNow && leg.DispatchStartedAt == null && leg.Payout?.ConfirmationNumber == null))
      {
        var failed = await FailedForHand(leg!, Now);
        if (failed.IsFailure()) return failed.FailureOrDefault();
        held = failed.Get();
      }
      var entry = LegEntry(w, leg!, AdminAuditTypes.WithdrawalLegHandPayStarted, "hand_pay_started");
      var cashOutHeld = IsCardCashOut(leg!, intended, cardMoneyHeld == true);
      var details = entry.Details.Append(new("legStatus", leg!.Status.ToString())).Append(new("paidVia", intended)).Append(new("cardCashOut", cashOutHeld ? "true" : "false"));
      if (cashOutHeld) details = details.Append(new("cardCashOutAcknowledged", "true")).Append(new("cardCashOutNote", note ?? string.Empty));
      return await Audited(await SaveAndRollup(w, Replace(p.Legs, held with { HandHoldBy = adminId, HandHoldAt = Now, HandHoldCardMoney = cardMoneyHeld, HandHoldPaidVia = intended })), entry with
      {
        Beneficiaries = LegBeneficiary(p, leg!), Details = details.ToDictionary(x => x.Key, x => x.Value),
      });
    });
  }

  // The owner gate of a cash-out of card money (a card part paid as PayNow / bank, or a PayNow part funded by card money): owner + acknowledgement + reason.
  // The funding read FAILS CLOSED. Null = this Start may go on.
  private async Task<Exception?> CashOutGate(Withdrawal w, WithdrawalLeg leg, string via, HandStart start, string? note, bool? knownCardMoney)
  {
    var cashOut = await IsCashOut(w, leg, via, knownCardMoney);
    if (cashOut.IsFailure()) return cashOut.FailureOrDefault();
    return cashOut.Get() ? CashOutRefusal(start.IsOwner, start.AcknowledgeCardCashOut, note) : null;
  }

  private async Task<Result<bool>> IsCashOut(Withdrawal w, WithdrawalLeg leg, string via, bool? knownCardMoney)
  {
    var cardMoney = false;
    if (leg.Rail == WithdrawalLegRail.PayNow)
    {
      if (knownCardMoney is bool known) cardMoney = known;
      else
      {
        var read = await CardMoneyOnPayNow(w, leg);
        if (read.IsFailure()) return read.FailureOrDefault();
        cardMoney = read.Get();
      }
    }
    return IsCardCashOut(leg, via, cardMoney);
  }

  // The declared method is one of two CLASSES: a refund of the same card by hand, or cash (PayNow / bank: the owner gate and the funding backing apply to
  // both alike). Moving between PayNow and bank needs no new Start; moving between the two classes does (its gates were not decided).
  private static bool MethodDiffers(string? held, string now) => held != null && (held == HandPaidVia.CardManualRefund) != (now == HandPaidVia.CardManualRefund);

  private static WithdrawalPiecesException CardFundingUnverified() =>
    Problem("card_funding_unverified", 409, "zinc could not confirm with Airwallex that the card payment behind this money is still there. Nothing was changed. Try again in a minute.");

  // Round 4 (7): card money paid out as CASH needs FRESH backing: the card intent must still back the money (not reversed / refunded away), proven by a
  // forced read of Airwallex, never by the owner's say-so. Unreadable = refused. Same rule as Approve's PayNow funding check; a card rail that is open
  // again is NOT a refusal here (an owner may cash it out). Outside every lock; run at Start and again at the submit.
  // Round 5 (1a): what the fresh read proved, bound to the locked decision: the refusal (null = backed) and a fingerprint of the money facts it was proven
  // against (every refund fragment of the checked card payments but the part own open one). Under the lock the same fingerprint is taken again: anything
  // that moved after the read (a new refund, a claim, a status) refuses hand_pay_evidence_changed and holds nothing.
  private sealed record BackingRead(Exception? Refusal, string? Fingerprint = null, IReadOnlySet<string>? Intents = null, string? OwnRequest = null);

  // follow-up 1: the fingerprint also binds the part's OWN fragment (request, status, amount, id: it is left out of the payment's fragments above, so a status change
  // of it would otherwise go unseen) and the LOT OWNERSHIP of the checked payments (which lots belong to which payment and source).
  private static string BackingFingerprint(PiecesSnapshot s, IReadOnlySet<string> intents, string? ownRequest, WithdrawalRefundFragment? own)
  {
    var payments = s.Payments.Values.Where(x => x.Gateway == AirwallexGateway && intents.Contains(x.IntentId)).ToArray();
    var paymentIds = payments.Select(x => x.PaymentId).ToHashSet();
    var facts = string.Join("|", payments.OrderBy(x => x.IntentId, StringComparer.Ordinal)
      .Select(x => $"{x.IntentId}:{x.Status}:{x.CapturedAmount}:" + string.Join(",", x.Fragments.Where(f => f.RequestId != ownRequest)
        .OrderBy(f => f.RequestId, StringComparer.Ordinal).Select(f => $"{f.RequestId}/{(int)f.Status}/{f.Amount}/{f.AirwallexRefundId}"))));
    var lots = string.Join(",", s.Lots.Where(l => l.PaymentId is { } pid && paymentIds.Contains(pid)).OrderBy(l => l.Id).Select(l => $"{l.Id}:{l.Source}:{l.PaymentId}"));
    var mine = own == null ? "-" : $"{own.RequestId}/{(int)own.Status}/{own.Amount}/{own.AirwallexRefundId}";
    return $"{facts}#lots:{lots}#own:{mine}";
  }

  private async Task<Exception?> BackingStillHolds(Withdrawal w, WithdrawalLeg leg, BackingRead? backing)
  {
    if (backing?.Fingerprint is not { } fingerprint || backing.Intents == null) return EvidenceChanged();
    var now = await piecesRepo.Load(w.Wallet.UserId);
    if (now.IsFailure() || now.Get() is not { } snapshot) return CardFundingUnverified();
    if (BackingFingerprint(snapshot, backing.Intents, backing.OwnRequest, leg.Refund) != fingerprint) return EvidenceChanged();
    return null;
  }

  // follow-up 1 (review of #162): the VERIFIED return attempts, not only their withdrawal ids. For every return candidate the Start's probe covered, each leg's
  // attempt, status, own refund (request, status, id) and late flags are bound to the locked decision. EVERY Start path takes this check, not only the cash-out.
  private static string ReturnFingerprint(Guid candidate, Withdrawal? other) =>
    other == null
      ? $"{candidate}:gone"
      : candidate + ":" + string.Join(",", other.Principal.Legs.OrderBy(l => l.LegNo).Select(l =>
        $"{l.LegNo}/{l.Attempt}/{(int)l.Status}/{l.Refund?.RequestId}/{(int?)l.Refund?.Status}/{l.Refund?.AirwallexRefundId}/{l.LateSettledAt:O}/{l.LateResolvedAt:O}"));

  // read again under the lock only, to compare with the evidence the probe bound (never to build it)
  private async Task<Result<string>> ReturnEvidence(IEnumerable<Guid> candidates)
  {
    var parts = new List<string>();
    foreach (var candidate in candidates.OrderBy(x => x))
    {
      var read = await withdrawals.Get(candidate, null);
      if (read.IsFailure()) return read.FailureOrDefault()!;
      parts.Add(ReturnFingerprint(candidate, read.Get()));
    }
    return string.Join("|", parts);
  }

  // under the lock: a return candidate that was NOT among the probed ones was never read for a settled refund; one that was probed but moved since is a different fact
  private async Task<Exception?> ReturnEvidenceStillHolds(Withdrawal w, IReadOnlySet<Guid> probed, string evidence)
  {
    if (lateWatch == null) return null;
    var candidates = await lateWatch.RecentlyReturnedWithdrawalIdsOfWallet(w.Wallet.Id, Now - LateWatchWindow, 20);
    if (candidates.IsFailure()) return CardFundingUnverified();
    if (candidates.Get().Any(c => !probed.Contains(c))) return EvidenceChanged();
    var now = await ReturnEvidence(probed);
    if (now.IsFailure()) return CardFundingUnverified();
    return now.Get() == evidence ? null : EvidenceChanged();
  }

  private static WithdrawalPiecesException EvidenceChanged() =>
    Problem("hand_pay_evidence_changed", 409, "The money facts this was checked against changed while it was being checked. Nothing was changed. Reload and try again.");

  private async Task<BackingRead> HandCardBacking(Withdrawal w, WithdrawalLeg leg)
  {
    var intents = leg.Slices.Where(s => s.Source is not (LotSource.PayNow or LotSource.AdminCredit) && s.PaymentIntentId != null)
      .Select(s => s.PaymentIntentId!).Distinct(StringComparer.Ordinal).ToArray();
    var settingsR = await settingsRepo.GetCurrent();
    if (settingsR.IsFailure()) return new BackingRead(CardFundingUnverified());
    var settings = settingsR.Get()?.Record ?? WithdrawalSettingsRecord.Default;
    var snapshotR = await piecesRepo.Load(w.Wallet.UserId);
    if (snapshotR.IsFailure() || snapshotR.Get() is not { } snapshot) return new BackingRead(CardFundingUnverified());
    var sync = NoFacts(true).Sync;
    if (intents.Length > 0)
    {
      try { sync = await piecesSync.Sync(w.Wallet.Id, w.Wallet.UserId, intents, fresh: true, exhaustive: true); }
      catch (Exception e) when (e is not OperationCanceledException)
      {
        logger?.LogWarning(e, "Card funding of leg {LegId} could not be read from Airwallex", leg.Id);
        return new BackingRead(CardFundingUnverified());
      }
    }
    var facts = new LegFacts(snapshot.Payments, sync, intents.ToHashSet(StringComparer.Ordinal));
    // The part's OWN open refund (the attempt this cash replaces) claims room in zinc's books until Start closes it under the lock. It is left out of the
    // claims here: if Airwallex still lists it as live money it then counts as a refund zinc does not own (funding_reversed: the card was already paid),
    // and a refund Airwallex proves FAILED simply holds no money.
    var ownRequest = leg.Refund?.RequestId;
    var rowsByIntent = snapshot.Payments.Values.Where(x => x.Gateway == AirwallexGateway)
      .Select(x => ownRequest == null ? x : x with { Fragments = x.Fragments.Where(f => f.RequestId != ownRequest).ToArray() })
      .GroupBy(x => x.IntentId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => (IReadOnlyList<PiecePayment>)g.ToArray(), StringComparer.Ordinal);
    var (verified, reason) = PayNowFunding(leg, snapshot, rowsByIntent, facts, settings, CardWindow, Now,
      new Dictionary<string, decimal>(StringComparer.Ordinal), new Dictionary<string, decimal>(StringComparer.Ordinal));
    if (reason != null && reason != PieceReason.CardRailAvailable)
      return new BackingRead(Problem("card_funding_not_backed", 409, $"The card payment behind this money no longer backs it ({reason}). It cannot be paid out as cash. Nothing was changed."));
    if (!verified) return new BackingRead(CardFundingUnverified());
    var checkedIntents = intents.ToHashSet(StringComparer.Ordinal);
    return new BackingRead(null, BackingFingerprint(snapshot, checkedIntents, ownRequest, leg.Refund), checkedIntents, ownRequest);
  }

  // The holder (or an owner) gives the part back: Approve may send it again, a cancel / reject is possible, a failed
  // single-source card part goes back to the wallet by itself. Audited with who released whose hold.
  // Never behind the switch: a part already held must always be finishable or releasable, or switching off would trap it.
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
      // a parked part keeps its hold: the owner's resolve needs it, and nothing else can move the part
      if (IsParkedHeldPayNow(leg))
        return Problem("leg_not_payable", 409, "Airwallex paid this part after it had failed: an owner must resolve it, the hold cannot be released.");
      logger?.LogWarning("Hand-pay hold of leg {LegId} on withdrawal {WithdrawalId} (by {HeldBy}) released by {ReleasedBy}", legId, id, leg.HandHoldBy, releasedBy);
      var entry = LegEntry(w, leg, AdminAuditTypes.WithdrawalLegHandPayReleased, "hand_pay_released");
      return await Audited(await SaveAndRollup(w, Replace(p.Legs, leg with { HandHoldBy = null, HandHoldAt = null, HandHoldPaidVia = null })), entry with
      {
        Details = entry.Details.Append(new("heldBy", leg.HandHoldBy)).ToDictionary(x => x.Key, x => x.Value),
      });
    }));

  // Round 5 (1b): once a hold exists the admin may ALREADY have paid cash. A submit refused for an EVIDENCE reason (the money facts, a frozen wallet, a late settlement,
  // the own refund or transfer no longer failed) never releases the hold and writes nothing: it answers the same code with words that say what to do next.
  private static readonly HashSet<string> EvidenceCodes = [ "card_funding_not_backed", "card_funding_unverified", "hand_pay_evidence_changed", "withdrawals_frozen",
    PieceReason.FundingFrozen, "airwallex_already_paid", "airwallex_in_flight", "leg_unverified", "late_check_unavailable", "refund_failed", "refund_outcome_changed",
    // follow-up 2: the same words for the other evidence refusals of a submit
    "leg_not_payable", "card_money_unverified", "refund_unverified", "refund_not_found" ];

  private static Exception KeepReceiptNotice(Exception refusal) => refusal is WithdrawalPiecesException { } p && EvidenceCodes.Contains(p.Code)
    ? new WithdrawalPiecesException(p.Code, p.Status, p.Message + " Do not pay again. Keep the receipt. Finance must resolve this first; then record the receipt here.", p.Quote, p.WithdrawalId, p.Available, p.LegacyWithdrawal)
    : refusal;

  // Never behind the switch either (only Start is): an admin who already paid must be able to record it.
  public async Task<Result<WithdrawalPrincipal>> PayByHand(Guid id, Guid legId, string adminId, HandPayment payment, Stream receipt)
  {
    var result = await PayByHandCore(id, legId, adminId, payment, receipt);
    return result.IsFailure() ? KeepReceiptNotice(result.FailureOrDefault()!) : result;
  }

  private async Task<Result<WithdrawalPrincipal>> PayByHandCore(Guid id, Guid legId, string adminId, HandPayment payment, Stream receipt)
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
    var cardCashEarlyRead = await CardMoneyForSubmit(peek.Get(), leg0);
    if (cardCashEarlyRead.IsFailure()) return cardCashEarlyRead.FailureOrDefault();
    var early = SubmitRefusal(before, leg0, via, note, refundId, payment, adminId, cardCashEarlyRead.Get());
    if (early != null) return early;
    var wid = before.Id;
    // round 6 (B1): a part that was ATTEMPTED (a PayNow transfer or a card refund was asked for) is only recorded as paid by hand while a FRESH read of
    // Airwallex still proves the ORIGINAL attempt is dead (failed, or never sent). In flight, unknown or unreadable keeps the hold and refuses; a SETTLED
    // one is parked for finance. Outside every lock; the same attempt is re-checked under the lock below.
    var attempted0 = leg0!.Attempt > 0 && leg0.Status != WithdrawalLegStatus.Pending;
    if (attempted0)
    {
      var original = await ProveOriginalAttemptDead(id, peek.Get().Wallet.UserId, leg0);
      if (original != null) return original;
    }

    // round 4 (7): card money paid out as cash needs FRESH backing again before the receipt is accepted (outside every lock; unreadable = refused)
    BackingRead? backing = null;
    if (IsCardCashOut(leg0!, via, cardCashEarlyRead.Get()))
    {
      backing = await HandCardBacking(peek.Get(), leg0!);
      if (backing.Refusal is { } unbacked) return unbacked;
    }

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
      // re-decided under the lock where Approve's claim also decides, card money from fresh facts again
      // the decision recorded at Start (N6); an older hold without one is decided fresh
      var cardCashRead = await CardMoneyForSubmit(w, leg);
      if (cardCashRead.IsFailure()) return cardCashRead.FailureOrDefault();
      var cardCash = cardCashRead.Get();
      if (SubmitRefusal(p, leg, via, note, refundId, payment, adminId, cardCash) is { } refused) return refused;
      if (IsCardCashOut(leg, via, cardCash) && await BackingStillHolds(w, leg, backing) is { } evidenceMoved) return evidenceMoved;
      // round 6 (B1): the attempt proven dead above is still exactly the one under this lock
      if (attempted0 && !SameHandAttempt(leg0!, leg)) return Problem("leg_changed", 409, "This part changed while it was being checked. Reload and try again.");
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
        // a part whose first hand refund FAILED can be paid again: every fragment of the withdrawal has its own request id
        var siblings = await refunds.ListByWithdrawal(id);
        if (siblings.IsFailure()) return siblings.FailureOrDefault();
        var key = HandFragmentPrefix + leg.Id.ToString("N");
        var earlier = siblings.Get().Count(f => f.RequestId.StartsWith(key, StringComparison.Ordinal));
        fragment = new WithdrawalRefundFragment
        {
          Id = Guid.NewGuid(), WithdrawalId = id, PaymentId = slice.PaymentId!.Value, PaymentIntentId = slice.PaymentIntentId!,
          AirwallexRefundId = refundId, AcquirerReferenceNumber = seen.AcquirerReferenceNumber, RequestId = earlier == 0 ? key : $"{key}-{earlier}",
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
          // finance already resolved this refund's loss row (debited it from the wallet): it is accounted for, it cannot pay a part too
          if (loss.Get() is { ResolvedAt: not null }) return Problem("refund_already_accounted", 409, "Finance already resolved this refund as a loss (debited from the wallet). It cannot pay a part by hand.");
          // the gateway said FAILED / CANCELLED between the one read and now: no money reached the card
          if (loss.Get() is { Status: var rowStatus } && rowStatus.ToUpperInvariant() is "FAILED" or "CANCELLED" or "CANCELED")
            return Problem("refund_failed", 409, "This refund failed or was cancelled at Airwallex: no money reached the card.");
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
      if (via != HandPaidVia.CardManualRefund && await LossFrozen(w.Wallet.Id) is { } frozen)
        return p.Legs.Any(l => l.Id != leg.Id && l.Rail == WithdrawalLegRail.Card && l.HandHeld)
          ? Problem(PieceReason.FundingFrozen, 409, "A refund or dispute zinc did not make is recorded on this wallet. If you already refunded a card part of this withdrawal on the Airwallex dashboard, submit that card part first: it clears this. Otherwise an admin must resolve it.")
          : frozen;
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
      if (leg.HandHoldBy != null && leg.HandHoldBy != adminId) { details["recordedForHolder"] = leg.HandHoldBy; details["actorRole"] = "owner"; }
      // a card leg paid out as cash: who acknowledged it (the note is the entry's Reason)
      if (IsCardCashOut(leg, via, cardCash))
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
      // a FAILED already handled (the part was reopened, or paid another way since): a redelivery must not undo what happened after it
      if (fragment.Status == RefundFragmentStatus.Failed) return p;
      if (leg.PostSettlementFailure) return p;
      var failed = fragment.Status == RefundFragmentStatus.Failed ? fragment : (await refunds.Update(fragment.Id, RefundFragmentStatus.Failed, refundId, null, null)).Get() ?? fragment;
      var now = Now;
      // The withdrawal is still OPEN (its reserve is not collected): nothing is lost for good. The hand refund is dead, so
      // the part goes back to a payable state (never a dead end for the other parts): untouched -> Pending, one with its own
      // failed attempt -> Failed. An admin can hold it again; the old receipt stays in storage only.
      if (p.Complete == null && p.ReserveCollectedAt == null)
      {
        var hadAttempt = leg.Attempt > 0;
        var reopened = leg with
        {
          Status = hadAttempt ? WithdrawalLegStatus.Failed : WithdrawalLegStatus.Pending,
          HandPaidVia = null, Receipt = null, CompleterId = null, CompletedAt = null, HandHoldBy = null, HandHoldAt = null,
          Refund = hadAttempt ? leg.Refund : null, RefundFragmentId = hadAttempt ? leg.RefundFragmentId : null,
        };
        logger?.LogWarning("Hand refund {RefundId} of withdrawal {WithdrawalId} leg {LegNo} FAILED while the withdrawal is open: the part is payable again", refundId, id, leg.LegNo);
        return await SaveAndRollup(w, Replace(p.Legs, reopened));
      }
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

  // A hand refund that FAILED (the part was reopened and paid another way, or by a second refund) SETTLES after all: the card was
  // refunded AND the customer was paid again. Like a refund Airwallex sent that settles after its leg was paid or returned (#14), it is
  // a finance incident: the withdrawal parks, every withdrawal of the wallet is frozen until an admin resolves it.
  public async Task<Result<WithdrawalPrincipal>> LateHandRefund(Guid id, Guid legId, string refundId, string? arn)
  {
    var peek = await PeekPieces(id);
    if (peek.IsFailure()) return peek.FailureOrDefault();
    // an old success event is only believed after ONE fresh read (like #14), outside every lock: a reordered or redelivered
    // event must not freeze a wallet while Airwallex still says FAILED. A gateway that cannot answer makes the event retry.
    var read = await Metered(() => refundGateway.GetRefundStatus(refundId));
    if (read.IsFailure()) return read.FailureOrDefault()!;
    if (read.Get().Outcome != PayoutOutcome.Settled || !string.Equals(read.Get().ConfirmationNumber, refundId, StringComparison.Ordinal))
      return StaleEvent<WithdrawalPrincipal>($"settled event for hand refund '{refundId}' but the gateway does not report it settled");
    return await AfterCommit(await Locked<WithdrawalPrincipal>(id, peek.Get().Wallet.UserId, async w =>
    {
      var p = w.Principal;
      var leg = p.Legs.SingleOrDefault(l => l.Id == legId);
      if (leg == null) return StaleEvent<WithdrawalPrincipal>($"late hand refund '{refundId}' names no leg of withdrawal '{id}'");
      var found = await refunds.ListByAirwallexRefundIds([refundId]);
      if (found.IsFailure()) return found.FailureOrDefault();
      var fragment = found.Get().FirstOrDefault(f => f.WithdrawalId == id && f.RequestId.StartsWith(HandFragmentPrefix, StringComparison.Ordinal));
      if (fragment == null) return StaleEvent<WithdrawalPrincipal>($"refund '{refundId}' is not a hand refund of withdrawal '{id}'");
      if (leg.LateSettledAt != null)
      {
        // round 6 (B2): an older flag is only "recorded" for ITS OWN refund. A DIFFERENT hand refund of the part that settles later is a second payment:
        // stored by its identity, audited once, and a resolved incident is re-opened (the wallet freezes again). No money moves.
        if (leg.Payout?.ConfirmationNumber == refundId || fragment.Status == RefundFragmentStatus.Settled) return p;
        var second = await refunds.Update(fragment.Id, RefundFragmentStatus.Settled, refundId, Now, arn);
        if (second.IsFailure()) return second.FailureOrDefault();
        var resolvedBefore = leg.LateResolvedAt != null;
        var legsNow = resolvedBefore ? Replace(p.Legs, leg with { LateResolvedAt = null, LateResolvedBy = null, LateResolutionNote = null }) : p.Legs;
        var savedSecond = !resolvedBefore ? new Result<WithdrawalPrincipal>(p)
          : p.Complete == null ? await SaveAndRollup(w, legsNow)
          : await legsRepo.Save(p with { Legs = legsNow, Status = new WithdrawalStatus { Status = WithdrawStatus.RequireManualIntervention }, ManualReason = "late_settlement_after_return" });
        if (savedSecond.IsFailure()) return savedSecond.FailureOrDefault();
        var secondEntry = LegEntry(w, leg, AdminAuditTypes.WithdrawalLegBothRefundsSettled, "both_refunds_settled");
        var secondDetails = secondEntry.Details.ToDictionary(x => x.Key, x => x.Value);
        secondDetails["handRefundId"] = leg.Payout?.ConfirmationNumber; secondDetails["secondHandRefundId"] = refundId;
        secondDetails["handRefundOutcome"] = "settled"; secondDetails["secondHandRefundOutcome"] = "settled";
        if (resolvedBefore) secondDetails["incidentReopened"] = "true";
        return await Audited(savedSecond.Get(), secondEntry with { Details = secondDetails });
      }
      // a reopened part that was not paid again yet is still Pending: the incident needs a Failed part (the database rule
      // CK_WithdrawalLegs_LateSettlement allows only Completed / Failed / Returned / Cancelled). Resolving it completes it.
      // (a part Approve re-claimed meanwhile is Processing: the same rule, the database allows no late settlement on it)
      var target = leg.Status is WithdrawalLegStatus.Pending or WithdrawalLegStatus.Processing ? leg with { Status = WithdrawalLegStatus.Failed } : leg;
      var late = await RecordLateSettlement(w, target, fragment, refundId, arn, Now, keepRefund: true);
      return late.IsFailure() ? late.FailureOrDefault() : late.Get().Principal;
    }));
  }

  // A FAILED PayNow transfer that Airwallex PAID after all, on a part an admin holds to pay by hand: the customer may be paid twice.
  // Parked for finance (the submit is refused as leg_not_payable). The marker the owner's resolve endpoint reads: a PayNow part with
  // PostSettlementFailure whose payout says PAID / SETTLED (a genuine post-settlement failure says FAILED).
  private static WithdrawalLeg PaidAfterFailure(WithdrawalLeg leg, string transferId, string? word, DateTime now)
  {
    var payout = leg.Payout ?? NewPayout(leg, Math.Max(leg.Attempt, 1), now);
    return leg with
    {
      PostSettlementFailure = true,
      Payout = payout with { ConfirmationNumber = transferId, PostSettlementFailure = true, GatewayStatus = word is "PAID" or "SETTLED" ? word : "PAID", GatewayCheckedAt = now,
        LastError = Clip("PAID AFTER FAILING: Airwallex paid this transfer after it had failed, while an admin was paying the part by hand. Do not pay it twice: finance reconciles it by hand.") },
    };
  }

  // a held PayNow part parked by PaidAfterFailure(): PayNow, post-settlement failure, and the payout says PAID / SETTLED (a genuine
  // post-settlement failure says FAILED, and stays finance's)
  public static bool IsPaidAfterFailure(WithdrawalLeg leg) =>
    leg.Rail == WithdrawalLegRail.PayNow && leg.PostSettlementFailure && leg.Status == WithdrawalLegStatus.Failed
    && leg.Payout is { PostSettlementFailure: true, GatewayStatus: "PAID" or "SETTLED" };

  // the whole "parked" family of a held PayNow part: a post-settlement failure on a part an admin still holds. The word on the payout says
  // which: PAID / SETTLED (Airwallex paid it after it had failed) or FAILED (it was paid, then failed AGAIN: F5). A genuine
  // post-settlement failure of a normal part has no hold and stays finance's.
  public static bool IsParkedHeldPayNow(WithdrawalLeg leg) =>
    leg.Rail == WithdrawalLegRail.PayNow && leg.PostSettlementFailure && leg.Status == WithdrawalLegStatus.Failed && leg.HandHeld
    && leg.Payout is { PostSettlementFailure: true };

  // OWNER only. The parked part is closed by ONE fresh read (outside every lock): PAID -> the part completes as paid by Airwallex (the reserve
  // is consumed once by the normal rollup); FAILED -> the parking is lifted and the held part is payable by hand again (F5). The locked
  // commit completes only if no FAILED word arrived after that read (CR1: a FAILED event is stored on the parked leg).
  public async Task<Result<WithdrawalPrincipal>> ResolvePaidAfterFailure(Guid id, Guid legId, string resolvedBy, string note, bool isOwner)
  {
    if (!isOwner)
      return Problem("owner_only", 403, "Only the owner can resolve a part that Airwallex paid after it had failed.");
    var reason = note?.Trim();
    if (string.IsNullOrWhiteSpace(resolvedBy) || (reason?.Length ?? 0) < HandPayCardCashOutNoteMin || reason!.Length > HandPayNoteMax)
      return Problem("resolve_note_required", 400, $"Resolving needs a reason of {HandPayCardCashOutNoteMin} to {HandPayNoteMax} characters.");
    var peek = await withdrawals.Get(id, null).NullToError(id.ToString());
    if (peek.IsFailure()) return peek.FailureOrDefault();
    var before = peek.Get().Principal.Legs.SingleOrDefault(l => l.Id == legId);
    if (before == null) return Problem("leg_not_found", 404, "This withdrawal has no such leg.");
    if (!IsParkedHeldPayNow(before))
      return Problem("not_paid_after_failure", 409, "This part is not parked as paid after failing: it needs no resolving here.");
    // never on trust: ONE fresh read must show the exact transfer PAID or FAILED (outside every lock)
    var proof = await payoutGateway.GetPayoutStatus(before.GetRequestId(), before.Payout?.ConfirmationNumber);
    if (proof.IsFailure()) return Problem("leg_unverified", 502, "Airwallex could not be read right now. Nothing was changed. Try again.");
    var sameTransfer = before.Payout?.ConfirmationNumber == null || proof.Get().ConfirmationNumber == before.Payout.ConfirmationNumber;
    var paid = proof.Get().Outcome == PayoutOutcome.Settled && sameTransfer;
    var failedAgain = proof.Get().Outcome == PayoutOutcome.Failed && sameTransfer;
    if (!paid && !failedAgain)
      return Problem("paid_not_confirmed", 409, "Airwallex shows this transfer neither paid nor failed right now. Nothing was changed.");
    return await AfterCommit(await Money<WithdrawalPrincipal>(async () =>
    {
      var read = await legsRepo.Lock(id).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.Get(); var p = w.Principal;
      var leg = p.Legs.SingleOrDefault(l => l.Id == legId);
      if (leg == null || !IsParkedHeldPayNow(leg) || leg.Payout?.ConfirmationNumber != before.Payout?.ConfirmationNumber)
        return Problem("not_paid_after_failure", 409, "This part is no longer parked as paid after failing. Reload and check it.");
      if (p.Complete != null || p.ReserveCollectedAt != null)
        return Problem("withdrawal_not_pending", 409, "This withdrawal already ended.");
      var now = Now;
      WithdrawalLeg next;
      string outcome;
      if (paid)
      {
        // CR1: a FAILED that landed after the proving read is stored on the parked leg (no gateway call under the lock): never complete over it
        // compared with what the owner's read started from: an OLD (redelivered) FAILED that was already stored must not block a proven PAID for ever
        if (leg.Payout!.GatewayStatus != before.Payout!.GatewayStatus || leg.Payout.GatewayCheckedAt != before.Payout.GatewayCheckedAt)
          return Problem("transfer_failed_after_proof", 409, "Airwallex reported this transfer FAILED after it was checked. Nothing was changed. Check it again.");
        // Airwallex paid it: the part is a paid part (the reserve is consumed once, by the normal rollup). Anything the admin paid by hand on
        // top is outside zinc's books: it is the owner's to recover, and the reason says so.
        next = leg with
        {
          Status = WithdrawalLegStatus.Completed, CompletedAt = now, PostSettlementFailure = false, HandHoldBy = null, HandHoldAt = null,
          Payout = leg.Payout! with { PostSettlementFailure = false, GatewayStatus = "PAID", GatewayCheckedAt = now, LastError = null },
        };
        outcome = "resolved";
      }
      else
      {
        // F5: PAID, then FAILED again. The fresh read says FAILED: the parking is lifted, the part is a held Failed part again (payable by hand)
        next = leg with
        {
          PostSettlementFailure = false,
          Payout = leg.Payout! with { PostSettlementFailure = false, GatewayStatus = "FAILED", GatewayCheckedAt = now,
            LastError = Clip("Airwallex reported this transfer paid and then FAILED again; an owner confirmed it failed and returned the part to be paid by hand.") },
        };
        outcome = "returned_to_payable";
      }
      var entry = LegEntry(w, leg, AdminAuditTypes.WithdrawalLegResolvePaidAfterFailure, outcome);
      var details = entry.Details.ToDictionary(x => x.Key, x => x.Value);
      details["transferId"] = leg.Payout!.ConfirmationNumber; details["heldBy"] = leg.HandHoldBy; details["gatewayRead"] = paid ? "PAID" : "FAILED";
      return await Audited(await SaveAndRollup(w, Replace(p.Legs, next)), entry with { Reason = reason, Details = details, Beneficiaries = LegBeneficiary(p, leg) });
    }));
  }

  public const int HandRefundReadsPerReconcile = 5;
  // F3: a hand refund can FAIL weeks after it was made, so the watch counts from when it was made with a long window
  public static readonly TimeSpan HandRefundWatchWindow = TimeSpan.FromDays(60);

  // an ended withdrawal still has a hand refund worth reading: open, or recently FAILED and not yet flagged
  private async Task<bool> HasWatchedHandRefund(Guid id, WithdrawalPrincipal principal)
  {
    var listed = await refunds.ListByWithdrawal(id);
    if (listed.IsFailure()) return false;
    var since = Now - HandRefundWatchWindow;
    return listed.Get().Any(f => f.RequestId.StartsWith(HandFragmentPrefix, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(f.AirwallexRefundId)
      && (f.Status == RefundFragmentStatus.Created || f.Status == RefundFragmentStatus.Failed && f.CreatedAt >= since
        && !HandRefundFinalForFlag(principal, f)));
  }

  // Round 7 (B2'): hand refunds are watched by REFUND IDENTITY. A Failed one is only final for a late flag when it IS the very refund that raised that flag
  // (the leg's Payout keeps its id); a DIFFERENT hand refund of a flagged part that settles later is still a second payment to find.
  private static bool HandRefundFinalForFlag(WithdrawalPrincipal principal, WithdrawalRefundFragment f) =>
    principal.Legs.SingleOrDefault(l => HandLegId(f.RequestId) == l.Id) is { LateSettledAt: not null } flagged
    && string.Equals(flagged.Payout?.ConfirmationNumber, f.AirwallexRefundId, StringComparison.Ordinal);

  // the leg a hand fragment belongs to: "hand-<legId N>" or "hand-<legId N>-<n>" after an earlier hand refund of it failed
  public static Guid? HandLegId(string requestId) =>
    requestId.StartsWith(HandFragmentPrefix, StringComparison.Ordinal) && requestId.Length >= HandFragmentPrefix.Length + 32
    && Guid.TryParseExact(requestId.Substring(HandFragmentPrefix.Length, 32), "N", out var id) ? id : null;

  // A hand refund (a card part refunded on the dashboard) is not settled for days. A FAILED webhook can be missed, and no
  // other path reads it: look at its still-open fragments here (ONE Airwallex GET each, at most HandRefundReadsPerReconcile).
  // FAILED -> FailHandRefund (the part is payable again, or parked for finance once the withdrawal ended); SETTLED -> the
  // fragment is completed. Never requires SETTLED at submit: card refunds take days.
  private async Task<Result<WithdrawalPrincipal?>> ReconcileHandRefunds(Guid id, WithdrawalPrincipal principal)
  {
    var listed = await refunds.ListByWithdrawal(id);
    if (listed.IsFailure()) return listed.FailureOrDefault();
    WithdrawalPrincipal? last = null;
    var since = Now - HandRefundWatchWindow;
    // open hand refunds (a missed FAILED), and recently FAILED ones whose SETTLED event was dropped (the part was paid another
    // way: a settle after that is a double payment, N3). Both bounded: GET only, at most HandRefundReadsPerReconcile per run.
    // round 3 (D): PERSISTENT least-recently-read-first order (never read = first, then oldest read, then open before failed, then a stable key); each
    // fragment taken is stamped, so every eligible one is reached within ceil(count / HandRefundReadsPerReconcile) runs however the list changes
    var candidates = listed.Get().Where(f => f.RequestId.StartsWith(HandFragmentPrefix, StringComparison.Ordinal)
      && !string.IsNullOrWhiteSpace(f.AirwallexRefundId)
      && (f.Status == RefundFragmentStatus.Created
        || f.Status == RefundFragmentStatus.Failed && f.CreatedAt >= since
          && !HandRefundFinalForFlag(principal, f))).ToList();
    var ordered = candidates.OrderBy(f => f.LateWatchCheckedAt != null).ThenBy(f => f.LateWatchCheckedAt)
      .ThenBy(f => f.Status != RefundFragmentStatus.Created).ThenBy(f => f.RequestId, StringComparer.Ordinal).Take(HandRefundReadsPerReconcile).ToList();
    var meter = Domain.Payment.WatchMetering.Current;
    // follow-up 3: a fragment is stamped only when its work was really DONE: the read, and the authoritative observation a settled / failed answer leads to (a
    // failed read still moves it to the back). A read or an observation the watch's budget gave up on (429) leaves the old stamp: it comes first next time.
    async Task StampDone(WithdrawalRefundFragment fragment)
    {
      var stamped = await refunds.MarkWatchChecked([fragment.Id], Now);
      if (stamped.IsFailure()) logger?.LogWarning(stamped.FailureOrDefault(), "Could not stamp the watch time on hand refund {RefundId} of withdrawal {WithdrawalId}", fragment.Id, id);
    }
    foreach (var fragment in ordered)
    {
      var read = await Metered(() => refundGateway.GetRefundStatus(fragment.AirwallexRefundId!));
      if (meter is { Deferred: true }) break;
      if (read.IsFailure()) { await StampDone(fragment); continue; }
      var status = read.Get();
      if (!string.Equals(status.ConfirmationNumber, fragment.AirwallexRefundId, StringComparison.Ordinal)) { await StampDone(fragment); continue; }
      if (fragment.Status == RefundFragmentStatus.Failed)
      {
        // a FAILED hand refund that SETTLED after all: the incident (LateHandRefund reads once more, outside every lock)
        if (status.Outcome == PayoutOutcome.Settled && HandLegId(fragment.RequestId) is { } failedLeg)
        {
          var late = await LateHandRefund(id, failedLeg, fragment.AirwallexRefundId!, status.AcquirerReferenceNumber);
          if (meter is { Deferred: true }) break;
          if (late.IsFailure() && late.FailureOrDefault() is not StalePayoutEventException) { await StampDone(fragment); return late.FailureOrDefault(); }
          if (late.IsSuccess()) last = late.Get();
        }
        await StampDone(fragment);
        continue;
      }
      if (status.Outcome == PayoutOutcome.Settled)
      {
        var done = await refunds.Update(fragment.Id, RefundFragmentStatus.Settled, fragment.AirwallexRefundId, Now, status.AcquirerReferenceNumber);
        if (done.IsFailure()) { await StampDone(fragment); return done.FailureOrDefault(); }
      }
      else if (status.Outcome == PayoutOutcome.Failed
        && HandLegId(fragment.RequestId) is { } legId)
      {
        var failed = await FailHandRefund(id, legId, fragment.AirwallexRefundId!, status.GatewayStatus);
        if (failed.IsFailure() && failed.FailureOrDefault() is not StalePayoutEventException) { await StampDone(fragment); return failed.FailureOrDefault(); }
        if (failed.IsSuccess()) last = failed.Get();
      }
      await StampDone(fragment);
    }
    return last;
  }

  private async Task<WithdrawalPiecesException?> ZincOwnsRefund(string? requestId)
  {
    if (string.IsNullOrWhiteSpace(requestId)) return null;
    if (WithdrawalLegRequestId.TryParse(requestId, out _, out _, out _) || requestId.Contains("-recon-", StringComparison.Ordinal)
      || requestId.StartsWith(HandFragmentPrefix, StringComparison.Ordinal))
      return Problem("refund_already_linked", 409, "zinc made this refund itself for a withdrawal. It cannot pay a part by hand.");
    var known = await refunds.GetByRequestId(requestId);
    // a failed lookup is NOT "not ours": refuse (nothing is saved yet, the admin retries)
    if (known.IsFailure()) return Problem("refund_unverified", 502, "zinc could not check whether it made this refund itself. Try again.");
    return known.Get() != null ? Problem("refund_already_linked", 409, "This refund already belongs to a withdrawal.") : null;
  }

  // null = this part may be taken by hand now. Pure over what the lock just read, so the same rule decides both
  // before and under the lock.
  private static WithdrawalPiecesException? StartRefusal(WithdrawalPrincipal p, WithdrawalLeg? leg, string adminId, DateTime now, bool isOwner = false)
  {
    if (leg == null) return Problem("leg_not_found", 404, "This withdrawal has no such leg.");
    if (p.Flow != WithdrawalFlow.Pieces) return Problem("pieces_required", 409, "This operation requires a pieces withdrawal.");
    if (leg.AbsorbedByFee || leg.Status is not (WithdrawalLegStatus.Pending or WithdrawalLegStatus.Processing or WithdrawalLegStatus.Failed))
      return Problem("leg_not_pending", 409, "This part is not waiting for payment (it may already be paid).");
    if (p.Complete != null || p.ReserveCollectedAt != null
      || p.Status.Status is WithdrawStatus.Completed or WithdrawStatus.Rejected or WithdrawStatus.Cancel)
      return Problem("withdrawal_not_pending", 409, "This withdrawal already ended.");
    if (p.Legs.Any(l => l.LateSettlementOpen)) return WithdrawalsFrozen();
    if (ClaimHeldByAnother(leg, adminId, isOwner) is { } held) return held;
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
    // An untouched Pending part (no attempt, nothing sent) is guarded by its OWN row under the lock: Approve claims every
    // non-held Pending part in one transaction, so this one was never sent whatever happened to its siblings (a sibling
    // sent, failed or paid does not make it unpayable: that was a dead end when the card rail had closed).
    if (HandPayTouched(leg))
      return Problem("approve_started", 409, "An approval of this part has started (or sent something). It can no longer be paid by hand.");
    return null;
  }

  // null = the holder may submit this part now (step 2). Rail rules never depend on state.
  private static WithdrawalPiecesException? SubmitRefusal(WithdrawalPrincipal p, WithdrawalLeg? leg, string via,
    string? note, string? refundId, HandPayment payment, string adminId, bool payNowCardMoney)
  {
    if (leg == null) return Problem("leg_not_found", 404, "This withdrawal has no such leg.");
    if (p.Flow != WithdrawalFlow.Pieces) return Problem("pieces_required", 409, "This operation requires a pieces withdrawal.");
    if (leg.Rail == WithdrawalLegRail.PayNow)
    {
      if (via is not (HandPaidVia.PayNow or HandPaidVia.Bank))
        return Problem("paid_via_invalid", 400, "A PayNow part is paid by hand with paynow or bank.");
      // a PayNow part funded by card money is a cash-out of card money, whatever rail the part is on
      if (payNowCardMoney && CashOutRefusal(payment.IsOwner, payment.AcknowledgeCardCashOut, note) is { } cashOut) return cashOut;
    }
    else if (via == HandPaidVia.CardManualRefund)
    {
      if (string.IsNullOrWhiteSpace(refundId))
        return Problem("refund_id_required", 409, "Enter the Airwallex refund id of the refund you made by hand.");
    }
    else
    {
      // card money paid out as cash: the stolen-card cash-out risk, owner only (never a plain admin)
      if (CashOutRefusal(payment.IsOwner, payment.AcknowledgeCardCashOut, note) is { } cashOut) return cashOut;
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
    // follow-up 2: an OWNER may record the receipt of a hold another admin took (the holder is away): audited as recorded for the holder
    if (leg.HandHoldBy != adminId && !payment.IsOwner)
      return Problem("hand_hold_held", 409, "Another admin holds this part to pay it by hand. Only that admin (or an owner) can release it first.");
    // round 4 (8): the method was decided at Start (its gates ran then): paying another way needs a release and a new Start
    if (MethodDiffers(leg.HandHoldPaidVia, via))
      return Problem("hand_hold_paid_via_differs", 409, $"This part was started to be paid by {leg.HandHoldPaidVia}. Release it first to pay another way.");
    if (leg.PostSettlementFailure || leg.Payout?.PostSettlementFailure == true)
      return Problem("leg_not_payable", 409, "This part needs finance to look at it first (it may have settled and failed afterwards).");
    return null;
  }

  // The one rule for card money paid out as cash (PayNow / bank / anything but a refund to the same card): OWNER only, the
  // acknowledgement (the red warning) and a typed reason; audited, and the part shows "Paid by hand". Used by this
  // endpoint and by the old mark-paid.
  internal static WithdrawalPiecesException? CashOutRefusal(bool isOwner, bool acknowledged, string? note)
  {
    if (!isOwner)
      return Problem("card_cash_out_owner_only", 403, "Only the owner can pay card money out by PayNow or bank. Refund the card by hand instead.");
    if (!acknowledged)
      return Problem("card_cash_out_ack_required", 409, "Tick the acknowledgement: this pays card money out as cash instead of refunding the card.");
    if ((note?.Trim().Length ?? 0) < HandPayCardCashOutNoteMin)
      return Problem("card_cash_out_note_required", 409, $"Write why (at least {HandPayCardCashOutNoteMin} characters) before paying card money out as cash.");
    return null;
  }

  private static bool IsCardCashOut(WithdrawalLeg leg, string via, bool payNowCardMoney) =>
    leg.Rail == WithdrawalLegRail.Card ? via != HandPaidVia.CardManualRefund : payNowCardMoney;

  private static WithdrawalPiecesException CardCashOutOwnerOnly() =>
    Problem("card_cash_out_owner_only", 403, "Only the owner can pay card money out by PayNow or bank. This PayNow part is funded by card money.");

  // Is this PayNow part paid out of CARD money? Any slice from a card lot (as quoted, or as the lot is classified NOW): that
  // money could have gone back to its card, so paying it as cash is the owner's call (this is the rule of Approve's
  // PayNowFunding, made strict). Read fresh every time, never from a stored flag.
  // N6: the submit uses the decision recorded in the hold at Start; an older hold without one is decided fresh.
  private async Task<Result<bool>> CardMoneyForSubmit(Withdrawal w, WithdrawalLeg? leg)
  {
    if (leg == null) return false;
    if (leg.HandHoldCardMoney is bool recorded) return recorded;
    return await CardMoneyOnPayNow(w, leg);
  }

  // FAILS CLOSED: when the wallet's pieces cannot be read the answer is "try again", never "not card money" (a plain admin
  // must not slip a cash-out of card money through a read error).
  private async Task<Result<bool>> CardMoneyOnPayNow(Withdrawal w, WithdrawalLeg leg)
  {
    if (leg.Rail != WithdrawalLegRail.PayNow) return false;
    if (leg.Slices.Any(s => s.Source == LotSource.Card)) return true;
    var snapshot = await piecesRepo.Load(w.Wallet.UserId);
    if (snapshot.IsFailure() || snapshot.Get() is not { } pieces)
      return Problem("card_money_unverified", 409, "zinc could not check whether this part is funded by card money. Nothing was changed. Try again.");
    var lots = pieces.Lots.ToDictionary(l => l.Id);
    return leg.Slices.Any(s => lots.TryGetValue(s.LotId, out var lot) && lot.Source == LotSource.Card);
  }

  // real money leaves the wallet for this part (a card refund made by hand and verified moves no new money)
  private static bool MoneyLeavesWallet(WithdrawalLeg leg, string? via) =>
    leg.Rail == WithdrawalLegRail.PayNow || via is HandPaidVia.PayNow or HandPaidVia.Bank;

  private static WithdrawalPiecesException PayByHandDisabled() =>
    Problem("pay_by_hand_disabled", 409, "Paying a part by hand is switched off on the server for now (App:PayByHand:Enabled). Ask the team to switch it on.");

  // The gateway proved a Processing part is NOT paid (FAILED / CANCELLED, or never sent): it becomes the Failed part it is
  // (its open refund fragment closed), so the existing Failed + held rules, incl. the late-settlement incident, cover it.
  private async Task<Result<WithdrawalLeg>> FailedForHand(WithdrawalLeg leg, DateTime now)
  {
    var refund = leg.Refund;
    if (leg.Rail == WithdrawalLegRail.Card && refund is { Status: RefundFragmentStatus.Created } stale)
    {
      var closed = await refunds.Update(stale.Id, RefundFragmentStatus.Failed, null, null, null);
      if (closed.IsFailure()) return closed.FailureOrDefault();
      refund = closed.Get() ?? stale with { Status = RefundFragmentStatus.Failed };
    }
    var payout = (leg.Payout ?? NewPayout(leg, Math.Max(leg.Attempt, 1), now)) with
    {
      ConfirmationNumber = leg.Payout?.ConfirmationNumber ?? refund?.AirwallexRefundId, GatewayStatus = "FAILED", GatewayCheckedAt = now,
      LastError = "Airwallex shows this part was never paid (failed, cancelled or never sent). Held to be paid by hand.",
    };
    return leg with { Status = WithdrawalLegStatus.Failed, Refund = refund, Payout = payout };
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
    && a.Payout?.ConfirmationNumber == b.Payout?.ConfirmationNumber && a.ManualClaimedBy == b.ManualClaimedBy
    // follow-up 1: the whole state of the attempt, not only its ids: the own refund (request, status, amount), the transfer status and the post-settlement flags
    && a.Refund?.RequestId == b.Refund?.RequestId && a.Refund?.Status == b.Refund?.Status && a.Refund?.Amount == b.Refund?.Amount
    && a.Payout?.GatewayStatus == b.Payout?.GatewayStatus && a.Payout?.PostSettlementFailure == b.Payout?.PostSettlementFailure
    && a.PostSettlementFailure == b.PostSettlementFailure && a.LateSettledAt == b.LateSettledAt;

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

  // Round 6 (B1): the Submit-time proof that the ORIGINAL attempt of an attempted part is dead. Null = proven (failed, or never sent). Anything else is an
  // EVIDENCE refusal: the hold is kept (the admin may already have paid cash) and the part is never recorded as paid.
  private async Task<Exception?> ProveOriginalAttemptDead(Guid id, string userId, WithdrawalLeg leg)
  {
    var evidence = new HandReadEvidence();
    var read = await ReadLegGateway(leg, evidence);
    if (read.IsFailure()) return read.FailureOrDefault();
    switch (read.Get())
    {
      case HandGatewayState.NotPaid: return null;
      case HandGatewayState.InFlight:
        return Problem("airwallex_in_flight", 409, "This part is still moving at Airwallex, so it may still be paid. Nothing was recorded.");
      case HandGatewayState.Paid:
      {
        // authoritative SETTLED: park it for finance (the late-settlement incident freezes the wallet), the hold stays
        if (leg.Rail == WithdrawalLegRail.PayNow)
        {
          var seen = await payoutGateway.GetPayoutStatus(leg.GetRequestId(), leg.Payout?.ConfirmationNumber);
          if (seen.IsSuccess() && seen.Get() is { Outcome: PayoutOutcome.Settled, ConfirmationNumber: { } paidId } && (leg.Payout?.ConfirmationNumber ?? paidId) == paidId)
          {
            var parked = await Revive(id, userId, leg, PayoutOutcome.Settled, seen.Get().GatewayStatus, null, null, paidId);
            if (parked.IsFailure()) return parked.FailureOrDefault();
          }
        }
        else
        {
          // round 7 (B1'): an UNBOUND original refund found SETTLED by the exact request listing is bound and parked exactly like the bound case
          var refundId = leg.Refund?.AirwallexRefundId ?? leg.Payout?.ConfirmationNumber;
          if (refundId == null && leg.Refund is { } unbound && evidence.Listed is { Outcome: PayoutOutcome.Settled } listedSettled)
          {
            // the evidence of the FIRST read (exact request key, same intent, same amount, real id): no second listing. Bound only while the fragment is still
            // this one and still unbound; the guarded observe below re-checks the attempt and re-reads the refund by its id.
            var current = await refunds.GetByRequestId(unbound.RequestId);
            if (current.IsFailure()) return current.FailureOrDefault();
            if (current.Get() is { } now && now.Id == unbound.Id && string.IsNullOrWhiteSpace(now.AirwallexRefundId))
            {
              var bound = await refunds.Update(unbound.Id, null, listedSettled.Id, null, listedSettled.AcquirerReferenceNumber);
              if (bound.IsFailure()) return bound.FailureOrDefault();
            }
            if (current.Get() is { } still && still.Id == unbound.Id && (string.IsNullOrWhiteSpace(still.AirwallexRefundId) || still.AirwallexRefundId == listedSettled.Id))
              refundId = listedSettled.Id;
          }
          if (refundId != null)
          {
            var parked = await ObserveRefund(id, leg.LegNo, leg.Attempt, refundId, PayoutOutcome.Settled, "SETTLED");
            if (parked.IsFailure() && parked.FailureOrDefault() is not StalePayoutEventException) return parked.FailureOrDefault();
          }
        }
        return Problem("airwallex_already_paid", 409, "Airwallex already paid this part. Nothing was recorded.");
      }
      default:
      {
        // not provable by the plain read (for example a refused create): the existing proof of a definitive failure decides
        var proven = await ProveFailure(leg);
        return proven.IsSuccess() ? null : Problem("leg_unverified", 502, "Airwallex could not confirm that the original attempt of this part failed. Nothing was recorded.");
      }
    }
  }

  private enum HandGatewayState { NotPaid, Paid, InFlight, Unknown }

  // Round 8: the exact, validated listing result of an UNBOUND original refund (id, intent, amount and outcome already checked), carried out of the first read
  // so the bind + the guarded observe use THAT evidence and never need a second listing (which may be briefly unavailable).
  private sealed class HandReadEvidence { public GatewayRefund? Listed { get; set; } }

  // ONE gateway read of a Processing leg's own transfer / refund. NotPaid = FAILED / CANCELLED, or nothing was ever
  // sent (no dispatch recorded, nothing at the gateway).
  private async Task<Result<HandGatewayState>> ReadLegGateway(WithdrawalLeg leg, HandReadEvidence? evidence = null)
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
    // round 7 (B1''): the same exact identity rule as ProveFailure: the listed refund must carry a real id and be on THIS payment intent for exactly the fragment's amount,
    // whatever its outcome. A mismatch proves nothing: unverified, and it never authorises a receipt.
    if (string.IsNullOrWhiteSpace(matches[0].Id) || matches[0].PaymentIntentId != fragment.PaymentIntentId || matches[0].Amount != fragment.Amount) return HandGatewayState.Unknown;
    if (evidence != null) evidence.Listed = matches[0];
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
