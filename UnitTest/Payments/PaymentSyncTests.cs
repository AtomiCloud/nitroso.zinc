using Domain.Payment;
using FluentAssertions;

namespace UnitTest.Payments;

// Fixtures are shaped like the prod rows the audit found: a payment whose
// Deposit ledger row exists (the wallet was credited) but whose Payments row
// was overwritten to REQUIRES_* with CapturedAmount 0 by an out-of-order
// webhook, while Airwallex shows the attempt PAID / SETTLED / CAPTURE_REQUESTED.
public class PaymentSyncTests
{
  private static StoredPaymentFact Row(
    string intent,
    string status = "REQUIRES_PAYMENT_METHOD",
    decimal amount = 30m,
    decimal captured = 0m,
    bool deposit = true
  ) =>
    new()
    {
      PaymentId = Guid.NewGuid(),
      IntentId = intent,
      Status = status,
      Amount = amount,
      CapturedAmount = captured,
      HasDepositRow = deposit,
    };

  private static GatewayIntentFact Fact(
    string intent,
    string intentStatus,
    decimal captured,
    params (string Status, string? Method)[] attempts
  ) =>
    new()
    {
      IntentId = intent,
      Status = intentStatus,
      CapturedAmount = captured,
      Attempts = attempts
        .Select(a => new GatewayAttemptFact { Status = a.Status, PaymentMethodType = a.Method })
        .ToArray(),
    };

  private static PaymentSyncPlan Plan(StoredPaymentFact row, GatewayIntentFact fact) =>
    PaymentSync.Plan([row], new Dictionary<string, GatewayIntentFact> { [row.IntentId] = fact });

  [Theory]
  [InlineData("REQUIRES_PAYMENT_METHOD", "REQUIRES_PAYMENT_METHOD", "PAID", "paynow")]
  [InlineData("REQUIRES_CUSTOMER_ACTION", "REQUIRES_CUSTOMER_ACTION", "SETTLED", "card")]
  [InlineData("REQUIRES_PAYMENT_METHOD", "REQUIRES_PAYMENT_METHOD", "CAPTURE_REQUESTED", "googlepay")]
  public void Regressed_row_with_a_paid_attempt_is_restored(
    string stored,
    string intentStatus,
    string attempt,
    string method
  )
  {
    var row = Row("int_a", stored);
    var plan = Plan(row, Fact("int_a", intentStatus, 30m, (attempt, method)));

    var repair = plan.Repairs.Should().ContainSingle().Subject;
    repair.Kind.Should().Be(PaymentRepairKind.RestoreSucceeded);
    repair.KindName.Should().Be("restore-succeeded");
    repair.OldStatus.Should().Be(stored);
    repair.OldCaptured.Should().Be(0m);
    repair.NewStatus.Should().Be("SUCCEEDED");
    repair.NewCaptured.Should().Be(30m);
    repair.Evidence.Should().Contain(attempt).And.Contain(method);
    repair.IsApplicable.Should().BeTrue();
  }

  [Fact]
  public void Cancelled_intent_with_a_paid_attempt_is_restored()
  {
    var row = Row("int_c", "REQUIRES_CUSTOMER_ACTION");
    var plan = Plan(
      row,
      Fact("int_c", "CANCELLED", 30m, ("CANCELLED", "card"), ("PAID", "card"))
    );

    plan.Repairs.Should().ContainSingle().Which.NewStatus.Should().Be("SUCCEEDED");
  }

  [Fact]
  public void Captured_comes_from_the_gateway_not_the_stored_amount()
  {
    var row = Row("int_d", amount: 50m);
    var plan = Plan(row, Fact("int_d", "SUCCEEDED", 47.5m));

    plan.Repairs.Should().ContainSingle().Which.NewCaptured.Should().Be(47.5m);
  }

  [Fact]
  public void Missing_captured_figure_falls_back_to_the_intent_amount_and_says_so()
  {
    var row = Row("int_e", amount: 30m);
    var plan = Plan(row, Fact("int_e", "REQUIRES_PAYMENT_METHOD", 0m, ("PAID", "paynow")));

    var repair = plan.Repairs.Should().ContainSingle().Subject;
    repair.NewCaptured.Should().Be(30m);
    repair.Evidence.Should().Contain("captured-from-intent-amount");
  }

  [Fact]
  public void A_regressed_cancelled_row_yields_to_the_money()
  {
    var row = Row("int_f", "CANCELLED");
    var plan = Plan(row, Fact("int_f", "SUCCEEDED", 30m));

    plan.Repairs.Should().ContainSingle().Which.Kind.Should().Be(PaymentRepairKind.RestoreSucceeded);
  }

  [Fact]
  public void Money_without_a_deposit_row_is_a_missed_credit_and_never_applicable()
  {
    var row = Row("int_g", deposit: false);
    var plan = Plan(row, Fact("int_g", "SUCCEEDED", 30m, ("PAID", "card")));

    var repair = plan.Repairs.Should().ContainSingle().Subject;
    repair.Kind.Should().Be(PaymentRepairKind.MissedCredit);
    repair.KindName.Should().Be("missed-credit");
    repair.IsApplicable.Should().BeFalse("a missed credit is report-only, never auto-credited");
  }

