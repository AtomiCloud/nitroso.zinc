using System.Security.Claims;
using System.Text.RegularExpressions;
using App.Modules.Withdrawals.API.V1;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using CSharp_Result;
using Domain;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;

namespace UnitTest.Withdrawals;

// The ONE withdrawal receipt: a PDF per final withdrawal covering every leg, old-style and new-style.
// Sample PDFs for review: RECEIPT_SAMPLES_DIR=/abs/dir dotnet test --filter WithdrawalReceiptPdfTests
public class WithdrawalReceiptPdfTests
{
  private static readonly Guid Id = Guid.Parse("5b1f0a52-3c7e-4d19-8a66-0d2f6c9e41aa");
  private static readonly DateTime Created = new(2026, 12, 20, 2, 0, 0, DateTimeKind.Utc);
  private static readonly DateTime Done = new(2026, 12, 24, 9, 30, 0, DateTimeKind.Utc);
  private const string ARN = "74123456789012345678901";

  private static Withdrawal Make(WithdrawalPrincipal p, IReadOnlyList<WithdrawalRefundFragment>? refunds = null) => new()
  {
    Principal = p,
    User = new() { Id = "user-1", Record = new() { Username = "Jane", Email = "jane@example.com", EmailNotifications = false } },
    Wallet = new() { Id = Guid.NewGuid(), UserId = "user-1", Record = new() { Usable = 0, BookingReserve = 0, WithdrawReserve = 0 } },
    Completer = null,
    Refunds = refunds ?? [],
  };

  private static WithdrawalPrincipal Base(WithdrawalRecord record, WithdrawStatus status = WithdrawStatus.Completed) => new()
  {
    Id = Id,
    CreatedAt = Created,
    Status = new() { Status = status },
    Record = record,
    Complete = status == WithdrawStatus.Pending ? null : new() { CompletedAt = Done, CompleterId = null, Note = "ok", Receipt = null },
    Payout = null,
  };

  // ---- fixtures ---------------------------------------------------------------------------

  public static Withdrawal LegacyPayNow() => Make(Base(new() { Amount = 100m, Method = WithdrawalMethod.PayNow, PayNowNumber = "+65-91234567", PayeeName = "Jane Ann Tan" }) with
  {
    Payout = new()
    {
      ConfirmationNumber = "9b16d1d4-716c-4c4e-87ac-aafc5a352720", Attempt = 1, Fee = 4m, GatewayStatus = "PAID",
      Reference = "BB WITHDRAWAL $96.00 5b1f0a52",
    },
  });

  private static readonly Guid PayVisa = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
  private static readonly Guid PayGoogle = Guid.Parse("00000000-0000-0000-0000-0000000000a2");

  public static IReadOnlyDictionary<Guid, ReceiptCardInfo> Cards() => new Dictionary<Guid, ReceiptCardInfo>
  {
    [PayVisa] = new("visa", "4242", "card"),
    [PayGoogle] = new("mastercard", "9876", "googlepay"),
  };

  private static WithdrawalRefundFragment Fragment(int index, Guid payment, decimal amount, RefundFragmentStatus status, string? arn, int attempt = 1) => new()
  {
    Id = Guid.NewGuid(), WithdrawalId = Id, PaymentId = payment, PaymentIntentId = "int_" + index,
    AirwallexRefundId = "rfd_" + index, AcquirerReferenceNumber = arn,
    RequestId = $"{Id}-{attempt}-{index}", Amount = amount, Status = status, CreatedAt = Created,
    SettledAt = status == RefundFragmentStatus.Settled ? Done.AddDays(-1) : null,
  };

  public static Withdrawal LegacyCardCompleted() => Make(
    Base(new() { Amount = 50m, Method = WithdrawalMethod.CardRefund, PayNowNumber = null }) with
    {
      Payout = new() { ConfirmationNumber = null, Attempt = 1, Fee = 2m, GatewayStatus = "SETTLED" },
    },
    [
      Fragment(0, PayVisa, 30m, RefundFragmentStatus.Settled, ARN),
      Fragment(1, PayGoogle, 18m, RefundFragmentStatus.Settled, null),
    ]);

  public static Withdrawal LegacyCardRefused() => Make(
    Base(new() { Amount = 50m, Method = WithdrawalMethod.CardRefund, PayNowNumber = null }, WithdrawStatus.Rejected) with
    {
      Payout = new() { ConfirmationNumber = null, Attempt = 1, Fee = 2m, GatewayStatus = "FAILED" },
    },
    [Fragment(0, PayVisa, 20m, RefundFragmentStatus.Failed, null), Fragment(1, PayGoogle, 28m, RefundFragmentStatus.Failed, null)]);

  private static WithdrawalLeg Leg(int no, WithdrawalLegRail rail, decimal gross, decimal fee, WithdrawalLegStatus status = WithdrawalLegStatus.Completed) => new()
  {
    Id = Guid.NewGuid(), WithdrawalId = Id, LegNo = no, Rail = rail, Gross = gross, Fee = fee, Net = gross - fee, Status = status, Attempt = 1,
    CompletedAt = status == WithdrawalLegStatus.Completed ? Done.AddHours(-no) : null,
  };

