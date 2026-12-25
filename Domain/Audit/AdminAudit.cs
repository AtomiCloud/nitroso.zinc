using System.Globalization;
using CSharp_Result;

namespace Domain.Audit;

// The append-only trail of admin (and tin) money actions (owner decision !A162). One row per action,
// written by IAdminAuditLog.Record INSIDE the database transaction that performs the action: the row
// commits with the action or not at all. The table refuses UPDATE / DELETE / TRUNCATE at the database.
// Rows hold ids and amounts only: a PayNow beneficiary is stored as a keyed hash, never its name or phone.
public static class AdminAuditTypes
{
  // (1) wallet balance changes made by an admin
  public const string WalletAdminInflow = "wallet.admin_inflow";
  public const string WalletAdminOutflow = "wallet.admin_outflow";
  public const string WalletPromo = "wallet.promo";

  // (2) withdrawal decisions (legacy and pieces flows)
  public const string WithdrawalCreateForUser = "withdrawal.create_for_user";
  public const string WithdrawalApprove = "withdrawal.approve";
  public const string WithdrawalReject = "withdrawal.reject";
  public const string WithdrawalCancel = "withdrawal.cancel";
  public const string WithdrawalManualComplete = "withdrawal.manual_complete";
  public const string WithdrawalForceCompletePayout = "withdrawal.force_complete_payout";
  public const string WithdrawalRequeue = "withdrawal.requeue";
  // the legacy stuck-Pending proof: GET-only evidence that no earlier PayNow transfer is alive or paid
  public const string WithdrawalPayoutProvenRetired = "withdrawal.payout_proven_retired";
  public const string WithdrawalPayNowDetails = "withdrawal.paynow_details";
  public const string WithdrawalLegMarkPaid = "withdrawal.leg.mark_paid";
  // a PENDING leg of a pieces withdrawal paid by an admin outside Airwallex (PayNow / bank, or a card refund made by hand)
  public const string WithdrawalLegPaidByHand = "withdrawal.leg.paid_by_hand";
  public const string WithdrawalLegHandPayStarted = "withdrawal.leg.hand_pay_started";
  public const string WithdrawalLegHandPayReleased = "withdrawal.leg.hand_pay_released";
  public const string WithdrawalLegSwitchToPayNow = "withdrawal.leg.switch_to_paynow";
  public const string WithdrawalLegClaimManual = "withdrawal.leg.claim_manual";
  public const string WithdrawalLegReleaseManual = "withdrawal.leg.release_manual";
  public const string WithdrawalLegResolveLateSettlement = "withdrawal.leg.resolve_late_settlement";
  public const string WithdrawalLegResolvePaidAfterFailure = "withdrawal.leg.resolve_paid_after_failure";
  // a PayNow part completed BY HAND whose Airwallex transfer was PAID afterwards (found by the watch / a PAID event): the customer was paid twice
  public const string WithdrawalLegPaidAfterHandPayment = "withdrawal.leg.paid_after_hand_payment";
  // a card part's refund made by hand AND the refund zinc sent for it both settled: the customer was paid twice
  public const string WithdrawalLegBothRefundsSettled = "withdrawal.leg.both_refunds_settled";
  // the refund an owner resolved past ("no refund exists") turned up at Airwallex FAILED: the customer was not paid twice. The saved fragment is not an
  // audit record, so this row says it (one per refund, written in the same transaction as the fragment update)
  public const string WithdrawalLegRefundFoundAfterOverride = "withdrawal.leg.refund_found_after_override";
  public const string WithdrawalRefundAttach = "withdrawal.refund_reconcile_attach";
  // legacy card withdrawal whose refunds the card refused: zinc returned the reserve (actor: system for a
  // webhook, else the admin / tin whose reconcile proved it), and each proven refusal recorded (auto or owner)
  public const string WithdrawalRefundRejectedByCard = "withdrawal.refund_rejected_by_card";
  public const string WithdrawalCardRefundRefusal = "withdrawal.card_refund_refusal";
  // D1: a classic withdrawal created while pieces are ON, because the wallet's pieces could not be built
  // exactly (the customer is never locked out). Recorded for every actor, the customer included.
  public const string WithdrawalPiecesFallback = "withdrawal.pieces_fallback";

