using App.Modules.Withdrawals.Data;
using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
namespace UnitTest.Withdrawals;

// The exported React Email HTML is gitignored and embedded at build time
// (task n); the rendering tests run when it is present, like LocalPostgresFact.
public class EmailTemplateFactAttribute : FactAttribute
{
  public EmailTemplateFactAttribute()
  {
    var missing = new[] { "withdrawal-completed", "withdrawal-paynow-details-required", "withdrawal-cancelled-upgrade" }
      .Where(t => typeof(EmailRenderer).Assembly.GetManifestResourceStream($"App.Templates.Email.templates.{t}.html") == null)
      .ToArray();
    if (missing.Length > 0)
      Skip = "Email templates are not exported (run `task n` in App/Templates/Email): " + string.Join(", ", missing);
  }
}

public class CardRefundTemplateFactAttribute : FactAttribute
{
  public CardRefundTemplateFactAttribute()
  {
    if (typeof(EmailRenderer).Assembly.GetManifestResourceStream("App.Templates.Email.templates.withdrawal-card-refund-failed.html") == null)
      Skip = "Email templates are not exported (run `task n` in App/Templates/Email): withdrawal-card-refund-failed";
  }
}

public class WithdrawalLegEmailTests
{
  private const string Statement =
    "shows on your statement as AIRWALLEX; if this card was cancelled, the bank still credits the account it belonged to";

  private static WithdrawalEmailLeg Card(decimal net, string brand = "visa", string last4 = "4242", decimal fee = 0,
    WithdrawalEmailLegStatus status = WithdrawalEmailLegStatus.Completed, bool absorbed = false) => new()
  {
    Rail = WithdrawalEmailLegRail.Card, CardBrand = brand, CardLast4 = last4, Gross = net + fee, Fee = fee, Net = net,
    Status = status, AbsorbedByFee = absorbed,
  };

  private static WithdrawalEmailLeg PayNow(decimal net, decimal fee = 0, string? name = "TAN AH KOW",
    string? phone = "+65-91234567", byte[]? receipt = null, bool paidByHand = false) => new()
  {
    Rail = WithdrawalEmailLegRail.PayNow, PayNowFullName = name, PayNowPhone = phone, Gross = net + fee, Fee = fee,
    Net = net, Status = WithdrawalEmailLegStatus.Completed, ReceiptPdf = receipt ?? (paidByHand ? null : [7]), PaidByHand = paidByHand,
  };

  private static Withdrawal W(bool notifications = true, string? email = "jane@example.com", string userName = "Jane",
    WithdrawStatus status = WithdrawStatus.Completed) => new()
  {
    Principal = new()
    {
      Id = Guid.Parse("22a4d164-ce43-47de-b54d-d64d4c648c8c"), CreatedAt = DateTime.UtcNow,
      Status = new() { Status = status },
      Record = new() { Amount = 46, Method = WithdrawalMethod.PayNow, PayNowNumber = "+65-91234567", PayeeName = "TAN AH KOW" },
      Payout = null,
      Complete = new() { CompletedAt = new DateTime(2026, 12, 17, 18, 30, 0, DateTimeKind.Utc), CompleterId = null, Note = "Paid", Receipt = null },
    },
    User = new() { Id = "user-1", Record = new() { Username = userName, Email = email, EmailNotifications = notifications } },
    Wallet = new() { Id = Guid.NewGuid(), UserId = "user-1", Record = new() { Usable = 0, BookingReserve = 0, WithdrawReserve = 0 } },
    Completer = null,
  };

  // ---------- pure model ----------

  [Fact]
  public void Card_only_lists_one_line_per_card_leg_with_the_contract_statement()
  {
    var m = WithdrawalCompletedEmailModel.From(W(), [Card(20), Card(10, "mastercard", "1111")])!;
    m.CardLegs.Select(x => x.Label).Should().Equal("Visa •••• 4242", "Mastercard •••• 1111");
    m.CardLegs.Select(x => x.Amount).Should().Equal("20.00", "10.00");
    m.CardLegs.Should().OnlyContain(x => x.StatementNote == Statement);
    m.PayNowLegs.Should().BeEmpty();
    (m.Fee, m.Total, m.Gross).Should().Be(("0.00", "30.00", "30.00"));
  }

  [Fact]
  public void PayNow_only_masks_the_phone_and_the_legal_name()
  {
    var m = WithdrawalCompletedEmailModel.From(W(), [PayNow(24.85m, 1.15m)])!;
    m.CardLegs.Should().BeEmpty();
    m.PayNowLegs.Should().ContainSingle().Which.Should().Be(new PayNowLegLine("TAN A. K.", "•••• 4567", "24.85"));
    (m.Fee, m.Total, m.Gross).Should().Be(("1.15", "24.85", "26.00"));
  }

