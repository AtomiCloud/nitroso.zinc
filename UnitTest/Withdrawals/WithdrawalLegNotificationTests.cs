using App.Modules.Withdrawals.Data;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging.Abstractions;
using App.StartUp.Database;
using App.StartUp.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace UnitTest.Withdrawals;

public class WithdrawalLegNotificationTests
{
  [Fact]
  public void Combined_leg_and_email_snapshot_has_no_pending_model_changes()
  {
    // Model comparison only. Port1 is deliberately unusable; no connection opens.
    using var db = new MainDbContext(new OfflineOptions(), NullLoggerFactory.Instance);
    db.Database.HasPendingModelChanges().Should().BeFalse();
  }
  [Fact]
  public async Task Completion_maps_each_legs_own_receipt_beneficiary_and_manual_evidence_to_Z7()
  {
    var w = Example(); var id = w.Principal.Id;
    var switched = Leg(id, 1, WithdrawalLegRail.Card) with { Status = WithdrawalLegStatus.SwitchedToPayNow, Fee = 1, Net = 9 };
    var automatic = Leg(id, 2, WithdrawalLegRail.PayNow) with { PayNowFullName = "FIRST PERSON", PayNowPhone = "+65-91234567" };
    var manual = Leg(id, 3, WithdrawalLegRail.PayNow) with { PayNowFullName = "SECOND PERSON", PayNowPhone = "+65-81112222", Receipt = "manual.png" };
    w = w with { Principal = w.Principal with { Legs = [switched, automatic, manual] } };
    byte[] pdf = "%PDF-own-transfer"u8.ToArray();
    var emails = new Emails();
    await Adapter(emails).TryNotify(w, new Dictionary<Guid, byte[]> { [automatic.Id] = pdf });
    emails.Completed.Should().Be(1);
    var sent = emails.Legs!;
    sent.Single(l => l.Id == switched.Id.ToString()).Should().Match<WithdrawalEmailLeg>(l =>
      l.Status == WithdrawalEmailLegStatus.SwitchedToPayNow && l.Gross == 10 && l.Fee == 1 && l.Net == 9);
    sent.Single(l => l.Id == automatic.Id.ToString()).ReceiptPdf.Should().BeSameAs(pdf);
    sent.Single(l => l.Id == automatic.Id.ToString()).PayNowFullName.Should().Be("FIRST PERSON");
    var paidByHand = sent.Single(l => l.Id == manual.Id.ToString());
    paidByHand.PaidByHand.Should().BeTrue(); paidByHand.ReceiptPdf.Should().BeNull();
    paidByHand.PayNowPhone.Should().Be("+65-81112222");
  }

  [Fact]
  public async Task A_card_part_paid_out_as_cash_by_hand_is_not_described_as_a_card_refund_but_a_hand_refund_to_the_card_is()
  {
    var w = Example(); var id = w.Principal.Id;
    var cashOut = Leg(id, 1, WithdrawalLegRail.Card) with { Receipt = "cash.png", HandPaidVia = HandPaidVia.PayNow };
    var cardRefund = Leg(id, 2, WithdrawalLegRail.Card) with { Receipt = "dash.png", HandPaidVia = HandPaidVia.CardManualRefund };
    var paynow = Leg(id, 3, WithdrawalLegRail.PayNow) with { Receipt = "bank.png", HandPaidVia = HandPaidVia.Bank };
    w = w with { Principal = w.Principal with { Legs = [cashOut, cardRefund, paynow] } };
    var emails = new Emails();
    await Adapter(emails).TryNotify(w, new Dictionary<Guid, byte[]>());
    emails.Completed.Should().Be(1, "the normal Completed email, once");
    var sent = emails.Legs!;
    sent.Single(l => l.Id == cashOut.Id.ToString()).Should().Match<WithdrawalEmailLeg>(l => l.PaidByHand && l.ManualRemainder);
    sent.Single(l => l.Id == cardRefund.Id.ToString()).Should().Match<WithdrawalEmailLeg>(l => l.PaidByHand && !l.ManualRemainder);
    sent.Single(l => l.Id == paynow.Id.ToString()).Should().Match<WithdrawalEmailLeg>(l => l.PaidByHand && !l.ManualRemainder);
  }

  [Fact]
  public async Task Missing_details_calls_the_Z7_notice_without_a_completion_notice()
  {
    var w = Example();
    w = w with { Principal = w.Principal with { Status = new() { Status = WithdrawStatus.RequireManualIntervention }, ManualReason = "paynow_details_required" } };
    var emails = new Emails(); await Adapter(emails).TryNotify(w, new Dictionary<Guid, byte[]>());
    emails.Details.Should().Be(1); emails.Completed.Should().Be(0);
  }

