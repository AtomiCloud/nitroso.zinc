using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.Withdrawal;

namespace App.Modules.Withdrawals.Data;

public class AirwallexPayoutGateway(AirWallexClient client) : IPayoutGateway
{
  private const string Currency = "SGD";

  public async Task<Result<PayoutConfirmation>> CreatePayout(PayoutRequest request)
  {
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

  // PayNow mobile IDs are addressed in E.164 form; local 8-digit numbers get
  // the Singapore country prefix
  private static string ToPayNowId(string payNowNumber) =>
    payNowNumber.StartsWith("+65-") ? payNowNumber
      : payNowNumber.StartsWith("+65") ? "+65-" + payNowNumber[3..]
      : "+65-" + payNowNumber;
}
