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
    decimal? deposit = 30m
  ) =>
    new()
    {
      PaymentId = Guid.NewGuid(),
      IntentId = intent,
      Status = status,
      Amount = amount,
      CapturedAmount = captured,
      DepositAmount = deposit,
    };

  // attempts: (status, method, captured_amount)
  private static GatewayIntentFact Fact(
    string intent,
    string intentStatus,
    decimal captured,
    params (string Status, string? Method, decimal Captured)[] attempts
  ) =>
    new()
    {
      IntentId = intent,
      Status = intentStatus,
      CapturedAmount = captured,
      Attempts = attempts
        .Select(a => new GatewayAttemptFact
        {
          Status = a.Status,
          PaymentMethodType = a.Method,
          CapturedAmount = a.Captured,
        })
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
    var plan = Plan(row, Fact("int_a", intentStatus, 30m, (attempt, method, 30m)));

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
  public void A_cancelled_gateway_intent_with_a_paid_attempt_restores_a_requires_row()
  {
    var row = Row("int_c", "REQUIRES_CUSTOMER_ACTION");
    var plan = Plan(
      row,
      Fact("int_c", "CANCELLED", 0m, ("CANCELLED", "card", 0m), ("PAID", "card", 30m))
    );

    plan.Repairs.Should().ContainSingle().Which.NewStatus.Should().Be("SUCCEEDED");
  }

  [Fact]
  public void The_paid_attempts_captured_amount_is_authoritative_over_the_intents()
  {
    var row = Row("int_d", amount: 50m, deposit: 47.5m);
    var plan = Plan(row, Fact("int_d", "SUCCEEDED", 50m, ("PAID", "card", 47.5m)));

    plan.Repairs.Should().ContainSingle().Which.NewCaptured.Should().Be(47.5m);
  }

  // a production write needs attempt-level proof: the intent's own figure
  // (even when it equals the Deposit) is report-only without a paid attempt
  // stating its captured amount
  [Fact]
  public void Without_an_attempt_figure_the_intents_captured_amount_never_authorises_a_restore()
  {
    var row = Row("int_d2", amount: 50m, deposit: 47.5m);
    var plan = Plan(row, Fact("int_d2", "SUCCEEDED", 47.5m));

    var repair = plan.Repairs.Should().ContainSingle().Subject;
    repair.Kind.Should().Be(PaymentRepairKind.AmountMismatch);
    repair.IsApplicable.Should().BeFalse();
    // refund room may still use the intent figure (display / planning only)
    plan.RefundRoomByIntent.Should().ContainKey("int_d2");
  }

  // a non-regressed row keeps its report label even without attempt evidence
  [Fact]
  public void A_cancelled_row_without_attempt_evidence_stays_unexpected_state()
  {
    var row = Row("int_d4", "CANCELLED", captured: 0m, deposit: 30m);
    var plan = Plan(row, Fact("int_d4", "SUCCEEDED", 30m));

    var repair = plan.Repairs.Should().ContainSingle().Subject;
    repair.Kind.Should().Be(PaymentRepairKind.UnexpectedState);
    repair.IsApplicable.Should().BeFalse();
  }

  [Fact]
  public void A_paid_attempt_without_a_stated_amount_never_authorises_a_restore_via_the_intent()
  {
    var row = Row("int_d3", amount: 30m, deposit: 30m);
    var plan = Plan(row, Fact("int_d3", "SUCCEEDED", 30m, ("PAID", "card", 0m)));

    var repair = plan.Repairs.Should().ContainSingle().Subject;
    repair.Kind.Should().Be(PaymentRepairKind.AmountMismatch);
    repair.IsApplicable.Should().BeFalse();
  }

  [Fact]
  public void An_unstated_captured_amount_is_never_guessed_from_the_stored_intent_amount()
  {
    // the gateway shows the money in but states no captured figure anywhere:
    // the stored Amount (30) equals the Deposit (30), and still nothing is applied
    var row = Row("int_e", amount: 30m, deposit: 30m);
    var plan = Plan(row, Fact("int_e", "REQUIRES_PAYMENT_METHOD", 0m, ("PAID", "paynow", 0m)));

    var repair = plan.Repairs.Should().ContainSingle().Subject;
    repair.Kind.Should().Be(PaymentRepairKind.AmountMismatch);
    repair.KindName.Should().Be("amount-mismatch");
    repair.IsApplicable.Should().BeFalse();
    repair.Evidence.Should().Contain("captured=unknown");
    plan.RefundRoomByIntent.Should().BeEmpty();
    plan.UnknownRoomIntents.Should().Equal("int_e");
  }

  [Fact]
  public void A_gateway_amount_that_differs_from_the_deposit_is_report_only()
  {
    var row = Row("int_e2", amount: 30m, deposit: 30m);
    var plan = Plan(row, Fact("int_e2", "SUCCEEDED", 40m, ("PAID", "card", 40m)));

    var repair = plan.Repairs.Should().ContainSingle().Subject;
    repair.Kind.Should().Be(PaymentRepairKind.AmountMismatch);
    repair.IsApplicable.Should().BeFalse();
    repair.Evidence.Should().Contain("captured=40.00").And.Contain("deposit=30.00");
  }

  [Fact]
  public void Two_paid_attempts_are_ambiguous_and_never_restored()
  {
    var row = Row("int_e3", deposit: 30m);
    var plan = Plan(
      row,
      Fact("int_e3", "SUCCEEDED", 30m, ("PAID", "card", 30m), ("SETTLED", "card", 30m))
    );

    plan.Repairs.Should().ContainSingle().Which.Kind.Should().Be(PaymentRepairKind.AmountMismatch);
  }

  [Fact]
  public void A_second_money_taking_attempt_is_ambiguous_even_when_it_states_no_amount()
  {
    var row = Row("int_e4", deposit: 30m);
    var plan = Plan(
      row,
      Fact("int_e4", "SUCCEEDED", 50m, ("PAID", "card", 30m), ("SETTLED", "card", 0m))
    );

    plan.Repairs.Should().ContainSingle().Which.Kind.Should().Be(PaymentRepairKind.AmountMismatch);
  }

  [Fact]
  public void Only_the_incident_shape_is_repaired_other_states_are_report_only()
  {
    // CANCELLED, or a partial captured figure, is outside the regressed REQUIRES_* + 0 cohort
    foreach (var (status, captured) in new[] { ("CANCELLED", 0m), ("REQUIRES_PAYMENT_METHOD", 10m), ("PENDING", 0m) })
    {
      var plan = Plan(Row("int_f", status, captured: captured), Fact("int_f", "SUCCEEDED", 30m, ("PAID", "card", 30m)));

      var repair = plan.Repairs.Should().ContainSingle().Subject;
      repair.Kind.Should().Be(PaymentRepairKind.UnexpectedState, status);
      repair.KindName.Should().Be("unexpected-state");
      repair.IsApplicable.Should().BeFalse();
    }
  }

  [Fact]
  public void Money_without_a_deposit_row_is_a_missed_credit_and_never_applicable()
  {
    var row = Row("int_g", deposit: null);
    var plan = Plan(row, Fact("int_g", "SUCCEEDED", 30m, ("PAID", "card", 30m)));

    var repair = plan.Repairs.Should().ContainSingle().Subject;
    repair.Kind.Should().Be(PaymentRepairKind.MissedCredit);
    repair.KindName.Should().Be("missed-credit");
    repair.IsApplicable.Should().BeFalse("a missed credit is report-only, never auto-credited");
  }

  [Fact]
  public void An_already_correct_row_needs_no_repair()
  {
    var row = Row("int_h", "SUCCEEDED", captured: 30m);
    var plan = Plan(row, Fact("int_h", "SUCCEEDED", 30m, ("SETTLED", "card", 30m)));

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
    var row = Row("int_j", "REQUIRES_PAYMENT_METHOD", deposit: null);
    var plan = Plan(
      row,
      Fact(
        "int_j",
        "REQUIRES_PAYMENT_METHOD",
        0m,
        ("FAILED", "card", 0m),
        ("CANCELLED", "card", 0m)
      )
    );

    plan.Repairs.Should().BeEmpty();
    plan.UnknownRoomIntents.Should().BeEmpty();
  }

  [Fact]
  public void A_deposit_row_without_gateway_evidence_is_not_restored()
  {
    var row = Row("int_k");
    var plan = Plan(row, Fact("int_k", "REQUIRES_PAYMENT_METHOD", 0m, ("FAILED", "card", 0m)));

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
  public void Refund_room_uses_only_the_gateways_captured_figure()
  {
    // stored captured is 100 but the gateway states 25: the room is read from 25
    var row = Row("int_o", "SUCCEEDED", captured: 100m);
    var fact = Fact("int_o", "SUCCEEDED", 25m, ("PAID", "card", 25m)) with
    {
      Refunds = [new GatewayRefundFact { Amount = 5m, Status = "SETTLED" }],
    };
    PaymentSync.Plan([row], new Dictionary<string, GatewayIntentFact> { ["int_o"] = fact })
      .RefundRoomByIntent["int_o"]
      .Should()
      .Be(20m);
  }

  [Fact]
  public void Refund_room_is_unknown_when_a_credited_row_has_no_stated_captured_figure()
  {
    var row = Row("int_o2", "SUCCEEDED", captured: 30m);
    var plan = Plan(row, Fact("int_o2", "SUCCEEDED", 0m));

    plan.RefundRoomByIntent.Should().NotContainKey("int_o2");
    plan.UnknownRoomIntents.Should().Equal("int_o2");
  }

  [Fact]
  public void A_credited_row_with_no_stated_captured_figure_has_an_unknown_refund_room()
  {
    var row = Row("int_o3", "REQUIRES_PAYMENT_METHOD", captured: 0m, deposit: 30m);
    var plan = Plan(row, Fact("int_o3", "REQUIRES_PAYMENT_METHOD", 0m));

    plan.Repairs.Should().BeEmpty();
    plan.UnknownRoomIntents.Should().Equal("int_o3");
  }

  [Fact]
  public void Planning_the_repaired_state_again_yields_nothing()
  {
    var row = Row("int_p");
    var fact = Fact("int_p", "REQUIRES_PAYMENT_METHOD", 0m, ("PAID", "card", 30m));
    var first = Plan(row, fact).Repairs.Single();

    var repaired = row with { Status = first.NewStatus, CapturedAmount = first.NewCaptured };
    Plan(repaired, fact).Repairs.Should().BeEmpty();
  }

  [Fact]
  public void The_plan_hash_covers_applicable_repairs_only()
  {
    var a = Plan(Row("int_q"), Fact("int_q", "SUCCEEDED", 30m, ("PAID", "card", 30m))).Repairs;

    var hash = PaymentSync.PlanHash(a);
    hash.Should().HaveLength(32);
    PaymentSync.PlanHash(a.ToArray()).Should().Be(hash);

    var changed = a.Select(r => r with { NewCaptured = r.NewCaptured + 1m });
    PaymentSync.PlanHash(changed).Should().NotBe(hash);

    var missed = Plan(Row("int_r", deposit: null), Fact("int_r", "SUCCEEDED", 30m)).Repairs;
    PaymentSync
      .PlanHash(a.Concat(missed))
      .Should()
      .Be(hash, "report-only rows are never written, so they are not part of the hash");
  }
}

public class ResyncTokenTests
{
  private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

  [Fact]
  public void A_token_round_trips_scope_cursor_page_size_and_plan_hash()
  {
    var cursor = ResyncCursor.Encode(Guid.NewGuid());
    var token = ResyncToken.Issue(Now, "all", cursor, 50, "abc123");

    ResyncToken.TryParse(token, out var data).Should().BeTrue();
    data.IssuedAt.Should().Be(Now);
    data.Scope.Should().Be("all");
    data.Cursor.Should().Be(cursor);
    data.PageSize.Should().Be(50);
    data.PlanHash.Should().Be("abc123");
  }

  [Fact]
  public void A_scope_containing_the_separator_still_round_trips()
  {
    var token = ResyncToken.Issue(Now, "auth|user|1", null, 0, "h");

    ResyncToken.TryParse(token, out var data).Should().BeTrue();
    data.Scope.Should().Be("auth|user|1");
    data.Cursor.Should().BeEmpty();
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("not a token")]
  [InlineData("bm9wZQ")] // base64url("nope")
  public void Garbage_does_not_parse(string? token)
  {
    ResyncToken.TryParse(token, out _).Should().BeFalse();
  }

  [Fact]
  public void A_token_is_fresh_for_30_minutes_only()
  {
    var token = ResyncToken.Issue(Now, "all", null, 100, "h");
    ResyncToken.TryParse(token, out var data);

    ResyncToken.IsFresh(data, Now.AddMinutes(30)).Should().BeTrue();
    ResyncToken.IsFresh(data, Now.AddMinutes(31)).Should().BeFalse();
    ResyncToken.IsFresh(data, Now.AddMinutes(-10)).Should().BeFalse("it cannot come from the future");
  }

  [Fact]
  public void A_cursor_round_trips_and_rejects_garbage()
  {
    var id = Guid.NewGuid();
    ResyncCursor.TryDecode(ResyncCursor.Encode(id), out var back).Should().BeTrue();
    back.Should().Be(id);
    ResyncCursor.TryDecode("xyz", out _).Should().BeFalse();
    ResyncCursor.TryDecode("", out _).Should().BeFalse();
  }
}