  [Fact]
  public void Mixed_sums_fee_and_total_across_rails()
  {
    var m = WithdrawalCompletedEmailModel.From(W(), [Card(20), PayNow(24.85m, 1.15m)])!;
    m.CardLegs.Should().ContainSingle();
    m.PayNowLegs.Should().ContainSingle();
    (m.Fee, m.Total, m.Gross).Should().Be(("1.15", "44.85", "46.00"));
  }

  [Fact]
  public void Absorbed_leg_is_omitted_but_its_fee_is_counted()
  {
    var absorbed = Card(0, "amex", "0005", fee: 0.50m, status: WithdrawalEmailLegStatus.Skipped, absorbed: true);
    var m = WithdrawalCompletedEmailModel.From(W(), [absorbed, Card(20, fee: 0.25m)])!;
    m.CardLegs.Should().ContainSingle().Which.Label.Should().Be("Visa •••• 4242");
    (m.Fee, m.Total).Should().Be(("0.75", "20.00"));
  }

  [Fact]
  public void Failed_switched_and_cancelled_legs_are_not_listed_and_nothing_paid_sends_nothing()
  {
    WithdrawalCompletedEmailModel.From(W(), [
      Card(20, status: WithdrawalEmailLegStatus.SwitchedToPayNow),
      Card(5, status: WithdrawalEmailLegStatus.Failed),
      Card(5, status: WithdrawalEmailLegStatus.Cancelled),
    ]).Should().BeNull();
  }

  [Fact]
  public void Switched_card_leg_only_contributes_its_fee()
  {
    // contract v1.3: original card leg gross 20 / fee 1 / net 19 is kept for audit but
    // SwitchedToPayNow; the money is the new PayNow leg gross 19 / fee 0 / net 19
    var switched = Card(19, fee: 1, status: WithdrawalEmailLegStatus.SwitchedToPayNow);
    var m = WithdrawalCompletedEmailModel.From(W(), [switched, PayNow(19m)])!;
    m.CardLegs.Should().BeEmpty();
    m.PayNowLegs.Should().ContainSingle().Which.Amount.Should().Be("19.00");
    (m.Fee, m.Total, m.Gross).Should().Be(("1.00", "19.00", "20.00"));
  }

  [Fact]
  public void A_withdrawal_whose_every_leg_was_absorbed_by_the_fee_still_gets_a_fee_only_completion()
  {
    var a = Card(0, fee: 0.40m, status: WithdrawalEmailLegStatus.Skipped, absorbed: true);
    var b = PayNow(0, fee: 0.60m) with { Status = WithdrawalEmailLegStatus.Skipped, AbsorbedByFee = true };
    var m = WithdrawalCompletedEmailModel.From(W(), [a, b])!;
    (m.FeeOnly, m.Fee, m.Total, m.Gross, m.HasLegs).Should().Be((true, "1.00", "0.00", "1.00", false));
    // still-open legs mean the withdrawal is not final: nothing yet
    WithdrawalCompletedEmailModel.From(W(), [a, Card(5, status: WithdrawalEmailLegStatus.Processing)]).Should().BeNull();
    WithdrawalCompletedEmailModel.From(W(), []).Should().BeNull();
  }

  [Fact]
  public void Failover_gives_each_PayNow_leg_its_own_line()
  {
    var m = WithdrawalCompletedEmailModel.From(W(), [PayNow(24.85m, 1.15m), PayNow(20m, 0m, name: null, phone: null)])!;
    m.PayNowLegs.Should().HaveCount(2);
    // second leg falls back to the withdrawal record's payee/phone
    m.PayNowLegs[1].Should().Be(new PayNowLegLine("TAN A. K.", "•••• 4567", "20.00"));
    (m.Fee, m.Total).Should().Be(("1.15", "44.85"));
  }

  [Theory]
  [InlineData("+65-91234567", "•••• 4567")]
  [InlineData("91234567", "•••• 4567")]
  [InlineData("+6591234567", "•••• 4567")]
  [InlineData(null, "••••")]
  [InlineData("12", "••••")]
  public void Phone_is_always_masked_to_the_last_four_digits(string? stored, string expected)
  {
    PayNowTransferFields.MaskMobile(stored).Should().Be(expected);
    if (stored is { Length: >= 8 }) expected.Should().NotContain("9123");
  }

