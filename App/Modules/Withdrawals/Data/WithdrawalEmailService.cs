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
  IWithdrawalEmailClaimRepository claims,
  ILogger<WithdrawalEmailService>? logger = null,
  TimeProvider? time = null,
  // App:EmailRetry:Enabled = false stops the job that releases a held email, so nothing is held then (it goes out at once)
  IOptionsMonitor<AppOption>? app = null,
  // the withdrawal receipt PDF: the SAME render the customer can download, made in its OWN DI scope (own DbContext);
  // null in tests that do not exercise it
  IWithdrawalReceiptPdfSource? receiptPdf = null,
  TimeSpan? receiptPdfTimeout = null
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

  public Task<Result<EmailSendOutcome>> SendWithdrawalCompleted(Withdrawal withdrawal, IReadOnlyList<WithdrawalEmailLeg> legs) =>
    this.Track(new WithdrawalEmailKey(withdrawal.Principal.Id, WithdrawalEmailKind.Completed), a => this.CompletedCore(withdrawal, legs, a));

  private async Task<Result<EmailSendOutcome>> CompletedCore(Withdrawal withdrawal, IReadOnlyList<WithdrawalEmailLeg> legs, Attempt a)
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

      // a settled card refund without its ARN yet: wait (at most 24 h after the last settle), then send without it.
      // The hold comes BEFORE the PDF render: nothing is rendered while held, and the PDF is made at send time, with the ARN.
      var now = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;
      var jobOn = app?.CurrentValue.EmailRetry?.Enabled ?? true;
      if (jobOn && WithdrawalEmailArnHold.HoldUntil(legs, withdrawal.Principal.Complete?.CompletedAt ?? now, now) is { } until)
      {
        // false: somebody already sent it (the claim is taken) or its row is past holding: nothing to hold, nothing to send
        return await claims.Hold(new WithdrawalEmailKey(withdrawal.Principal.Id, WithdrawalEmailKind.Completed), until)
          ? EmailSendOutcome.SkippedHeldForArn
          : EmailSendOutcome.SkippedAlreadySent;
      }

      // the withdrawal receipt PDF: rendered from the committed state in its own scope, BEFORE the claim and bounded in time.
      // Whatever goes wrong here (no source, a render failure, a slow read, a timeout) is logged by withdrawal id only and the
      // email goes out without it: neither the claim nor the send ever depends on it.
      var receiptFile = await this.ReceiptPdf(withdrawal.Principal.Id);
      var receipts = legs
        .Where(l => l.Rail == WithdrawalEmailLegRail.PayNow && l.Status == WithdrawalEmailLegStatus.Completed
          && !l.AbsorbedByFee && l.ReceiptPdf is { Length: > 0 })
        .Select((l, i) => new SmtpAttachment(
          $"withdrawal-{withdrawal.Principal.Id}-paynow-{i + 1}.pdf", "application/pdf", l.ReceiptPdf!))
        .ToList();
      var payNowReceipts = receipts.Count;
      if (receiptFile != null) receipts.Add(new SmtpAttachment(receiptFile.FileName, "application/pdf", receiptFile.Pdf));
      var vars = new Dictionary<string, object?>(this.Common(withdrawal))
      {
        ["hasLegs"] = true,
        ["hasLines"] = model.HasLegs,
        ["feeLabel"] = model.FeeLabel,
        ["feeLine"] = WithdrawalCompletedEmailModel.FeeLine(model.Fee),
        ["receiptsNote"] = WithdrawalCompletedEmailModel.ReceiptsNote(payNowReceipts),
        ["feeOnly"] = model.FeeOnly,
        // the email only mentions attached receipts when there really are some
        ["hasReceipts"] = payNowReceipts > 0,
        ["hasReceiptPdf"] = receiptFile != null,
        ["receiptPdfNote"] = WithdrawalCompletedEmailModel.ReceiptPdfNote(legs.Any(WithdrawalEmailArnHold.NeedsArn)),
        ["hasCardLegs"] = model.CardLegs.Count > 0,
        ["cardLegs"] = model.CardLegs.Select(c => new { label = c.Label, amount = c.Amount, statementNote = c.StatementNote, arn = c.Arn }).ToArray(),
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
      return await this.ClaimAndSend(withdrawal, WithdrawalEmailKind.Completed, message, a);
    }
    catch (Exception ex) { return ex; }
  }

  public static readonly TimeSpan DefaultReceiptPdfTimeout = TimeSpan.FromSeconds(10);

  private async Task<WithdrawalReceiptFile?> ReceiptPdf(Guid withdrawalId)
  {
    if (receiptPdf == null) return null;
    try
    {
      // Task.Run: the render (and its DB read) runs off the caller's thread in its own scope, so a stall can neither block this
      // call nor touch the caller's DbContext; on a timeout the work is abandoned (it ends and disposes its own scope later)
      var got = await Task.Run(() => receiptPdf.Render(withdrawalId)).WaitAsync(receiptPdfTimeout ?? DefaultReceiptPdfTimeout);
      if (got.IsSuccess()) return got.SuccessOrDefault();
      // a refusal (not final, nothing to receipt) or a render failure: ids only
      logger?.LogWarning("Withdrawal {WithdrawalId}: the receipt PDF is not attached to the completed email ({Failure})",
        withdrawalId, got.FailureOrDefault()!.GetType().Name);
    }
    catch (Exception e)
    {
      logger?.LogWarning("Withdrawal {WithdrawalId}: the receipt PDF is not attached to the completed email ({Failure})",
        withdrawalId, e.GetType().Name);
    }
    return null;
  }

  public Task<Result<EmailSendOutcome>> SendPayNowDetailsRequired(Withdrawal withdrawal) =>
    this.Track(new WithdrawalEmailKey(withdrawal.Principal.Id, WithdrawalEmailKind.PayNowDetailsRequired), a => this.DetailsRequiredCore(withdrawal, a));

  private async Task<Result<EmailSendOutcome>> DetailsRequiredCore(Withdrawal withdrawal, Attempt a)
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
      return await this.ClaimAndSend(withdrawal, WithdrawalEmailKind.PayNowDetailsRequired, message, a);
    }
    catch (Exception ex) { return ex; }
  }

  public Task<Result<EmailSendOutcome>> SendCancelledUpgrade(Withdrawal withdrawal) =>
    this.Track(new WithdrawalEmailKey(withdrawal.Principal.Id, WithdrawalEmailKind.CancelledUpgrade), a => this.CancelledUpgradeCore(withdrawal, a));

  private async Task<Result<EmailSendOutcome>> CancelledUpgradeCore(Withdrawal withdrawal, Attempt a)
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
      return await this.ClaimAndSend(withdrawal, WithdrawalEmailKind.CancelledUpgrade, message, a);
    }
    catch (Exception ex) { return ex; }
  }

  public Task<Result<EmailSendOutcome>> SendRemade(Withdrawal original, RemadeEmailModel model) =>
    this.Track(new WithdrawalEmailKey(original.Principal.Id, WithdrawalEmailKind.Remade), a => this.RemadeCore(original, model, a));

  private async Task<Result<EmailSendOutcome>> RemadeCore(Withdrawal original, RemadeEmailModel model, Attempt a)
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
      return await this.ClaimAndSend(original, WithdrawalEmailKind.Remade, message, a);
    }
    catch (Exception ex) { return ex; }
  }

  public const string CardRefundFailedTemplate = "withdrawal-card-refund-failed";

  public Task<Result<EmailSendOutcome>> SendCardRefundReturned(Withdrawal withdrawal, WithdrawalLeg leg) =>
    this.Track(new WithdrawalEmailKey(withdrawal.Principal.Id, WithdrawalEmailKind.CardRefundReturned, leg.Id), a => this.ReturnedCore(withdrawal, leg, a));

  private async Task<Result<EmailSendOutcome>> ReturnedCore(Withdrawal withdrawal, WithdrawalLeg leg, Attempt a)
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
      return await this.ClaimAndSend(withdrawal, WithdrawalEmailKind.CardRefundReturned, message, a, leg.Id);
    }
    catch (Exception ex) { return ex; }
  }

  public const string CardRefundDeclinedTemplate = "withdrawal-card-refund-declined";

  public Task<Result<EmailSendOutcome>> SendCardRefundRejected(Withdrawal withdrawal, decimal returned, string cardLabel) =>
    this.Track(new WithdrawalEmailKey(withdrawal.Principal.Id, WithdrawalEmailKind.CardRefundRejected), a => this.RejectedCore(withdrawal, returned, cardLabel, a));

  private async Task<Result<EmailSendOutcome>> RejectedCore(Withdrawal withdrawal, decimal returned, string cardLabel, Attempt a)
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
      return await this.ClaimAndSend(withdrawal, WithdrawalEmailKind.CardRefundRejected, message, a);
    }
    catch (Exception ex) { return ex; }
  }

  private static EmailSendOutcome? Gate(Withdrawal w, WithdrawalEmailKind kind)
  {
    if (!WithdrawalEmailPolicy.HasAddress(w.User.Record)) return EmailSendOutcome.SkippedNoEmail;
    if (!WithdrawalEmailPolicy.ShouldSend(w.User.Record, kind)) return EmailSendOutcome.SkippedOptOut;
    return null;
  }

  private async Task<Result<EmailSendOutcome>> ClaimAndSend(Withdrawal w, WithdrawalEmailKind kind, SmtpEmailMessage message,
    Attempt attempt, Guid? legId = null)
  {
    // everything that can fail locally happens BEFORE the once-only claim: a malformed stored
    // address or a missing mailbox must not burn it (after it, delivery may be uncertain)
    if (!global::System.Net.Mail.MailAddress.TryCreate(message.To, out _))
      return new FormatException("the recipient address is not a valid email address");
    var client = smtp.Get(SmtpProviders.Transactional);
    var key = new WithdrawalEmailKey(w.Principal.Id, kind, legId);
    attempt.Reached = true;
    var claimedAt = legId is { } leg
      ? await claims.ClaimLeg(w.Principal.Id, leg, kind)
      : await claims.Claim(w.Principal.Id, kind);
    if (claimedAt == null) return EmailSendOutcome.SkippedAlreadySent;
    // from here the claim is ours: a definite failure frees it and schedules a retry, an uncertain one keeps it
    // and flags it, success marks the row Sent (see WithdrawalEmailSend)
    var sent = await WithdrawalEmailSend.SendClaimed(claims, key, claimedAt.Value, client, message, logger);
    if (sent.IsFailure()) return sent.FailureOrDefault()!;
    return EmailSendOutcome.Sent;
  }

  // One send attempt: did it get as far as the claim?
  private sealed class Attempt { public bool Reached; }

  // A failure that never reached the claim (render, address) is not forgotten: it gets a retry row too.
  private async Task<Result<EmailSendOutcome>> Track(WithdrawalEmailKey key, Func<Attempt, Task<Result<EmailSendOutcome>>> body)
  {
    var attempt = new Attempt();
    Result<EmailSendOutcome> result;
    try { result = await body(attempt); }
    catch (Exception ex) { result = ex; }
    if (result.IsFailure() && !attempt.Reached)
      await WithdrawalEmailSend.NoteFailureBeforeClaim(claims, key, result.FailureOrDefault()!, logger);
    return result;
  }
}
