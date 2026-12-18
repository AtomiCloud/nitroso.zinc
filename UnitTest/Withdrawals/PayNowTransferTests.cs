using System.Net;
using System.Text.Json;
using App.Modules.Payments.Airwallex;
using App.Modules.Withdrawals.Data;
using Domain.Withdrawal;
using FluentAssertions;
namespace UnitTest.Withdrawals;

public class PayNowTransferTests
{
  private static readonly Guid Id = Guid.Parse("22a4d164-ce43-47de-b54d-d64d4c648c8c");
  [Fact]
  public void Customer_responses_hide_raw_gateway_diagnostics()
  {
    var p = new WithdrawalPayout { Attempt = 1, Fee = 4, ConfirmationNumber = "transfer-1", LastError = "internal provider details" };
    App.Modules.Withdrawals.API.V1.WithdrawalMapper.ToRes(p).LastError.Should().BeNull();
    App.Modules.Withdrawals.API.V1.WithdrawalMapper.ToRes(p, includePayoutDiagnostics: true)
      .LastError.Should().Be("internal provider details");
  }
  [Fact]
  public void Gateway_rejects_a_different_request_or_transfer_id()
  {
    var transfer = new AirwallexTransferRes { Id = "transfer-1", RequestId = "unrelated", Status = "PAID" };
    AirwallexPayoutGateway.MapStatus(transfer, "our-request", "transfer-1").IsFailure().Should().BeTrue();
    transfer.RequestId = "our-request";
    AirwallexPayoutGateway.MapStatus(transfer, "our-request", "another-transfer").IsFailure().Should().BeTrue();
    transfer.Status = "FAILED";
    transfer.FailureDetails = new() { Code = "90701", Message = "Account closed" };
    var failed = AirwallexPayoutGateway.MapStatus(transfer, "our-request", "transfer-1");
    failed.SuccessOrDefault().LastError.Should().Be("90701: Account closed");
  }

  [Fact]
  public void Root_failure_reason_is_retained_on_gateway_and_webhook_payloads()
  {
    var transfer = JsonSerializer.Deserialize<AirwallexTransferRes>("""{"id":"t","request_id":"r","status":"FAILED","failure_reason":"90701: Account closed"}""")!;
    transfer.FailureDescription.Should().Be("90701: Account closed");
    var evt = JsonSerializer.Deserialize<AirwallexEvent>("""{"name":"payout.transfer.failed","data":{"id":"t","request_id":"r","status":"FAILED","failure_reason":"90701: Account closed"}}""")!;
    evt.Data.Payload.FailureDescription.Should().Be("90701: Account closed");
  }

  [Theory]
  [InlineData("")]
  [InlineData("bad")]
  [InlineData("22a4d164-ce43-47de-b54d-d64d4c648c8c")]
  [InlineData("22a4d164-ce43-47de-b54d-d64d4c648c8c-old")]
  [InlineData("22a4d164-ce43-47de-b54d-d64d4c648c8c-0")]
  [InlineData("22a4d164-ce43-47de-b54d-d64d4c648c8c-01")]
  public void Noncanonical_request_ids_cannot_bind_a_current_attempt(string requestId)
  {
    var evt = new AirwallexEvent { Name = "payout.transfer.paid", Data = new() { Object = new() {
      Id = "old-transfer", RequestId = requestId, Status = "PAID",
    } } };
    new AirwallexEventAdapter().ProcessTransferEvent(evt).WithdrawalId.Should().BeNull();
  }

  [Theory]
  [InlineData(409, "request_pending", false)]
  [InlineData(400, "request_pending", false)]
  [InlineData(400, "duplicate_request_id", false)]
  [InlineData(400, "unknown_error", false)]
  [InlineData(429, "rate_limit", false)]
  [InlineData(500, "server_error", false)]
  [InlineData(400, "validation_failed", true)]
  public void Only_explicit_validation_rejection_can_release_first_send(int status, string code, bool expected) =>
    AirWallexClient.IsDefinitiveTransferRejection((HttpStatusCode)status,
      JsonSerializer.Serialize(new { code })).Should().Be(expected);