  // (3) fees, withdrawal settings, funding losses and admin payment repairs
  public const string FeeAdd = "fee.add";
  public const string FeeCancel = "fee.cancel";
  public const string WithdrawalSettingsCreate = "withdrawal_settings.create";
  public const string FundingLossResolve = "funding_loss.resolve";
  public const string PaymentResyncRestore = "payment.resync_restore";
  public const string PaymentMethodBackfill = "payment.method_backfill";
  // an admin re-reading one deposit's intent at the gateway (POST admin/payments/{id}/sync): credits it
  // through the webhook's own path when the intent SUCCEEDED but its webhook never arrived
  public const string PaymentSync = "payment.sync";
  // the automatic reconcile worker stopped watching an open deposit / in-flight payout after GiveUpAfterHours:
  // nothing moved, a human should look (actor: system)
  public const string ReconcileGaveUp = "reconcile.gave_up";
  // a withdrawal money email whose send outcome is unknown (a pod died between the claim and the send, or the mail
  // server timed out after the message may have gone): never resent automatically, a human should check (actor: system)
  public const string WithdrawalEmailUncertain = "withdrawal.email_uncertain";
  // a withdrawal money email that could not be delivered in the whole retry window (actor: system)
  public const string WithdrawalEmailGaveUp = "withdrawal.email_gave_up";
  public const string WalletPiecesBackfill = "wallet.pieces_backfill";

  // (4) booking money actions an admin or tin performs (the owner's own self-service is not recorded)
  public const string BookingRefund = "booking.refund";
  public const string BookingComplete = "booking.complete";
  public const string BookingCompleteNoCollect = "booking.complete_no_collect";
  public const string BookingRevert = "booking.revert";
  public const string BookingDuplicate = "booking.duplicate";
  public const string BookingRecoveryExpire = "booking.recovery_expire";
  public const string BookingCancel = "booking.cancel";
  // an admin refunded a booking in manual intervention WITHOUT a fresh "KTMB has no ticket" answer (reason required)
  public const string BookingCancelOverride = "booking.cancel_override";
  // KTMB turned out to hold a live ticket for a booking that was already refunded: give the ticket back at KTMB
  public const string BookingTicketAfterRefund = "booking.ticket_after_refund";
  public const string BookingTerminate = "booking.terminate";
  public const string BookingPurchase = "booking.purchase";
  public const string BookingPrioritize = "booking.prioritize";

  // (5) pricing configuration: what every later customer is charged
  public const string PricingCostCreate = "pricing.cost.create";
  public const string PricingCostPolicyCreate = "pricing.cost_policy.create";
  public const string PricingCostPolicyUpdate = "pricing.cost_policy.update";
  public const string PricingCostPolicyDelete = "pricing.cost_policy.delete";
  public const string PricingDiscountCreate = "pricing.discount.create";
  public const string PricingDiscountUpdate = "pricing.discount.update";
  public const string PricingDiscountDelete = "pricing.discount.delete";
  public const string PricingPrioritySettings = "pricing.priority_settings.set";
  public const string PricingPriorityAccessAdd = "pricing.priority_access.add";
  public const string PricingPriorityAccessRemove = "pricing.priority_access.remove";
  public const string PricingKtmbCost = "pricing.ktmb_cost.set";
  public const string PricingKtmbFx = "pricing.ktmb_fx.set";
  // admin-granted roles feed discount and priority targeting
  public const string PricingExtraRoleGrant = "pricing.extra_role.grant";
  public const string PricingExtraRoleRemove = "pricing.extra_role.remove";

  // (6) staff role management inside zinc (!A174): an owner granting / revoking admin or owner
  public const string RoleGrant = "role.grant";
  public const string RoleRevoke = "role.revoke";

