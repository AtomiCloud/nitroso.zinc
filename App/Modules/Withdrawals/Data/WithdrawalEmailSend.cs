using System.Net.Mail;
using System.Net.Sockets;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Withdrawal;

namespace App.Modules.Withdrawals.Data;

// Decides what an SMTP failure tells us about delivery. SMTP has no idempotency protocol: after the client has
// sent the message data and before the server's final answer arrives, a dropped connection or a timeout leaves
// "was it delivered?" unanswerable (exactly-once over SMTP is impossible). So:
//   DEFINITE   the server answered with a refusal (any SmtpStatusCode other than the generic one), we never connected
//              (refused / unknown host / unreachable network), or the failure is local (a bad address, an argument)
//   UNCERTAIN  a timeout, a cancellation, an I/O error or reset, or the generic "failure sending mail" with no proof
//              that it happened before the connection
// A definite failure frees the claim and is retried; an uncertain one keeps the claim and is flagged for a human.
public static class SmtpSendFailure
{
  public static EmailAttemptResult Classify(Exception failure)
  {
    var generic = false;
    for (var e = failure; e != null; e = e.InnerException)
    {
      switch (e)
      {
        case OperationCanceledException or TimeoutException or IOException:
          return EmailAttemptResult.Uncertain;
        case SocketException s:
          return s.SocketErrorCode is SocketError.ConnectionRefused or SocketError.HostNotFound or SocketError.HostUnreachable
            or SocketError.NetworkUnreachable or SocketError.NetworkDown or SocketError.TryAgain or SocketError.NoData
            or SocketError.AddressNotAvailable
            ? EmailAttemptResult.DefinitelyFailed
            : EmailAttemptResult.Uncertain;
        case SmtpException s when s.StatusCode != SmtpStatusCode.GeneralFailure:
          return EmailAttemptResult.DefinitelyFailed;
        case SmtpException:
          generic = true;
          break;
      }
    }
    return generic ? EmailAttemptResult.Uncertain : EmailAttemptResult.DefinitelyFailed;
  }
}

public static class WithdrawalEmailSend
{
  // Send a message whose claim `claimedAt` is already won, then record the answer on the delivery row. A bookkeeping
  // failure never changes the answer the caller sees; the row stays Sending and the sweeper flags it for a human.
  public static async Task<Result<Unit>> SendClaimed(IWithdrawalEmailClaimRepository claims, WithdrawalEmailKey key,
    DateTime claimedAt, ISmtpClient client, SmtpEmailMessage message, ILogger? logger)
  {
    Result<Unit> sent;
    try { sent = await client.SendAsync(message); }
    catch (Exception ex) { sent = ex; }
    var failure = sent.IsFailure() ? sent.FailureOrDefault() : null;
    var result = failure == null ? EmailAttemptResult.Sent : SmtpSendFailure.Classify(failure);
    // by TYPE only: messages can echo the recipient address
    var error = failure?.GetType().Name;
    for (var i = 1; i <= 3; i++)
    {
      try
      {
        await claims.Settle(key, claimedAt, result, error);
        break;
      }
      catch (Exception e)
      {
        logger?.LogError("Withdrawal money email {Kind} for {WithdrawalId}: could not record the outcome {Result} ({Failure}, try {Try} of 3)",
          key.Kind, key.WithdrawalId, result, e.GetType().Name, i);
        if (i < 3) await Task.Delay(TimeSpan.FromMilliseconds(250 * i));
      }
    }
    return sent;
  }

  // A failure before the claim (render, address): no claim to release, but the email must not be forgotten.
  public static async Task NoteFailureBeforeClaim(IWithdrawalEmailClaimRepository claims, WithdrawalEmailKey key,
    Exception failure, ILogger? logger)
  {
    try { await claims.Settle(key, null, EmailAttemptResult.DefinitelyFailed, failure.GetType().Name); }
    catch (Exception e)
    {
      logger?.LogError("Withdrawal money email {Kind} for {WithdrawalId}: could not schedule a retry ({Failure})",
        key.Kind, key.WithdrawalId, e.GetType().Name);
    }
  }
}