  [Theory]
  [InlineData("payout.transfer.paid", "PAID", TransferOutcome.Settled)]
  [InlineData("payout.transfer.failed", "FAILED", TransferOutcome.Failed)]
  [InlineData("payout.transfer.in_approval", "IN_APPROVAL", TransferOutcome.InFlight)]
  public void Documented_flat_webhooks_resolve_the_withdrawal(string name, string status, TransferOutcome outcome)
  {
    var json = JsonSerializer.Serialize(new
    {
      id = "evt-1",
      name,
      data = new
      {
        id = "transfer-1",
        request_id = $"{Id}-1",
        status,
      }
    });
    var evt = JsonSerializer.Deserialize<AirwallexEvent>(json)!;
    AirwallexEventAdapter.IsTransferEvent(evt).Should().BeTrue();
    var parsed = new AirwallexEventAdapter().ProcessTransferEvent(evt);
    parsed.WithdrawalId.Should().Be(Id);
    parsed.Attempt.Should().Be(1);
    parsed.Outcome.Should().Be(outcome);
  }

  [Theory]
  [InlineData(100, 4, "4")]
  [InlineData(100, 4.5, "4.5")]
  [InlineData(200, 1, "0.5")]
  [InlineData(100, 0, "0")]
  public void Full_owner_text_is_culture_independent_and_contains_the_full_id(decimal amount, decimal fee, string pct)
  {
    var (reference, remarks) = PayNowTransferFields.Build(Id, amount, fee);
    remarks.Should().Be($"BUNNYBOOKER WITHDRAWAL $" + amount.ToString("0.00", global::System.Globalization.CultureInfo.InvariantCulture) + $" MINUS {pct}% FEES {Id}");
    reference.Should().Be(remarks);
    reference.Length.Should().BeLessThanOrEqualTo(140);
  }
  [Fact]
  public void Short_reference_retains_net_and_id_and_full_remarks()
  {
    var (reference, remarks) = PayNowTransferFields.Build(Id, 100m, 4m, referenceLimit: 35);
    reference.Should().Be("BB WITHDRAWAL $96.00 22a4d164");
    reference.Length.Should().BeLessThanOrEqualTo(35);
    remarks.Should().Contain(Id.ToString()).And.Contain("$100.00 MINUS 4% FEES");
  }
  [Theory]
  [InlineData("Jane Tan")]
  [InlineData("Jose\u0301 Tan")]
  [InlineData("தமிழ்")]
  [InlineData("O'Neil, Jane / A@B & (Tan)-Lee.")]
  [InlineData("陈 伟")]
  public void Legal_names_accept_supported_characters(string name) => PayNowTransferFields.ValidPayeeName(name).Should().BeTrue();
  [Fact]
  public void Overlong_names_are_rejected() => PayNowTransferFields.ValidPayeeName(new string('A', 141)).Should().BeFalse();

  // ---- customer-entered payee name (withdrawal request) ----

  [Theory]
  [InlineData("Jane Tan")]
  [InlineData("Jo")]
  [InlineData("O'Neil-Smith, Jane A.")]
  [InlineData("José Tan")]
  [InlineData("Nguyễn Văn An")]
  [InlineData("தமிழ் செல்வி")]
  [InlineData("陈伟")]
  [InlineData("محمد علي")]
  [InlineData("Иван Петров")]
  public void Customer_names_accept_letters_in_any_script_spaces_and_basic_punctuation(string name) =>
    PayNowTransferFields.ValidCustomerPayeeName(name).Should().BeTrue();