  // S$100 requested: card Visa 4242 (S$30, ARN), card Google Pay (S$20, no ARN yet), PayNow (S$25 net, 1 fee),
  // a returned card leg (S$20 gross, S$1 kept as fee), a leg the fee swallowed (S$5)
  public static Withdrawal PiecesMixed()
  {
    var legs = new[]
    {
      Leg(1, WithdrawalLegRail.Card, 31m, 1m) with
      {
        Card = new PieceCard("visa", "4242"),
        Refund = Fragment(0, PayVisa, 30m, RefundFragmentStatus.Settled, ARN),
      },
      Leg(2, WithdrawalLegRail.Card, 20m, 0m) with
      {
        Card = new PieceCard("mastercard", "9876"), CardVia = "googlepay",
        Refund = Fragment(1, PayGoogle, 20m, RefundFragmentStatus.Settled, null),
      },
      Leg(3, WithdrawalLegRail.PayNow, 26m, 1m) with
      {
        PayNowFullName = "Tan Wei Ming", PayNowPhone = "+65-87654321",
        Payout = new() { ConfirmationNumber = "0c3f9e21-5a7b-4c1d-9e8f-112233445566", Attempt = 1, Fee = 1m, GatewayStatus = "PAID", Reference = "BB 25.00" },
      },
      Leg(4, WithdrawalLegRail.Card, 20m, 0m, WithdrawalLegStatus.ReturnedToWallet) with
      {
        Card = new PieceCard("visa", "1111"), FeeRetained = 1m, ReturnedAt = Done.AddHours(-2),
        Refund = Fragment(2, PayVisa, 20m, RefundFragmentStatus.Failed, null),
      },
      Leg(5, WithdrawalLegRail.Card, 3m, 3m) with { AbsorbedByFee = true, Card = new PieceCard("visa", "4242") },
    };
    return Make(Base(new() { Amount = 100m, Method = WithdrawalMethod.Pieces, PayNowNumber = null }) with
    {
      Flow = WithdrawalFlow.Pieces, Legs = legs,
      // fee collected: 1 + 0 + 1 + 3 (absorbed) + 1 (kept from the returned leg) = 6; paid 30+20+25 = 75; returned 19
      FinalFee = 6m,
    });
  }

  public static Withdrawal PiecesAllReturned() => Make(Base(new() { Amount = 40m, Method = WithdrawalMethod.Pieces, PayNowNumber = null }, WithdrawStatus.Rejected) with
  {
    Flow = WithdrawalFlow.Pieces,
    Legs = [Leg(1, WithdrawalLegRail.Card, 40m, 0m, WithdrawalLegStatus.ReturnedToWallet) with { Card = new PieceCard("visa", "4242"), ReturnedAt = Done }],
    Complete = null,
  });

  // ---- content ----------------------------------------------------------------------------

  private static WithdrawalReceiptContent C(Withdrawal w, IReadOnlyDictionary<Guid, ReceiptCardInfo>? cards = null) =>
    new WithdrawalReceiptPdf().Content(w, cards ?? Cards());

  private static IEnumerable<string> AllText(WithdrawalReceiptContent c) => c.Lines
    .SelectMany(l => new[] { l.Title, l.Status, l.Amount }.Concat(l.Details.SelectMany(d => new[] { d.Label, d.Value })));

  [Fact]
  public void Classic_paynow_masks_the_payee_and_phone_and_shows_the_transfer()
  {
    var c = C(LegacyPayNow());
    c.Outcome.Should().Be("COMPLETED");
    var line = c.Lines.Should().ContainSingle().Subject;
    line.Kind.Should().Be("paynow");
    line.Amount.Should().Be("96.00");
    line.Details.Should().Contain(new WithdrawalReceiptDetail("Paid to", "Jane A. T."));
    line.Details.Should().Contain(new WithdrawalReceiptDetail("PayNow mobile", "ending •••• 4567"));
    line.Details.Should().Contain(new WithdrawalReceiptDetail("Airwallex transfer ID", "9b16d1d4-716c-4c4e-87ac-aafc5a352720"));
    line.Details.Should().Contain(d => d.Label == "Airwallex request ID" && d.Value == Id + "-1");
    string.Join(" ", AllText(c)).Should().NotContain("91234567").And.NotContain("Ann Tan");
    (c.AmountRequested, c.Fee, c.PaidOut, c.Returned).Should().Be(("100.00", "-4.00", "96.00", null));
    c.FeeLabel.Should().Be("Withdrawal fee (4%)");
    c.RequestedAt.Should().Be("20 Dec 2026 10:00:00 SGT");
    c.ClosedAt.Should().Be("24 Dec 2026 17:30:00 SGT");
    c.ReceiptNumber.Should().Be("WR-20261224-5B1F0A523C7E");
  }

  [Fact]
  public void Classic_paynow_paid_by_hand_does_not_invent_a_transfer_id()
  {
    var w = LegacyPayNow();
    w = w with { Principal = w.Principal with { Payout = null, Complete = w.Principal.Complete! with { CompleterId = "admin-1", Receipt = "r.png" } } };
    var line = C(w).Lines.Single();
    line.Amount.Should().Be("100.00");
    line.Details.Should().NotContain(d => d.Label.StartsWith("Airwallex"));
    line.Kind.Should().Be("manual");
    line.Status.Should().Be("Paid by hand");
    line.Details.Should().Contain(d => d.Label == "Payment" && d.Value.Contains("by our team"));
    C(w).Notes.Should().NotContain(WithdrawalReceiptBuilder.PayNowNote, "a hand payment was not sent through Airwallex");
  }

  [Fact]
  public void Classic_card_refund_lists_each_refund_with_its_card_and_arn_when_known()
  {
    var c = C(LegacyCardCompleted());
    c.Lines.Select(l => l.Kind).Should().Equal("card", "card");
    var visa = c.Lines[0];
    visa.Title.Should().Be("Visa •••• 4242");
    visa.Amount.Should().Be("30.00");
    visa.Details.Should().Contain(new WithdrawalReceiptDetail(WithdrawalReceiptBuilder.ArnLabel, ARN));
    visa.Details.Should().Contain(new WithdrawalReceiptDetail("Airwallex refund ID", "rfd_0"));
    var wallet = c.Lines[1];
    wallet.Title.Should().Be("Mastercard via Google Pay", "a phone-wallet payment never shows its device token's last 4");
    wallet.Amount.Should().Be("18.00");
    wallet.Details.Should().Contain(new WithdrawalReceiptDetail(WithdrawalReceiptBuilder.ArnLabel, WithdrawalReceiptBuilder.ArnPending));
    string.Join(" ", AllText(c)).Should().NotContain("9876");
    (c.AmountRequested, c.Fee, c.PaidOut).Should().Be(("50.00", "-2.00", "48.00"));
    c.Notes.Should().Contain(WithdrawalReceiptBuilder.CardNote);
  }

