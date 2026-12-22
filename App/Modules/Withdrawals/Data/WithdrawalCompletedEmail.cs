using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;
namespace App.Modules.Withdrawals.Data;

public class WithdrawalCompletedEmail(
  ISmtpClientFactory smtp, IEmailRenderer renderer, IOptionsMonitor<DomainOptions> options,
  IWithdrawalEmailClaimRepository? claims = null, ILogger<WithdrawalCompletedEmail>? logger = null)
{
  public async Task<Result<SmtpEmailMessage>> Prepare(Withdrawal withdrawal, byte[] receipt)
  {
    var w = withdrawal.Principal;
    var p = w.Payout!;
    var o = options.CurrentValue;
    var net = WithdrawalCompletedEmailModel.Money(w.Record.Amount - p.Fee);
    // Same receipt-style layout as the leg-by-leg email: one PayNow line.
    // Payee and phone are masked exactly as on the attached PDF.
    var html = await renderer.RenderEmail("withdrawal-completed", new
    {
      hasLegs = false,
      hasLines = true,
      feeOnly = false,
      hasReceipts = true,
      baseUrl = o.BaseUrl,
      whatsappUrl = o.WhatsAppUrl,
      telegramUrl = o.TelegramUrl,
      supportEmail = o.SupportEmail,
      userName = withdrawal.User.Record.Username,
      userEmail = withdrawal.User.Record.Email,
      withdrawalId = w.Id,
      cardLegs = Array.Empty<object>(),
      payNowLegs = new[]
      {
        new
        {
          payee = PayNowTransferFields.MaskPayeeName(w.Record.PayeeName),
          phone = PayNowTransferFields.MaskMobile(w.Record.PayNowNumber),
          amount = net,
        },
      },
      gross = WithdrawalCompletedEmailModel.Money(w.Record.Amount),
      feeLine = WithdrawalCompletedEmailModel.FeeLine(WithdrawalCompletedEmailModel.Money(p.Fee)),
      receiptsNote = WithdrawalCompletedEmailModel.ReceiptsNote(1),
      feeLabel = $"Withdrawal fee ({PayNowTransferFields.FeePercent(w.Record.Amount, p.Fee)}%)",
      total = net,
      date = PayNowPayoutReceipt.DateSgt(w.Complete!.CompletedAt),
    });
    if (html.IsFailure()) return html.FailureOrDefault();
    return new SmtpEmailMessage
    {
      To = withdrawal.User.Record.Email!,
      Subject = "BunnyBooker - Withdrawal completed",
      Body = html.SuccessOrDefault(),
      IsHtml = true,
      MessageId = $"<paynow-{p.ConfirmationNumber}@bunnybooker.com>",
      Attachments = [new SmtpAttachment($"withdrawal-{w.Id}.pdf", "application/pdf", receipt)],
    };
  }

  public Task<Result<Unit>> SendPrepared(SmtpEmailMessage message) =>
    smtp.Get(SmtpProviders.Transactional).SendAsync(message);

  // The legacy PayNow payout email after its once-only claim is won: same outcome rules as every withdrawal money
  // email (a definite failure frees the claim and is retried, an uncertain one keeps it and is flagged).
  public async Task<Result<Unit>> SendPrepared(SmtpEmailMessage message, WithdrawalEmailKey key, DateTime claimedAt) =>
    claims == null
      ? await this.SendPrepared(message)
      : await WithdrawalEmailSend.SendClaimed(claims, key, claimedAt, smtp.Get(SmtpProviders.Transactional), message, logger);

  public async Task NoteFailureBeforeClaim(WithdrawalEmailKey key, Exception failure)
  {
    if (claims != null) await WithdrawalEmailSend.NoteFailureBeforeClaim(claims, key, failure, logger);
  }
}
