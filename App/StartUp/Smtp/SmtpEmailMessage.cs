namespace App.StartUp.Smtp;

public record SmtpAttachment(string FileName, string ContentType, byte[] Content);

public record SmtpEmailMessage
{
  public IReadOnlyList<SmtpAttachment> Attachments { get; init; } = [];
  public string? MessageId { get; init; }
  public required string To { get; init; }
  public required string Subject { get; init; }
  public required string Body { get; init; }
  public string? FromEmail { get; init; } = null;
  public string? FromName { get; init; } = null;
  public bool IsHtml { get; init; } = true;
}