  // (7) the owner choosing which wallets the cash float leaves out
  public const string CashFloatExclude = "cash_float.exclude";
  public const string CashFloatInclude = "cash_float.include";

  // (8) the pause buttons: an admin or owner pausing / resuming new top-ups or new customer bookings
  public const string ServiceDepositsPaused = "service.deposits_paused";
  public const string ServiceDepositsResumed = "service.deposits_resumed";
  public const string ServiceBookingsPaused = "service.bookings_paused";
  public const string ServiceBookingsResumed = "service.bookings_resumed";
}

public static class AdminAuditDirections
{
  public const string Credit = "credit";
  public const string Debit = "debit";
  public const string None = "none";
}

public static class AdminAuditActorKinds
{
  public const string Admin = "admin";
  public const string Tin = "tin";
  public const string User = "user";
  public const string System = "system";
}

// Transient: hashed by the recorder (keyed HMAC), never persisted as is.
public record PayNowBeneficiary(string? Name, string? Phone);

public record AdminAuditEntry
{
  public required string Type { get; init; }
  public string Outcome { get; init; } = "applied";
  public Guid? WalletId { get; init; }
  public string? UserId { get; init; }
  public Guid? WithdrawalId { get; init; }
  public Guid? LegId { get; init; }
  public Guid? LedgerTransactionId { get; init; }
  // the other row the action acted on (fee event, settings row, funding loss, payment, refund fragment)
  public Guid? SubjectId { get; init; }
  public string? SubjectKind { get; init; }
  public decimal? Amount { get; init; }
  public decimal? Fee { get; init; }
  public string Direction { get; init; } = AdminAuditDirections.None;
  // the admin's own reason / note for the action
  public string? Reason { get; init; }
  public IReadOnlyList<PayNowBeneficiary> Beneficiaries { get; init; } = [];
  // ids, amounts and enum words only (a card brand is one) — never a name, phone, email, card last4 or fingerprint
  public IReadOnlyDictionary<string, string?> Details { get; init; } = new Dictionary<string, string?>();
  // a self-service call (the owning user cancelling, or editing their own PayNow details) is not an
  // admin action: recorded only when the caller is an admin or tin
  public bool StaffOnly { get; init; }
  // the owner of the money: a staff member acting on their OWN wallet is self-service too (not recorded)
  public string? SelfServiceUserId { get; init; }

  public static string Money(decimal value) => value.ToString("0.00######", CultureInfo.InvariantCulture);
}

public record AdminAuditEvent
{
  public required Guid Id { get; init; }
  public required long Seq { get; init; }
  public required DateTime OccurredAt { get; init; }
  public required string ActorId { get; init; }
  public required string ActorKind { get; init; }
  public required string Type { get; init; }
  public required string Outcome { get; init; }
  public Guid? WalletId { get; init; }
  public string? UserId { get; init; }
  public Guid? WithdrawalId { get; init; }
  public Guid? LegId { get; init; }
  public Guid? LedgerTransactionId { get; init; }
  public Guid? SubjectId { get; init; }
  public string? SubjectKind { get; init; }
  public decimal? Amount { get; init; }
  public decimal? Fee { get; init; }
  public required string Direction { get; init; }
  public string? Reason { get; init; }
  public string? BeneficiaryHash { get; init; }
  public required IReadOnlyDictionary<string, string?> Details { get; init; }
}

public record AdminAuditQuery
{
  public Guid? WalletId { get; init; }
  public Guid? WithdrawalId { get; init; }
  public string? ActorId { get; init; }
  // exact event types to keep (OR within the list, AND with the other filters); null / empty = every type
  public IReadOnlyList<string>? Types { get; init; }
  public DateTime? From { get; init; }
  public DateTime? To { get; init; }
  // the previous page's NextCursor (exclusive), newest first
  public long? Cursor { get; init; }
  public int Limit { get; init; } = 50;
}

public record AdminAuditPage(IReadOnlyList<AdminAuditEvent> Items, long? NextCursor);