  [Theory]
  [InlineData("J")]
  [InlineData("陈")]
  [InlineData("Jane Tan 2")]
  [InlineData("Jane123")]
  [InlineData("Jane 😀 Tan")]
  [InlineData("...")]
  [InlineData("- '")]
  [InlineData("Jane / Tan")]
  [InlineData("A@B")]
  [InlineData("Jane & Tan")]
  [InlineData("(Jane) Tan")]
  [InlineData("<script>")]
  [InlineData("Jane_Tan")]
  [InlineData("Jane​Tan")]
  public void Customer_names_reject_digits_emoji_symbols_and_letterless_input(string name) =>
    PayNowTransferFields.ValidCustomerPayeeName(name).Should().BeFalse();

  // Names that render blank or garble: Hangul fillers, default-ignorables,
  // a leading non-letter, marks off a letter. Both rules refuse them.
  [Theory]
  [InlineData("\u3164\u3164")]
  [InlineData("\u115F\u1160")]
  [InlineData("Jane\u3164Tan")]
  [InlineData("\uFFA0Jane")]
  [InlineData("Jane\uFE0FTan")]
  [InlineData("Jane\uFE00Tan")]
  [InlineData("Jane\u034FTan")]
  [InlineData("Jane\u180BTan")]
  [InlineData("Jane\u180FTan")]
  [InlineData("Jane\u17B4Tan")]
  [InlineData("Jane\u17B5Tan")]
  [InlineData("Jane\u200BTan")]
  [InlineData("Jane\u200DTan")]
  [InlineData("Jane\u202ETan")]
  [InlineData("Jane\u0000Tan")]
  [InlineData("\u0301Jane")]
  [InlineData(" Jane")]
  [InlineData(".Jane")]
  [InlineData("'Jane")]
  [InlineData("-Jane")]
  [InlineData("Jane \u0301Tan")]
  [InlineData("Jane.\u0301Tan")]
  [InlineData("Ja\u0301\u0302\u0303\u0304ne")]
  public void Both_rules_reject_invisible_and_mark_abuse(string name)
  {
    PayNowTransferFields.ValidCustomerPayeeName(name).Should().BeFalse();
    PayNowTransferFields.ValidPayeeName(name).Should().BeFalse();
  }

  [Fact]
  public void Both_rules_reject_a_letter_buried_under_100_accents()
  {
    var name = "J" + new string('\u0301', 100);
    PayNowTransferFields.ValidCustomerPayeeName(name).Should().BeFalse();
    PayNowTransferFields.ValidPayeeName(name).Should().BeFalse();
  }

  [Fact]
  public void Up_to_three_marks_on_one_letter_are_fine()
  {
    var name = "Ja\u0301\u0302\u0303ne";
    PayNowTransferFields.ValidCustomerPayeeName(name).Should().BeTrue();
    PayNowTransferFields.ValidPayeeName(name).Should().BeTrue();
  }

  [Fact]
  public void Customer_name_length_is_2_to_140()
  {
    PayNowTransferFields.ValidCustomerPayeeName(new string('A', 140)).Should().BeTrue();
    PayNowTransferFields.ValidCustomerPayeeName(new string('A', 141)).Should().BeFalse();
  }

  [Theory]
  [InlineData("Tan (Jane)")]
  [InlineData("A@B & C/D")]
  public void Admin_rule_still_allows_its_wider_set(string name) =>
    PayNowTransferFields.ValidPayeeName(name).Should().BeTrue();

