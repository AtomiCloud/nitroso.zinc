using System.Text.Json;
using Domain.Payment;
using Domain.Withdrawal;

namespace App.Modules.Payments.Airwallex;

public enum TransferOutcome
{
  // non-terminal statuses (e.g. NEW, PROCESSING, SENT): acknowledge and wait
  InFlight = 0,
  Settled = 1,
  Failed = 2,
}

public class AirwallexEventAdapter
{
  private static readonly string[] SettledStatuses = AirwallexTransferStatuses.Settled;

  private static readonly string[] FailedStatuses = AirwallexTransferStatuses.Failed;

  public (Guid, PaymentRecord, bool) ProcessEvent(AirwallexEvent evt)
  {
    var id = Guid.Parse(evt.Data.Payload.RequestId);
    var record = new PaymentRecord
    {
      Amount = evt.Data.Payload.Amount,
      CapturedAmount = evt.Data.Payload.CapturedAmount,
      Currency = evt.Data.Payload.Currency,
      LastUpdated = DateTime.UtcNow,
      // canonical uppercase: refund-pool and routing queries compare exactly
      Status = (evt.Data.Payload.Status ?? "").ToUpperInvariant(),
      AdditionalData = JsonDocument.Parse("{}"),
    };
    var complete = record.Status == PaymentStatusGuard.Succeeded;
    // The method is recorded ONLY from the event that captured the money: an
    // earlier event's latest attempt may be a failed try with another method,
    // and a recorded method is never overwritten (it fixes the lot source).
    if (complete)
    {
      var method = AirwallexMethodExtractor.FromEventAttempt(evt.Data.Payload.LatestPaymentAttempt);
      if (method is not null)
        record = record.WithMethod(method);
      // dates the credit (a redelivered event hours later is still dated when paid)
      record = record with { PaidAt = AirwallexPaidAt.FromEvent(evt) };
    }
    return (id, record, complete);
  }

  // Webhook body -> event. Payout (transfer) events are reduced to name + id
  // so a drifted payload shape can never make the typed bind fail; anything
  // else binds to the typed model. null = not a JSON object / does not fit
  // (the caller answers 400).
  public static AirwallexEvent? ParseWebhookEvent(string body)
  {
    try
    {
      using var doc = JsonDocument.Parse(body);
      if (doc.RootElement.ValueKind != JsonValueKind.Object)
        return null;
      // envelope keys are matched case-insensitively, like MVC's web defaults
      var name = RootString(doc.RootElement, "name") ?? "";
      var shell = new AirwallexEvent { Name = name };
      if (IsTransferEvent(shell))
      {
        shell.Id = RootString(doc.RootElement, "id") ?? "";
        return shell;
      }
      var typed = JsonSerializer.Deserialize<AirwallexEvent>(
        body,
        new JsonSerializerOptions(JsonSerializerDefaults.Web)
      );
      // what MVC's required-member validation used to reject with a 400
      return typed?.Data == null ? null : typed;
    }
    catch (JsonException)
    {
      return null;
    }
  }