  [Theory]
  [InlineData("visa", "4242", "Visa •••• 4242")]
  [InlineData("<script>alert(1)</script>", "4242", "Scriptalert1script •••• 4242")]
  [InlineData("v\"isa & co", "42x2", "Visa  co card")]
  [InlineData(null, null, "Card")]
  [InlineData("jcb", "123", "JCB card")]
  public void Card_brand_from_the_gateway_is_reduced_to_safe_characters(string? brand, string? last4, string expected)
  {
    var label = WithdrawalCompletedEmailModel.CardLabel(brand, last4);
    label.Should().NotContainAny("<", ">", "\"", "&", "'");
    if (brand != "v\"isa & co") label.Should().Be(expected);
  }

  [Fact]
  public void Opt_out_policy_matches_the_existing_withdrawal_email_and_the_cutover_notice_is_always_sent()
  {
    var optedOut = W(notifications: false).User.Record;
    WithdrawalEmailPolicy.ShouldSend(optedOut, WithdrawalEmailKind.Completed).Should().BeFalse();
    WithdrawalEmailPolicy.ShouldSend(optedOut, WithdrawalEmailKind.PayNowDetailsRequired).Should().BeFalse();
    WithdrawalEmailPolicy.ShouldSend(optedOut, WithdrawalEmailKind.CancelledUpgrade).Should().BeTrue();
    WithdrawalEmailPolicy.ShouldSend(W(email: "  ").User.Record, WithdrawalEmailKind.CancelledUpgrade).Should().BeFalse();
  }

  // ---------- service (fakes) ----------

