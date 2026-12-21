using System.Text.Json;
using App.Modules.Payments.Airwallex;
using Domain.Payment;

namespace UnitTest.Payments;

public class DepositFailureTests
{
  [Theory]
  [InlineData("fraud_rejected", "risk_declined", DepositFailureReason.RiskBlocked)]
  [InlineData(null, "risk_declined", DepositFailureReason.RiskBlocked)]
  [InlineData("FRAUD_REJECTED", null, DepositFailureReason.RiskBlocked)]
  [InlineData("authorization_failed", "issuer_declined", DepositFailureReason.BankDeclined)]
  [InlineData(null, "insufficient_funds", DepositFailureReason.BankDeclined)]
  [InlineData(null, "do_not_honor", DepositFailureReason.BankDeclined)]
  [InlineData("authentication_failed", "issuer_declined", DepositFailureReason.AuthenticationFailed)]
  [InlineData(null, "authentication_declined", DepositFailureReason.AuthenticationFailed)]
  [InlineData(null, "3ds_cancelled", DepositFailureReason.AuthenticationFailed)]
  [InlineData("provider_unavailable", null, DepositFailureReason.Unknown)]
  [InlineData("authorization_failed", null, DepositFailureReason.Unknown)]
  [InlineData("capture_failed", null, DepositFailureReason.Unknown)]
  [InlineData(null, "some future code", DepositFailureReason.Unknown)]
  public void Maps_only_known_codes_but_latest_attempt_alone_cannot_prove_no_charge(string? failure, string? detail, DepositFailureReason expected)
  {
    var intent = Failed();
    intent.LatestPaymentAttempt!.FailureCode = failure;
    intent.LatestPaymentAttempt.FailureDetails = new() { Code = detail };
    AirwallexDepositFailure.Reason(intent).Should().Be(expected);
    AirwallexDepositFailure.NothingCharged(intent).Should().BeFalse("full history is required even for a recognized failure");
  }

  [Theory]
  [InlineData("fraud_rejected")]
  [InlineData("authentication_failed")]
  [InlineData("authorization_failed")]
  public void All_attempts_explicitly_failed_before_authorization_proves_zero_capture(string failure)
  {
    var intent = Failed();
    intent.LatestPaymentAttempt!.FailureCode = failure;
    AirwallexDepositFailure.NothingCharged(intent, [intent.LatestPaymentAttempt]).Should().BeTrue();
  }

  [Theory]
  [InlineData("AUTHORIZED")]
  [InlineData("CAPTURE_REQUESTED")]
  [InlineData("SETTLED")]
  [InlineData("PAID")]
  [InlineData("PENDING_AUTHORIZATION")]
  [InlineData("AUTHENTICATION_REDIRECTED")]
  [InlineData("RECEIVED")]
  [InlineData("CANCELLED")]
  [InlineData("EXPIRED")]
  [InlineData("UNKNOWN")]
  public void Earlier_capture_hold_pending_or_uncertain_attempt_blocks_the_claim_even_for_a_cancelled_intent(string status)
  {
    var intent = Failed();
    intent.Status = "CANCELLED";
    AirwallexDepositFailure.NothingCharged(intent,
      [new() { Id = "older", Status = status }, intent.LatestPaymentAttempt!]).Should().BeFalse();
  }

  [Fact]
  public void Capture_failure_cannot_promise_no_authorisation_hold()
  {
    var intent = Failed();
    intent.LatestPaymentAttempt!.FailureCode = "capture_failed";
    AirwallexDepositFailure.NothingCharged(intent, [intent.LatestPaymentAttempt]).Should().BeFalse();
  }

  [Fact]
  public void Authorization_code_on_a_later_failed_attempt_is_still_a_possible_hold()
  {
    var intent = Failed();
    intent.LatestPaymentAttempt!.AuthorizationCode = "authorized";
    AirwallexDepositFailure.NothingCharged(intent, [intent.LatestPaymentAttempt]).Should().BeFalse();
  }

  [Theory]
  [InlineData("SUCCEEDED", 0)]
  [InlineData("PENDING_REVIEW", 0)]
  [InlineData("REQUIRES_CAPTURE", 0)]
  [InlineData("REQUIRES_PAYMENT_METHOD", 1)]
  public void Intent_success_capture_or_authorization_overrides_failure_codes(string status, decimal captured)
  {
    var intent = Failed();
    intent.Status = status;
    intent.CapturedAmount = captured;
    AirwallexDepositFailure.NothingCharged(intent, [intent.LatestPaymentAttempt!]).Should().BeFalse();
    AirwallexDepositFailure.Reason(intent).Should().Be(DepositFailureReason.Unknown);
  }

  [Fact]
  public void Missing_capture_history_latest_attempt_or_ambiguous_ids_are_not_proof()
  {
    var missing = JsonSerializer.Deserialize<AirwallexPaymentIntentRes>("""
      {"id":"int_own","status":"REQUIRES_PAYMENT_METHOD","latest_payment_attempt":{"id":"att_1","status":"FAILED","failure_code":"fraud_rejected"}}
      """)!;
    AirwallexDepositFailure.NothingCharged(missing, [missing.LatestPaymentAttempt!]).Should().BeFalse();
    var intent = Failed();
    AirwallexDepositFailure.NothingCharged(intent, []).Should().BeFalse();
    AirwallexDepositFailure.NothingCharged(intent, [intent.LatestPaymentAttempt!, intent.LatestPaymentAttempt!]).Should().BeFalse();
    AirwallexDepositFailure.NothingCharged(intent, [new() { Status = "FAILED", FailureCode = "fraud_rejected" }]).Should().BeFalse();
  }

  [Fact]
  public void Cancelled_with_a_complete_empty_history_has_no_attempt_or_authorization()
  {
    var intent = new AirwallexPaymentIntentRes { Status = "CANCELLED", CapturedAmount = 0m };
    AirwallexDepositFailure.NothingCharged(intent, []).Should().BeTrue();
    AirwallexDepositFailure.NothingCharged(intent).Should().BeFalse();
  }

  private static AirwallexPaymentIntentRes Failed() => new()
  {
    Id = "int_own", Status = "REQUIRES_PAYMENT_METHOD", CapturedAmount = 0m,
    LatestPaymentAttempt = new() { Id = "att_1", Status = "FAILED", FailureCode = "fraud_rejected" },
  };
}
