using System.Reflection;
using App.Modules.Ops;
using App.Modules.Ops.API.V1;
using App.Modules.Users.Data;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Smtp;
using CSharp_Result;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UnitTest.Wallets;

namespace UnitTest.Ops;

// The "KTMB wallet is empty" email on a throwaway PostgreSQL (opt-in: ZINC_TEST_POSTGRES_BIN).
// It goes to ONE configured user and nobody else. The database is shared with other live tests, so users
// carry a unique tag and every assertion looks only at this test's own addresses.
public class KtmbWalletAlertTests(WalletPiecesLivePostgres pg) : IClassFixture<WalletPiecesLivePostgres>
{
  private sealed class Smtp : ISmtpClientFactory, ISmtpClient
  {
    public List<SmtpEmailMessage> Messages { get; } = [];
    public bool Fail { get; set; }
    public string Mailbox => "transactional";
    public ISmtpClient Get(string mailbox) => this;
    public Task<Result<Unit>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
    {
      if (Fail) return Task.FromResult<Result<Unit>>(new InvalidOperationException("smtp down"));
      lock (Messages) Messages.Add(email);
      return Task.FromResult<Result<Unit>>(new Unit());
    }
  }

  private sealed class CapLog : ILogger<KtmbWalletAlertService>
  {
    public List<(LogLevel Level, string Text)> Lines { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Lines.Add((logLevel, formatter(state, exception)));
  }

  private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
  {
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
  }

  private static string Tag() => $"t{Guid.NewGuid():N}";

  private async Task Add(string id, string? email, string[]? roles = null, string[]? extra = null, bool wiped = false)
  {
    await using var db = pg.Context();
    db.Users.Add(new UserData
    {
      Id = id, Username = id, Email = email, Roles = roles, ExtraRoles = extra ?? [],
      WipedAt = wiped ? DateTime.UtcNow : null,
    });
    await db.SaveChangesAsync();
  }

  private async Task<(Result<int> Result, Smtp Mail, CapLog CapLog)> Run(string configuredUserId, KtmbWalletLowSpec? spec = null, bool smtpDown = false)
  {
    var mail = new Smtp { Fail = smtpDown };
    var log = new CapLog();
    var opt = new AppOption { KtmbWalletAlert = new KtmbWalletAlertOption { OwnerUserId = configuredUserId } };
    await using var db = pg.Context();
    var r = await new KtmbWalletAlertService(db, mail, new Monitor<AppOption>(opt), log).Alert(spec ?? new KtmbWalletLowSpec());
    return (r, mail, log);
  }

  [LocalPostgresFact]
  public async Task Only_the_configured_user_gets_it_never_owners_admins_or_customers()
  {
    var tag = Tag();
    string Mail(string who) => $"{who}@{tag}.test";
    await Add($"{tag}-chosen", Mail("chosen"));
    await Add($"{tag}-owner", Mail("owner"), roles: ["admin", "Owner"], extra: ["owner"]);
    await Add($"{tag}-admin", Mail("admin"), roles: ["admin"], extra: ["admin"]);
    await Add($"{tag}-customer", Mail("customer"));

    var (r, mail, log) = await Run($"{tag}-chosen");

    r.SuccessOrDefault().Should().Be(1);
    mail.Messages.Select(m => m.To).Should().Equal(Mail("chosen"));
    mail.Messages.Single().IsHtml.Should().BeFalse();
    log.Lines.Should().NotContain(l => l.Level == LogLevel.Error);
  }

  [LocalPostgresFact]
  public async Task The_address_is_read_at_send_time()
  {
    var tag = Tag();
    await Add($"{tag}-u", $"old@{tag}.test");
    await using (var db = pg.Context())
    {
      var u = db.Users.Single(x => x.Id == $"{tag}-u");
      u.Email = $"new@{tag}.test";
      await db.SaveChangesAsync();
    }
    var (_, mail, _) = await Run($"{tag}-u");
    mail.Messages.Single().To.Should().Be($"new@{tag}.test");
  }