  [Fact]
  public void A_later_arn_shows_up_because_the_receipt_is_rendered_from_current_state()
  {
    var before = C(LegacyCardCompleted());
    var w = LegacyCardCompleted();
    var refunds = w.Refunds.Select(r => r.RequestId.EndsWith("-1") ? r with { AcquirerReferenceNumber = "70000000000000000000009" } : r).ToList();
    var after = C(w with { Refunds = refunds });
    before.Lines[1].Details.Should().Contain(d => d.Label == WithdrawalReceiptBuilder.ArnLabel && d.Value == WithdrawalReceiptBuilder.ArnPending);
    after.Lines[1].Details.Should().Contain(d => d.Label == WithdrawalReceiptBuilder.ArnLabel && d.Value == "70000000000000000000009");
    after.ReceiptNumber.Should().Be(before.ReceiptNumber, "the number is stable across regenerations");
  }

  [Fact]
  public void Classic_card_completed_by_hand_adds_one_line_for_what_the_refunds_do_not_cover()
  {
    var w = LegacyCardCompleted();
    w = w with
    {
      Principal = w.Principal with { Complete = w.Principal.Complete! with { CompleterId = "admin-1" } },
      Refunds = [w.Refunds[0]],
    };
    var c = C(w);
    c.Lines.Should().HaveCount(2);
    // zinc cannot know how an admin paid by hand (47 of 57 prod ones were PayNow): never "card refund", no statement note
    c.Lines[1].Kind.Should().Be("manual");
    c.Lines[1].Title.Should().Be(WithdrawalReceiptBuilder.PaidByHandLabel);
    c.Lines[1].Status.Should().Be("Paid by hand");
    c.Lines[1].Amount.Should().Be("18.00");
    c.Lines[1].Details.Should().NotContain(d => d.Label == WithdrawalReceiptBuilder.ArnLabel);
  }

  [Fact]
  public void Classic_card_refused_by_the_card_shows_the_money_went_back_to_the_wallet()
  {
    var c = C(LegacyCardRefused());
    c.Outcome.Should().Be("RETURNED TO WALLET");
    c.AllReturned.Should().BeTrue();
    c.Lines.Select(l => l.Kind).Should().Equal("returned", "returned");
    c.Lines.Sum(l => decimal.Parse(l.Amount)).Should().Be(50m, "the refused refunds plus the uncharged fee share add up to the whole withdrawal");
    c.Lines.Select(l => l.Status).Should().OnlyContain(s => s == "Returned to wallet");
    c.Lines[0].Details.Should().Contain(d => d.Label == "What happened" && d.Value == WithdrawalReceiptBuilder.ReturnedWhy);
    (c.PaidOut, c.Returned, c.Fee).Should().Be(("0.00", "-50.00", "0.00"));
    c.HeroLabel.Should().Be("Returned to your wallet");
    c.HeroAmount.Should().Be("50.00");
    c.Notes.Should().Contain(WithdrawalReceiptBuilder.ReturnedNote);
  }

  [Fact]
  public void Classic_card_with_a_settled_refund_among_refused_ones_is_left_to_finance_not_receipted()
  {
    var w = LegacyCardRefused();
    w = w with { Refunds = [w.Refunds[0], w.Refunds[1] with { Status = RefundFragmentStatus.Settled, SettledAt = Done }] };
    var act = () => C(w);
    act.Should().Throw<WithdrawalReceiptUnavailableException>().Which.Code.Should().Be(WithdrawalReceiptBuilder.NothingToReceipt);
  }

  [Fact]
  public void Pieces_receipt_covers_card_wallet_paynow_returned_and_fee_swallowed_legs()
  {
    var c = C(PiecesMixed());
    c.Outcome.Should().Be("PARTLY RETURNED");
    c.Lines.Select(l => l.Kind).Should().Equal("card", "card", "paynow", "returned");
    c.Lines[0].Title.Should().Be("Visa •••• 4242");
    c.Lines[0].Amount.Should().Be("30.00");
    c.Lines[0].Details.Should().Contain(new WithdrawalReceiptDetail(WithdrawalReceiptBuilder.ArnLabel, ARN));
    c.Lines[1].Title.Should().Be("Mastercard via Google Pay");
    c.Lines[1].Details.Should().Contain(d => d.Label == WithdrawalReceiptBuilder.ArnLabel && d.Value == WithdrawalReceiptBuilder.ArnPending);
    c.Lines[2].Amount.Should().Be("25.00");
    c.Lines[2].Details.Should().Contain(new WithdrawalReceiptDetail("Paid to", "Tan W. M."));
    c.Lines[2].Details.Should().Contain(new WithdrawalReceiptDetail("PayNow mobile", "ending •••• 4321"));
    c.Lines[2].Details.Should().Contain(d => d.Label == "Airwallex request ID" && d.Value == $"{Id}-L3-1");
    c.Lines[3].Title.Should().Be("Visa •••• 1111");
    c.Lines[3].Amount.Should().Be("19.00");
    c.Lines[3].Details.Should().Contain(d => d.Label == "Kept as withdrawal fee" && d.Value == "1.00");
    (c.AmountRequested, c.Fee, c.Returned, c.PaidOut).Should().Be(("100.00", "-6.00", "-19.00", "75.00"));
    (100m - 6m - 19m).Should().Be(75m);
    string.Join(" ", AllText(c)).Should().NotContain("87654321").And.NotContain("Wei Ming").And.NotContain("9876");
  }

  [Fact]
  public void Pieces_fee_is_summed_from_the_legs_when_no_final_fee_was_stored()
  {
    var w = PiecesMixed();
    w = w with { Principal = w.Principal with { FinalFee = null } };
    // own fees 1 + 0 + 1 + 3 (absorbed) plus the 1 the returned leg left in the reserve
    C(w).Fee.Should().Be("-6.00");
  }