  [Fact]
  public async Task Completed_email_is_sent_once_and_replays_never_double_send()
  {
    var h = Harness();
    var first = await h.Service.SendWithdrawalCompleted(W(), [Card(20), PayNow(24.85m, 1.15m, receipt: [1, 2, 3])]);
    first.SuccessOrDefault().Should().Be(EmailSendOutcome.Sent);
    h.Smtp.Messages.Should().ContainSingle();
    h.Smtp.Messages[0].To.Should().Be("jane@example.com");
    h.Smtp.Messages[0].Attachments.Should().ContainSingle().Which.Content.Should().Equal(1, 2, 3);
    (await h.Service.SendWithdrawalCompleted(W(), [Card(20), PayNow(24.85m, 1.15m, receipt: [1, 2, 3])]))
      .SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedAlreadySent);
    h.Smtp.Messages.Should().ContainSingle();
  }

  [Fact]
  public async Task Each_PayNow_leg_attaches_its_own_receipt_and_card_only_attaches_none()
  {
    var h = Harness();
    await h.Service.SendWithdrawalCompleted(W(), [PayNow(10, receipt: [1]), PayNow(5, receipt: [2])]);
    h.Smtp.Messages[0].Attachments.Select(a => a.Content[0]).Should().Equal(1, 2);
    h.Smtp.Messages[0].Attachments.Select(a => a.FileName).Should().OnlyHaveUniqueItems();
    var h2 = Harness();
    await h2.Service.SendWithdrawalCompleted(W(), [Card(20)]);
    h2.Smtp.Messages[0].Attachments.Should().BeEmpty();
  }

  [Fact]
  public async Task Opted_out_or_addressless_users_get_no_completed_email_and_no_claim()
  {
    var h = Harness();
    (await h.Service.SendWithdrawalCompleted(W(notifications: false), [Card(20)])).SuccessOrDefault()
      .Should().Be(EmailSendOutcome.SkippedOptOut);
    (await h.Service.SendWithdrawalCompleted(W(email: null), [Card(20)])).SuccessOrDefault()
      .Should().Be(EmailSendOutcome.SkippedNoEmail);
    h.Smtp.Messages.Should().BeEmpty();
    h.Claims.Claimed.Should().BeEmpty();
  }

  [Fact]
  public async Task Render_failure_does_not_burn_the_claim_but_smtp_failure_after_claim_never_retries()
  {
    var h = Harness();
    h.Renderer.Fail = true;
    (await h.Service.SendWithdrawalCompleted(W(), [Card(20)])).IsFailure().Should().BeTrue();
    h.Claims.Claimed.Should().BeEmpty();
    h.Renderer.Fail = false;
    h.Smtp.Fail = true;
    (await h.Service.SendWithdrawalCompleted(W(), [Card(20)])).IsFailure().Should().BeTrue();
    h.Claims.Claimed.Should().ContainSingle();
    h.Smtp.Fail = false;
    (await h.Service.SendWithdrawalCompleted(W(), [Card(20)])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedAlreadySent);
    h.Smtp.Messages.Should().BeEmpty();
  }

  [Fact]
  public async Task A_missing_receipt_neither_sends_nor_burns_the_claim_and_a_retry_with_it_sends()
  {
    var h = Harness();
    var noReceipt = PayNow(10) with { ReceiptPdf = null };
    (await h.Service.SendWithdrawalCompleted(W(), [Card(5), noReceipt])).SuccessOrDefault()
      .Should().Be(EmailSendOutcome.SkippedReceiptPending);
    (await h.Service.SendWithdrawalCompleted(W(), [noReceipt with { ReceiptPdf = [] }])).SuccessOrDefault()
      .Should().Be(EmailSendOutcome.SkippedReceiptPending);
    h.Smtp.Messages.Should().BeEmpty();
    h.Claims.Claimed.Should().BeEmpty();
    // once the PDF exists the email goes out, with the receipt
    (await h.Service.SendWithdrawalCompleted(W(), [Card(5), noReceipt with { ReceiptPdf = [9] }]))
      .SuccessOrDefault().Should().Be(EmailSendOutcome.Sent);
    h.Smtp.Messages[0].Attachments.Should().ContainSingle();
  }

  [Fact]
  public async Task A_PayNow_leg_paid_by_hand_needs_no_generated_receipt()
  {
    var h = Harness();
    (await h.Service.SendWithdrawalCompleted(W(), [PayNow(10, paidByHand: true)])).SuccessOrDefault()
      .Should().Be(EmailSendOutcome.Sent);
    h.Smtp.Messages[0].Attachments.Should().BeEmpty();
  }

  [Fact]
  public async Task A_non_final_snapshot_is_never_sent_or_claimed()
  {
    var h = Harness();
    (await h.Service.SendWithdrawalCompleted(W(), [Card(5), PayNow(5) with { Status = WithdrawalEmailLegStatus.Processing }]))
      .SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedNotFinal);
    (await h.Service.SendWithdrawalCompleted(W(status: WithdrawStatus.Processing), [Card(5)]))
      .SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedNotFinal);
    h.Smtp.Messages.Should().BeEmpty();
    h.Claims.Claimed.Should().BeEmpty();
  }

  [Fact]
  public async Task A_malformed_stored_address_fails_before_the_claim_is_consumed()
  {
    var h = Harness();
    (await h.Service.SendCancelledUpgrade(W(email: "not an address", status: WithdrawStatus.Cancel))).IsFailure().Should().BeTrue();
    h.Claims.Claimed.Should().BeEmpty();
    h.Smtp.Messages.Should().BeEmpty();
  }

  [Fact]
  public async Task Nothing_paid_sends_nothing()
  {
    var h = Harness();
    (await h.Service.SendWithdrawalCompleted(W(), [])).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedNothingToSend);
    h.Smtp.Messages.Should().BeEmpty();
  }

  [Fact]
  public async Task Details_required_respects_opt_out_and_is_sent_once()
  {
    var h = Harness();
    var w = W(status: WithdrawStatus.RequireManualIntervention);
    (await h.Service.SendPayNowDetailsRequired(W(false, status: WithdrawStatus.RequireManualIntervention))).SuccessOrDefault()
      .Should().Be(EmailSendOutcome.SkippedOptOut);
    (await h.Service.SendPayNowDetailsRequired(w)).SuccessOrDefault().Should().Be(EmailSendOutcome.Sent);
    (await h.Service.SendPayNowDetailsRequired(w)).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedAlreadySent);
    h.Renderer.Templates.Distinct().Should().Equal("withdrawal-paynow-details-required");
  }

  [Fact]
  public async Task Cancelled_upgrade_is_sent_even_when_opted_out_but_only_once()
  {
    var h = Harness();
    var w = W(false, status: WithdrawStatus.Cancel);
    (await h.Service.SendCancelledUpgrade(w)).SuccessOrDefault().Should().Be(EmailSendOutcome.Sent);
    (await h.Service.SendCancelledUpgrade(w)).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedAlreadySent);
    h.Smtp.Messages.Should().ContainSingle();
  }

  private static (Withdrawal W, WithdrawalLeg Leg) Returned(bool notifications = true, WithdrawalLegStatus status = WithdrawalLegStatus.ReturnedToWallet,
    bool absorbed = false)
  {
    var w = W(notifications, status: WithdrawStatus.Completed);
    var leg = new WithdrawalLeg {
      Id = Guid.Parse("0d6b6c55-1111-4d2a-9a8b-6b3d1b0f0c01"), WithdrawalId = w.Principal.Id, LegNo = 2, Rail = WithdrawalLegRail.Card,
      Status = status, Gross = 30m, Fee = absorbed ? 30m : 1.25m, Net = absorbed ? 0m : 28.75m, AbsorbedByFee = absorbed,
      Card = new Domain.Withdrawal.Pieces.PieceCard("mastercard", "1111"),
    };
    return (w with { Principal = w.Principal with { Flow = WithdrawalFlow.Pieces, Legs = [leg] } }, leg);
  }

  [Fact]
  public async Task Card_refund_returned_is_sent_once_per_leg_with_the_returned_gross_and_card()
  {
    var h = Harness();
    var (w, leg) = Returned();
    (await h.Service.SendCardRefundReturned(w, leg)).SuccessOrDefault().Should().Be(EmailSendOutcome.Sent);
    (await h.Service.SendCardRefundReturned(w, leg)).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedAlreadySent);
    h.Smtp.Messages.Should().ContainSingle().Which.Subject.Should().Contain("card refund could not go through");
    h.Renderer.Templates.Distinct().Should().Equal("withdrawal-card-refund-failed");
    var vars = (IReadOnlyDictionary<string, object?>)h.Renderer.LastVariables!;
    (vars["returnedAmount"], vars["cardLabel"], vars["amount"]).Should().Be(("30.00", "Mastercard •••• 1111", "46.00"));
    h.Claims.Claimed.Should().Contain((leg.Id, WithdrawalEmailKind.CardRefundReturned));
  }

  [Fact]
  public async Task Card_refund_returned_follows_the_opt_out_and_only_describes_a_returned_card_leg()
  {
    // owner ruling !A340 (2026-12-22): an opted-out customer gets no email and no claim is burned
    WithdrawalEmailPolicy.ShouldSend(W(notifications: false).User.Record, WithdrawalEmailKind.CardRefundReturned).Should().BeFalse();
    WithdrawalEmailPolicy.ShouldSend(W(notifications: false).User.Record, WithdrawalEmailKind.CardRefundRejected).Should().BeFalse();
    WithdrawalEmailPolicy.ShouldSend(W().User.Record, WithdrawalEmailKind.CardRefundReturned).Should().BeTrue();
    var optOut = Harness();
    var (optedOut, optedOutLeg) = Returned(notifications: false);
    (await optOut.Service.SendCardRefundReturned(optedOut, optedOutLeg)).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedOptOut);
    optOut.Smtp.Messages.Should().BeEmpty();
    optOut.Claims.Claimed.Should().BeEmpty();
    optOut.Claims.Settled.Should().BeEmpty();
    var noAddress = Harness();
    var (addressless, addresslessLeg) = Returned();
    addressless = addressless with { User = addressless.User with { Record = addressless.User.Record with { Email = "  " } } };
    (await noAddress.Service.SendCardRefundReturned(addressless, addresslessLeg)).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedNoEmail);

    var h = Harness();
    var (failed, failedLeg) = Returned(status: WithdrawalLegStatus.Failed);
    (await h.Service.SendCardRefundReturned(failed, failedLeg)).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedNothingToSend);
    var (absorbed, absorbedLeg) = Returned(absorbed: true);
    (await h.Service.SendCardRefundReturned(absorbed, absorbedLeg)).SuccessOrDefault().Should().Be(EmailSendOutcome.SkippedNothingToSend);
    h.Smtp.Messages.Should().BeEmpty();
    h.Claims.Claimed.Should().BeEmpty();
  }

  [CardRefundTemplateFact]
  public async Task Template_card_refund_failed_says_the_money_is_back_and_to_use_PayNow()
  {
    var h = Harness();
    var (w, leg) = Returned();
    await h.Service.SendCardRefundReturned(w, leg);
    var html = await Render("withdrawal-card-refund-failed", h.Renderer.LastVariables!);
    Text(html).Should().Contain("We could not refund SGD 30.00 to your Mastercard •••• 1111")
      .And.Contain("back in your BunnyBooker wallet").And.Contain("choose PayNow");
    html.Should().Contain("/withdrawals\"");
  }

  // ---------- real templates (skipped unless exported) ----------

  private static async Task<string> Render(string id, object vars) =>
    (await new EmailRenderer(NullLogger<EmailRenderer>.Instance).RenderEmail(id, vars)).SuccessOrDefault()!;

  private static async Task<string> RenderCompleted(Withdrawal w, params WithdrawalEmailLeg[] legs)
  {
    var h = Harness();
    await h.Service.SendWithdrawalCompleted(w, legs);
    return await Render("withdrawal-completed", h.Renderer.LastVariables!);
  }

  // visible text: tags become spaces, runs of whitespace collapse, and the space a tag
  // boundary leaves before punctuation is removed
  private static string Text(string html) => System.Text.RegularExpressions.Regex.Replace(
    System.Text.RegularExpressions.Regex.Replace(
      System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " ")), @"\s+", " "),
    @" ([,.)])", "$1");

  [EmailTemplateFact]
  public async Task Template_mentions_the_attached_withdrawal_receipt_only_when_there_is_one_and_the_arn_note_when_pending()
  {
    var h = Harness();
    await h.Service.SendWithdrawalCompleted(W(), [Card(20)]);
    var vars = ((IReadOnlyDictionary<string, object?>)h.Renderer.LastVariables!).ToDictionary(k => k.Key, v => v.Value);
    Text(await Render("withdrawal-completed", vars)).Should().NotContain("withdrawal receipt");
    vars["hasReceiptPdf"] = true;
    vars["receiptPdfNote"] = WithdrawalCompletedEmailModel.ReceiptPdfNote(false);
    Text(await Render("withdrawal-completed", vars)).Should().Contain("Your withdrawal receipt (PDF) is attached. Keep it for your records.");
    vars["receiptPdfNote"] = WithdrawalCompletedEmailModel.ReceiptPdfNote(true);
    Text(await Render("withdrawal-completed", vars)).Should().Contain("is added to it once your bank's network publishes it");
  }

  [EmailTemplateFact]
  public async Task Template_card_only()
  {
    var t = Text(await RenderCompleted(W(), Card(20)));
    t.Should().Contain("Your withdrawal is paid").And.Contain("PAID")
      .And.Contain("Card refund · Visa •••• 4242").And.Contain(Statement)
      .And.Contain("Amount withdrawn SGD 20.00").And.Contain("Withdrawal fee (0%) SGD 0.00").And.NotContain("-SGD 0.00")
      .And.Contain("Total paid out SGD 20.00")
      .And.NotContain("Join thousands of travelers", "a money email carries no promotional banner")
      .And.NotContain("PayNow ·").And.NotContain("payout receipt (PDF) is attached");
  }

  [EmailTemplateFact]
  public async Task Template_paynow_only_has_masked_phone_and_name_and_receipt_note()
  {
    var t = Text(await RenderCompleted(W(), PayNow(24.85m, 1.15m)));
    t.Should().Contain("PayNow · TAN A. K. Mobile ending •••• 4567 SGD 24.85")
      .And.Contain("Amount withdrawn SGD 26.00").And.Contain("Withdrawal fee (4.42%) -SGD 1.15")
      .And.Contain("Total paid out SGD 24.85").And.Contain("payout receipt (PDF) is attached")
      .And.NotContain("91234567").And.NotContain("AH KOW").And.NotContain(Statement);
  }

  [EmailTemplateFact]
  public async Task Template_mixed_and_absorbed_leg_omitted()
  {
    var absorbed = Card(0, "amex", "0005", fee: 0.5m, status: WithdrawalEmailLegStatus.Skipped, absorbed: true);
    var t = Text(await RenderCompleted(W(), Card(20, fee: 0.25m), absorbed, PayNow(24.85m, 1.15m)));
    t.Should().Contain("Card refund · Visa •••• 4242").And.Contain("PayNow · TAN A. K.")
      .And.Contain("-SGD 1.90").And.Contain("Total paid out SGD 44.85").And.NotContain("0005").And.NotContain("American");
    Regex(t, "Visa").Should().Be(1);
  }

  [EmailTemplateFact]
  public async Task Template_lists_the_bank_reference_of_a_card_refund_only_when_it_is_known()
  {
    var known = Text(await RenderCompleted(W(), Card(20) with { CardArn = "74123456789012345678901" }, Card(10, "mastercard", "1111")));
    known.Should().Contain("Bank reference (ARN): 74123456789012345678901");
    Regex(known, "Bank reference").Should().Be(1, "only the refund that has one");
    Text(await RenderCompleted(W(), Card(20))).Should().NotContain("Bank reference");
    Text(await RenderCompleted(W(), PayNow(10m))).Should().NotContain("Bank reference");
  }

  [EmailTemplateFact]
  public async Task Template_mentions_attached_receipts_only_when_there_are_attachments()
  {
    var byHand = Text(await RenderCompleted(W(), PayNow(10, paidByHand: true)));
    byHand.Should().Contain("PayNow · TAN A. K.").And.NotContain("payout receipt (PDF) is attached");
    Text(await RenderCompleted(W(), PayNow(10))).Should().Contain("payout receipt (PDF) is attached");
  }

  [EmailTemplateFact]
  public async Task Template_fee_only_completion_says_nothing_was_paid_out()
  {
    var a = Card(0, fee: 0.40m, status: WithdrawalEmailLegStatus.Skipped, absorbed: true);
    var t = Text(await RenderCompleted(W(), a));
    t.Should().Contain("Your withdrawal is complete").And.Contain("covered by the withdrawal fee, so nothing was paid out")
      .And.Contain("Withdrawal fee -SGD 0.40").And.Contain("Total paid out SGD 0.00")
      .And.Contain("Completed on").And.NotContain("Paid on")
      .And.NotContain("Card refund").And.NotContain("Paid to").And.NotContain("Your withdrawal is paid");
  }

  [EmailTemplateFact]
  public async Task Template_lists_every_PayNow_leg_after_failover()
  {
    var t = Text(await RenderCompleted(W(), PayNow(24.85m, 1.15m), PayNow(10m, name: "LIM BEE", phone: "+65-81112222")));
    t.Should().Contain("PayNow · TAN A. K. Mobile ending •••• 4567 SGD 24.85")
      .And.Contain("PayNow · LIM B. Mobile ending •••• 2222 SGD 10.00")
      .And.Contain("Your 2 PayNow payout receipts (PDFs) are attached");
  }

  [EmailTemplateFact]
  public async Task Template_escapes_user_controlled_text()
  {
    const string evil = "<script>alert(1)</script>\"'&";
    var w = W(userName: evil);
    var html = await RenderCompleted(w, PayNow(10m, name: evil), Card(5, brand: evil));
    html.Should().NotContain("<script>alert").And.NotContain("alert(1)</script>");
    html.Should().Contain("&lt;script&gt;alert(1)&lt;/script&gt;");
  }

  [EmailTemplateFact]
  public async Task Template_legacy_single_PayNow_email_uses_the_same_receipt_layout_masked()
  {
    var email = new WithdrawalCompletedEmail(null!, new EmailRenderer(NullLogger<EmailRenderer>.Instance),
      new Monitor<DomainOptions>(new() { SupportEmail = "support@bunnybooker.com" }));
    var message = (await email.Prepare(PayNowReceiptDesignTests.Sample(100m, 4m), "%PDF-x"u8.ToArray())).SuccessOrDefault()!;
    var t = Text(message.Body);
    t.Should().Contain("Your withdrawal is paid").And.Contain("PayNow · Jane A. T. Mobile ending •••• 4567 SGD 96.00")
      .And.Contain("Amount withdrawn SGD 100.00").And.Contain("Withdrawal fee (4%) -SGD 4.00")
      .And.Contain("Total paid out SGD 96.00").And.Contain("payout receipt (PDF) is attached").And.Contain("18 Dec 2026 02:30:00 SGT")
      .And.NotContain("Ann Tan").And.NotContain("91234567").And.NotContain(Statement);
    message.Attachments.Should().ContainSingle().Which.FileName.Should().EndWith(".pdf");
  }

  // Writes review samples of the completed email when RECEIPT_SAMPLES_DIR is set.
  [EmailTemplateFact]
  public async Task Write_completed_email_samples_for_review()
  {
    var dir = Environment.GetEnvironmentVariable("RECEIPT_SAMPLES_DIR");
    if (string.IsNullOrEmpty(dir)) return;
    Directory.CreateDirectory(dir);
    var options = new Monitor<DomainOptions>(new()
    {
      BaseUrl = "https://bunnybooker.com", SupportEmail = "support@bunnybooker.com",
      WhatsAppUrl = "https://wa.me/", TelegramUrl = "https://t.me/",
    });
    var legacy = new WithdrawalCompletedEmail(null!, new EmailRenderer(NullLogger<EmailRenderer>.Instance), options);
    foreach (var (name, gross, fee) in new[] { ("s1", 1m, 0.04m), ("s48-fee4pct", 48m, 1.92m) })
    {
      var m = (await legacy.Prepare(PayNowReceiptDesignTests.Sample(gross, fee), "%PDF-x"u8.ToArray())).SuccessOrDefault()!;
      await File.WriteAllTextAsync(Path.Combine(dir, $"email-{name}.html"), m.Body);
    }
    // S$60 withdrawn: two card refunds + a PayNow leg that carries the 4% fee
    var h = Harness(options.CurrentValue);
    await h.Service.SendWithdrawalCompleted(W(), [Card(20, fee: 0m), Card(10, "mastercard", "1111", fee: 0m),
      PayNow(27.60m, 2.40m, name: "Tan Wei Ming", phone: "+65-87654321")]);
    var multi = await Render("withdrawal-completed", h.Renderer.LastVariables!);
    await File.WriteAllTextAsync(Path.Combine(dir, "email-multi-leg-card-and-paynow.html"), multi);
  }

  [EmailTemplateFact]
  public async Task Template_details_required_and_cancelled_upgrade()
  {
    var h = Harness();
    await h.Service.SendPayNowDetailsRequired(W(status: WithdrawStatus.RequireManualIntervention, userName: "<b>x</b>"));
    var d = await Render("withdrawal-paynow-details-required", h.Renderer.LastVariables!);
    Text(d).Should().Contain("card refunds for your withdrawal of SGD 46.00 could not go through").And.Contain("Add PayNow details");
    d.Should().NotContain("<b>x</b>");
    var h2 = Harness();
    await h2.Service.SendCancelledUpgrade(W(status: WithdrawStatus.Cancel));
    var cancelledHtml = await Render("withdrawal-cancelled-upgrade", h2.Renderer.LastVariables!);
    var c = Text(cancelledHtml);
    // the buttons land on screens that exist in argon: /withdrawals/{id} and /withdrawals
    d.Should().Contain("/withdrawals/22a4d164-ce43-47de-b54d-d64d4c648c8c\"").And.NotContain("/wallet\"");
    cancelledHtml.Should().Contain("/withdrawals\"").And.NotContain("/wallet\"");
    c.Should().Contain("upgraded withdrawals").And.Contain("the money is back in your wallet")
      .And.Contain("Please request your withdrawal again").And.Contain("choose where each part of your money goes");
  }

  private static int Regex(string text, string pattern) => System.Text.RegularExpressions.Regex.Matches(text, pattern).Count;

  // ---------- fakes ----------

  private static (WithdrawalEmailService Service, Renderer Renderer, Smtp Smtp, Claims Claims) Harness(DomainOptions? options = null)
  {
    var renderer = new Renderer(); var smtp = new Smtp(); var claims = new Claims();
    return (new WithdrawalEmailService(smtp, renderer, new Monitor<DomainOptions>(options ?? new()), claims), renderer, smtp, claims);
  }

  private sealed class Claims : IWithdrawalEmailClaimRepository
  {
    public HashSet<(Guid, WithdrawalEmailKind)> Claimed { get; } = [];
    public List<(WithdrawalEmailKey Key, DateTime? ClaimedAt, EmailAttemptResult Result, string? Error)> Settled { get; } = [];
    public List<(WithdrawalEmailKey Key, DateTime Until)> Held { get; } = [];
    public Task<bool> Hold(WithdrawalEmailKey key, DateTime until) { Held.Add((key, until)); return Task.FromResult(true); }
    public Task<DateTime?> Claim(Guid id, WithdrawalEmailKind kind) => Task.FromResult<DateTime?>(Claimed.Add((id, kind)) ? DateTime.UtcNow : null);
    public Task<DateTime?> ClaimLeg(Guid withdrawalId, Guid legId, WithdrawalEmailKind kind) => Task.FromResult<DateTime?>(Claimed.Add((legId, kind)) ? DateTime.UtcNow : null);
    public Task<EmailSettled?> Settle(WithdrawalEmailKey key, DateTime? claimedAt, EmailAttemptResult result, string? error)
    {
      Settled.Add((key, claimedAt, result, error));
      // the real repository frees the claim of a definite failure
      if (result == EmailAttemptResult.DefinitelyFailed) Claimed.Remove((key.LegId ?? key.WithdrawalId, key.Kind));
      return Task.FromResult<EmailSettled?>(null);
    }
  }

  private sealed class Renderer : IEmailRenderer
  {
    public bool Fail;
    public List<string> Templates { get; } = [];
    public object? LastVariables;
    public Task<Result<string>> RenderEmail(string id, object variables)
    {
      Templates.Add(id); LastVariables = variables;
      return Task.FromResult<Result<string>>(Fail ? new IOException("render failed") : "<p>ok</p>");
    }
  }

  private sealed class Smtp : ISmtpClientFactory, ISmtpClient
  {
    public bool Fail;
    public List<SmtpEmailMessage> Messages { get; } = [];
    public string Mailbox => "transactional";
    public ISmtpClient Get(string mailbox) => this;
    public Task<Result<Unit>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
    {
      if (Fail) return Task.FromResult<Result<Unit>>(new IOException("smtp down"));
      Messages.Add(email); return Task.FromResult<Result<Unit>>(new Unit());
    }
  }

  private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
  {
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
  }
}
