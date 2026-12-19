using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.Withdrawal;

namespace App.Modules.Withdrawals.Data;

public class AirwallexPayoutGateway(AirWallexClient client) : IPayoutGateway
{
  private const string Currency = "SGD";

  public async Task<Result<PayoutConfirmation>> CreatePayout(PayoutRequest request)
  {
    // refused before anything is sent: nothing exists at the gateway, so this is a definitive rejection
    if (!AirwallexMoney.IsWireSafe(request.Amount))
      return new Domain.Exceptions.PayoutRejectedException($"Payout amount {request.Amount} is not a positive amount in whole cents; nothing was sent.");
    var req = BuildRequest(request);
    var created = await client.CreateTransfer(req);
    if (created.IsFailure()) return created.FailureOrDefault();
    return Confirm(request, created.SuccessOrDefault());
  }

  // The create response must echo the request id before its transfer id is bound to the leg. The response
  // exposes neither amount nor beneficiary, so the request id is the only echo there is to check. A mismatch is
  // ambiguous (the transfer may or may not exist) and is NOT a definitive rejection.
  public static Result<PayoutConfirmation> Confirm(PayoutRequest request, AirwallexTransferRes res)
  {
    if (string.IsNullOrWhiteSpace(res.Id) || !string.Equals(res.RequestId, request.RequestId, StringComparison.Ordinal))
      return new InvalidOperationException("Airwallex returned a transfer that does not match this payout request; resolve by lookup.");
    return new PayoutConfirmation
    {
      Id = res.Id,
      LastError = res.FailureDescription,
      GatewayStatus = string.IsNullOrWhiteSpace(res.Status) ? null : res.Status,
    };
  }

  public static AirwallexCreateTransferReq BuildRequest(PayoutRequest request) => new()
  {
    RequestId = request.RequestId,
    SourceCurrency = Currency,
    TransferCurrency = Currency,
    TransferAmount = request.Amount,
    TransferMethod = "LOCAL",
    Reason = PayNowTransferFields.Reason,
    Reference = request.Reference,
    Remarks = request.Remarks,
    Beneficiary = new AirwallexTransferBeneficiary
    {
      EntityType = "PERSONAL",
      BankDetails = new AirwallexTransferBankDetails
      {
        // SG FAST requires account_name and a supported PayNow routing
        // type: phone_number, formatted +65-XXXXXXXX (not paynow_id).
        // https://www.airwallex.com/docs/payouts/payout-network/bank-accounts/singapore
        AccountName = request.PayeeName,
        LocalClearingSystem = "FAST",
        AccountCurrency = Currency,
        BankCountryCode = "SG",
        AccountRoutingType1 = "phone_number",
        AccountRoutingValue1 = ToPayNowId(request.PayNowNumber),
      },
    },
  };

  public async Task<Result<PayoutStatus>> GetPayoutStatus(string requestId, string? confirmationNumber)
  {
    var lookup = await (confirmationNumber != null
      ? client.GetTransfer(confirmationNumber) : client.GetTransferByRequestId(requestId));
    if (lookup.IsFailure()) return lookup.FailureOrDefault();
    return MapStatus(lookup.SuccessOrDefault(), requestId, confirmationNumber);
  }

  public async Task<Result<IReadOnlyList<GatewayPayout>>> ListPayoutsByRequestId(string requestId, string ownerPrefix, DateTime createdFromUtc)
  {
    var listed = await client.ListTransfersByRequestIdStrict(requestId, ownerPrefix, createdFromUtc);
    if (listed.IsFailure()) return listed.FailureOrDefault();
    return listed.SuccessOrDefault().Select(ToGatewayPayout).ToArray();
  }

  public async Task<Result<GatewayPayout?>> GetPayoutByTransferId(string transferId)
  {
    var found = await client.GetTransfer(transferId);
    if (found.IsFailure()) return found.FailureOrDefault();
    var t = found.SuccessOrDefault();
    if (t == null) return (GatewayPayout?)null;
    // a body for some other transfer is not an answer about this one
    if (!string.Equals(t.Id, transferId, StringComparison.Ordinal))
      return new Domain.Exceptions.PayoutIdentityMismatchException("Airwallex returned a different transfer than the one asked for.");
    return ToGatewayPayout(t);
  }

  public static GatewayPayout ToGatewayPayout(AirwallexTransferRes t)
  {
    var status = (t.Status ?? "").ToUpperInvariant();
    return new GatewayPayout
    {
      Id = t.Id,
      RequestId = t.RequestId ?? "",
      GatewayStatus = string.IsNullOrWhiteSpace(t.Status) ? null : t.Status,
      LastError = t.FailureDescription,
      Outcome = AirwallexTransferStatuses.Settled.Contains(status) ? PayoutOutcome.Settled
        : AirwallexTransferStatuses.Failed.Contains(status) ? PayoutOutcome.Failed : PayoutOutcome.InFlight,
    };
  }

  public static Result<PayoutStatus> MapStatus(AirwallexTransferRes? transfer, string requestId, string? confirmationNumber)
  {
    if (transfer == null) return new PayoutStatus { Outcome = PayoutOutcome.NotFound, ConfirmationNumber = null };
    if (transfer.RequestId != requestId || (confirmationNumber != null && transfer.Id != confirmationNumber))
      return new Domain.Exceptions.PayoutIdentityMismatchException("Airwallex returned a transfer that does not match this payout attempt; resolve manually.");
    var status = (transfer.Status ?? "").ToUpperInvariant();
    var outcome = AirwallexTransferStatuses.Settled.Contains(status) ? PayoutOutcome.Settled
      : AirwallexTransferStatuses.Failed.Contains(status) ? PayoutOutcome.Failed : PayoutOutcome.InFlight;
    return new PayoutStatus
    {
      Outcome = outcome,
      ConfirmationNumber = transfer.Id,
      GatewayStatus = transfer.Status,
      LastError = transfer.FailureDescription
    };
  }

  // Airwallex accepts PayNow mobiles only as +65-XXXXXXXX. Only separators
  // (spaces, "-", "+") are removed, and the result must be (65)? + exactly 8
  // digits. Anything else (e.g. free text stored before the 2026-07-08
  // validator, like a UEN "53312345K") is sent UNCHANGED so Airwallex
  // rejects it and no money moves; stripping letters could turn it into a
  // real phone number that belongs to someone else.
  public static string ToPayNowId(string payNowNumber)
  {
    var compact = new string(payNowNumber.Where(c => c is not (' ' or '-' or '+')).ToArray());
    var m = global::System.Text.RegularExpressions.Regex.Match(compact, @"\A(?:65)?([0-9]{8})\z");
    return m.Success ? "+65-" + m.Groups[1].Value : payNowNumber;
  }
}