  [Fact]
  public void Pieces_with_every_card_leg_returned_is_a_returned_to_wallet_receipt()
  {
    var c = C(PiecesAllReturned());
    c.Outcome.Should().Be("RETURNED TO WALLET");
    c.Lines.Should().ContainSingle().Which.Amount.Should().Be("40.00");
    c.ClosedLabel.Should().Be("Returned on");
    c.ClosedAt.Should().Be("24 Dec 2026 17:30:00 SGT");
  }

  [Theory]
  [InlineData(WithdrawStatus.Pending)]
  [InlineData(WithdrawStatus.Processing)]
  [InlineData(WithdrawStatus.RequireManualIntervention)]
  public void An_open_withdrawal_has_no_receipt(WithdrawStatus status)
  {
    var w = PiecesMixed();
    w = w with { Principal = w.Principal with { Status = new() { Status = status } } };
    WithdrawalReceiptBuilder.Unavailable(w).Should().Be(WithdrawalReceiptBuilder.NotFinal);
    var act = () => C(w);
    act.Should().Throw<WithdrawalReceiptUnavailableException>().Which.Code.Should().Be(WithdrawalReceiptBuilder.NotFinal);
  }

  [Fact]
  public void A_completed_withdrawal_with_a_leg_still_in_flight_is_not_final()
  {
    var w = PiecesMixed();
    w = w with { Principal = w.Principal with { Legs = w.Principal.Legs.Select((l, i) => i == 2 ? l with { Status = WithdrawalLegStatus.Processing } : l).ToArray() } };
    WithdrawalReceiptBuilder.Unavailable(w).Should().Be(WithdrawalReceiptBuilder.NotFinal);
  }

  [Fact]
  public void A_payout_that_failed_after_settlement_has_no_receipt()
  {
    var w = LegacyPayNow();
    w = w with { Principal = w.Principal with { Payout = w.Principal.Payout! with { PostSettlementFailure = true } } };
    WithdrawalReceiptBuilder.Unavailable(w).Should().Be(WithdrawalReceiptBuilder.NothingToReceipt);
  }

  [Theory]
  [InlineData(WithdrawStatus.Rejected)]
  [InlineData(WithdrawStatus.Cancel)]
  public void A_rejected_or_cancelled_withdrawal_where_no_money_moved_has_no_receipt(WithdrawStatus status)
  {
    var w = LegacyPayNow();
    w = w with { Principal = w.Principal with { Status = new() { Status = status } } };
    var act = () => C(w);
    act.Should().Throw<WithdrawalReceiptUnavailableException>().Which.Code.Should().Be(WithdrawalReceiptBuilder.NothingToReceipt);
  }

  // ---- review fixes ------------------------------------------------------------------------

  [Fact]
  public void A_hand_completed_classic_card_receipt_never_says_card_refund_or_airwallex_for_the_hand_part()
  {
    var w = LegacyCardCompleted();
    w = w with
    {
      Principal = w.Principal with { Complete = w.Principal.Complete! with { CompleterId = "admin-1" } },
      Refunds = [],
    };
    var c = C(w);
    c.Lines.Should().ContainSingle().Which.Kind.Should().Be("manual");
    c.Notes.Should().NotContain(WithdrawalReceiptBuilder.CardNote).And.NotContain(WithdrawalReceiptBuilder.PayNowNote);
    var text = Text(Render(w), out _);
    text.Should().Contain(WithdrawalReceiptBuilder.PaidByHandLabel).And.NotContain("AIRWALLEX").And.NotContain("Card refund").And.NotContain("ARN");
  }

  [Fact]
  public void A_hand_paid_pieces_card_leg_is_neutral_too()
  {
    var w = PiecesMixed();
    w = w with { Principal = w.Principal with { Legs = w.Principal.Legs.Select(l => l.LegNo == 1 ? l with { Receipt = "r1.png" } : l).ToArray() } };
    var c = C(w);
    c.Lines[0].Kind.Should().Be("manual");
    c.Lines[0].Title.Should().Be(WithdrawalReceiptBuilder.PaidByHandLabel);
    c.Lines[0].Details.Should().NotContain(d => d.Label == WithdrawalReceiptBuilder.ArnLabel || d.Label.StartsWith("Airwallex"));
    c.Lines[0].Details.Should().NotContain(d => d.Value.Contains("4242"));
  }

  private const string FailedTransfer = "failed-transfer-0000-aaaa";

  [Fact]
  public void A_pieces_paynow_leg_paid_by_hand_after_a_failed_transfer_never_shows_the_failed_transfer_as_the_payment()
  {
    var w = PiecesMixed();
    w = w with
    {
      Principal = w.Principal with
      {
        Legs = w.Principal.Legs.Select(l => l.LegNo == 3
          ? l with { Receipt = "hand.png", Payout = l.Payout! with { ConfirmationNumber = FailedTransfer, GatewayStatus = "FAILED" } } : l).ToArray(),
      },
    };
    var c = C(w);
    var line = c.Lines.Single(l => l.Title == "PayNow payout");
    line.Kind.Should().Be("manual");
    line.Status.Should().Be("Paid by hand");
    line.Details.Should().NotContain(d => d.Value.Contains(FailedTransfer) || d.Label.StartsWith("Airwallex"));
    line.Details.Should().Contain(d => d.Label == "Paid by hand on");
    c.Notes.Should().NotContain(WithdrawalReceiptBuilder.PayNowNote);
    Text(Render(w), out _).Should().NotContain(FailedTransfer);
  }

  [Fact]
  public void A_classic_paynow_paid_by_hand_after_a_failed_transfer_never_shows_the_failed_transfer()
  {
    var w = LegacyPayNow();
    w = w with
    {
      Principal = w.Principal with
      {
        Payout = w.Principal.Payout! with { ConfirmationNumber = FailedTransfer, GatewayStatus = "FAILED" },
        Complete = w.Principal.Complete! with { CompleterId = "admin-1", Receipt = "hand.png" },
      },
    };
    var c = C(w);
    c.Lines.Should().ContainSingle().Which.Details.Should().NotContain(d => d.Value.Contains(FailedTransfer));
    c.Lines[0].Status.Should().Be("Paid by hand");
    Text(Render(w), out _).Should().NotContain(FailedTransfer);
  }