public interface IAdminAuditLog
{
  // Writes one row in the CURRENT database transaction. Fails (and so rolls the action back) when no
  // transaction is open: an audited action can never commit without its row.
  Task<Result<Unit>> Record(AdminAuditEntry entry);

  Task<Result<AdminAuditPage>> Search(AdminAuditQuery query, CancellationToken ct = default);
}

public static class AdminAuditExtensions
{
  // null log (tests that do not wire it) records nothing
  public static Task<Result<Unit>> RecordOrSkip(this IAdminAuditLog? log, AdminAuditEntry entry) =>
    log == null ? Task.FromResult<Result<Unit>>(new Unit()) : log.Record(entry);

  // records, then passes the action's own result through (a failed record fails the action)
  public static async Task<Result<T>> Audited<T>(this IAdminAuditLog? log, Result<T> result, Func<T, AdminAuditEntry?> entry)
  {
    if (log == null || result.IsFailure()) return result;
    var e = entry(result.Get());
    if (e == null) return result;
    var recorded = await log.Record(e);
    return recorded.IsFailure() ? recorded.FailureOrDefault()! : result;
  }
}

public static class AdminAuditPass
{
  // records, then hands the value on; a failed record fails (and so rolls back) the action
  public static async Task<Result<T>> Pass<T>(this IAdminAuditLog? log, T value, AdminAuditEntry entry)
  {
    var r = await log.RecordOrSkip(entry);
    if (r.IsFailure()) return r.FailureOrDefault()!;
    return value;
  }

  // details["legDetail"] of a pieces approve: where each sent leg's money goes, in the order of details["legs"].
  // One entry per leg joined by ';', eight '|'-separated fields each (';' and '|' never occur inside a field):
  //   legNo|rail|cardBrand|paymentId|topUpAt|gross|fee|net
  // rail is Card / PayNow; topUpAt is the leg's oldest top-up, ISO 8601 UTC whole seconds; money as in "legs".
  // An unknown field is empty. cardBrand and paymentId (the payment the leg refunds) are always empty on a PayNow
  // leg. Never here: the card's last4 (read it from the withdrawal's own legs) and the PayNow beneficiary (it
  // stays the entry's keyed hash).
  public static string LegDetail(IEnumerable<Domain.Withdrawal.WithdrawalLeg> legs) =>
    string.Join(";", legs.Select(l =>
    {
      var card = l.Rail == Domain.Withdrawal.WithdrawalLegRail.Card;
      DateTime? topUpAt = l.Slices.Count == 0 ? null : l.Slices.Min(s => s.PieceCreatedAt);
      return string.Join("|",
        l.LegNo.ToString(CultureInfo.InvariantCulture), l.Rail,
        card ? (l.Card?.Brand ?? "").Replace('|', ' ').Replace(';', ' ').Trim() : "",
        card ? l.Slices.FirstOrDefault()?.PaymentId : null,
        topUpAt?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        AdminAuditEntry.Money(l.Gross), AdminAuditEntry.Money(l.Fee), AdminAuditEntry.Money(l.Net));
    }));

  // the common fields of a withdrawal decision: ids, the requested amount, method and flow (no PII)
  public static AdminAuditEntry ForWithdrawal(Domain.Withdrawal.Withdrawal w, string type, string outcome,
    IReadOnlyDictionary<string, string?>? extra = null)
  {
    var details = new Dictionary<string, string?>
    {
      ["method"] = w.Principal.Record.Method.ToString(),
      ["flow"] = w.Principal.Flow.ToString(),
      ["statusBefore"] = w.Principal.Status.Status.ToString(),
    };
    if (w.Principal.Payout is { } payout) details["attempt"] = payout.Attempt.ToString(CultureInfo.InvariantCulture);
    foreach (var (k, v) in extra ?? new Dictionary<string, string?>()) details[k] = v;
    return new AdminAuditEntry
    {
      Type = type, Outcome = outcome, WithdrawalId = w.Principal.Id, WalletId = w.Wallet.Id, UserId = w.Wallet.UserId,
      Amount = w.Principal.Record.Amount, Details = details,
    };
  }
}
