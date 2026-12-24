using System.Security.Cryptography;
using System.Text;
using App.Error.Common;
using App.Error.V1;
using App.Utility;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Withdrawal;

namespace App.Modules.Payments.Airwallex;

public partial class AirwallexWebhookService(
  IPaymentService paymentService,
  IWithdrawalService withdrawalService,
  AirwallexEventAdapter adapter,
  AirwallexHmacCalculator airwallexHmacCalculator,
  ILogger<AirwallexWebhookService> logger,
  IServiceScopeFactory? scopeFactory = null,
  IWithdrawalLegService? legService = null,
  IPaymentMethodLookup? methodLookup = null,
  IWebhookEventStore? eventStore = null,
  IWithdrawalRefundRepository? refundRepo = null,
  IRefundGateway? refundGateway = null,
  IFundingLossRepository? fundingLoss = null
)
{
  public Task<Result<Unit>> ProcessEvent(
    AirwallexEvent evt,
    string timestamp,
    string payload,
    string signature
  )
  {
    return airwallexHmacCalculator
      .Compute(timestamp, payload)
      .ToAsyncResult()
      .Then(x =>
        SignatureMatches(x, signature)
          ? new Unit().ToResult()
          // Never echo the computed digest (or the supplied one): returning
          // the expected HMAC lets anyone forge a valid signature for any
          // payload by sending it once with a wrong signature.
          : new Unauthorized("Incorrect Signature", [], []).ToException()
      )
      .ThenAwait(_ => this.Dispatch(evt, payload));
  }

  // Verified event -> handler. A refund event first has its refund identity
  // checked against our fragment (see VerifyRefundBinding).
  private async Task<Result<Unit>> Dispatch(AirwallexEvent evt, string payload)
  {
    if (AirwallexEventAdapter.IsRefundEvent(evt))
    {
      var verdict = await this.VerifyRefundBinding(evt);
      if (verdict != null)
        return verdict.Value;
    }
    return AirwallexEventAdapter.IsRefundEvent(evt)
      && WithdrawalLegRequestId.TryParse(evt.Data.Payload.RequestId, out var withdrawalId, out var legNo, out var attempt)
      ? await this.ProcessCardLeg(evt, withdrawalId, legNo, attempt)
      : AirwallexEventAdapter.IsTransferEvent(evt) ? await this.ProcessTransfer(evt, payload)
      : AirwallexEventAdapter.IsRefundEvent(evt) ? await this.ProcessRefund(evt)
      : IsDisputeEvent(evt) ? await this.ProcessDispute(evt)
      : await this.ProcessPayment(evt);
  }

  // Bind canonical leg keys before the legacy adapters: an L-key must never
  // be acknowledged as a foreign transfer or handled as a legacy refund.
  private async Task<Result<Unit>> ProcessCardLeg(AirwallexEvent evt, Guid id, int legNo, int attempt)
  {
    if (legService == null) return new InvalidOperationException("Withdrawal leg handling is unavailable; retry this event.");
    var parsed = adapter.ProcessRefundEvent(evt);
    var outcome = parsed.Outcome == TransferOutcome.Settled ? PayoutOutcome.Settled
      : parsed.Outcome == TransferOutcome.Failed ? PayoutOutcome.Failed : PayoutOutcome.InFlight;
    var result = await legService.ObserveRefund(id, legNo, attempt, parsed.RefundId,
      outcome, evt.Data.Payload.Status, parsed.AcquirerReferenceNumber);
    return result.IsFailure() && result.FailureOrDefault() is not StalePayoutEventException
      ? result.FailureOrDefault() : new Unit();
  }

  // Constant-time compare of the hex digests; empty never matches.
  public static bool SignatureMatches(string expected, string? supplied)
  {
    if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(supplied))
      return false;
    return CryptographicOperations.FixedTimeEquals(
      Encoding.UTF8.GetBytes(expected),
      Encoding.UTF8.GetBytes(supplied.Trim().ToLowerInvariant())
    );
  }

  // Deposits: payment_intent.* events resolve a Payment
  private async Task<Result<Unit>> ProcessPayment(AirwallexEvent evt)
  {
    // not ours (the other environment shares the Airwallex account; any intent zinc creates carries its
    // Payment id as request_id): acknowledge, or Airwallex redelivers it for days
    if (!Guid.TryParse(evt.Data.Payload.RequestId, out var requestGuid))
    {
      logger.LogDebug("Acknowledging Airwallex payment event '{Name}' (event '{EventId}'): request id is not one of ours", evt.Name, evt.Id);
      return new Unit();
    }
    // checked first (before any method lookup or credit transaction): no Payment with that id = not ours
    var known = await paymentService.GetById(requestGuid);
    if (known.IsFailure())
      return known.FailureOrDefault();
    if (known.Get() == null)
    {
      logger.LogDebug("Acknowledging Airwallex payment event '{Name}' (event '{EventId}'): no Payment '{PaymentId}' here", evt.Name, evt.Id, requestGuid);
      return new Unit();
    }
    var (guid, record, complete) = adapter.ProcessEvent(evt);
    // the method must be known BEFORE the credit: it decides the Deposit
    // piece's lot source
    if (complete && record.Method is null)
      record = await this.WithLookedUpMethod(evt, guid, record);
    return await (complete
      ? paymentService.CompleteById(guid, record).Then(_ => new Unit(), Errors.MapNone)
      : paymentService.UpdateById(guid, record).Then(_ => new Unit(), Errors.MapNone));
  }

  // The event carried no usable latest_payment_attempt: ONE extra GET of the
  // intent. Never blocks the credit: any failure is logged and the payment is
  // credited with Method null, left for the payment-method backfill.
  private async Task<PaymentRecord> WithLookedUpMethod(
    AirwallexEvent evt,
    Guid paymentId,
    PaymentRecord record
  )
  {
    var intentId = evt.Data.Payload.Id;
    if (methodLookup is null || string.IsNullOrWhiteSpace(intentId))
      return record;
    try
    {
      var method = await methodLookup.ForIntent(intentId);
      if (method is not null)
        return record.WithMethod(method);
      logger.LogWarning(
        "Payment '{PaymentId}' (intent '{IntentId}') is being credited without a payment method: the lookup found none; the payment-method backfill will fill it",
        paymentId,
        intentId
      );
    }
    catch (Exception e)
    {
      logger.LogWarning(
        "Payment '{PaymentId}' (intent '{IntentId}') is being credited without a payment method: the lookup failed ({ErrorType}); the payment-method backfill will fill it",
        paymentId,
        intentId,
        e.GetType().Name
      );
    }
    return record;
  }

  // Payouts: payout.transfer.* / transfer.* events are a POKE. The body is
  // never trusted for money: it is only mined (best effort, see
  // PayoutPokeBody) for a hint of WHICH withdrawal to re-check, and the
  // settle/fail decision comes only from WithdrawalService.Reconcile, which
  // GETs the transfer from the gateway.
  //
  //   funding events (*.funding.*)         -> acknowledge + log, nothing else
  //   request_id is ours ({id}-{n} or      -> reconcile that withdrawal
  //     {id}-L{leg}-{n})
  //   transfer id matches a payout         -> reconcile that withdrawal
  //   request_id present but not ours and  -> a transfer we did not mint
  //     transfer id matches nothing           (hand-made in the dashboard):
  //                                           acknowledge and ignore
  //   no usable ids at all (unknown        -> reconcile ALL open PayNow
  //     layout)                               payouts, oldest first, <= 50
  //
  // 2xx always, except when our own DB/infra failed in a way a redelivery
  // could fix (then the failure is returned and the controller answers 5xx).
  // A gateway GET failure is logged and acknowledged: the 6-hourly tin sweep
  // is the safety net. Pokes never count inconclusive lookups (never park).
  public const int MaxSweepPerPoke = 50;

  // The reconcile-all sweep runs inside the webhook request, so it is time
  // boxed: no NEW lookup is started once the budget is spent (the first one
  // always runs). The rest is picked up by the next poke (least recently
  // checked first) and the 6-hourly tin sweep.
  public TimeSpan SweepBudget { get; init; } = TimeSpan.FromSeconds(8);

  private async Task<Result<Unit>> ProcessTransfer(AirwallexEvent evt, string payload)
  {
    var body = PayoutPokeBody.Parse(payload);
    // key paths only — never values (amounts, names, phone numbers, account
    // details) — so we learn the real payload layout safely
    logger.LogInformation(
      "Airwallex payout event '{Name}' (event '{EventId}') body key paths: {KeyPaths}",
      evt.Name,
      evt.Id,
      string.Join(",", body.KeyPaths)
    );

    if (PayoutPokeBody.IsFundingEvent(evt.Name))
    {
      logger.LogInformation(
        "Acknowledging Airwallex payout funding event '{Name}' (event '{EventId}'): funding events do not move our withdrawals",
        evt.Name,
        evt.Id
      );
      return new Unit();
    }

    // Every hint is re-checked, not just the first: the distinct withdrawals
    // named by our-shaped request-id candidates AND those whose payout carries
    // a candidate transfer id (bounded: 8 candidates per key). An early
    // generic hint that merely names some other withdrawal must not hide the
    // real one, and each withdrawal is decided by its own gateway GET anyway.
    var targets = new List<(Guid Id, string Hint)>();
    foreach (
      var byRequest in body
        .RequestIds.Select(PayoutPokeBody.ParseOurWithdrawalId)
        .Where(x => x != null)
        .Distinct()
    )
      targets.Add((byRequest!.Value, "request id"));

    foreach (var transferId in body.TransferIds)
    {
      var found = await withdrawalService.FindIdByTransferId(transferId);
      if (found.IsFailure())
      {
        logger.LogError(
          "Could not look up the withdrawal for payout event '{Name}' (event '{EventId}') ({Failure}); failing so the gateway redelivers",
          evt.Name,
          evt.Id,
          found.FailureOrDefault().GetType().Name
        );
        return new PayoutPokeInfraException(found.FailureOrDefault().GetType().Name);
      }
      var withdrawalId = found.SuccessOrDefault();
      if (withdrawalId != null && targets.All(t => t.Id != withdrawalId.Value))
        targets.Add((withdrawalId.Value, "transfer id"));
    }

    var anyHandled = false;
    Result<Unit> firstFailure = new Unit();
    foreach (var (targetId, hint) in targets)
    {
      var (outcome, handled) = await PokeOneInOwnScope(evt, targetId, hint);
      anyHandled |= handled;
      if (outcome.IsFailure() && firstFailure.IsSuccess())
        firstFailure = outcome;
    }
    if (firstFailure.IsFailure() || anyHandled)
      return firstFailure;

    // A request id in the documented payout field that is not ours (and whose
    // transfer id matches nothing of ours) is a transfer we did not mint:
    // nothing to re-check. A request_id found only by the generic search
    // proves nothing about ownership, so that case falls through to the sweep.
    if (body.ReliableRequestId != null)
    {
      // usually the other environment's payout (shared Airwallex account)
      logger.LogDebug(
        "Ignoring Airwallex payout event '{Name}' (event '{EventId}'): request id is not one of ours and the transfer id matches no payout",
        evt.Name,
        evt.Id
      );
      return new Unit();
    }

    // Unknown layout / nothing to go on: re-check every open PayNow payout
    return await PokeAllOpen(evt);
  }

  private async Task<Result<Unit>> PokeAllOpen(AirwallexEvent evt)
  {
    var open = await withdrawalService.OpenPayoutIds(MaxSweepPerPoke);
    if (open.IsFailure())
    {
      logger.LogError(
        "Could not list open payouts for payout event '{Name}' (event '{EventId}') ({Failure}); failing so the gateway redelivers",
        evt.Name,
        evt.Id,
        open.FailureOrDefault().GetType().Name
      );
      return new PayoutPokeInfraException(open.FailureOrDefault().GetType().Name);
    }
    var ids = open.SuccessOrDefault();
    logger.LogInformation(
      "Airwallex payout event '{Name}' (event '{EventId}') carried no usable ids: re-checking up to {Count} open PayNow payout(s)",
      evt.Name,
      evt.Id,
      ids.Count
    );
    // Sequential. Each withdrawal gets its OWN DI scope (so its own EF
    // context): a failed settlement must never leave tracked entity state
    // behind that a later withdrawal's SaveChanges could flush. One failing
    // withdrawal must not starve the rest, so keep going and surface the
    // first infra failure at the end.
    Exception? infraFailure = null;
    var clock = global::System.Diagnostics.Stopwatch.StartNew();
    for (var i = 0; i < ids.Count; i++)
    {
      if (i > 0 && clock.Elapsed >= SweepBudget)
      {
        logger.LogWarning(
          "Airwallex payout sweep for event '{EventId}' stopped after {Done} of {Total}: time budget spent; the next poke / tin sweep continues",
          evt.Id,
          i,
          ids.Count
        );
        break;
      }
      var (r, _) = await PokeOneInOwnScope(evt, ids[i], "open payout sweep", openPayoutSweep: true);
      if (r.IsFailure())
        infraFailure ??= r.FailureOrDefault();
    }
    return infraFailure != null ? infraFailure : new Unit();
  }

  // Each re-check gets its OWN DI scope (so its own EF context and change
  // tracker): a failed settlement must never leave tracked entity state
  // behind that a later withdrawal's SaveChanges could flush.
  private async Task<(Result<Unit> Outcome, bool Handled)> PokeOneInOwnScope(
    AirwallexEvent evt,
    Guid withdrawalId,
    string hint,
    bool openPayoutSweep = false
  )
  {
    if (scopeFactory == null)
      return await PokeOne(withdrawalService, evt, withdrawalId, hint, openPayoutSweep);
    using var scope = scopeFactory.CreateScope();
    return await PokeOne(
      scope.ServiceProvider.GetRequiredService<IWithdrawalService>(),
      evt,
      withdrawalId,
      hint,
      openPayoutSweep
    );
  }

  // Re-check one withdrawal from the gateway. Returns success for anything
  // that is a final answer (settled, failed, still in flight, stale, not
  // ours, gateway lookup failed — Reconcile itself absorbs gateway GET
  // failures without writing anything) and a failure only for our own
  // DB/infra trouble, which a redelivery could fix. Failures are logged by
  // TYPE only: their messages can carry gateway response bodies or row data.
  // Handled = the withdrawal was actually re-checked (false: not found /
  // not reconcilable / stale, so the caller may try another hint)
  private async Task<(Result<Unit> Outcome, bool Handled)> PokeOne(
    IWithdrawalService service,
    AirwallexEvent evt,
    Guid withdrawalId,
    string hint,
    bool openPayoutSweep = false
  )
  {
    Result<WithdrawalPrincipal> result;
    try
    {
      // countInconclusive: false => a poke can never advance the strike
      // counter or park a withdrawal
      result = await service.Reconcile(withdrawalId, countInconclusive: false, openPayoutSweep: openPayoutSweep);
    }
    catch (Exception e)
    {
      result = e;
    }

    if (result.IsSuccess())
    {
      logger.LogInformation(
        "Airwallex payout event '{Name}' (event '{EventId}', matched by {Hint}) re-checked Withdrawal '{WithdrawalId}': now {Status}",
        evt.Name,
        evt.Id,
        hint,
        withdrawalId,
        result.SuccessOrDefault().Status.Status
      );
      return (new Unit(), true);
    }

    var failure = result.FailureOrDefault();
    if (failure is NotFoundException)
    {
      // not ours (the other environment shares the Airwallex account)
      logger.LogDebug("Acknowledging Airwallex payout event '{Name}' (event '{EventId}'): no Withdrawal '{WithdrawalId}' here", evt.Name, evt.Id, withdrawalId);
      return (new Unit(), false);
    }
    if (failure is StalePayoutEventException or InvalidWithdrawalOperationException)
    {
      // not reconcilable (not found, not a PayNow payout in a reconcilable
      // state, superseded attempt): acknowledge or the gateway redelivers
      // forever
      logger.LogWarning(
        "Ignoring Airwallex payout event '{Name}' (event '{EventId}') for Withdrawal '{WithdrawalId}': {Reason}",
        evt.Name,
        evt.Id,
        withdrawalId,
        failure.GetType().Name
      );
      return (new Unit(), false);
    }

    logger.LogError(
      "Failed re-checking Withdrawal '{WithdrawalId}' for payout event '{Name}' (event '{EventId}') ({Failure}); failing so the gateway redelivers",
      withdrawalId,
      evt.Name,
      evt.Id,
      failure.GetType().Name
    );
    // our own failure, whatever its type: it must surface as a 5xx so the
    // gateway redelivers (domain problems such as an inconsistent reserve
    // would otherwise be mapped to a 4xx by the generic API error mapper)
    return (new PayoutPokeInfraException(failure.GetType().Name), false);
  }

  // Card refunds: refund.* events resolve a fragment of a card-refund
  // Withdrawal (settled fragments may complete the withdrawal; a failed
  // fragment parks it for a human)
  private async Task<Result<Unit>> ProcessRefund(AirwallexEvent evt)
  {
    var (withdrawalId, requestId, refundId, attempt, outcome, arn) = adapter.ProcessRefundEvent(
      evt
    );
    logger.LogInformation(
      "Airwallex refund event '{Name}' for Withdrawal '{WithdrawalId}' (refund '{RefundId}', request '{RequestId}', attempt {Attempt}): {Outcome}",
      evt.Name,
      withdrawalId,
      refundId,
      requestId,
      attempt,
      outcome
    );

    // a refund we did not mint (e.g. issued by hand on the Airwallex
    // dashboard): the deposit lost that money outside zinc's books. Record it
    // and freeze the wallet behind it (review #3); never ignore it.
    if (withdrawalId == null)
      return await this.HandAttachedRefund(evt) ?? await this.RecordFundingLoss(evt, FundingLossKind.Refund, refundId);

    var result = await (
      outcome switch
      {
        TransferOutcome.Settled => withdrawalService
          .SettleRefundFragment(withdrawalId.Value, requestId, refundId, attempt, arn)
          .Then(_ => new Unit(), Errors.MapNone),
        TransferOutcome.Failed => withdrawalService
          .FailRefundFragment(
            withdrawalId.Value,
            requestId,
            refundId,
            $"Airwallex refund '{refundId}' ended as '{evt.Name}'",
            attempt
          )
          .Then(_ => new Unit(), Errors.MapNone),
        // RECEIVED / ACCEPTED: record the progress for the admin page;
        // settlement decides later
        _ => RecordProgress(withdrawalId.Value, requestId, refundId, RefundEventStatus(evt), arn),
      }
    );

    if (result.IsFailure() && result.FailureOrDefault() is StalePayoutEventException stale)
    {
      logger.LogWarning(
        stale,
        "Ignoring stale Airwallex refund event '{Name}' ('{EventId}') for Withdrawal '{WithdrawalId}'",
        evt.Name,
        evt.Id,
        withdrawalId
      );
      return new Unit();
    }
    return result;
  }

  // A refund an admin made by hand and then attached to a withdrawal leg (pay by hand) is that leg's OWN refund: its
  // fragment already holds the refund id (request id "hand-<legId>"), so it is not a loss and never freezes the
  // wallet. Null = not such a refund (the caller records it as a funding loss). A FAILED event is never taken
  // here: the part is parked as a post-settlement failure (the card was not paid), and a visible, non-freezing row
  // is recorded as well.
  private async Task<Result<Unit>?> HandAttachedRefund(AirwallexEvent evt)
  {
    if (refundRepo == null) return null;
    var parsed = adapter.ProcessRefundEvent(evt);
    if (string.IsNullOrWhiteSpace(parsed.RefundId)) return null;
    var attached = await refundRepo.ListByAirwallexRefundIds([parsed.RefundId]);
    if (attached.IsFailure())
      return new PayoutPokeInfraException("attached refund lookup failed: " + attached.FailureOrDefault().GetType().Name);
    if (attached.Get().FirstOrDefault(f => f.RequestId.StartsWith(WithdrawalLegService.HandFragmentPrefix, StringComparison.Ordinal)) is not { } own)
      return null;
    if (parsed.Outcome == TransferOutcome.Failed)
    {
      // the refund the admin made by hand did not reach the card: the leg must not read "paid" for good
      if (legService != null && WithdrawalLegService.HandLegId(own.RequestId) is { } legId)
      {
        var parked = await legService.FailHandRefund(own.WithdrawalId, legId, parsed.RefundId, RefundEventStatus(evt));
        if (parked.IsFailure() && parked.FailureOrDefault() is not StalePayoutEventException)
          return new PayoutPokeInfraException("failed hand refund could not be parked: " + parked.FailureOrDefault().GetType().Name);
      }
      return null;
    }
    // a hand refund that FAILED earlier (its part was paid again another way) and now settles: the customer was paid twice
    if (parsed.Outcome == TransferOutcome.Settled && own.Status == RefundFragmentStatus.Failed
      && legService != null && WithdrawalLegService.HandLegId(own.RequestId) is { } failedLegId)
    {
      var late = await legService.LateHandRefund(own.WithdrawalId, failedLegId, parsed.RefundId, parsed.AcquirerReferenceNumber);
      if (late.IsFailure() && late.FailureOrDefault() is not StalePayoutEventException)
        return new PayoutPokeInfraException("late hand refund could not be recorded: " + late.FailureOrDefault().GetType().Name + ": " + late.FailureOrDefault().Message);
      return new Unit();
    }
    logger.LogInformation("Airwallex refund event '{Name}' (refund '{RefundId}') belongs to the hand-paid leg fragment '{FragmentId}'",
      evt.Name, parsed.RefundId, own.Id);
    var arn = parsed.AcquirerReferenceNumber;
    Result<WithdrawalRefundFragment?>? noted = null;
    if (parsed.Outcome == TransferOutcome.Settled && own.Status == RefundFragmentStatus.Created)
      noted = await refundRepo.Update(own.Id, RefundFragmentStatus.Settled, null, DateTime.UtcNow, arn);
    else if (arn != null && own.AcquirerReferenceNumber == null)
      noted = await refundRepo.Update(own.Id, null, null, null, arn);
    return noted is { } done && done.IsFailure() ? done.FailureOrDefault()! : new Unit();
  }

  // Airwallex dispute / chargeback lifecycle events (payment_dispute.requires_response, .accepted,
  // .challenged, .won, .lost, .reversed, .expired, .pending_closure, ...). Before review #3 they fell
  // through to the deposit handler; now every one is recorded against the deposit's intent.
  // (older accounts may be subscribed to the legacy "dispute.*" names: both are routed here)
  private static bool IsDisputeEvent(AirwallexEvent evt) =>
    evt.Name.StartsWith("payment_dispute.", StringComparison.OrdinalIgnoreCase)
    || evt.Name.StartsWith("dispute.", StringComparison.OrdinalIgnoreCase);

  private Task<Result<Unit>> ProcessDispute(AirwallexEvent evt) =>
    this.RecordFundingLoss(evt, FundingLossKind.Dispute, evt.Data.Payload.Id);

  // Review #3: a refund zinc did not make, or a dispute, on a deposit's card payment. Recorded once per
  // gateway object (redeliveries merge into the same row); an unresolved one freezes every withdrawal of
  // the wallet behind the intent until an admin resolves it. No balance is debited here. A DB failure is
  // returned so the controller answers 5xx and the gateway redelivers.
  // intent / amount / currency default to the event's; a caller that verified them on the gateway passes those
  // with gatewayChecked: true (the refund was already read there, so it is never read twice).
  private async Task<Result<Unit>> RecordFundingLoss(AirwallexEvent evt, FundingLossKind kind, string? objectId,
    string? intentOverride = null, decimal? amountOverride = null, string? currencyOverride = null, bool gatewayChecked = false)
  {
    var payload = evt.Data.Payload;
    var intent = string.IsNullOrWhiteSpace(intentOverride) ? payload.PaymentIntentId : intentOverride;
    decimal? amount = amountOverride ?? (payload.Amount > 0m ? payload.Amount : null);
    var currency = string.IsNullOrWhiteSpace(currencyOverride) ? NullIfBlank(payload.Currency) : currencyOverride;
    // a refund notification may be sparse: complete it from the gateway (the canonical record) before it is
    // recorded or acknowledged, so the loss lands on the right intent with the amount the reconciled-fragment
    // exemption compares. A lookup that cannot be made or fails is retried; a refund the gateway does not
    // know moved no money. Only a missing intent or amount needs the gateway: an event that names both is
    // recorded as it is (a missing currency is cosmetic), so a lagging or 404 GET never drops a signed loss.
    var incomplete = string.IsNullOrWhiteSpace(intent) || amount == null;
    if (kind == FundingLossKind.Refund && incomplete && gatewayChecked)
      return new PayoutPokeInfraException("refund evidence is incomplete on the gateway (intent or amount missing)");
    if (kind == FundingLossKind.Refund && !string.IsNullOrWhiteSpace(objectId) && incomplete)
    {
      if (refundGateway == null)
        return new InvalidOperationException("Refund evidence cannot be completed: no gateway lookup; retry this event.");
      var lookup = await refundGateway.GetRefundStatus(objectId);
      if (lookup.IsFailure())
        return new PayoutPokeInfraException("refund evidence lookup failed: " + lookup.FailureOrDefault().GetType().Name);
      var got = lookup.Get();
      if (got.Outcome == PayoutOutcome.NotFound || !string.Equals(got.ConfirmationNumber, objectId, StringComparison.Ordinal))
      {
        logger.LogError(
          "Ignoring Airwallex refund event '{Name}' (event '{EventId}'): the gateway does not know refund '{RefundId}'",
          evt.Name, evt.Id, objectId);
        return new Unit();
      }
      intent = string.IsNullOrWhiteSpace(got.PaymentIntentId) ? intent : got.PaymentIntentId;
      amount = got.Amount ?? amount;
      currency = NullIfBlank(got.Currency) ?? currency;
      // the canonical record must name the intent and the amount: a partial answer is retried, never
      // recorded blind (no owner) or at zero (the reconciled-fragment exemption could not match it)
      if (string.IsNullOrWhiteSpace(intent) || amount == null)
        return new PayoutPokeInfraException("refund evidence is incomplete on the gateway (intent or amount missing)");
    }
    if (string.IsNullOrWhiteSpace(objectId) || string.IsNullOrWhiteSpace(intent))
    {
      logger.LogError(
        "Airwallex {Kind} event '{Name}' (event '{EventId}', object '{ObjectId}') names no payment intent: it cannot be bound to a deposit; review it on the gateway dashboard",
        kind, evt.Name, evt.Id, objectId);
      return new Unit();
    }
    if (fundingLoss == null)
      return new InvalidOperationException("Funding-loss recording is unavailable; retry this event.");
    // the other environment's deposit (shared Airwallex account): not ours, acknowledge quietly
    var ours = await fundingLoss.KnowsIntent(intent);
    if (ours.IsFailure())
      return new PayoutPokeInfraException("intent ownership lookup failed: " + ours.FailureOrDefault().GetType().Name);
    if (!ours.Get())
    {
      logger.LogDebug("Acknowledging Airwallex {Kind} event '{Name}' (event '{EventId}'): intent '{IntentId}' is not one of ours",
        kind, evt.Name, evt.Id, intent);
      return new Unit();
    }
    var recorded = await fundingLoss.Record(new FundingLossObservation
    {
      Kind = kind,
      GatewayObjectId = objectId,
      PaymentIntentId = intent,
      Amount = amount ?? 0m,
      Currency = currency ?? string.Empty,
      Status = RefundEventStatus(evt),
      EventName = evt.Name,
      EventId = string.IsNullOrWhiteSpace(evt.Id) ? null : evt.Id,
      ObservedAt = DateTime.UtcNow,
    });
    if (recorded.IsFailure())
      return recorded.FailureOrDefault();
    var loss = recorded.Get();
    // ids and status only: never amounts tied to a person in a warning that may be shipped elsewhere
    logger.LogError(
      "Funding loss recorded: Airwallex {Kind} '{ObjectId}' ({Status}) on intent '{IntentId}' wallet '{WalletId}'; withdrawals frozen: {Frozen}",
      kind, objectId, loss.Status, intent, loss.WalletId, loss.Active);
    return new Unit();
  }

  // Display-only bookkeeping for an in-flight refund event. A failure here is
  // logged and acknowledged, never surfaced: a non-2xx would make Airwallex
  // redeliver an event that moves no money, and the next reconcile records
  // the same progress anyway.
  private async Task<Result<Unit>> RecordProgress(
    Guid withdrawalId,
    string requestId,
    string refundId,
    string status,
    string? arn
  )
  {
    Result<Unit> recorded;
    try
    {
      recorded = await withdrawalService.RecordRefundProgress(requestId, refundId, status, arn);
    }
    catch (Exception e)
    {
      // some repository reads rethrow rather than return their failure
      recorded = e;
    }
    if (recorded.IsFailure())
      logger.LogWarning(
        recorded.FailureOrDefault(),
        "Could not record Airwallex refund progress '{Status}' for Withdrawal '{WithdrawalId}' (refund '{RefundId}'); acknowledging anyway",
        status,
        withdrawalId,
        refundId
      );
    return new Unit();
  }

  // the refund's new status as the event object carries it; falls back to
  // the event name's last segment ("refund.accepted" -> "ACCEPTED")
  private static string RefundEventStatus(AirwallexEvent evt)
  {
    var status = evt.Data.Payload.Status;
    if (!string.IsNullOrWhiteSpace(status))
      return status.ToUpperInvariant();
    var dot = evt.Name.LastIndexOf('.');
    return (dot >= 0 ? evt.Name[(dot + 1)..] : evt.Name).ToUpperInvariant();
  }
}

// A payout poke that failed on OUR side (DB / invariant / infra). Deliberately
// not a domain problem: the webhook answers 5xx so the gateway redelivers.
public class PayoutPokeInfraException(string cause)
  : Exception($"Payout poke failed locally ({cause})");