  [Fact]
  public void A_force_completed_paynow_keeps_its_real_transfer_id()
  {
    var w = LegacyPayNow(); // Receipt null: the transfer really happened
    w = w with { Principal = w.Principal with { Complete = w.Principal.Complete! with { CompleterId = "admin-1" } } };
    var line = C(w).Lines.Single();
    line.Kind.Should().Be("paynow");
    line.Details.Should().Contain(d => d.Label == "Airwallex transfer ID");
  }

  [Fact]
  public void Reconciled_card_refunds_keep_their_arn_whatever_the_method_of_the_row()
  {
    var recon = Fragment(0, PayVisa, 30m, RefundFragmentStatus.Settled, ARN) with { RequestId = $"{Id}-recon-rfd_9" };
    // stored as PayNow (most reconciled rows are)
    var payNow = LegacyPayNow();
    payNow = payNow with { Refunds = [recon] };
    var c = C(payNow);
    c.Lines.Select(l => l.Kind).Should().Equal("card", "paynow");
    c.Lines[0].Details.Should().Contain(new WithdrawalReceiptDetail(WithdrawalReceiptBuilder.ArnLabel, ARN));
    c.Lines[1].Amount.Should().Be("66.00", "only what the card refund does not cover stays a PayNow line");
    // stored as a card refund whose own attempt failed
    var card = LegacyCardCompleted();
    card = card with { Refunds = [Fragment(0, PayVisa, 48m, RefundFragmentStatus.Failed, null, attempt: 1), recon with { Amount = 48m }] };
    var c2 = C(card);
    c2.Lines.Should().ContainSingle().Which.Details.Should().Contain(new WithdrawalReceiptDetail(WithdrawalReceiptBuilder.ArnLabel, ARN));
  }

  [Theory]
  [InlineData("김민수 이")]
  [InlineData("สมชาย ใจดี")]
  [InlineData("علي حسن")]
  public void A_payee_name_no_font_covers_prints_as_dots_instead_of_failing_the_download(string name)
  {
    var w = LegacyPayNow();
    w = w with { Principal = w.Principal with { Record = w.Principal.Record with { PayeeName = name } } };
    var text = Text(Render(w), out var pages);
    pages.Should().Be(1);
    text.Should().Contain("Paid to •••").And.NotContain(name.Split(' ')[0]);
  }

  [Fact]
  public void The_fee_percentage_is_of_what_was_paid_plus_the_fee()
  {
    var c = C(PiecesMixed());
    // fee 6.00, paid 75.00: 6 / 81
    c.FeeLabel.Should().Be("Withdrawal fee (7.41%)");
    C(LegacyPayNow()).FeeLabel.Should().Be("Withdrawal fee (4%)");
  }

  [Fact]
  public void An_old_classic_row_without_a_recorded_fee_says_so_instead_of_stating_zero()
  {
    var w = LegacyPayNow();
    w = w with { Principal = w.Principal with { Payout = null, Complete = w.Principal.Complete! with { CompleterId = "admin-1", Receipt = "r.png" } } };
    var c = C(w);
    c.Fee.Should().Be(WithdrawalReceiptBuilder.FeeNotRecorded);
    c.TotalLabel.Should().Be("Total (fee not recorded)");
    c.HeroLabel.Should().Be("Amount withdrawn");
    c.Notes.Should().Contain(WithdrawalReceiptBuilder.FeeUnknownNote);
    var text = Text(Render(w), out _);
    text.Should().Contain("not recorded").And.NotContain("Total paid out");
    // a recorded fee of 0 is still a real 0.00
    var zero = LegacyPayNow();
    zero = zero with { Principal = zero.Principal with { Payout = zero.Principal.Payout! with { Fee = 0m } } };
    C(zero).Fee.Should().Be("0.00");
  }

  [Fact]
  public void The_stored_final_fee_wins_over_the_leg_fees_and_the_difference_goes_back_to_the_wallet()
  {
    var w = PiecesMixed();
    w = w with { Principal = w.Principal with { FinalFee = 2.50m } };
    var c = C(w);
    c.Fee.Should().Be("-2.50");
    c.PaidOut.Should().Be("75.00");
    c.Returned.Should().Be("-22.50", "100 - 2.50 - 75");
    // the returned leg explains 19.00; the other 3.50 is the fee that was not due
    c.Lines.Last().Title.Should().Be(WithdrawalReceiptBuilder.FeeReturnedTitle);
    c.Lines.Last().Amount.Should().Be("3.50");
  }

  [Fact]
  public void A_receipt_whose_legs_cannot_add_up_to_the_request_is_refused()
  {
    var w = PiecesMixed();
    w = w with { Principal = w.Principal with { FinalFee = 30m } };
    var act = () => C(w);
    act.Should().Throw<WithdrawalReceiptUnavailableException>().Which.Code.Should().Be(WithdrawalReceiptBuilder.NothingToReceipt);
  }

  [Fact]
  public void A_leg_that_failed_after_settlement_has_no_receipt_even_when_the_withdrawal_row_is_clean()
  {
    var w = PiecesMixed();
    w = w with { Principal = w.Principal with { Legs = w.Principal.Legs.Select(l => l.LegNo == 3 ? l with { PostSettlementFailure = true } : l).ToArray() } };
    WithdrawalReceiptBuilder.Unavailable(w).Should().Be(WithdrawalReceiptBuilder.NothingToReceipt);
    w = PiecesMixed();
    w = w with { Principal = w.Principal with { Legs = w.Principal.Legs.Select(l => l.LegNo == 3 ? l with { Payout = l.Payout! with { PostSettlementFailure = true } } : l).ToArray() } };
    WithdrawalReceiptBuilder.Unavailable(w).Should().Be(WithdrawalReceiptBuilder.NothingToReceipt);
  }

