using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using App.Modules.Bookings;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using App.StartUp.Smtp;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace UnitTest.Withdrawals;

// Review of #146 (F1): the REAL client against a loopback SMTP server that misbehaves AFTER the message data. SmtpClient.Timeout
// only bounds the synchronous Send, so the client must use it: a hang is cut off by the timeout and a connection dropped after the
// final dot is an error, and both mean "we cannot know if it was delivered" (UNCERTAIN: flagged, never resent).
public class NativeSmtpClientTests
{
  private enum AfterData { Hang, Close, Reset, Refuse451, Accept }

  // a minimal SMTP server: greets, answers EHLO/MAIL/RCPT/DATA, reads the data up to the lone dot, then does `after`
  private sealed class FakeSmtp : IAsyncDisposable
  {
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    public int Port => ((IPEndPoint)this.listener.LocalEndpoint).Port;

    // messages taken; addresses with "gone" in them are refused
    public int Queued { get; private set; }

    public FakeSmtp(AfterData after)
    {
      this.listener.Start();
      _ = Task.Run(async () =>
      {
        while (!this.stop.IsCancellationRequested)
        {
          TcpClient c;
          try { c = await this.listener.AcceptTcpClientAsync(this.stop.Token); } catch { return; }
          _ = Task.Run(() => this.Serve(c, after));
        }
      });
    }

    private async Task Serve(TcpClient c, AfterData after)
    {
      using var _ = c;
      var stream = c.GetStream();
      async Task Say(string line) => await stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"));
      var buf = new byte[4096];
      var acc = new StringBuilder();
      var inData = false;
      try
      {
        await Say("220 fake ready");
        while (true)
        {
          var n = await stream.ReadAsync(buf, this.stop.Token);
          if (n == 0) return;
          acc.Append(Encoding.ASCII.GetString(buf, 0, n));
          if (inData)
          {
            if (!acc.ToString().Contains("\r\n.\r\n")) continue;
            switch (after)
            {
              case AfterData.Hang: await Task.Delay(Timeout.Infinite, this.stop.Token); return;
              case AfterData.Close: return;
              case AfterData.Reset: c.Client.LingerState = new LingerOption(true, 0); return;
              case AfterData.Refuse451: await Say("451 4.3.0 try again later"); return;
              default: this.Queued++; await Say("250 queued"); inData = false; acc.Clear(); continue;
            }
          }
          foreach (var line in acc.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
          {
            var u = line.ToUpperInvariant();
            if (u.StartsWith("EHLO") || u.StartsWith("HELO")) await Say("250 fake");
            else if (u.StartsWith("RCPT") && u.Contains("GONE")) await Say("550 5.1.1 no such mailbox");
            else if (u.StartsWith("MAIL") || u.StartsWith("RCPT")) await Say("250 ok");
            else if (u.StartsWith("DATA")) { await Say("354 go"); inData = true; }
            else if (u.StartsWith("QUIT")) { await Say("221 bye"); return; }
          }
          if (!inData) acc.Clear(); else acc.Clear();
        }
      }
      catch { /* the client went away */ }
    }

    public async ValueTask DisposeAsync()
    {
      await this.stop.CancelAsync();
      this.listener.Stop();
    }
  }

  private static NativeSmtpClient Client(FakeSmtp server, int timeoutMs) => new(
    new SmtpOption
    {
      Host = "127.0.0.1", Port = server.Port, Username = "u", Password = "p", FromEmail = "from@example.test", FromName = "Test",
      EnableSsl = false, UseDefaultCredentials = false, Timeout = timeoutMs,
    }, "transactional", NullLogger<NativeSmtpClient>.Instance);

  private static readonly SmtpEmailMessage Message = new() { To = "to@example.test", Subject = "s", Body = "<p>b</p>" };

  private static async Task<(Exception? Failure, TimeSpan Took)> Send(AfterData after, int timeoutMs)
  {
    await using var server = new FakeSmtp(after);
    var sw = Stopwatch.StartNew();
    Exception? failure = null;
    try { await Client(server, timeoutMs).SendAsync(Message).WaitAsync(TimeSpan.FromSeconds(30)); }
    catch (Exception e) { failure = e; }
    return (failure, sw.Elapsed);
  }

  [Fact]
  public async Task A_server_that_stays_silent_after_the_data_is_cut_off_by_the_timeout_and_is_uncertain()
  {
    var (failure, took) = await Send(AfterData.Hang, 1500);
    failure.Should().NotBeNull("the send must not hang for ever");
    failure.Should().NotBeOfType<TimeoutException>("this is the CLIENT timing out, not our safety net");
    took.Should().BeLessThan(TimeSpan.FromSeconds(15));
    SmtpSendFailure.Classify(failure!).Should().Be(EmailAttemptResult.Uncertain);
  }

  [Fact]
  public async Task A_connection_closed_after_the_data_without_an_answer_is_an_error_and_uncertain_never_a_success()
  {
    var (failure, _) = await Send(AfterData.Close, 5000);
    failure.Should().NotBeNull("a dropped connection after DATA must not be reported as sent");
    SmtpSendFailure.Classify(failure!).Should().Be(EmailAttemptResult.Uncertain);
  }

  [Fact]
  public async Task A_connection_reset_after_the_data_is_uncertain()
  {
    var (failure, _) = await Send(AfterData.Reset, 5000);
    failure.Should().NotBeNull();
    SmtpSendFailure.Classify(failure!).Should().Be(EmailAttemptResult.Uncertain);
  }

  // the report to several people is tried again only when the server took nothing for anybody
  [Theory]
  [InlineData("gone@example.test", true)]
  [InlineData("gone1@example.test,gone2@example.test", true)]
  [InlineData("gone1@example.test,here@example.test", false)]
  [InlineData("gone1@example.test,here@example.test,gone2@example.test", false)]
  public async Task A_mail_reached_nobody_only_when_every_address_was_refused(string to, bool nobody)
  {
    await using var server = new FakeSmtp(AfterData.Accept);
    var send = () => Client(server, 5000).SendAsync(Message with { To = to });
    var failure = (await send.Should().ThrowAsync<Exception>()).Which;
    server.Queued.Should().Be(nobody ? 0 : 1);
    NotRunningReportSender.ReachedNobody(failure, to.Split(',').Length).Should().Be(nobody);
  }

  [Fact]
  public async Task A_451_after_the_data_is_a_definite_refusal_and_an_accepted_message_is_a_success()
  {
    var (refused, _) = await Send(AfterData.Refuse451, 5000);
    refused.Should().NotBeNull();
    SmtpSendFailure.Classify(refused!).Should().Be(EmailAttemptResult.DefinitelyFailed);
    var (ok, _) = await Send(AfterData.Accept, 5000);
    ok.Should().BeNull();
  }
}
