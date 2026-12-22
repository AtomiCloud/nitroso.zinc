using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;
namespace App.Modules.Withdrawals.Data;

// Leg-by-leg withdrawal emails (Z7). Order for every email: address/opt-out
// check -> render (a render failure leaves the claim free for a retry) ->
// claim (at-most-once) -> send.
public class WithdrawalEmailService(
  ISmtpClientFactory smtp,
  IEmailRenderer renderer,
  IOptionsMonitor<DomainOptions> options,
  IWithdrawalEmailClaimRepository claims
) : IWithdrawalEmailService
{
  public const string CompletedTemplate = "withdrawal-completed";
  public const string DetailsRequiredTemplate = "withdrawal-paynow-details-required";
  public const string CancelledUpgradeTemplate = "withdrawal-cancelled-upgrade";
  public const string RemadeTemplate = "withdrawal-remade";

  private IReadOnlyDictionary<string, object?> Common(Withdrawal w)
  {
    var o = options.CurrentValue;
    return new Dictionary<string, object?>
    {
      ["baseUrl"] = o.BaseUrl,
      ["whatsappUrl"] = o.WhatsAppUrl,
      ["telegramUrl"] = o.TelegramUrl,
      ["supportEmail"] = o.SupportEmail,
      ["userName"] = w.User.Record.Username,
      ["userEmail"] = w.User.Record.Email,
      ["withdrawalId"] = w.Principal.Id,
      ["amount"] = WithdrawalCompletedEmailModel.Money(w.Principal.Record.Amount),
    };
  }

  public async Task<Result<EmailSendOutcome>> SendWithdrawalCompleted(
    Withdrawal withdrawal, IReadOnlyList<WithdrawalEmailLeg> legs)
  {
    try
    {
      var gate = Gate(withdrawal, WithdrawalEmailKind.Completed);
      if (gate != null) return gate.Value;
      // only a final snapshot: completed withdrawal, no active non-absorbed leg
      if (withdrawal.Principal.Status.Status != WithdrawStatus.Completed
          || legs.Any(l => !l.AbsorbedByFee && l.Status is WithdrawalEmailLegStatus.Pending or WithdrawalEmailLegStatus.Processing))
        return EmailSendOutcome.SkippedNotFinal;
      var model = WithdrawalCompletedEmailModel.From(withdrawal, legs);
      if (model == null) return EmailSendOutcome.SkippedNothingToSend;
      if (legs.Any(l => l.Rail == WithdrawalEmailLegRail.PayNow && l.Status == WithdrawalEmailLegStatus.Completed
            && !l.AbsorbedByFee && !l.PaidByHand && l.ReceiptPdf is not { Length: > 0 }))
        return EmailSendOutcome.SkippedReceiptPending;

      var receipts = legs
        .Where(l => l.Rail == WithdrawalEmailLegRail.PayNow && l.Status == WithdrawalEmailLegStatus.Completed
          && !l.AbsorbedByFee && l.ReceiptPdf is { Length: > 0 })
        .Select((l, i) => new SmtpAttachment(
          $"withdrawal-{withdrawal.Principal.Id}-paynow-{i + 1}.pdf", "application/pdf", l.ReceiptPdf!))
        .ToArray();
      var vars = new Dictionary<string, object?>(this.Common(withdrawal))
      {
        ["hasLegs"] = true,
        ["hasLines"] = model.HasLegs,
        ["feeLabel"] = model.FeeLabel,
        ["feeLine"] = WithdrawalCompletedEmailModel.FeeLine(model.Fee),
        ["receiptsNote"] = WithdrawalCompletedEmailModel.ReceiptsNote(receipts.Length),
        ["feeOnly"] = model.FeeOnly,
        // the email only mentions attached receipts when there really are some
        ["hasReceipts"] = receipts.Length > 0,
        ["hasCardLegs"] = model.CardLegs.Count > 0,
        ["cardLegs"] = model.CardLegs.Select(c => new { label = c.Label, amount = c.Amount, statementNote = c.StatementNote }).ToArray(),
        ["hasPayNow"] = model.PayNowLegs.Count > 0,
        ["payNowLegs"] = model.PayNowLegs.Select(p => new { payee = p.PayeeName, phone = p.MaskedPhone, amount = p.Amount }).ToArray(),
        ["fee"] = model.Fee,
        ["gross"] = model.Gross,
        ["total"] = model.Total,
        ["date"] = PayNowPayoutReceipt.DateSgt(withdrawal.Principal.Complete?.CompletedAt ?? DateTime.UtcNow),
      };
      var html = await renderer.RenderEmail(CompletedTemplate, vars);
      if (html.IsFailure()) return html.FailureOrDefault()!;

      var message = new SmtpEmailMessage
      {
        To = withdrawal.User.Record.Email!,
        Subject = "BunnyBooker - Withdrawal completed",
        Body = html.SuccessOrDefault(),
        IsHtml = true,
        MessageId = $"<withdrawal-{withdrawal.Principal.Id}@bunnybooker.com>",
        Attachments = receipts,
      };
      return await this.ClaimAndSend(withdrawal, WithdrawalEmailKind.Completed, message);
    }
    catch (Exception ex) { return ex; }
  }

  public async Task<Result<EmailSendOutcome>> SendPayNowDetailsRequired(Withdrawal withdrawal)
  {
    try
    {
      var gate = Gate(withdrawal, WithdrawalEmailKind.PayNowDetailsRequired);
      if (gate != null) return gate.Value;
      var html = await renderer.RenderEmail(DetailsRequiredTemplate, this.Common(withdrawal));
      if (html.IsFailure()) return html.FailureOrDefault()!;
      var message = new SmtpEmailMessage
      {
        To = withdrawal.User.Record.Email!,
        Subject = "BunnyBooker - Action needed: add your PayNow details",
        Body = html.SuccessOrDefault(),
        IsHtml = true,
        MessageId = $"<withdrawal-details-{withdrawal.Principal.Id}@bunnybooker.com>",
      };
      return await this.ClaimAndSend(withdrawal, WithdrawalEmailKind.PayNowDetailsRequired, message);
    }
    catch (Exception ex) { return ex; }
  }

  public async Task<Result<EmailSendOutcome>> SendCancelledUpgrade(Withdrawal withdrawal)
  {
    try
    {
      var gate = Gate(withdrawal, WithdrawalEmailKind.CancelledUpgrade);
      if (gate != null) return gate.Value;
      var html = await renderer.RenderEmail(CancelledUpgradeTemplate, this.Common(withdrawal));
      if (html.IsFailure()) return html.FailureOrDefault()!;
      var message = new SmtpEmailMessage
      {
        To = withdrawal.User.Record.Email!,
        Subject = "BunnyBooker - Your withdrawal request was cancelled",
        Body = html.SuccessOrDefault(),
        IsHtml = true,
        MessageId = $"<withdrawal-upgrade-{withdrawal.Principal.Id}@bunnybooker.com>",
      };
      return await this.ClaimAndSend(withdrawal, WithdrawalEmailKind.CancelledUpgrade, message);
    }
    catch (Exception ex) { return ex; }
  }

  public async Task<Result<EmailSendOutcome>> SendRemade(Withdrawal original, RemadeEmailModel model)
  {
    try
    {
      var gate = Gate(original, WithdrawalEmailKind.Remade);
      if (gate != null) return gate.Value;
      // only the withdrawal the tool cancelled can carry the claim
      if (original.Principal.Status.Status != WithdrawStatus.Cancel) return EmailSendOutcome.SkippedNothingToSend;
      var vars = new Dictionary<string, object?>(this.Common(original))
      {
        ["amount"] = model.Amount,
        ["hasCardLegs"] = model.HasCardLegs,
        ["cardLegs"] = model.CardLegs.Select(c => new { label = c.Label, net = c.Net, gross = c.Gross, fee = c.Fee, hasFee = c.HasFee }).ToArray(),
        ["hasFee"] = model.HasFee,
        ["fee"] = model.Fee,
        ["hasRemainder"] = model.HasRemainder,
        ["remainder"] = model.Remainder,
        ["refundTime"] = RemadeEmailModel.CardRefundTime,
        ["walletOnly"] = model.WalletOnly,
        ["title"] = model.Title,
        ["firstLine"] = model.FirstLine,
        ["newWithdrawalId"] = model.NewWithdrawalId,
      };
      var html = await renderer.RenderEmail(RemadeTemplate, vars);
      if (html.IsFailure()) return html.FailureOrDefault()!;
      var message = new SmtpEmailMessage
      {
        To = original.User.Record.Email!,
        Subject = model.Subject,
        Body = html.SuccessOrDefault(),
        IsHtml = true,
        MessageId = $"<withdrawal-remade-{original.Principal.Id}@bunnybooker.com>",
      };
      return await this.ClaimAndSend(original, WithdrawalEmailKind.Remade, message);
    }
    catch (Exception ex) { return ex; }
  }

  public const string CardRefundFailedTemplate = "withdrawal-card-refund-failed";

  public async Task<Result<EmailSendOutcome>> SendCardRefundReturned(Withdrawal withdrawal, WithdrawalLeg leg)
  {
    try
    {
      var gate = Gate(withdrawal, WithdrawalEmailKind.CardRefundReturned);
      if (gate != null) return gate.Value;
      if (leg.Status != WithdrawalLegStatus.ReturnedToWallet || leg.Rail != WithdrawalLegRail.Card || leg.AbsorbedByFee
          || withdrawal.Principal.Legs.All(l => l.Id != leg.Id))
        return EmailSendOutcome.SkippedNothingToSend;
      var vars = new Dictionary<string, object?>(this.Common(withdrawal))
      {
        ["returnedAmount"] = WithdrawalCompletedEmailModel.Money(leg.Gross - leg.FeeRetained),
        ["cardLabel"] = WithdrawalCompletedEmailModel.CardLabel(leg.Card?.Brand, leg.Card?.Last4, leg.ViaFor(withdrawal.Principal.Source)),
      };
      var html = await renderer.RenderEmail(CardRefundFailedTemplate, vars);
      if (html.IsFailure()) return html.FailureOrDefault()!;
      var message = new SmtpEmailMessage
      {
        To = withdrawal.User.Record.Email!,
        Subject = "BunnyBooker - Your card refund could not go through",
        Body = html.SuccessOrDefault(),
        IsHtml = true,
        MessageId = $"<withdrawal-returned-{withdrawal.Principal.Id}-{leg.Id}@bunnybooker.com>",
      };
      if (!global::System.Net.Mail.MailAddress.TryCreate(message.To, out _))
        return new FormatException("the recipient address is not a valid email address");
      var client = smtp.Get(SmtpProviders.Transactional);
      if (!await claims.ClaimLeg(withdrawal.Principal.Id, leg.Id, WithdrawalEmailKind.CardRefundReturned))
        return EmailSendOutcome.SkippedAlreadySent;
      var sent = await client.SendAsync(message);
      if (sent.IsFailure()) return sent.FailureOrDefault()!;
      return EmailSendOutcome.Sent;
    }
    catch (Exception ex) { return ex; }
  }

  public const string CardRefundDeclinedTemplate = "withdrawal-card-refund-declined";

  public async Task<Result<EmailSendOutcome>> SendCardRefundRejected(Withdrawal withdrawal, decimal returned, string cardLabel)
  {
    try
    {
      var gate = Gate(withdrawal, WithdrawalEmailKind.CardRefundRejected);
      if (gate != null) return gate.Value;
      if (withdrawal.Principal.Record.Method != WithdrawalMethod.CardRefund || returned <= 0m
          || withdrawal.Principal.Status.Status is not (WithdrawStatus.Rejected or WithdrawStatus.Cancel))
        return EmailSendOutcome.SkippedNothingToSend;
      var vars = new Dictionary<string, object?>(this.Common(withdrawal))
      {
        ["returnedAmount"] = WithdrawalCompletedEmailModel.Money(returned),
        ["cardLabel"] = cardLabel,
      };
      var html = await renderer.RenderEmail(CardRefundDeclinedTemplate, vars);
      if (html.IsFailure()) return html.FailureOrDefault()!;
      var message = new SmtpEmailMessage
      {
        To = withdrawal.User.Record.Email!,
        Subject = "BunnyBooker - Your card refund could not be completed",
        Body = html.SuccessOrDefault(),
        IsHtml = true,
        MessageId = $"<withdrawal-declined-{withdrawal.Principal.Id}@bunnybooker.com>",
      };
      return await this.ClaimAndSend(withdrawal, WithdrawalEmailKind.CardRefundRejected, message);
    }
    catch (Exception ex) { return ex; }
  }

  private static EmailSendOutcome? Gate(Withdrawal w, WithdrawalEmailKind kind)
  {
    if (!WithdrawalEmailPolicy.HasAddress(w.User.Record)) return EmailSendOutcome.SkippedNoEmail;
    if (!WithdrawalEmailPolicy.ShouldSend(w.User.Record, kind)) return EmailSendOutcome.SkippedOptOut;
    return null;
  }

  private async Task<Result<EmailSendOutcome>> ClaimAndSend(Withdrawal w, WithdrawalEmailKind kind, SmtpEmailMessage message)
  {
    // everything that can fail locally happens BEFORE the once-only claim: a malformed stored
    // address or a missing mailbox must not burn it (after it, delivery may be uncertain)
    if (!global::System.Net.Mail.MailAddress.TryCreate(message.To, out _))
      return new FormatException("the recipient address is not a valid email address");
    var client = smtp.Get(SmtpProviders.Transactional);
    if (!await claims.Claim(w.Principal.Id, kind)) return EmailSendOutcome.SkippedAlreadySent;
    var sent = await client.SendAsync(message);
    if (sent.IsFailure()) return sent.FailureOrDefault()!;
    return EmailSendOutcome.Sent;
  }
}