  [Fact]
  public void Only_the_refunds_of_the_current_payout_attempt_are_listed()
  {
    var w = LegacyCardCompleted();
    // attempt 1 left a stale settled fragment; the payout is on attempt 2 with its own two refunds
    var stale = Fragment(7, PayVisa, 99m, RefundFragmentStatus.Settled, "STALE-ARN-0000", attempt: 1);
    var current = w.Refunds.Select(r => r with { RequestId = r.RequestId.Replace($"{Id}-1-", $"{Id}-2-") }).ToList();
    w = w with { Principal = w.Principal with { Payout = w.Principal.Payout! with { Attempt = 2 } }, Refunds = [stale, .. current] };
    var c = C(w);
    c.Lines.Should().HaveCount(2);
    string.Join(" ", AllText(c)).Should().NotContain("STALE-ARN-0000").And.NotContain("99.00");
  }

  [Fact]
  public void A_leg_of_a_google_pay_withdrawal_with_no_recorded_wallet_still_never_prints_a_device_last4()
  {
    // an older leg: CardVia was not stored, the source says the money is grouped by Google Pay
    var w = PiecesMixed();
    var source = new WithdrawalSource("wallet:googlepay:visa", WithdrawalSourceKind.Card, new PieceCard("visa", null));
    w = w with
    {
      Principal = w.Principal with
      {
        Source = source,
        Legs = w.Principal.Legs.Select(l => l.LegNo == 1 ? l with { CardVia = null, Card = new PieceCard("visa", "7777") } : l).ToArray(),
      },
    };
    var c = C(w);
    c.Lines[0].Title.Should().Be("Visa via Google Pay");
    Text(Render(w), out _).Should().NotContain("7777");
  }

  [Fact]
  public void No_leg_block_and_no_summary_heading_is_split_across_pages()
  {
    // every length from a short receipt to four pages: wherever the page ends, no block is cut
    var blocks = 0;
    foreach (var n in Enumerable.Range(5, 28))
    {
      var w = PiecesMixed();
      var legs = Enumerable.Range(1, n).Select(i => Leg(i, WithdrawalLegRail.Card, 5m, 0m) with
      {
        Card = new PieceCard("visa", (1000 + i).ToString()), Refund = Fragment(i, PayVisa, 5m, RefundFragmentStatus.Settled, ARN),
      }).ToArray();
      w = w with { Principal = w.Principal with { Legs = legs, FinalFee = 0m, Record = w.Principal.Record with { Amount = 5m * n } } };
      using var doc = PdfDocument.Open(Render(w));
      var total = 0;
      foreach (var page in doc.GetPages())
      {
        var words = page.GetWords().Select(x => x.Text).ToList();
        var text = string.Join(" ", words);
        // every block on the page is whole: its status word, its settled line, its ARN line and its refund id travel together
        var refunded = words.Count(x => x == "Refunded");
        Regex.Matches(text, "Refund settled").Count.Should().Be(refunded, $"n={n}");
        Regex.Matches(text, @"Bank reference \(ARN\):").Count.Should().Be(refunded, $"n={n}");
        Regex.Matches(text, "Airwallex refund ID").Count.Should().Be(refunded, $"n={n}");
        total += refunded;
        if (text.Contains("SUMMARY")) text.Should().Contain("Total paid out", $"n={n}: the summary heading never sits alone at the bottom of a page");
      }
      total.Should().Be(n);
      blocks += doc.NumberOfPages;
    }
    blocks.Should().BeGreaterThan(40);
  }

  // ---- the real PDF -----------------------------------------------------------------------

