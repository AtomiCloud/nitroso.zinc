using System.Text.Json;
using App.Modules.Payments.Airwallex;
using Domain.Payment;

namespace UnitTest.Payments;

// Which time dates a credit: the gateway's capture time (the earliest of the
// "last changed" times it gives, each an upper bound), clamped to
// [payment created, now]; unknown = now. An unreadable timestamp is unknown and
// never fails the response (that would block the credit).
public class DepositPaidTimeTests
{
  private static readonly DateTime Created = new(2026, 12, 19, 6, 0, 0, DateTimeKind.Utc);
  private static readonly DateTime Now = new(2026, 12, 19, 8, 41, 0, DateTimeKind.Utc);

  [Fact]
  public void Unknown_paid_time_is_now() =>
    PaymentService.CreditTime(null, Created, Now).Should().Be(Now);

  [Fact]
  public void A_paid_time_inside_the_bounds_is_kept()
  {
    var paid = new DateTime(2026, 12, 19, 6, 3, 0, DateTimeKind.Utc);
    var at = PaymentService.CreditTime(paid, Created, Now);
    at.Should().Be(paid);
    at.Kind.Should().Be(DateTimeKind.Utc);
  }

  [Fact]
  public void A_paid_time_before_the_payment_existed_is_clamped_to_its_creation() =>
    PaymentService.CreditTime(Created.AddMinutes(-5), Created, Now).Should().Be(Created);

  [Fact]
  public void A_paid_time_in_the_future_is_clamped_to_now() =>
    PaymentService.CreditTime(Now.AddHours(1), Created, Now).Should().Be(Now);

  [Fact]
  public void A_payment_created_after_now_by_clock_skew_still_never_dates_past_now() =>
    PaymentService.CreditTime(Now.AddMinutes(-1), Now.AddSeconds(5), Now).Should().Be(Now);

  private static AirwallexPaymentIntentRes Intent(string json) =>
    AirwallexJson.Read<AirwallexPaymentIntentRes>(json);

  [Fact]
  public void The_intent_GET_takes_the_earliest_of_the_intent_and_the_paying_attempt_time()
  {
    var intent = Intent("""
      { "id": "int_1", "status": "SUCCEEDED", "captured_amount": 5, "updated_at": "2026-12-19T06:03:09+0000",
        "latest_payment_attempt": { "id": "att_1", "status": "PAID", "updated_at": "2026-12-19T06:03:07+0000",
          "payment_method": { "type": "googlepay" } } }
      """);
    AirwallexPaidAt.FromIntent(intent).Should().Be(new DateTime(2026, 12, 19, 6, 3, 7, DateTimeKind.Utc));
  }

  [Fact]
  public void A_settled_attempt_updated_a_day_later_never_moves_the_paid_time_later()
  {
    var intent = Intent("""
      { "id": "int_1", "status": "SUCCEEDED", "captured_amount": 5, "updated_at": "2026-12-19T06:03:09Z",
        "latest_payment_attempt": { "id": "att_1", "status": "SETTLED", "updated_at": "2026-12-20T02:00:00Z" } }
      """);
    AirwallexPaidAt.FromIntent(intent).Should().Be(new DateTime(2026, 12, 19, 6, 3, 9, DateTimeKind.Utc));
  }

  [Fact]
  public void An_attempt_that_took_no_money_never_dates_the_payment()
  {
    var intent = Intent("""
      { "id": "int_1", "status": "SUCCEEDED", "captured_amount": 5, "updated_at": "2026-12-19T06:03:09Z",
        "latest_payment_attempt": { "id": "att_0", "status": "FAILED", "updated_at": "2026-12-19T05:00:00Z" } }
      """);
    AirwallexPaidAt.FromIntent(intent).Should().Be(new DateTime(2026, 12, 19, 6, 3, 9, DateTimeKind.Utc));
  }

