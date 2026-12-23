using CSharp_Result;
using App.Modules.Withdrawals.Data;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// The completion email of a legacy card refund COMPLETED BY HAND (POST withdrawals/{id}/complete), on real
// Postgres. Same mechanism as the automatic completion (#111): the completing transaction stamps
// CardRefundEmailDueAt, the once-only claim and the delivery run after the commit and never block the money.
// What the receipt lists: one line per settled refund fragment, plus ONE "Card" line for whatever the admin paid
// by hand (the net minus the settled fragments); the lines always add up to the net, to the cent.
public partial class LegacyWithdrawalLiveTests
{
  private async Task<Result<WithdrawalPrincipal>> CompleteByHand(Rig rig, Guid id) =>
    await rig.Run(s => s.Complete(id, rig.Admin, "paid by hand", new MemoryStream([1]), HandPayments.CashOut));

  // a parked card withdrawal: the 60.00 refund settled, the 37.50 refund failed (the admin pays that by hand)
  private async Task<(Rig Rig, WithdrawalPrincipal W)> ParkedHalfSettled(bool optIn = true, bool hasEmail = true)
  {
    var rig = await NewRig(optIn, hasEmail);
    rig.Emails = true;
    await rig.Card(60);
    await rig.Card(40);
    var w = await rig.CreateCard(100); // net 97.50 -> 60 + 37.50
    rig.UseListing();
    Rig.Ok(await rig.Run(s => s.Approve(w.Id)));
    rig.Outcomes[RefundId(w.Id, 1, 0)] = PayoutOutcome.Settled;
    rig.Outcomes[RefundId(w.Id, 1, 1)] = PayoutOutcome.Failed;
    Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-0", RefundId(w.Id, 1, 0), 1, "74000000000000000000001")));
    Rig.Ok(await rig.Run(s => s.FailRefundFragment(w.Id, $"{w.Id}-1-1", RefundId(w.Id, 1, 1), "declined", 1)))
      .Status.Status.Should().Be(WithdrawStatus.RequireManualIntervention);
    rig.Mail.Messages.Should().BeEmpty("nothing is delivered before the admin completes it");
    return (rig, w);
  }

