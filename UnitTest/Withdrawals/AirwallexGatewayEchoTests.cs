using App.Modules.Payments.Airwallex;
using App.Modules.Withdrawals.Data;
using Domain.Exceptions;
using Domain.Withdrawal;

namespace UnitTest.Withdrawals;

// A create response is bound to a leg only when it echoes the request it answers. Pure adapter checks: no
// network, no gateway, no secret.
public class AirwallexGatewayEchoTests
{
  private static readonly string Key = $"{Guid.Parse("11111111-2222-3333-4444-555555555555"):D}-L1-1";

  private static RefundRequest Refund() => new() { RequestId = Key, PaymentIntentId = "int_1", Amount = 9.75m };
  private static AirwallexRefundRes Echo() => new() { Id = "rfd_1", RequestId = Key, PaymentIntentId = "int_1", Amount = 9.75m, Status = "received" };

  [Fact]
  public void An_exact_refund_echo_is_confirmed_with_its_status_outcome_and_arn()
  {
    var ok = AirwallexRefundGateway.Confirm(Refund(), Echo() with { Status = "settled", AcquirerReferenceNumber = " " });
    ok.IsSuccess().Should().BeTrue();
    ok.SuccessOrDefault().Should().Be(new RefundConfirmation { Id = "rfd_1", GatewayStatus = "SETTLED", Outcome = PayoutOutcome.Settled, AcquirerReferenceNumber = null });
    AirwallexRefundGateway.Confirm(Refund(), Echo()).SuccessOrDefault().Outcome.Should().Be(PayoutOutcome.InFlight);
    AirwallexRefundGateway.Confirm(Refund(), Echo() with { Status = "failed" }).SuccessOrDefault().Outcome.Should().Be(PayoutOutcome.Failed);
  }

  [Theory]
  [InlineData("id")]
  [InlineData("request")]
  [InlineData("intent")]
  [InlineData("amount")]
  public void A_refund_response_that_does_not_echo_the_request_is_never_bound(string wrong)
  {
    var echo = wrong switch {
      "id" => Echo() with { Id = " " },
      "request" => Echo() with { RequestId = $"{Guid.NewGuid():D}-L1-1" },
      "intent" => Echo() with { PaymentIntentId = "int_2" },
      _ => Echo() with { Amount = 9.76m },
    };
    var result = AirwallexRefundGateway.Confirm(Refund(), echo);
    result.IsFailure().Should().BeTrue();
    // ambiguous, not definitive: the refund may exist, and the leg stays recoverable by exact listing
    result.FailureOrDefault().Should().BeOfType<RefundCreateFailedException>();
  }

  private static PayoutRequest Payout() => new() { RequestId = Key, Amount = 9.75m, PayNowNumber = "+65-91234567" };

  [Fact]
  public void An_exact_transfer_echo_is_confirmed_and_a_foreign_one_is_ambiguous_never_a_rejection()
  {
    var res = new AirwallexTransferRes { Id = "trf_1", RequestId = Key, Status = "IN_APPROVAL" };
    var ok = AirwallexPayoutGateway.Confirm(Payout(), res);
    ok.IsSuccess().Should().BeTrue();
    ok.SuccessOrDefault().Id.Should().Be("trf_1");
    ok.SuccessOrDefault().GatewayStatus.Should().Be("IN_APPROVAL");

    foreach (var wrong in new[] { res with { RequestId = $"{Guid.NewGuid():D}-L1-1" }, res with { Id = "" }, res with { RequestId = null! } })
    {
      var bad = AirwallexPayoutGateway.Confirm(Payout(), wrong);
      bad.IsFailure().Should().BeTrue();
      bad.FailureOrDefault().Should().NotBeOfType<PayoutRejectedException>("a mismatch is not a definitive refusal");
    }
  }
}
