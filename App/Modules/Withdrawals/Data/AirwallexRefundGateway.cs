using App.Modules.Payments.Airwallex;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Withdrawal;

namespace App.Modules.Withdrawals.Data;

// Card-refund rail: returns withdrawal money to the cards behind the
// payment intents that funded the wallet, via the Airwallex Refunds API
public class AirwallexRefundGateway(AirWallexClient client) : IRefundGateway
{
  public Task<Result<RefundConfirmation>> CreateRefund(RefundRequest request)
  {
    if (!AirwallexMoney.IsWireSafe(request.Amount))
      return Task.FromResult<Result<RefundConfirmation>>(new RefundCreateFailedException(
        $"Refund amount {request.Amount} is not a positive amount in whole cents; nothing was sent.",
        "Refund amount is not in whole cents (not sent)"));
    var req = new AirwallexCreateRefundReq
    {
      RequestId = request.RequestId,
      PaymentIntentId = request.PaymentIntentId,
      Amount = request.Amount,
      Reason = "BunnyBooker Withdrawal",
    };
    return CreateAndConfirm(request, req);
  }

  private async Task<Result<RefundConfirmation>> CreateAndConfirm(RefundRequest request, AirwallexCreateRefundReq req)
  {
    var created = await client.CreateRefund(req);
    if (created.IsFailure()) return created.FailureOrDefault();
    return Confirm(request, created.SuccessOrDefault());
  }

  // The create response must echo exactly what was asked for before anything is bound to the leg: the same
  // request id, payment intent and amount. Anything else is ambiguous (the refund may or may not exist), so
  // it is surfaced as a failed create and the exact-list recovery decides later; a foreign id is never bound.
  public static Result<RefundConfirmation> Confirm(RefundRequest request, AirwallexRefundRes res)
  {
    if (string.IsNullOrWhiteSpace(res.Id)
      || !string.Equals(res.RequestId, request.RequestId, StringComparison.Ordinal)
      || !string.Equals(res.PaymentIntentId, request.PaymentIntentId, StringComparison.Ordinal)
      || res.Amount != request.Amount)
      return new RefundCreateFailedException(
        "Airwallex returned a refund that does not match this request; resolve by exact listing.",
        "Airwallex refund response did not match the request (unconfirmed)"
      );
    return new RefundConfirmation
    {
      Id = res.Id,
      GatewayStatus = string.IsNullOrWhiteSpace(res.Status) ? null : res.Status.ToUpperInvariant(),
      Outcome = string.IsNullOrWhiteSpace(res.Status) ? PayoutOutcome.InFlight : Classify(res.Status),
      AcquirerReferenceNumber = string.IsNullOrWhiteSpace(res.AcquirerReferenceNumber) ? null : res.AcquirerReferenceNumber,
    };
  }

  public Task<Result<List<GatewayRefund>>> ListRefunds(DateTime fromUtc, DateTime toUtc)
  {
    return client.ListRefunds(fromUtc, toUtc).Then(ToGatewayRefunds, Errors.MapNone);
  }

  public Task<Result<List<GatewayRefund>>> ListRefundsByPaymentIntent(string paymentIntentId)
  {
    return client
      .ListRefundsByPaymentIntent(paymentIntentId)
      .Then(ToGatewayRefunds, Errors.MapNone);
  }

  private static List<GatewayRefund> ToGatewayRefunds(AirwallexRefundRes[] refunds) =>
    refunds
      .Select(r => new GatewayRefund
      {
        Id = r.Id,
        PaymentIntentId = r.PaymentIntentId,
        Amount = r.Amount,
        Outcome = Classify(r.Status),
        // a blank ARN is the same fact as an absent one
        AcquirerReferenceNumber = string.IsNullOrWhiteSpace(r.AcquirerReferenceNumber)
          ? null
          : r.AcquirerReferenceNumber,
        CreatedAt = r.CreatedAt,
        UpdatedAt = r.UpdatedAt,
        RequestId = string.IsNullOrWhiteSpace(r.RequestId) ? null : r.RequestId,
      })
      .ToList();

  private static PayoutOutcome Classify(string status)
  {
    var normalized = status.ToUpperInvariant();
    return AirwallexRefundStatuses.Settled.Contains(normalized) ? PayoutOutcome.Settled
      : AirwallexRefundStatuses.Failed.Contains(normalized) ? PayoutOutcome.Failed
      : PayoutOutcome.InFlight;
  }

  public Task<Result<RefundStatus>> GetRefundStatus(string refundId)
  {
    return client
      .GetRefund(refundId)
      .Then(
        refund =>
        {
          if (refund == null)
            return new RefundStatus
            {
              Outcome = PayoutOutcome.NotFound,
              ConfirmationNumber = null,
              AcquirerReferenceNumber = null,
            };
          return new RefundStatus
          {
            Outcome = Classify(refund.Status),
            ConfirmationNumber = refund.Id,
            GatewayStatus = string.IsNullOrWhiteSpace(refund.Status)
              ? null
              : refund.Status.ToUpperInvariant(),
            // a blank ARN is the same fact as an absent one: the network has
            // not issued a reference, and only null leaves a stored value alone
            AcquirerReferenceNumber = string.IsNullOrWhiteSpace(refund.AcquirerReferenceNumber)
              ? null
              : refund.AcquirerReferenceNumber,
            RequestId = string.IsNullOrWhiteSpace(refund.RequestId) ? null : refund.RequestId,
            PaymentIntentId = string.IsNullOrWhiteSpace(refund.PaymentIntentId) ? null : refund.PaymentIntentId,
            // a missing amount deserializes to 0: that is "the lookup did not say", never a value
            Amount = refund.Amount > 0 ? refund.Amount : null,
            Currency = string.IsNullOrWhiteSpace(refund.Currency) ? null : refund.Currency,
            CreatedAt = refund.CreatedAt == default ? null : refund.CreatedAt,
          };
        },
        Errors.MapNone
      );
  }
}
