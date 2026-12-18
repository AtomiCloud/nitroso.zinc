using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;
namespace App.Modules.Withdrawals.Data;

public class WithdrawalCompletedEmail(
  ISmtpClientFactory smtp, IEmailRenderer renderer, IOptionsMonitor<DomainOptions> options)
{
  public async Task<Result<SmtpEmailMessage>> Prepare(Withdrawal withdrawal, byte[] receipt)
  {
    var w = withdrawal.Principal;
    var p = w.Payout!;
    var o = options.CurrentValue;
    var html = await renderer.RenderEmail("withdrawal-completed", new
    {
      hasLegs = false,
      baseUrl = o.BaseUrl,
      whatsappUrl = o.WhatsAppUrl,
      telegramUrl = o.TelegramUrl,
      supportEmail = o.SupportEmail,
      userName = withdrawal.User.Record.Username,
      userEmail = withdrawal.User.Record.Email,
      withdrawalId = w.Id,
      amount = w.Record.Amount.ToString("0.00", global::System.Globalization.CultureInfo.InvariantCulture),
      fee = p.Fee.ToString("0.00", global::System.Globalization.CultureInfo.InvariantCulture),
      net = (w.Record.Amount - p.Fee).ToString("0.00", global::System.Globalization.CultureInfo.InvariantCulture),
      payeeName = w.Record.PayeeName,
      payNowNumber = PayNowTransferFields.Mask(w.Record.PayNowNumber),
      reference = p.Reference,
      remarks = p.Remarks,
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
}