  private static string Text(byte[] pdf, out int pages)
  {
    using var doc = PdfDocument.Open(pdf);
    pages = doc.NumberOfPages;
    // words joined by single spaces: line wraps never split an assertion
    return Regex.Replace(string.Join(" ", doc.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text)), @"\s+", " ");
  }

  private static byte[] Render(Withdrawal w) => new WithdrawalReceiptPdf().Render(w, Cards(), "BunnyBooker");

  private static void Save(string name, byte[] bytes)
  {
    if (Environment.GetEnvironmentVariable("RECEIPT_SAMPLES_DIR") is { Length: > 0 } dir)
    {
      Directory.CreateDirectory(dir);
      File.WriteAllBytes(Path.Combine(dir, name), bytes);
    }
  }

  [Fact]
  public void The_mixed_pieces_pdf_states_every_leg_and_hides_what_must_stay_hidden()
  {
    var bytes = Render(PiecesMixed());
    Save("withdrawal-pieces-mixed.pdf", bytes);
    var text = Text(bytes, out var pages);
    pages.Should().BeLessThanOrEqualTo(2);
    text.Should().Contain("Withdrawal receipt").And.Contain("PARTLY RETURNED").And.Contain("WR-20261224-5B1F0A523C7E");
    text.Should().Contain("Visa •••• 4242").And.Contain(ARN).And.Contain("Mastercard via Google Pay");
    text.Should().Contain("Bank reference (ARN): pending").And.Contain("Returned to wallet").And.Contain("Visa •••• 1111");
    text.Should().Contain("Tan W. M.").And.Contain("•••• 4321").And.Contain("0c3f9e21-5a7b-4c1d-9e8f-112233445566");
    text.Should().Contain("SGD 30.00").And.Contain("SGD 19.00").And.Contain("SGD 25.00");
    text.Should().Contain("20 Dec 2026 10:00:00 SGT").And.Contain("24 Dec 2026 17:30:00 SGT");
    text.Should().Contain("Total paid out").And.Contain("75.00").And.Contain("-6.00").And.Contain("-19.00");
    text.Should().NotContain("87654321").And.NotContain("Wei Ming").And.NotContain("9876").And.NotContain("jane@example.com");
  }

  [Fact]
  public void The_classic_card_pdf_shows_the_arn_and_the_statement_note()
  {
    var bytes = Render(LegacyCardCompleted());
    Save("withdrawal-classic-card.pdf", bytes);
    var text = Text(bytes, out var pages);
    pages.Should().Be(1);
    text.Should().Contain("COMPLETED").And.Contain("Visa •••• 4242").And.Contain(ARN).And.Contain("rfd_0");
    text.Should().Contain("AIRWALLEX").And.Contain("Bank reference (ARN): " + ARN);
    text.Should().Contain("Total paid out").And.Contain("48.00");
  }

  [Fact]
  public void The_classic_paynow_pdf_matches_the_old_receipts_facts()
  {
    var bytes = Render(LegacyPayNow());
    Save("withdrawal-classic-paynow.pdf", bytes);
    var text = Text(bytes, out var pages);
    pages.Should().Be(1);
    text.Should().Contain("Jane A. T.").And.Contain("•••• 4567").And.Contain("9b16d1d4-716c-4c4e-87ac-aafc5a352720");
    text.Should().Contain("Withdrawal fee (4%)").And.Contain("96.00");
    text.Should().NotContain("91234567").And.NotContain("Ann Tan");
  }

  [Fact]
  public void A_returned_classic_card_pdf_says_the_money_is_back_in_the_wallet()
  {
    var bytes = Render(LegacyCardRefused());
    Save("withdrawal-classic-card-returned.pdf", bytes);
    var text = Text(bytes, out var pages);
    pages.Should().Be(1);
    text.Should().Contain("RETURNED TO WALLET").And.Contain("Returned to your wallet").And.Contain("is back in your wallet");
    text.Should().Contain("Visa •••• 4242").And.Contain("Mastercard via Google Pay");
    text.Should().Contain("Returned on").And.Contain("24 Dec 2026 17:30:00 SGT");
  }

  [Fact]
  public void An_all_returned_pieces_pdf_renders()
  {
    var bytes = Render(PiecesAllReturned());
    Save("withdrawal-pieces-returned.pdf", bytes);
    Text(bytes, out var pages).Should().Contain("RETURNED TO WALLET").And.Contain("40.00");
    pages.Should().Be(1);
  }

  [Fact]
  public void A_cjk_payee_name_renders_masked_with_the_embedded_font()
  {
    var w = LegacyPayNow();
    w = w with { Principal = w.Principal with { Record = w.Principal.Record with { PayeeName = "陈 伟明" } } };
    var bytes = Render(w);
    Text(bytes, out _).Should().Contain("陈").And.NotContain("伟明");
  }

  [Fact]
  public void Many_legs_flow_onto_a_second_page_without_breaking()
  {
    var w = PiecesMixed();
    var legs = Enumerable.Range(1, 12).Select(i => Leg(i, WithdrawalLegRail.Card, 5m, 0m) with
    {
      Card = new PieceCard("visa", (1000 + i).ToString()), Refund = Fragment(i, PayVisa, 5m, RefundFragmentStatus.Settled, ARN),
    }).ToArray();
    w = w with { Principal = w.Principal with { Legs = legs, FinalFee = 0m, Record = w.Principal.Record with { Amount = 60m } } };
    var bytes = Render(w);
    Save("withdrawal-twelve-cards.pdf", bytes);
    var text = Text(bytes, out var pages);
    pages.Should().BeGreaterThanOrEqualTo(2);
    text.Should().Contain("Visa •••• 1012").And.Contain("Total paid out");
  }

  // ---- the endpoint -------------------------------------------------------------------------

  private sealed class Auth(params string[] roles) : IAuthHelper
  {
    public bool HasAll(ClaimsPrincipal? user, string field, params string[] scopes) => scopes.All(roles.Contains);
    public bool HasAny(ClaimsPrincipal? user, string field, params string[] scopes) => scopes.Any(roles.Contains);
    public IEnumerable<string> FieldToScope(ClaimsPrincipal? user, string field) => field == AuthRoles.Field ? roles : [];
    public ILogger<IAuthHelper> Logger => NullLogger<IAuthHelper>.Instance;
  }

  private sealed class Repo(Withdrawal? w) : IWithdrawalRepository
  {
    public List<string?> Asked { get; } = [];
    public Task<Result<Withdrawal?>> Get(Guid id, string? userId)
    {
      Asked.Add(userId);
      var visible = w != null && w.Principal.Id == id && (userId == null || userId == w.Wallet.UserId);
      return Task.FromResult<Result<Withdrawal?>>(visible ? w : null);
    }
    public Task<Result<IEnumerable<WithdrawalPrincipal>>> Search(WithdrawalSearch search) => throw new NotImplementedException();
    public Task<Result<WithdrawalPrincipal>> Create(Guid walletId, WithdrawalRecord record, Guid? id = null) => throw new NotImplementedException();
    public Task<Result<WithdrawalPrincipal?>> Update(string? userId, Guid id, WithdrawalRecord? record, WithdrawalStatus? status, WithdrawalComplete? complete, WithdrawalPayout? payout = null) => throw new NotImplementedException();
    public Task<Result<Guid?>> FindIdByTransferId(string transferId) => throw new NotImplementedException();
    public Task<Result<IReadOnlyList<Guid>>> OpenPayoutIds(int limit) => throw new NotImplementedException();
    public Task<Result<LegacyFunding>> LegacyFunding(Guid walletId, Guid? withdrawalId) => throw new NotImplementedException();
    public Task<Result<Unit?>> Delete(Guid id) => throw new NotImplementedException();
    public Task<Result<int>> MarkCardRefundEmailDue(Guid id) => throw new NotImplementedException();
    public Task<Result<int>> ClearReconcileAttempts(Guid id, int attempt) => throw new NotImplementedException();
    public Task<Result<int>> TouchGatewayCheckedAt(Guid id, int attempt) => throw new NotImplementedException();
  }

  private sealed class FakeCards : IReceiptCardReader
  {
    public Task<IReadOnlyDictionary<Guid, ReceiptCardInfo>> Read(IReadOnlyCollection<Guid> paymentIds) => Task.FromResult(Cards());
  }

  private sealed class Opts(WithdrawalOption v) : IOptionsMonitor<WithdrawalOption>
  {
    public WithdrawalOption CurrentValue => v;
    public WithdrawalOption Get(string? name) => v;
    public IDisposable? OnChange(Action<WithdrawalOption, string?> listener) => null;
  }

  private static (WithdrawalController c, Repo repo) Controller(Withdrawal? w, string sub, params string[] roles)
  {
    var repo = new Repo(w);
    var service = new WithdrawalReceiptService(repo, new FakeCards(), new WithdrawalReceiptPdf(), new Opts(new WithdrawalOption()),
      NullLogger<WithdrawalReceiptService>.Instance);
    var c = new WithdrawalController(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new Auth(roles))
    {
      ControllerContext = new ControllerContext
      {
        HttpContext = new DefaultHttpContext
        {
          User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, sub)], "test")),
        },
      },
    };
    return (c, repo);
  }

  private static int Status(ActionResult r) => r switch { StatusCodeResult s => s.StatusCode, ObjectResult o => o.StatusCode ?? 200, FileContentResult => 200, _ => 0 };

  // the problem the controller stored for the problem-details middleware
  private static string Problem(WithdrawalController c) =>
    System.Text.Json.JsonSerializer.Serialize(c.ControllerContext.HttpContext.Items["DomainProblemContext"], c.ControllerContext.HttpContext.Items["DomainProblemContext"]!.GetType());

  private static Task<ActionResult> Call(WithdrawalController c, Guid id, Withdrawal? w) =>
    c.Receipt(id, new WithdrawalReceiptService(new Repo(w), new FakeCards(), new WithdrawalReceiptPdf(), new Opts(new WithdrawalOption()),
      NullLogger<WithdrawalReceiptService>.Instance));

  [Fact]
  public async Task The_owner_downloads_their_receipt_as_a_pdf_attachment()
  {
    var w = PiecesMixed();
    var (c, _) = Controller(w, "user-1", "customer");
    var r = await Call(c, Id, w);
    var file = r.Should().BeOfType<FileContentResult>().Subject;
    file.ContentType.Should().Be("application/pdf");
    file.FileDownloadName.Should().Be($"withdrawal-receipt-{Id}.pdf");
    file.FileContents.Take(5).Should().Equal("%PDF-"u8.ToArray());
    c.Response.Headers.CacheControl.ToString().Should().Be("no-store");
  }

  [Theory]
  [InlineData("admin")]
  [InlineData("owner")]
  public async Task Staff_download_any_receipt(string role)
  {
    var w = PiecesMixed();
    var (c, _) = Controller(w, "staff-9", role);
    Status(await Call(c, Id, w)).Should().Be(200);
  }

  [Fact]
  public async Task Another_customer_gets_404_not_403_and_no_bytes()
  {
    var w = PiecesMixed();
    var (c, _) = Controller(w, "user-2", "customer");
    var r = await Call(c, Id, w);
    Status(r).Should().Be(404);
    r.Should().NotBeOfType<FileContentResult>();
  }

  [Fact]
  public async Task A_caller_without_a_user_id_and_without_staff_role_is_never_treated_as_staff()
  {
    var w = PiecesMixed();
    var (c, _) = Controller(w, "", "customer");
    c.ControllerContext.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity());
    Status(await Call(c, Id, w)).Should().Be(404);
  }

  [Fact]
  public async Task The_machine_token_is_not_staff_here()
  {
    var w = PiecesMixed();
    var (c, _) = Controller(w, "tin-m2m", "tin");
    Status(await Call(c, Id, w)).Should().Be(404);
  }

  [Fact]
  public async Task An_unknown_withdrawal_is_404()
  {
    var (c, _) = Controller(null, "user-1", "customer");
    Status(await Call(c, Guid.NewGuid(), null)).Should().Be(404);
  }

  [Theory]
  [InlineData(WithdrawStatus.Pending)]
  [InlineData(WithdrawStatus.Processing)]
  public async Task An_open_withdrawal_is_409_receipt_not_final_for_owner_and_staff(WithdrawStatus status)
  {
    var w = PiecesMixed();
    w = w with { Principal = w.Principal with { Status = new() { Status = status } } };
    foreach (var (sub, role) in new[] { ("user-1", "customer"), ("admin-1", "admin") })
    {
      var (c, _) = Controller(w, sub, role);
      var r = await Call(c, Id, w);
      Status(r).Should().Be(409);
      Problem(c).Should().Contain(WithdrawalReceiptBuilder.NotFinal);
    }
  }

  [Fact]
  public async Task A_withdrawal_with_nothing_receiptable_is_409_receipt_not_available()
  {
    var w = LegacyPayNow();
    w = w with { Principal = w.Principal with { Status = new() { Status = WithdrawStatus.Rejected } } };
    var (c, _) = Controller(w, "user-1", "customer");
    var r = await Call(c, Id, w);
    Status(r).Should().Be(409);
    Problem(c).Should().Contain(WithdrawalReceiptBuilder.NothingToReceipt);
  }

  [Fact]
  public async Task The_customer_lookup_is_scoped_to_their_own_user_id_and_staff_lookup_is_not()
  {
    var w = PiecesMixed();
    (WithdrawalController c, Repo repo) repoFor(string sub, string role)
    {
      var repo = new Repo(w);
      var (c, _) = Controller(w, sub, role);
      return (c, repo);
    }
    var (cust, custRepo) = repoFor("user-1", "customer");
    await cust.Receipt(Id, new WithdrawalReceiptService(custRepo, new FakeCards(), new WithdrawalReceiptPdf(), new Opts(new WithdrawalOption()), NullLogger<WithdrawalReceiptService>.Instance));
    custRepo.Asked.Should().Equal("user-1");
    var (staff, staffRepo) = repoFor("admin-1", "admin");
    await staff.Receipt(Id, new WithdrawalReceiptService(staffRepo, new FakeCards(), new WithdrawalReceiptPdf(), new Opts(new WithdrawalOption()), NullLogger<WithdrawalReceiptService>.Instance));
    staffRepo.Asked.Should().Equal((string?)null);
  }
}