  [Fact]
  public void Unreadable_timestamps_are_unknown_and_never_break_the_intent_or_its_method()
  {
    var intent = Intent("""
      { "id": "int_1", "status": "SUCCEEDED", "captured_amount": 5, "updated_at": "yesterday-ish",
        "latest_payment_attempt": { "id": "att_1", "status": "PAID", "updated_at": 12345,
          "payment_method": { "type": "card", "card": { "brand": "visa", "last4": "4242", "fingerprint": "fp" } } } }
      """);
    AirwallexPaidAt.FromIntent(intent).Should().BeNull();
    AirwallexMethodExtractor.FromAttempt(intent.LatestPaymentAttempt)!.Method.Should().Be("card");
    intent.CapturedAmount.Should().Be(5m);
  }

  [Fact]
  public void Object_or_array_timestamps_are_unknown_and_the_rest_of_the_intent_still_reads()
  {
    var intent = Intent("""
      { "id": "int_1", "status": "SUCCEEDED", "updated_at": { "nested": ["x", 1] }, "captured_amount": 5,
        "latest_payment_attempt": { "id": "att_1", "status": "PAID", "updated_at": [1, 2, { "a": null }],
          "payment_method": { "type": "paynow" } } }
      """);
    AirwallexPaidAt.FromIntent(intent).Should().BeNull();
    (intent.CapturedAmount, intent.LatestPaymentAttempt!.PaymentMethod!.Type).Should().Be((5m, "paynow"));
  }

  [Fact]
  public void An_unreadable_attempt_timestamp_never_loses_the_webhooks_method()
  {
    using var doc = JsonDocument.Parse("""
      { "id": "att_1", "status": "PAID", "updated_at": "garbage",
        "payment_method": { "type": "card", "card": { "brand": "visa", "last4": "4242", "fingerprint": "fp" } } }
      """);
    AirwallexMethodExtractor.FromEventAttempt(doc.RootElement.Clone())!.CardLast4.Should().Be("4242");
  }

  [Fact]
  public void A_webhook_takes_the_earliest_of_payload_attempt_and_event_times()
  {
    var evt = AirwallexEventAdapter.ParseWebhookEvent("""
      { "id": "evt_1", "name": "payment_intent.succeeded", "created_at": "2026-12-19T06:03:10+0000",
        "data": { "object": { "id": "int_1", "request_id": "6f9619ff-8b86-d011-b42d-00c04fc964ff", "status": "SUCCEEDED",
          "amount": 5, "captured_amount": 5, "currency": "SGD", "merchant_order_id": "6f9619ff-8b86-d011-b42d-00c04fc964ff",
          "updated_at": "2026-12-19T06:03:09+0000",
          "latest_payment_attempt": { "id": "att_1", "status": "PAID", "updated_at": "2026-12-19T06:03:08+0000" } } } }
      """)!;
    AirwallexPaidAt.FromEvent(evt).Should().Be(new DateTime(2026, 12, 19, 6, 3, 8, DateTimeKind.Utc));
    var (_, record, complete) = new AirwallexEventAdapter().ProcessEvent(evt);
    complete.Should().BeTrue();
    record.PaidAt.Should().Be(new DateTime(2026, 12, 19, 6, 3, 8, DateTimeKind.Utc));
  }

  [Fact]
  public void A_non_succeeded_webhook_carries_no_paid_time()
  {
    var evt = AirwallexEventAdapter.ParseWebhookEvent("""
      { "id": "evt_1", "name": "payment_intent.requires_payment_method", "created_at": "2026-12-19T06:03:10+0000",
        "data": { "object": { "id": "int_1", "request_id": "6f9619ff-8b86-d011-b42d-00c04fc964ff", "status": "REQUIRES_PAYMENT_METHOD",
          "amount": 5, "captured_amount": 0, "currency": "SGD", "merchant_order_id": "6f9619ff-8b86-d011-b42d-00c04fc964ff",
          "updated_at": "2026-12-19T06:03:09+0000" } } }
      """)!;
    new AirwallexEventAdapter().ProcessEvent(evt).Item2.PaidAt.Should().BeNull();
  }

  [Fact]
  public void No_timestamp_at_all_is_unknown() =>
    AirwallexPaidAt.FromIntent(Intent("""{ "id": "int_1", "status": "SUCCEEDED", "captured_amount": 5 }""")).Should().BeNull();
}

// the client's own body -> model read (Client.GetPaymentIntent uses ToObj)
internal static class AirwallexJson
{
  public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json)!;
}