  [Fact]
  public async Task Legacy_and_post_settlement_failures_never_send_piece_completion_email()
  {
    var w = Example(); var emails = new Emails();
    await Adapter(emails).TryNotify(w with { Principal = w.Principal with { Flow = WithdrawalFlow.Legacy } }, new Dictionary<Guid, byte[]>());
    await Adapter(emails).TryNotify(w with { Principal = w.Principal with { Legs = [Leg(w.Principal.Id, 1, WithdrawalLegRail.PayNow) with { PostSettlementFailure = true }] } }, new Dictionary<Guid, byte[]>());
    emails.Completed.Should().Be(0); emails.Details.Should().Be(0);
    var probe = new WithdrawalPiecesFlowProbe();
    probe.IsLegacy(w).Should().BeFalse();
    probe.IsLegacy(w with { Principal = w.Principal with { Flow = WithdrawalFlow.Legacy } }).Should().BeTrue();
  }

  [Fact]
  public async Task Each_card_leg_returned_to_the_wallet_gets_its_own_notice_and_absorbed_legs_none()
  {
    var w = Example(); var id = w.Principal.Id;
    var paid = Leg(id, 1, WithdrawalLegRail.Card);
    var returned = Leg(id, 2, WithdrawalLegRail.Card) with { Status = WithdrawalLegStatus.ReturnedToWallet };
    var absorbed = Leg(id, 3, WithdrawalLegRail.Card) with { Status = WithdrawalLegStatus.ReturnedToWallet, Fee = 10, Net = 0, AbsorbedByFee = true };
    var emails = new Emails();
    await Adapter(emails).TryNotify(w with { Principal = w.Principal with { Legs = [paid, returned, absorbed] } }, new Dictionary<Guid, byte[]>());
    emails.Returned.Should().Equal(returned.Id);
    emails.Completed.Should().Be(1, "leg 1 was paid: the completion email still goes out");
    emails.Legs!.Single(l => l.Id == returned.Id.ToString()).Status.Should().Be(WithdrawalEmailLegStatus.ReturnedToWallet);
  }

  [Fact]
  public async Task A_retry_of_one_email_never_sends_its_siblings_so_history_that_was_never_delivered_stays_unsent()
  {
    var w = Example(); var id = w.Principal.Id;
    var returnedA = Leg(id, 1, WithdrawalLegRail.Card) with { Status = WithdrawalLegStatus.ReturnedToWallet };
    var returnedB = Leg(id, 2, WithdrawalLegRail.Card) with { Status = WithdrawalLegStatus.ReturnedToWallet };
    var paid = Leg(id, 3, WithdrawalLegRail.Card);
    w = w with { Principal = w.Principal with { Legs = [returnedA, returnedB, paid] } };
    var emails = new Emails();
    await Adapter(emails).TryNotify(w, new Dictionary<Guid, byte[]>(), new WithdrawalEmailKey(id, WithdrawalEmailKind.CardRefundReturned, returnedB.Id));
    emails.Returned.Should().Equal(returnedB.Id);
    emails.Completed.Should().Be(0);
    emails.Details.Should().Be(0);

    var completed = new Emails();
    await Adapter(completed).TryNotify(w, new Dictionary<Guid, byte[]>(), new WithdrawalEmailKey(id, WithdrawalEmailKind.Completed));
    completed.Completed.Should().Be(1);
    completed.Returned.Should().BeEmpty();

    var details = w with { Principal = w.Principal with { Status = new() { Status = WithdrawStatus.RequireManualIntervention }, ManualReason = "paynow_details_required" } };
    var onlyDetails = new Emails();
    await Adapter(onlyDetails).TryNotify(details, new Dictionary<Guid, byte[]>(), new WithdrawalEmailKey(id, WithdrawalEmailKind.PayNowDetailsRequired));
    (onlyDetails.Details, onlyDetails.Returned.Count, onlyDetails.Completed).Should().Be((1, 0, 0));
    var noDetails = new Emails();
    await Adapter(noDetails).TryNotify(details, new Dictionary<Guid, byte[]>(), new WithdrawalEmailKey(id, WithdrawalEmailKind.CardRefundReturned, returnedA.Id));
    noDetails.Details.Should().Be(0);
  }