  private static string? RootString(JsonElement root, string key)
  {
    foreach (var prop in root.EnumerateObject())
      if (prop.Name.Equals(key, StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
        return prop.Value.GetString();
    return null;
  }

  // True for payout (transfer.*) events, which resolve a Withdrawal instead
  // of a Payment
  public static bool IsTransferEvent(AirwallexEvent evt) =>
    evt.Name.StartsWith("transfer.", StringComparison.OrdinalIgnoreCase)
    || evt.Name.StartsWith("payout.transfer.", StringComparison.OrdinalIgnoreCase);

  // True for refund.* events (refund.received/accepted/settled/failed),
  // which resolve a card-refund Withdrawal fragment
  public static bool IsRefundEvent(AirwallexEvent evt) =>
    evt.Name.StartsWith("refund.", StringComparison.OrdinalIgnoreCase);

  // Refund request ids are "{withdrawalId}-{attempt}-{index}". WithdrawalId
  // is null for ids not minted by us (e.g. a refund issued by hand on the
  // Airwallex dashboard) — such events must be acknowledged and ignored.
  public (
    Guid? WithdrawalId,
    string RequestId,
    string RefundId,
    int? Attempt,
    TransferOutcome Outcome,
    // null until the refund settles; the backfill sweep fills the gap for
    // fragments whose settled event carried none
    string? AcquirerReferenceNumber
  ) ProcessRefundEvent(AirwallexEvent evt)
  {
    var requestId = evt.Data.Payload.RequestId ?? "";
    if (WithdrawalLegRequestId.TryParse(requestId, out var legWithdrawalId, out _, out var legAttempt))
    {
      var legStatus = evt.Data.Payload.Status?.ToUpperInvariant() ?? "";
      var legOutcome = AirwallexRefundStatuses.Settled.Contains(legStatus) ? TransferOutcome.Settled
        : AirwallexRefundStatuses.Failed.Contains(legStatus) ? TransferOutcome.Failed : TransferOutcome.InFlight;
      return (legWithdrawalId, requestId, evt.Data.Payload.Id, legAttempt, legOutcome,
        string.IsNullOrWhiteSpace(evt.Data.Payload.AcquirerReferenceNumber) ? null : evt.Data.Payload.AcquirerReferenceNumber);
    }
    Guid? withdrawalId = null;
    int? attempt = null;
    var parts = requestId.Split('-');
    // guid is 5 dash-separated groups; ours is guid + attempt + index = 7
    if (parts.Length == 7 && Guid.TryParse(string.Join('-', parts[..5]), out var parsed))
    {
      withdrawalId = parsed;
      if (int.TryParse(parts[5], out var n))
        attempt = n;
    }

    var status = evt.Data.Payload.Status?.ToUpperInvariant() ?? "";
    var outcome = AirwallexRefundStatuses.Settled.Contains(status) ? TransferOutcome.Settled
      : AirwallexRefundStatuses.Failed.Contains(status) ? TransferOutcome.Failed
      : TransferOutcome.InFlight;

    // normalize an empty string to null: "absent" and "blank" both mean the
    // network has not issued a reference yet, and only null leaves a
    // previously-captured value untouched downstream
    var arn = string.IsNullOrWhiteSpace(evt.Data.Payload.AcquirerReferenceNumber)
      ? null
      : evt.Data.Payload.AcquirerReferenceNumber;

    return (withdrawalId, requestId, evt.Data.Payload.Id, attempt, outcome, arn);
  }

  // Transfer request ids are "{withdrawalId}-{attempt}"; the number after the
  // last dash is the attempt counter, everything before it the withdrawal id.
  // WithdrawalId is null for ids not minted by us (e.g. a transfer created by
  // hand in the Airwallex dashboard) — such events must be acknowledged and
  // ignored. Only canonical positive-attempt IDs were ever minted by this rail;
  // bare UUIDs and malformed suffixes must never bind an unconfirmed attempt.
  public (
    Guid? WithdrawalId,
    string TransferId,
    int? Attempt,
    TransferOutcome Outcome
  ) ProcessTransferEvent(AirwallexEvent evt)
  {
    var requestId = evt.Data.Payload.RequestId ?? "";
    if (WithdrawalLegRequestId.TryParse(requestId, out var legWithdrawalId, out _, out var legAttempt))
    {
      var legStatus = evt.Data.Payload.Status?.ToUpperInvariant() ?? "";
      var legOutcome = SettledStatuses.Contains(legStatus) ? TransferOutcome.Settled
        : FailedStatuses.Contains(legStatus) ? TransferOutcome.Failed : TransferOutcome.InFlight;
      return (legWithdrawalId, evt.Data.Payload.Id, legAttempt, legOutcome);
    }
    var cut = requestId.LastIndexOf('-');
    Guid? withdrawalId = null;
    int? attempt = null;
    if (cut > 0 && Guid.TryParseExact(requestId[..cut], "D", out var prefixed)
        && int.TryParse(requestId[(cut + 1)..], out var n) && n > 0
        && requestId == $"{prefixed:D}-{n}")
    {
      withdrawalId = prefixed;
      attempt = n;
    }

    var status = evt.Data.Payload.Status?.ToUpperInvariant() ?? "";
    var outcome = SettledStatuses.Contains(status) ? TransferOutcome.Settled
      : FailedStatuses.Contains(status) ? TransferOutcome.Failed
      : TransferOutcome.InFlight;

    return (withdrawalId, evt.Data.Payload.Id, attempt, outcome);
  }
}