  [LocalPostgresFact]
  public async Task Manual_complete_of_a_parked_card_withdrawal_emails_the_settled_lines_plus_the_hand_paid_remainder_once()
  {
    var (rig, w) = await ParkedHalfSettled();

    var done = Rig.Ok(await CompleteByHand(rig, w.Id));
    done.Status.Status.Should().Be(WithdrawStatus.Completed);

    var mail = rig.Mail.Messages.Should().ContainSingle().Subject;
    mail.To.Should().Be($"{rig.User}@example.com");
    var vars = rig.Mail.Rendered.Should().ContainSingle().Subject;
    vars.Should().Contain("Visa •••• 4242").And.Contain("\"60.00\"")           // the settled fragment, with its card
      .And.Contain("\"37.50\"").And.Contain("Refund processed by our team")    // what the admin paid by hand: no card
      .And.Contain("\"fee\":\"2.50\"").And.Contain("\"total\":\"97.50\"").And.Contain("\"gross\":\"100.00\"");
    var row = await rig.Read(w.Id);
    row.CardRefundEmailDueAt.Should().NotBeNull();
    row.PayoutEmailClaimedAt.Should().NotBeNull();
    (await rig.Books()).WithdrawReserve.Should().Be(0m, "the reserve was collected");

    // a second complete is refused, and a redelivery / direct delivery / reconcile sends nothing more
    (await CompleteByHand(rig, w.Id)).IsFailure().Should().BeTrue();
    var (_, db) = rig.Build();
    await using (db)
    {
      var effects = new WithdrawalSettlementEffects(new WithdrawalPayoutDeliveryRepository(db), rig.Gateway, new PayNowPayoutReceipt(),
        new WithdrawalCompletedEmail(rig.Mail, rig.Mail, new MailMonitor<App.StartUp.Options.DomainOptions>(new())),
        new MailMonitor<App.StartUp.Options.WithdrawalOption>(new()), NullLogger<WithdrawalSettlementEffects>.Instance,
        new WithdrawalEmailService(rig.Mail, rig.Mail, new MailMonitor<App.StartUp.Options.DomainOptions>(new()), new WithdrawalEmailClaimRepository(db)));
      await effects.TryDeliver(w.Id);
      (await effects.Regenerate(w.Id)).IsSuccess().Should().BeTrue("already claimed: nothing to send");
    }
    rig.Mail.Messages.Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task Manual_complete_with_no_settled_fragment_emails_one_card_line_for_the_whole_net()
  {
    var rig = await NewRig();
    rig.Emails = true;
    await rig.Card(60);
    await rig.Card(40);
    var w = await rig.CreateCard(100);
    rig.UseListing();
    Rig.Ok(await rig.Run(s => s.Approve(w.Id)));
    foreach (var i in new[] { 0, 1 })
    {
      rig.Outcomes[RefundId(w.Id, 1, i)] = PayoutOutcome.Failed;
      Rig.Ok(await rig.Run(s => s.FailRefundFragment(w.Id, $"{w.Id}-1-{i}", RefundId(w.Id, 1, i), "declined", 1)));
    }

    Rig.Ok(await CompleteByHand(rig, w.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);

    var vars = rig.Mail.Rendered.Should().ContainSingle().Subject;
    vars.Should().Contain("\"97.50\"").And.Contain("\"total\":\"97.50\"").And.Contain("Refund processed by our team")
      .And.NotContain("Visa").And.NotContain("AIRWALLEX", "a hand payment is not an Airwallex card refund");
    rig.Mail.Messages.Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task Manual_complete_of_a_pending_card_withdrawal_emails_too()
  {
    var rig = await NewRig();
    rig.Emails = true;
    await rig.Card(100);
    var w = await rig.CreateCard(100);

    Rig.Ok(await CompleteByHand(rig, w.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);

    rig.Mail.Messages.Should().ContainSingle();
    rig.Mail.Rendered.Single().Should().Contain("\"total\":\"97.50\"");
  }

  [LocalPostgresFact]
  public async Task A_card_withdrawal_manually_completed_before_this_release_is_never_emailed()
  {
    var (rig, w) = await ParkedHalfSettled();
    rig.Emails = false; // complete it as the previous release did: no email
    Rig.Ok(await CompleteByHand(rig, w.Id));
    await rig.Execute($"UPDATE \"Withdrawals\" SET \"CardRefundEmailDueAt\" = NULL, \"PayoutEmailClaimedAt\" = NULL WHERE \"Id\" = {w.Id}");
    rig.Emails = true;

    var (_, db) = rig.Build();
    await using (db)
    {
      var effects = new WithdrawalSettlementEffects(new WithdrawalPayoutDeliveryRepository(db), rig.Gateway, new PayNowPayoutReceipt(),
        new WithdrawalCompletedEmail(rig.Mail, rig.Mail, new MailMonitor<App.StartUp.Options.DomainOptions>(new())),
        new MailMonitor<App.StartUp.Options.WithdrawalOption>(new()), NullLogger<WithdrawalSettlementEffects>.Instance,
        new WithdrawalEmailService(rig.Mail, rig.Mail, new MailMonitor<App.StartUp.Options.DomainOptions>(new()), new WithdrawalEmailClaimRepository(db)));
      (await effects.Regenerate(w.Id)).IsFailure().Should().BeTrue();
      await effects.TryDeliver(w.Id);
      (await new WithdrawalEmailClaimRepository(db).Claim(w.Id, WithdrawalEmailKind.Completed) != null).Should().BeFalse();
    }
    rig.Mail.Messages.Should().BeEmpty();
    rig.Mail.Rendered.Should().BeEmpty();
    (await rig.Read(w.Id)).PayoutEmailClaimedAt.Should().BeNull();
  }

  [LocalPostgresFact]
  public async Task An_opted_out_or_failing_email_never_blocks_the_manual_completion()
  {
    var (optedOut, a) = await ParkedHalfSettled(optIn: false);
    Rig.Ok(await CompleteByHand(optedOut, a.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    optedOut.Mail.Messages.Should().BeEmpty();

    var (broken, b) = await ParkedHalfSettled();
    broken.Mail.FailSend = true;
    Rig.Ok(await CompleteByHand(broken, b.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    broken.Mail.Messages.Should().BeEmpty();
    (await broken.Books()).WithdrawReserve.Should().Be(0m, "the money moved even though the email did not");
    (await broken.Read(b.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
  }

  [LocalPostgresFact]
  public async Task A_manually_completed_paynow_withdrawal_sends_no_card_email_and_stamps_no_marker()
  {
    var rig = await NewRig();
    rig.Emails = true;
    await rig.PayNowDeposit(50);
    var id = await rig.Seed(30, WithdrawalMethod.PayNow);

    Rig.Ok(await CompleteByHand(rig, id)).Status.Status.Should().Be(WithdrawStatus.Completed);

    (await rig.Read(id)).CardRefundEmailDueAt.Should().BeNull();
    rig.Mail.Messages.Should().BeEmpty();
  }
  // Q1 (round 4): an old-style back-to-card withdrawal holds card money: completing it by hand is a cash-out, owner only
  [LocalPostgresFact]
  public async Task Q1_completing_a_back_to_card_withdrawal_by_hand_is_owner_only_with_the_acknowledgement_and_a_reason()
  {
    var rig = await NewRig(); await rig.Card(100); var w = await rig.CreateCard(100);
    string? Code(Result<WithdrawalPrincipal> r) => (r.FailureOrDefault() as Domain.Exceptions.WithdrawalPiecesException)?.Code;
    Task<Result<WithdrawalPrincipal>> By(bool owner, bool ack, string note) => rig.Run(s => s.Complete(w.Id, rig.Admin, "", new MemoryStream([1]),
      new HandPayment { PaidVia = "paynow", Note = note, AcknowledgeCardCashOut = ack, IsOwner = owner }));

    Code(await By(false, true, "customer card is closed")).Should().Be("card_cash_out_owner_only");
    Code(await rig.Run(s => s.Complete(w.Id, rig.Admin, "", new MemoryStream([1])))).Should().Be("card_cash_out_owner_only", "no cash-out details = refused");
    Code(await By(true, false, "customer card is closed")).Should().Be("card_cash_out_ack_required");
    Code(await By(true, true, "short")).Should().Be("card_cash_out_note_required");
    (await rig.Read(w.Id)).Status.Status.Should().Be(WithdrawStatus.Pending);

    Rig.Ok(await By(true, true, "customer card is closed")).Status.Status.Should().Be(WithdrawStatus.Completed);
    (await rig.Read(w.Id)).Complete!.Note.Should().Be("customer card is closed");
  }
}