  [LocalPostgresFact]
  public async Task Subject_and_body_are_plain_words_with_SGT_time_and_a_test_prefix_only_for_tests()
  {
    var tag = Tag();
    await Add($"{tag}-o", $"o@{tag}.test");
    // 2026-12-23 02:05 UTC = 10:05 AM SGT
    var started = new DateTime(2026, 12, 23, 2, 5, 0, DateTimeKind.Utc);

    var (_, real, _) = await Run($"{tag}-o", new KtmbWalletLowSpec { FirstRefusalAt = started });
    var m = real.Messages.Single();
    m.Subject.Should().Be("BunnyBooker: KTMB wallet is empty, ticket buying has stopped");
    m.Body.Should().Contain("23 December 2026, 10:05 AM SGT").And.Contain("top up the KTM wallet")
      .And.Contain("stay waiting and are retried automatically").And.Contain("refunded as usual")
      .And.Contain("will not get another email").And.NotContain("Nobody is refunded");

    var (_, test, _) = await Run($"{tag}-o", new KtmbWalletLowSpec { FirstRefusalAt = started, Test = true });
    test.Messages.Single().Subject.Should().Be("[TEST] BunnyBooker: KTMB wallet is empty, ticket buying has stopped");
  }

  [LocalPostgresFact]
  public async Task Key_not_set_sends_nothing_and_logs_an_error_saying_so()
  {
    var tag = Tag();
    await Add($"{tag}-owner", $"owner@{tag}.test", roles: ["owner"]);
    foreach (var empty in new[] { "", "  " })
    {
      var (r, mail, log) = await Run(empty);
      r.SuccessOrDefault().Should().Be(0);
      r.IsSuccess().Should().BeTrue();
      mail.Messages.Should().BeEmpty();
      log.Lines.Should().ContainSingle(l => l.Level == LogLevel.Error && l.Text.Contains("OwnerUserId is not set"));
    }
  }

  [LocalPostgresFact]
  public async Task Missing_user_sends_nothing_and_logs_an_error_saying_so()
  {
    var (r, mail, log) = await Run($"{Tag()}-nobody");
    r.SuccessOrDefault().Should().Be(0);
    mail.Messages.Should().BeEmpty();
    log.Lines.Should().ContainSingle(l => l.Level == LogLevel.Error && l.Text.Contains("does not exist"));
  }

  [LocalPostgresFact]
  public async Task Wiped_user_sends_nothing_and_logs_an_error_saying_so()
  {
    var tag = Tag();
    await Add($"{tag}-w", $"w@{tag}.test", roles: ["owner"], wiped: true);
    var (r, mail, log) = await Run($"{tag}-w");
    r.SuccessOrDefault().Should().Be(0);
    mail.Messages.Should().BeEmpty();
    log.Lines.Should().ContainSingle(l => l.Level == LogLevel.Error && l.Text.Contains("was wiped"));
  }

  [LocalPostgresFact]
  public async Task User_without_email_sends_nothing_and_logs_an_error_saying_so()
  {
    var tag = Tag();
    await Add($"{tag}-n", null, roles: ["owner"]);
    await Add($"{tag}-b", "", roles: ["owner"]);
    foreach (var id in new[] { $"{tag}-n", $"{tag}-b" })
    {
      var (r, mail, log) = await Run(id);
      r.SuccessOrDefault().Should().Be(0);
      mail.Messages.Should().BeEmpty();
      log.Lines.Should().ContainSingle(l => l.Level == LogLevel.Error && l.Text.Contains("has no email"));
    }
  }

  [LocalPostgresFact]
  public async Task A_failed_send_is_an_error_so_tin_retries()
  {
    var tag = Tag();
    await Add($"{tag}-o", $"o@{tag}.test");
    var (r, _, _) = await Run($"{tag}-o", smtpDown: true);
    r.IsFailure().Should().BeTrue();
  }

  [Fact]
  public void The_route_is_open_to_admins_and_tin_only()
  {
    var m = typeof(OpsController).GetMethod(nameof(OpsController.KtmbWalletLow))!;
    m.GetCustomAttribute<AuthorizeAttribute>()!.Policy.Should().Be(AuthPolicies.AdminOrTin);
    m.GetCustomAttribute<HttpPostAttribute>()!.Template.Should().Be("ktmb-wallet-low");
    typeof(OpsController).GetCustomAttribute<RouteAttribute>()!.Template
      .Should().Be("api/v{version:apiVersion}/[controller]");
  }

  [Fact]
  public void The_alert_user_defaults_to_empty()
  {
    new AppOption().KtmbWalletAlert.OwnerUserId.Should().BeEmpty();
  }
}