  [Fact]
  public void An_already_correct_row_needs_no_repair()
  {
    var row = Row("int_h", "SUCCEEDED", captured: 30m);
    var plan = Plan(row, Fact("int_h", "SUCCEEDED", 30m, ("SETTLED", "card")));

    plan.Repairs.Should().BeEmpty();
  }

  [Fact]
  public void A_succeeded_row_is_frozen_even_if_the_gateway_figure_differs()
  {
    // the status guard freezes captured once SUCCEEDED: not a repair
    var row = Row("int_i", "SUCCEEDED", captured: 30m);
    var plan = Plan(row, Fact("int_i", "SUCCEEDED", 31m));

    plan.Repairs.Should().BeEmpty();
  }

  [Fact]
  public void A_payment_that_never_took_money_is_left_alone()
  {
    var row = Row("int_j", "REQUIRES_PAYMENT_METHOD", deposit: false);
    var plan = Plan(
      row,
      Fact("int_j", "REQUIRES_PAYMENT_METHOD", 0m, ("FAILED", "card"), ("CANCELLED", "card"))
    );

    plan.Repairs.Should().BeEmpty();
  }

  [Fact]
  public void A_deposit_row_without_gateway_evidence_is_not_restored()
  {
    var row = Row("int_k");
    var plan = Plan(row, Fact("int_k", "REQUIRES_PAYMENT_METHOD", 0m, ("FAILED", "card")));

    plan.Repairs.Should().BeEmpty();
  }

  [Fact]
  public void Unverified_facts_are_reported_but_never_applicable()
  {
    var row = Row("int_l");
    var plan = Plan(row, Fact("int_l", "SUCCEEDED", 30m) with { Verified = false });

    var repair = plan.Repairs.Should().ContainSingle().Subject;
    repair.Verified.Should().BeFalse();
    repair.IsApplicable.Should().BeFalse();
    repair.Evidence.Should().Contain("last-known-unverified");
  }

  [Fact]
  public void Intents_the_gateway_did_not_answer_for_are_skipped()
  {
    var plan = PaymentSync.Plan([Row("int_m")], new Dictionary<string, GatewayIntentFact>());
    plan.Repairs.Should().BeEmpty();
    plan.RefundRoomByIntent.Should().BeEmpty();
  }

  [Fact]
  public void Refund_room_is_captured_minus_every_non_failed_refund()
  {
    var row = Row("int_n", "SUCCEEDED", captured: 100m);
    var fact = Fact("int_n", "SUCCEEDED", 100m) with
    {
      Refunds =
      [
        new GatewayRefundFact { Amount = 30m, Status = "SETTLED" },
        new GatewayRefundFact { Amount = 10m, Status = "RECEIVED" },
        new GatewayRefundFact { Amount = 20m, Status = "FAILED" },
      ],
    };

    PaymentSync.Plan([row], new Dictionary<string, GatewayIntentFact> { ["int_n"] = fact })
      .RefundRoomByIntent["int_n"]
      .Should()
      .Be(60m, "the FAILED refund returned no money out");
  }

  [Fact]
  public void Refund_room_never_goes_negative()
  {
    PaymentSync
      .RefundRoom(10m, [new GatewayRefundFact { Amount = 15m, Status = "SETTLED" }])
      .Should()
      .Be(0m);
  }

  [Fact]
  public void Refund_room_of_a_restorable_row_uses_the_restored_captured_amount()
  {
    var row = Row("int_o");
    var fact = Fact("int_o", "REQUIRES_PAYMENT_METHOD", 0m, ("PAID", "card")) with
    {
      Refunds = [new GatewayRefundFact { Amount = 5m, Status = "SETTLED" }],
    };
    PaymentSync.Plan([row], new Dictionary<string, GatewayIntentFact> { ["int_o"] = fact })
      .RefundRoomByIntent["int_o"]
      .Should()
      .Be(25m);
  }

  [Fact]
  public void Planning_the_repaired_state_again_yields_nothing()
  {
    var row = Row("int_p");
    var fact = Fact("int_p", "REQUIRES_PAYMENT_METHOD", 0m, ("PAID", "card"));
    var first = Plan(row, fact).Repairs.Single();

    var repaired = row with { Status = first.NewStatus, CapturedAmount = first.NewCaptured };
    Plan(repaired, fact).Repairs.Should().BeEmpty();
  }

  [Fact]
  public void The_confirm_token_covers_scope_and_applicable_repairs_only()
  {
    var a = Plan(Row("int_q"), Fact("int_q", "SUCCEEDED", 30m)).Repairs;
    var again = a.ToArray();

    var token = PaymentSync.ConfirmToken("all", a);
    token.Should().HaveLength(32);
    PaymentSync.ConfirmToken("ALL ", again).Should().Be(token, "scope is normalised");
    PaymentSync.ConfirmToken("user-1", a).Should().NotBe(token);

    var changed = a.Select(r => r with { NewCaptured = r.NewCaptured + 1m });
    PaymentSync.ConfirmToken("all", changed).Should().NotBe(token);

    var missed = Plan(Row("int_r", deposit: false), Fact("int_r", "SUCCEEDED", 30m)).Repairs;
    PaymentSync
      .ConfirmToken("all", a.Concat(missed))
      .Should()
      .Be(token, "report-only rows are never written, so they are not part of the token");
  }
}
