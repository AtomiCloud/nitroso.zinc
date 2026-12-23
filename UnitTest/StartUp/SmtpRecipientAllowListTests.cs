using System.Diagnostics;
using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace UnitTest.StartUp;

public class SmtpRecipientAllowListTests
{
  private static readonly SmtpEmailMessage Message = new()
  {
    To = "alice@example.test",
    Subject = "test subject",
    Body = "test body"
  };

  private sealed class Logs : ILogger<NativeSmtpClient>
  {
    public List<(LogLevel Level, string Text, string State, Exception? Error)> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
      Func<TState, Exception?, string> formatter) =>
      Entries.Add((logLevel, formatter(state, exception),
        string.Join(";", (state as IEnumerable<KeyValuePair<string, object?>> ?? [])
          .Select(pair => $"{pair.Key}={pair.Value}")), exception));
  }

  private static SmtpOption Options(int port) => new()
  {
    Host = "127.0.0.1",
    Port = port,
    EnableSsl = false,
    Timeout = 100,
    FromEmail = "sender@example.test",
    FromName = "Test"
  };

  // A listening socket with no greeting: allowed sends connect and time out, suppressed sends never connect.
  // No external SMTP server or DNS is involved, and no message can be delivered.
  [Theory]
  [InlineData("alice@example.test", "alice@example.test", true)]
  [InlineData(" ALICE@EXAMPLE.TEST ", "alice@example.test", true)]
  [InlineData("alice@example.test", " ALICE@EXAMPLE.TEST ", true)]
  [InlineData("alice@example.test", "other@example.test; alice@example.test, third@example.test\tfourth@example.test\nfifth@example.test", true)]
  [InlineData("alice@example.test", "@EXAMPLE.TEST", true)]
  [InlineData("Alice <alice@example.test>", "@example.test", true)]
  [InlineData("\"Alice, Test\" <alice@example.test>", "alice@example.test", true)]
  [InlineData("alice@example.test", "other@example.test", false)]
  [InlineData("alice@sub.example.test", "@example.test", false)]
  [InlineData("alice@notexample.test", "@example.test", false)]
  [InlineData("alice@example.test.evil.test", "@example.test", false)]
  [InlineData("alice@example.test", "@sub.example.test", false)]
  [InlineData("alice@example.test", "", false)]
  [InlineData("alice@example.test", " , ; \t\n", false)]
  [InlineData("alice@example.test", null, false)]
  [InlineData("alice@example.test", "*@example.test", false)]
  [InlineData("alice@example.test", "@", false)]
  [InlineData("not-an-address", "@example.test", false)]
  [InlineData("alice@@example.test", "@example.test", false)]
  [InlineData("", "@example.test", false)]
  [InlineData("   ", "@example.test", false)]
  [InlineData(null, "@example.test", false)]
  [InlineData("alice@example.test, bob@example.test", "@example.test", true)]
  [InlineData("alice@example.test, bob@other.test", "alice@example.test;bob@other.test", true)]
  [InlineData("alice@example.test, bob@other.test", "@example.test", false)]
  [InlineData("bob@other.test, alice@example.test", "@example.test", false)]
  [InlineData("alice@example.test, malformed", "@example.test", false)]
  [InlineData("alice@example.test; bob@example.test", "@example.test", true)]
  [InlineData("\"alice@example.test\" <bob@other.test>", "alice@example.test", false)]
  public async Task Every_envelope_recipient_must_match_before_any_connection(string? to, string? allowed, bool connects)
  {
    using var endpoint = new TcpListener(IPAddress.Loopback, 0);
    endpoint.Start();
    var options = Options(((IPEndPoint)endpoint.LocalEndpoint).Port);
    options.RestrictRecipients = true;
    options.AllowedRecipients = allowed!;
    var logs = new Logs();
    var client = new NativeSmtpClient(options, "TRANSACTIONAL", logs);
    var watch = Stopwatch.StartNew();

    if (connects)
    {
      await Assert.ThrowsAsync<SmtpException>(() => client.SendAsync(Message with { To = to! }));
      endpoint.Pending().Should().BeTrue("allowed mail reaches the SMTP transport");
      logs.Entries.Should().NotContain(entry => entry.Text.Contains("suppressed"));
    }
    else
    {
      var result = await client.SendAsync(Message with { To = to! });
      result.IsSuccess().Should().BeTrue("suppression completes the retry worker's send successfully");
      endpoint.Pending().Should().BeFalse("suppression must happen before opening an SMTP connection");
      var entry = logs.Entries.Should().ContainSingle().Subject;
      entry.Level.Should().Be(LogLevel.Information);
      entry.Text.Should().Contain("Email suppressed by the recipient allow-list via TRANSACTIONAL: subject 'test subject'");
      entry.Error.Should().BeNull();
    }

    watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
  }

  [Theory]
  [InlineData("Alice <alice@example.test>, Bob <bob@other.test>", "a***@example.test, b***@other.test")]
  [InlineData("alice@@example.test", "[invalid recipient]")]
  public async Task Suppression_logs_only_masked_addresses_including_structured_state(string to, string masked)
  {
    var options = Options(1);
    options.RestrictRecipients = true;
    var logs = new Logs();

    var result = await new NativeSmtpClient(options, "TRANSACTIONAL", logs).SendAsync(Message with { To = to });

    result.IsSuccess().Should().BeTrue();
    var entry = logs.Entries.Should().ContainSingle().Subject;
    entry.Text.Should().Contain(masked).And.NotContain("alice@").And.NotContain("bob@");
    entry.State.Should().Contain(masked).And.NotContain("alice@").And.NotContain("bob@");
    entry.Error.Should().BeNull();
  }

  [Fact]
  public async Task Suppression_runs_before_smtp_configuration_message_validation_or_cancellation()
  {
    var options = new SmtpOption { RestrictRecipients = true };
    var logs = new Logs();
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();

    var result = await new NativeSmtpClient(options, "TRANSACTIONAL", logs).SendAsync(Message, cancelled.Token);

    result.IsSuccess().Should().BeTrue();
    logs.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Information);
  }

  [Theory]
  [InlineData("")]
  [InlineData("@other.test")]
  public async Task Default_disabled_restriction_still_attempts_delivery_and_keeps_existing_logs(string allowed)
  {
    using var endpoint = new TcpListener(IPAddress.Loopback, 0);
    endpoint.Start();
    var options = Options(((IPEndPoint)endpoint.LocalEndpoint).Port);
    options.RestrictRecipients.Should().BeFalse();
    options.AllowedRecipients = allowed;
    var logs = new Logs();

    await Assert.ThrowsAsync<SmtpException>(() => new NativeSmtpClient(options, "TRANSACTIONAL", logs).SendAsync(Message));

    endpoint.Pending().Should().BeTrue();
    logs.Entries.Select(entry => entry.Text).Should().Equal(
      "Sending email via TRANSACTIONAL to alice@example.test with subject 'test subject'",
      "Failed to send email via TRANSACTIONAL to alice@example.test with subject 'test subject'");
  }

  [Fact]
  public async Task Default_disabled_restriction_keeps_the_existing_malformed_recipient_error()
  {
    var options = Options(1);
    var logs = new Logs();

    await Assert.ThrowsAsync<FormatException>(() => new NativeSmtpClient(options, "TRANSACTIONAL", logs)
      .SendAsync(Message with { To = "not-an-address" }));

    var entry = logs.Entries.Should().ContainSingle().Subject;
    entry.Level.Should().Be(LogLevel.Error);
    entry.Text.Should().StartWith("Failed to send email").And.NotContain("suppressed");
  }
}
