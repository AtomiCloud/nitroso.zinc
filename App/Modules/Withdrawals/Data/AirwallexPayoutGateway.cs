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

  // PayNow mobile IDs are addressed in E.164 form; local 8-digit numbers get
  // the Singapore country prefix
  // Airwallex accepts only +65-XXXXXXXX. Keep digits only (drops spaces,
  // dashes, a leading +65 / 65), so "+65 9123 4567" never goes out as
  // "+65- 9123 4567".
  public static string ToPayNowId(string payNowNumber)
  {
    var digits = new string(payNowNumber.Where(char.IsAsciiDigit).ToArray());
    if (digits.Length == 10 && digits.StartsWith("65"))
      digits = digits[2..];
    return "+65-" + digits;
  }
}
