using System.Net;
using System.Net.Mail;
using System.Text.RegularExpressions;
using App.StartUp.Options;
using App.Utility;
using CSharp_Result;

namespace App.StartUp.Smtp;

public class NativeSmtpClient(
  SmtpOption config,
  string mailbox,
  ILogger<NativeSmtpClient> logger)
  : ISmtpClient
{
  public string Mailbox { get; } = mailbox;
  public async Task<Result<Unit>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
  {
    if (config.RestrictRecipients && !RecipientsAllowed(email.To, out var maskedRecipients))
    {
      logger.LogInformation("Email suppressed by the recipient allow-list via {Mailbox}: subject '{Subject}' (to {To})",
        this.Mailbox, email.Subject, maskedRecipients);
      return new Unit();
    }

    try
    {
      using var client = new SmtpClient(config.Host, config.Port);
      client.EnableSsl = config.EnableSsl;
      client.UseDefaultCredentials = config.UseDefaultCredentials;
      client.Credentials = new NetworkCredential(config.Username, config.Password);
      client.Timeout = config.Timeout;

      var fromEmail = !string.IsNullOrWhiteSpace(email.FromEmail) ? email.FromEmail : config.FromEmail;
      var fromName = !string.IsNullOrWhiteSpace(email.FromName) ? email.FromName : config.FromName;

      using var message = new MailMessage();
      message.From = new MailAddress(fromEmail, fromName);
      message.Subject = email.Subject;
      message.Body = email.Body;
      message.IsBodyHtml = email.IsHtml;

      message.To.Add(email.To);
      if (email.MessageId != null) message.Headers.Add("Message-ID", email.MessageId);
      foreach (var attachment in email.Attachments)
        message.Attachments.Add(new Attachment(new MemoryStream(attachment.Content, writable: false),
          attachment.FileName, attachment.ContentType));

      logger.LogInformation("Sending email via {Mailbox} to {To} with subject '{Subject}'", this.Mailbox, email.To, email.Subject);
      // SmtpClient.Timeout only bounds the SYNCHRONOUS Send (SendMailAsync ignores it and can hang for ever, or report success
      // when the connection drops after DATA). Send() off-thread raises SmtpException on a timeout and on a drop after the final
      // dot, which SmtpSendFailure.Classify reads as UNCERTAIN (flag, never resend).
      cancellationToken.ThrowIfCancellationRequested();
      await Task.Run(() => client.Send(message), cancellationToken);
      logger.LogInformation("Email sent successfully via {Mailbox} to {To}", this.Mailbox, email.To);

      return new Unit();
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Failed to send email via {Mailbox} to {To} with subject '{Subject}'", this.Mailbox, email.To, email.Subject);
      throw;
    }
  }

  private bool RecipientsAllowed(string to, out string maskedRecipients)
  {
    maskedRecipients = "[invalid recipient]";
    if (string.IsNullOrWhiteSpace(to)) return false;

    var recipients = new MailAddressCollection();
    try
    {
      // Use the same parser as MailMessage.To.Add so every actual envelope recipient is checked.
      recipients.Add(to.Trim());
    }
    catch (FormatException)
    {
      return false;
    }

    maskedRecipients = string.Join(", ", recipients.Select(r => $"{r.User[0]}***@{r.Host}"));
    var allowed = Regex.Split(config.AllowedRecipients ?? "", @"[,;\s]+")
      .Where(entry => entry.Length > 0)
      .ToHashSet(StringComparer.OrdinalIgnoreCase);
    return recipients.Count > 0 && recipients.All(r =>
      allowed.Contains(r.Address) || allowed.Contains("@" + r.Host));
  }
}
