using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.Withdrawal;

namespace App.Modules.Withdrawals.Data;

public class AirwallexPayoutGateway(AirWallexClient client) : IPayoutGateway
{
  private const string Currency = "SGD";

  public Task<Result<PayoutConfirmation>> CreatePayout(PayoutRequest request)
  {
    var req = BuildRequest(request);
    return client.CreateTransfer(req).Then(res => new PayoutConfirmation { Id = res.Id, LastError = res.FailureDescription, GatewayStatus = string.IsNullOrWhiteSpace(res.Status) ? null : res.Status }, Errors.MapNone);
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
