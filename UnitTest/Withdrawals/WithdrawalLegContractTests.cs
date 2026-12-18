using App.Modules.Payments.Airwallex;
using App.Modules.Withdrawals.API.V1;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Withdrawal;

namespace UnitTest.Withdrawals;

public class WithdrawalLegContractTests
{
  [Theory]
  [InlineData("+6591234567")]
  [InlineData("91234567")]
  [InlineData("+65 9123 4567")]
  [InlineData("+65-91234567")]
  public void Legal_beneficiary_forms_normalise_to_the_gateway_format(string phone)
  {
    var details = WithdrawalLegService.Details("  TAN AH KOW  ", phone, true);
    details.IsSuccess().Should().BeTrue();
    details.Get().Name.Should().Be("TAN AH KOW");
    details.Get().Phone.Should().Be("+65-91234567");
  }

  [Theory]
  [InlineData("+60123456789")]
  [InlineData("61234567")]
  [InlineData("9123456")]
  [InlineData("912345678")]
  [InlineData("9a1234567")]
  [InlineData("+65-9-1234567")]
  [InlineData("(65)91234567")]
  [InlineData("9١234567")]
  [InlineData("9１２34567")]
  public void Invalid_beneficiaries_are_rejected_instead_of_rewritten(string phone)
  {
    var details = WithdrawalLegService.Details("TAN AH KOW", phone, true);
    details.IsFailure().Should().BeTrue();
    details.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>()
      .Which.Code.Should().Be("paynow_phone_invalid");
  }

  [Theory]
  [InlineData(null, null, "paynow_details_required")]
  [InlineData("T", "91234567", "payee_name_invalid")]
  [InlineData("1234", "91234567", "payee_name_invalid")]
  public void Required_paynow_details_return_the_documented_problem(string? name, string? phone, string code)
  {
    WithdrawalLegService.Details(name, phone, true).FailureOrDefault()
      .Should().BeOfType<WithdrawalPiecesException>().Which.Code.Should().Be(code);
  }

  [Fact]
  public void Pure_card_withdrawal_needs_no_paynow_details()
  {
    var details = WithdrawalLegService.Details(null, null, false);
    details.IsSuccess().Should().BeTrue();
    details.Get().Should().Be(((string?)null, (string?)null));
  }

  [Fact]
  public void Leg_request_keys_round_trip_canonically_within_gateway_limit()
  {
    var id = Guid.NewGuid();
    foreach (var number in new[] { 1, 2, int.MaxValue })
      foreach (var attempt in new[] { 1, 2, int.MaxValue })
      {
        var key = WithdrawalLegRequestId.Format(id, number, attempt);
        key.Length.Should().BeLessThanOrEqualTo(64);
        WithdrawalLegRequestId.TryParse(key, out var parsed, out var leg, out var parsedAttempt).Should().BeTrue();
        (parsed, leg, parsedAttempt).Should().Be((id, number, attempt));
      }
  }

  [Theory]
  [InlineData("L0-1")]
  [InlineData("L1-0")]
  [InlineData("L01-1")]
  [InlineData("L1-01")]
  [InlineData("L-1-1")]
  [InlineData("L1-1-extra")]
  [InlineData("L2147483648-1")]
  public void Invalid_or_noncanonical_leg_keys_do_not_bind(string suffix) =>
    WithdrawalLegRequestId.TryParse($"{Guid.NewGuid()}-{suffix}", out _, out _, out _).Should().BeFalse();

  [Fact]
  public void Paynow_leg_shows_current_details_until_its_own_beneficiary_is_frozen()
  {
    var record = new WithdrawalRecord { Amount = 10, Method = WithdrawalMethod.Pieces, PayeeName = "CURRENT PERSON", PayNowNumber = "+65-91234567" };
    var leg = new WithdrawalLeg { Id = Guid.NewGuid(), WithdrawalId = Guid.NewGuid(), LegNo = 1,
      Rail = WithdrawalLegRail.PayNow, Gross = 10, Fee = 1, Net = 9 };
    leg.ToRes(false, record).PayNow.Should().Be(new PayNowBeneficiaryRes("CURRENT PERSON", "+65-91234567"));
    (leg with { PayNowFullName = "FROZEN PERSON", PayNowPhone = "+65-81112222" }).ToRes(false, record)
      .PayNow.Should().Be(new PayNowBeneficiaryRes("FROZEN PERSON", "+65-81112222"));
    (leg with { Rail = WithdrawalLegRail.Card }).ToRes(false, record).PayNow.Should().BeNull();
  }

  [Fact]
  public void Customer_leg_mapping_hides_both_refund_and_payout_diagnostics()
  {
    var id = Guid.NewGuid();
    var leg = new WithdrawalLeg {
      Id = Guid.NewGuid(), WithdrawalId = id, LegNo = 1, Rail = WithdrawalLegRail.Card,
      Gross = 20, Fee = 1, Net = 19,
      Refund = new WithdrawalRefundFragment {
        Id = Guid.NewGuid(), WithdrawalId = id, PaymentId = Guid.NewGuid(), PaymentIntentId = "int_test",
        AirwallexRefundId = "rfd_test", RequestId = $"{id}-L1-1", Amount = 19,
        Status = RefundFragmentStatus.Created, CreatedAt = DateTime.UtcNow, SettledAt = null,
        LastError = "private refund diagnostics",
      },
      Payout = new WithdrawalPayout { ConfirmationNumber = "rfd_test", Fee = 1, Attempt = 1, LastError = "private payout diagnostics" },
    };
    leg.ToRes().Refund!.LastError.Should().BeNull();
    leg.ToRes().Payout.Should().BeNull("card payout bookkeeping is internal; card legs expose refunds");
    leg.ToRes(true).Refund!.LastError.Should().Be("private refund diagnostics");
    var paynow = leg with { Rail = WithdrawalLegRail.PayNow, Refund = null };
    paynow.ToRes().Payout!.LastError.Should().BeNull();
    paynow.ToRes(true).Payout!.LastError.Should().Be("private payout diagnostics");
    var lateFailure = paynow with { PayoutReceipt = "old.pdf", Payout = paynow.Payout! with { GatewayStatus = "RETURNED" } };
    lateFailure.ToRes().Receipt.Should().BeNull();
    (lateFailure with { Receipt = "manual-proof.png" }).ToRes().Receipt!.Key.Should().Be("manual-proof.png");
    var paidByHand = lateFailure with { Status = WithdrawalLegStatus.Completed, Receipt = "manual-proof.png" };
    paidByHand.ToRes().DefinitivelyFailed.Should().BeFalse();
    paidByHand.ToRes().Payout!.DefinitivelyFailed.Should().BeFalse();
    paidByHand.ToRes().Payout!.GatewayStatus.Should().Be("RETURNED", "raw gateway audit remains available");
  }
}