  [Theory]
  [InlineData("  Jane Tan  ", "Jane Tan")]
  [InlineData("Jane    Ann\tTan", "Jane Ann Tan")]
  [InlineData("\n Jane \r\n Tan \t", "Jane Tan")]
  [InlineData("Jane Tan", "Jane Tan")]
  [InlineData("José", "José")]
  public void Normalize_trims_collapses_whitespace_and_composes(string raw, string expected) =>
    PayNowTransferFields.NormalizePayeeName(raw).Should().Be(expected);

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("   ")]
  [InlineData("\t\n")]
  public void Normalize_returns_null_when_nothing_is_left(string? raw) =>
    PayNowTransferFields.NormalizePayeeName(raw).Should().BeNull();

  [Theory]
  [InlineData("91234567")]
  [InlineData("+6591234567")]
  [InlineData("+65-91234567")]
  public void Transfer_uses_documented_singapore_FAST_beneficiary_shape(string number)
  {
    var fields = PayNowTransferFields.Build(Id, 100, 4);
    var req = AirwallexPayoutGateway.BuildRequest(new PayoutRequest
    {
      RequestId = $"{Id}-1",
      Amount = 96,
      PayNowNumber = number,
      PayeeName = "Jane Tan",
      Reference = fields.Reference,
      Remarks = fields.Remarks,
    });
    req.Reason.Should().Be("business_expenses");
    req.TransferMethod.Should().Be("LOCAL");
    req.Beneficiary.BankDetails.LocalClearingSystem.Should().Be("FAST");
    req.Beneficiary.EntityType.Should().Be("PERSONAL");
    req.Beneficiary.BankDetails.AccountName.Should().Be("Jane Tan");
    req.Beneficiary.BankDetails.AccountRoutingType1.Should().Be("phone_number");
    req.Beneficiary.BankDetails.AccountRoutingValue1.Should().Be("+65-91234567");
    var json = JsonSerializer.Serialize(req);
    json.Should().Contain("account_name").And.Contain("remarks").And.NotContain("personal_funds_transfer");
    req.Reference.Should().Be(fields.Reference);
  }

  [Theory]
  [InlineData("transfer.", "PAID", TransferOutcome.Settled)]
  [InlineData("payout.transfer.", "PAID", TransferOutcome.Settled)]
  [InlineData("transfer.", "SETTLED", TransferOutcome.Settled)]
  [InlineData("payout.transfer.", "FAILED", TransferOutcome.Failed)]
  [InlineData("transfer.", "CANCELLED", TransferOutcome.Failed)]
  [InlineData("payout.transfer.", "REJECTED", TransferOutcome.Failed)]
  [InlineData("transfer.", "RETURNED", TransferOutcome.Failed)]
  [InlineData("payout.transfer.", "IN_APPROVAL", TransferOutcome.InFlight)]
  [InlineData("transfer.", "SCHEDULED", TransferOutcome.InFlight)]
  [InlineData("payout.transfer.", "PROCESSING", TransferOutcome.InFlight)]
  [InlineData("transfer.", "SENT", TransferOutcome.InFlight)]
  public void Both_event_names_route_and_classify(string prefix, string status, TransferOutcome expected)
  {
    var evt = new AirwallexEvent
    {
      Name = prefix + status.ToLowerInvariant(),
      Data = new()
      {
        Object = new()
        {
          RequestId = $"{Id}-2",
          Id = "transfer-2",
          Status = status,
        }
      }
    };
    AirwallexEventAdapter.IsTransferEvent(evt).Should().BeTrue();
    var result = new AirwallexEventAdapter().ProcessTransferEvent(evt);
    result.WithdrawalId.Should().Be(Id);
    result.Attempt.Should().Be(2);
    result.Outcome.Should().Be(expected);
  }

  [Theory]
  [InlineData("duplicate_request_id", "details")]
  [InlineData("request_id_duplicate", "params")]
  public void Duplicate_create_recovers_existing_id_without_new_payment(string code, string field)
  {
    using var response = new HttpResponseMessage(HttpStatusCode.BadRequest);
    var json = JsonSerializer.Serialize(new Dictionary<string, object>
    {
      ["code"] = code,
      [field] = new { id = Id, request_id = "req-1" },
    });
    AirWallexClient.TryReadDuplicateTransfer(response, json, "req-1", out var recovered).Should().BeTrue();
    recovered.Should().Be(Id.ToString());
    AirWallexClient.TryReadDuplicateTransfer(response, json, "another-request", out _).Should().BeFalse();
    AirWallexClient.TryReadDuplicateTransfer(response, "{}", "req-1", out _).Should().BeFalse();
  }
}