  [Fact]
  public async Task A_failed_refund_paid_by_hand_never_prints_its_arn_and_is_not_waited_for()
  {
    var w = Example(); var id = w.Principal.Id;
    var at = new DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc);
    WithdrawalRefundFragment Fragment(RefundFragmentStatus status) => new()
    {
      Id = Guid.NewGuid(), WithdrawalId = id, PaymentId = Guid.NewGuid(), PaymentIntentId = "int_x", AirwallexRefundId = "rf_x",
      AcquirerReferenceNumber = "74FAILED0000000000000001", RequestId = "r", Amount = 10, Status = status, CreatedAt = at, SettledAt = at,
    };
    // the refund FAILED (an in-flight event had stored an ARN), then an admin paid the leg by hand: a hand receipt on the leg
    var byHand = Leg(id, 1, WithdrawalLegRail.Card) with { Receipt = "receipt/1.pdf", Refund = Fragment(RefundFragmentStatus.Failed) };
    var emails = new Emails();
    await Adapter(emails).TryNotify(w with { Principal = w.Principal with { Legs = [byHand] } }, new Dictionary<Guid, byte[]>());
    var sent = emails.Legs!.Single();
    (sent.PaidByHand, sent.CardArn, sent.SettledAt).Should().Be((true, null, null));
    // a hand receipt on a leg that also has a settled refund: still a hand payment, never a card ARN
    var both = Leg(id, 2, WithdrawalLegRail.Card) with { Receipt = "receipt/2.pdf", Refund = Fragment(RefundFragmentStatus.Settled) };
    var emails2 = new Emails();
    await Adapter(emails2).TryNotify(w with { Principal = w.Principal with { Legs = [both] } }, new Dictionary<Guid, byte[]>());
    emails2.Legs!.Single().CardArn.Should().BeNull();
    // a failed refund with no receipt (returned to the wallet etc.) never shows an ARN either
    var failed = Leg(id, 3, WithdrawalLegRail.Card) with { Refund = Fragment(RefundFragmentStatus.Failed) };
    var emails3 = new Emails();
    await Adapter(emails3).TryNotify(w with { Principal = w.Principal with { Legs = [failed] } }, new Dictionary<Guid, byte[]>());
    emails3.Legs!.Single().CardArn.Should().BeNull();
  }

  [Fact]
  public async Task A_card_leg_hands_the_arn_and_settle_time_of_its_refund_to_the_email()
  {
    var w = Example(); var id = w.Principal.Id;
    var settled = new DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc);
    var leg = Leg(id, 1, WithdrawalLegRail.Card) with { Refund = new WithdrawalRefundFragment
    {
      Id = Guid.NewGuid(), WithdrawalId = id, PaymentId = Guid.NewGuid(), PaymentIntentId = "int_x", AirwallexRefundId = "rf_x",
      AcquirerReferenceNumber = "74123456789012345678901", RequestId = "r", Amount = 10, Status = RefundFragmentStatus.Settled,
      CreatedAt = settled, SettledAt = settled,
    } };
    var emails = new Emails();
    await Adapter(emails).TryNotify(w with { Principal = w.Principal with { Legs = [leg] } }, new Dictionary<Guid, byte[]>());
    var sent = emails.Legs!.Single();
    (sent.CardArn, sent.SettledAt).Should().Be(("74123456789012345678901", settled));
  }

  [Fact]
  public async Task Email_failure_is_reported_without_throwing_after_the_money_committed()
  {
    var emails = new Emails { Fail = true };
    await Adapter(emails).TryNotify(Example(), new Dictionary<Guid, byte[]>());
    emails.Completed.Should().Be(1);
  }

  private static WithdrawalLegNotifications Adapter(Emails emails) => new(emails, NullLogger<WithdrawalLegNotifications>.Instance);
  private static WithdrawalLeg Leg(Guid id, int number, WithdrawalLegRail rail) => new() {
    Id = Guid.NewGuid(), WithdrawalId = id, LegNo = number, Rail = rail, Status = WithdrawalLegStatus.Completed,
    Gross = 10, Fee = 0, Net = 10,
  };
  private static Withdrawal Example() => new() {
    Principal = new() { Id = Guid.NewGuid(), CreatedAt = DateTime.UtcNow, Flow = WithdrawalFlow.Pieces,
      Status = new() { Status = WithdrawStatus.Completed },
      Record = new() { Amount = 20, Method = WithdrawalMethod.Pieces, PayeeName = "CURRENT PERSON", PayNowNumber = "+65-91234567" },
      Complete = null, Payout = null },
    User = new() { Id = "synthetic-user", Record = new() { Username = "Synthetic" } },
    Wallet = new() { Id = Guid.NewGuid(), UserId = "synthetic-user", Record = new() { Usable = 0, WithdrawReserve = 0, BookingReserve = 0 } },
    Completer = null,
  };
  private sealed class Emails : IWithdrawalEmailService
  {
    public int Completed { get; private set; }
    public int Details { get; private set; }
    public bool Fail { get; init; }
    public IReadOnlyList<WithdrawalEmailLeg>? Legs { get; private set; }
    public Task<Result<EmailSendOutcome>> SendWithdrawalCompleted(Withdrawal w, IReadOnlyList<WithdrawalEmailLeg> legs)
    {
      Completed++; Legs = legs;
      return Task.FromResult<Result<EmailSendOutcome>>(Fail ? new InvalidOperationException("synthetic delivery failure") : EmailSendOutcome.Sent);
    }
    public Task<Result<EmailSendOutcome>> SendPayNowDetailsRequired(Withdrawal w) { Details++; return Task.FromResult<Result<EmailSendOutcome>>(EmailSendOutcome.Sent); }
    public Task<Result<EmailSendOutcome>> SendCancelledUpgrade(Withdrawal w) => throw new InvalidOperationException("Pieces flow must not send upgrade-cancel mail");
    public List<Guid> Returned { get; } = [];
    public Task<Result<EmailSendOutcome>> SendCardRefundReturned(Withdrawal w, WithdrawalLeg leg) { Returned.Add(leg.Id); return Task.FromResult<Result<EmailSendOutcome>>(EmailSendOutcome.Sent); }
  }
  private sealed class OfflineOptions : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => new() {
      [MainDbContext.Key] = new() { Host = "127.0.0.1", Port = 1, User = "offline", Password = "", Database = "offline", AutoMigrate = false },
    };
    public Dictionary<string, DatabaseOption> Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }
}
