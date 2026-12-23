using App.Modules.Withdrawals.Data;
using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Text.Json;
namespace UnitTest.Withdrawals;

// The completion email of a LEGACY card refund withdrawal (production runs the legacy flow). The effects
// are the real WithdrawalSettlementEffects + WithdrawalEmailService; the database is a world fake that
// mirrors the real conditional claim (marker required, once only). The real SQL is exercised by
// LegacyWithdrawalLiveTests.
public class CardRefundCompletionEmailTests
{
  private const string Statement =
    "shows on your statement as AIRWALLEX; if this card was cancelled, the bank still credits the account it belonged to";
  private static readonly Guid Id = Guid.Parse("5b0d3a0e-4f2c-4a58-9d7e-3c1f6a2b9e10");

  private static Withdrawal Completed(bool due = true, bool optIn = true, string? email = "jane@example.com") => new()
  {
    Principal = new()
    {
      Id = Id, CreatedAt = DateTime.UtcNow, Status = new() { Status = WithdrawStatus.Completed },
      Record = new() { Amount = 100m, Method = WithdrawalMethod.CardRefund, PayNowNumber = null },
      Payout = new() { Fee = 2.5m, Attempt = 1, ConfirmationNumber = "rf_0", GatewayStatus = null },
      Complete = new() { CompletedAt = new DateTime(2026, 12, 17, 18, 30, 0, DateTimeKind.Utc), CompleterId = null, Note = "auto", Receipt = null },
      CardRefundEmailDueAt = due ? DateTime.UtcNow : null,
    },
    User = new() { Id = "user-1", Record = new() { Username = "Jane", Email = email, EmailNotifications = optIn } },
    Wallet = new() { Id = Guid.NewGuid(), UserId = "user-1", Record = new() { Usable = 0, BookingReserve = 0, WithdrawReserve = 0 } },
    Completer = null,
  };

  private static readonly SettledCardRefund[] TwoCards = [new(60m, "visa", "4242"), new(37.5m, "mastercard", "1111")];

  private sealed class World(Withdrawal withdrawal, IReadOnlyList<SettledCardRefund> refunds)
    : IWithdrawalPayoutDeliveryRepository, IWithdrawalEmailClaimRepository
  {
    public Withdrawal Withdrawal { get; set; } = withdrawal;
    private readonly SemaphoreSlim gate = new(1);
    public async Task<IAsyncDisposable> Lock(Guid id) { await gate.WaitAsync(); return new Unlock(gate); }
    private sealed class Unlock(SemaphoreSlim gate) : IAsyncDisposable { public ValueTask DisposeAsync() { gate.Release(); return ValueTask.CompletedTask; } }
    public Task<Withdrawal?> Get(Guid id) => Task.FromResult<Withdrawal?>(Withdrawal);
    public Task<IReadOnlyList<SettledCardRefund>> SettledCardRefunds(Guid id, int attempt) => Task.FromResult(Refunds);
    public Task<bool> SaveReceipt(Guid id, string transferId, string key) => throw new NotImplementedException();
    public Task<DateTime?> ClaimEmail(Guid id, string transferId) => throw new NotImplementedException();
    public Task<EmailSettled?> Settle(WithdrawalEmailKey key, DateTime? claimedAt, EmailAttemptResult result, string? error) => Task.FromResult<EmailSettled?>(null);
    public Task<bool> Hold(WithdrawalEmailKey key, DateTime until) => Task.FromResult(true);
    public IReadOnlyList<SettledCardRefund> Refunds { get; set; } = refunds;
    // the real claim: unclaimed, Completed, and (card refund) marked by its own completion
    public Task<DateTime?> Claim(Guid id, WithdrawalEmailKind kind)
    {
      var p = Withdrawal.Principal;
      if (kind != WithdrawalEmailKind.Completed || p.PayoutEmailClaimedAt != null || p.Status.Status != WithdrawStatus.Completed
          || (p.Record.Method == WithdrawalMethod.CardRefund && p.CardRefundEmailDueAt == null)) return Task.FromResult<DateTime?>(null);
      var now = DateTime.UtcNow;
      Withdrawal = Withdrawal with { Principal = p with { PayoutEmailClaimedAt = now } };
      return Task.FromResult<DateTime?>(now);
    }
    public Task<DateTime?> ClaimLeg(Guid withdrawalId, Guid legId, WithdrawalEmailKind kind) => Task.FromResult<DateTime?>(null);
  }

  private sealed class Renderer : IEmailRenderer
  {
    public bool Fail; public string? Template; public object? Variables;
    public Task<Result<string>> RenderEmail(string id, object variables)
    {
      Template = id; Variables = variables;
      return Task.FromResult<Result<string>>(Fail ? new IOException("template render failed") : "<p>Refunded</p>");
    }
  }

  private sealed class Smtp : ISmtpClientFactory, ISmtpClient
  {
    public bool Fail; public List<SmtpEmailMessage> Messages { get; } = [];
    public string Mailbox => "transactional";
    public ISmtpClient Get(string mailbox) => this;
    public Task<Result<Unit>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
    {
      if (Fail) return Task.FromResult<Result<Unit>>(new IOException("smtp down"));
      Messages.Add(email); return Task.FromResult<Result<Unit>>(new Unit());
    }
  }

  private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
  {
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
  }

  private static (WithdrawalSettlementEffects Effects, World World, Smtp Smtp, Renderer Renderer) Harness(Withdrawal w, IReadOnlyList<SettledCardRefund>? refunds = null,
    IWithdrawalReceiptPdfSource? receipt = null, TimeSpan? receiptTimeout = null)
  {
    var world = new World(w, refunds ?? TwoCards); var smtp = new Smtp(); var renderer = new Renderer();
    var emails = new WithdrawalEmailService(smtp, renderer, new Monitor<DomainOptions>(new()), world, receiptPdf: receipt, receiptPdfTimeout: receiptTimeout);
    // the PayNow-only collaborators (storage, pdf, PayNow email) are never touched by the card branch
    var effects = new WithdrawalSettlementEffects(world, null!, null!, null!, new Monitor<WithdrawalOption>(new()),
      NullLogger<WithdrawalSettlementEffects>.Instance, emails);
    return (effects, world, smtp, renderer);
  }

  private static readonly JsonSerializerOptions Plain = new() { Encoder = global::System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
  private static string Vars(Renderer r) => JsonSerializer.Serialize(r.Variables, Plain);

  [Fact]
  public async Task Completion_sends_one_email_with_a_card_line_per_settled_refund_the_statement_note_the_fee_and_total()
  {
    var h = Harness(Completed());

    await h.Effects.TryDeliver(Id);

    var mail = h.Smtp.Messages.Should().ContainSingle().Subject;
    mail.To.Should().Be("jane@example.com");
    mail.Subject.Should().Be("BunnyBooker - Withdrawal completed");
    mail.Attachments.Should().BeNullOrEmpty("a card refund has no PayNow receipt");
    h.Renderer.Template.Should().Be("withdrawal-completed");
    var v = Vars(h.Renderer);
    v.Should().Contain("Visa •••• 4242").And.Contain("60.00").And.Contain("Mastercard •••• 1111").And.Contain("37.50")
      .And.Contain(Statement).And.Contain("AIRWALLEX")
      .And.Contain("\"fee\":\"2.50\"").And.Contain("\"total\":\"97.50\"").And.Contain("\"gross\":\"100.00\"")
      .And.Contain("\"feeLine\":\"-SGD 2.50\"").And.Contain("Withdrawal fee (2.5%)")
      .And.Contain("\"hasReceipts\":false").And.Contain("\"payNowLegs\":[]")
      .And.Contain("18 Dec 2026 02:30:00 SGT");
    h.World.Withdrawal.Principal.PayoutEmailClaimedAt.Should().NotBeNull();
  }

  private static readonly byte[] ReceiptBytes = "%PDF-the-withdrawal-receipt"u8.ToArray();
  private const string ReceiptName = "withdrawal-receipt-5b0d3a0e-4f2c-4a58-9d7e-3c1f6a2b9e10.pdf";

  // the render the download endpoint uses (in a scope of its own); records whether the claim was already taken when it was asked
  private sealed class Receipts(Func<Task<Result<WithdrawalReceiptFile>>> answer) : IWithdrawalReceiptPdfSource
  {
    public int Calls; public bool? ClaimedWhenAsked; public World? World;
    public Task<Result<WithdrawalReceiptFile>> Render(Guid id)
    {
      Calls++; ClaimedWhenAsked = World?.Withdrawal.Principal.PayoutEmailClaimedAt != null;
      return answer();
    }
  }

  [Fact]
  public async Task The_completed_email_attaches_the_same_receipt_pdf_the_customer_can_download_asked_before_the_claim()
  {
    var receipts = new Receipts(() => Task.FromResult<Result<WithdrawalReceiptFile>>(new WithdrawalReceiptFile(ReceiptBytes, ReceiptName)));
    var h = Harness(Completed(), TwoCards, receipts);
    receipts.World = h.World;
    await h.Effects.TryDeliver(Id);
    var mail = h.Smtp.Messages.Should().ContainSingle().Subject;
    var pdf = mail.Attachments.Should().ContainSingle().Subject;
    (pdf.FileName, pdf.ContentType).Should().Be((ReceiptName, "application/pdf"));
    pdf.Content.Should().Equal(ReceiptBytes);
    receipts.Calls.Should().Be(1);
    receipts.ClaimedWhenAsked.Should().BeFalse("the render happens before the claim, so a slow or failing render can never burn it");
    Vars(h.Renderer).Should().Contain("\"hasReceiptPdf\":true").And.Contain("Your withdrawal receipt (PDF) is attached.");
  }

  [Fact]
  public async Task The_email_says_the_arn_comes_later_only_when_a_settled_refund_still_has_none()
  {
    static Task<Result<WithdrawalReceiptFile>> file() => Task.FromResult<Result<WithdrawalReceiptFile>>(new WithdrawalReceiptFile(ReceiptBytes, ReceiptName));
    // no ARN after the 24 h (sent without it): the PDF says pending, the email says it is added later
    var without = Harness(Completed(), TwoCards, new Receipts(file));
    await without.Effects.TryDeliver(Id);
    without.Smtp.Messages.Should().ContainSingle();
    Vars(without.Renderer).Should().Contain("once your bank's network publishes it");
    // every ARN is already shown: no promise of a later one
    var with = Harness(Completed(), [new(60m, "visa", "4242", "74000000000000000000001"), new(37.5m, "mastercard", "1111", "74000000000000000000002")], new Receipts(file));
    await with.Effects.TryDeliver(Id);
    with.Smtp.Messages.Should().ContainSingle();
    Vars(with.Renderer).Should().Contain("\"hasReceiptPdf\":true").And.NotContain("once your bank's network publishes it").And.Contain("Keep it for your records");
  }

  [Fact]
  public async Task A_held_email_renders_nothing_while_held_then_goes_out_once_with_the_arn_and_a_pdf_made_at_send_time()
  {
    World? world = null;
    // the PDF is made when it is asked for: it carries the ARNs that exist at that moment
    var receipts = new Receipts(() => Task.FromResult<Result<WithdrawalReceiptFile>>(new WithdrawalReceiptFile(
      System.Text.Encoding.UTF8.GetBytes("pdf:" + string.Join(",", world!.Refunds.Select(r => r.Arn))), ReceiptName)));
    var held = Harness(Completed(), [new(60m, "visa", "4242", null, DateTime.UtcNow), new(37.5m, "mastercard", "1111", "74000000000000000000002", DateTime.UtcNow)], receipts);
    world = held.World;
    await held.Effects.TryDeliver(Id);
    held.Smtp.Messages.Should().BeEmpty();
    receipts.Calls.Should().Be(0, "nothing is rendered for a held email");
    held.World.Refunds = [new(60m, "visa", "4242", "74000000000000000000001", DateTime.UtcNow), new(37.5m, "mastercard", "1111", "74000000000000000000002", DateTime.UtcNow)];
    await held.Effects.TryDeliver(Id);
    var mail = held.Smtp.Messages.Should().ContainSingle().Subject;
    Vars(held.Renderer).Should().Contain("\"arn\":\"74000000000000000000001\"").And.Contain("\"hasReceiptPdf\":true");
    System.Text.Encoding.UTF8.GetString(mail.Attachments.Should().ContainSingle().Subject.Content).Should().Contain("74000000000000000000001");
    receipts.Calls.Should().Be(1);
    await held.Effects.TryDeliver(Id);
    held.Smtp.Messages.Should().ContainSingle("a later trigger sends nothing more");
  }

  [Fact]
  public async Task A_receipt_that_fails_throws_or_hangs_is_logged_and_the_email_still_goes_out_without_it()
  {
    var failures = new (string Name, Func<Task<Result<WithdrawalReceiptFile>>> Answer)[]
    {
      ("result failure", () => Task.FromResult<Result<WithdrawalReceiptFile>>(new InvalidOperationException("no pdf"))),
      ("throws", () => throw new IOException("render blew up")),
      ("hangs", async () => { await Task.Delay(Timeout.Infinite); return new WithdrawalReceiptFile(ReceiptBytes, ReceiptName); }),
    };
    foreach (var (name, answer) in failures)
    {
      var receipts = new Receipts(answer);
      var h = Harness(Completed(), TwoCards, receipts, TimeSpan.FromMilliseconds(300));
      await h.Effects.TryDeliver(Id).WaitAsync(TimeSpan.FromSeconds(20));
      var mail = h.Smtp.Messages.Should().ContainSingle($"the email goes out when the receipt {name}").Subject;
      mail.Attachments.Should().BeEmpty();
      Vars(h.Renderer).Should().Contain("\"hasReceiptPdf\":false");
      h.World.Withdrawal.Principal.PayoutEmailClaimedAt.Should().NotBeNull();
    }
  }

  [Fact]
  public async Task Without_the_receipt_service_the_email_is_unchanged_and_an_opted_out_customer_is_never_rendered_a_receipt()
  {
    var plain = Harness(Completed(), TwoCards);
    await plain.Effects.TryDeliver(Id);
    plain.Smtp.Messages.Should().ContainSingle().Subject.Attachments.Should().BeEmpty();
    var receipts = new Receipts(() => Task.FromResult<Result<WithdrawalReceiptFile>>(new WithdrawalReceiptFile(ReceiptBytes, ReceiptName)));
    var quiet = Harness(Completed(optIn: false), TwoCards, receipts);
    await quiet.Effects.TryDeliver(Id);
    quiet.Smtp.Messages.Should().BeEmpty();
    receipts.Calls.Should().Be(0, "an opted-out customer's receipt is not even rendered");
  }

  [Fact]
  public void The_wiring_gives_the_email_service_the_same_receipt_service_the_download_uses()
  {
    // the dependency is optional in the constructor (older tests build the service without it), so a lost registration would
    // silently send emails with no receipt: the registration and the parameter are pinned here
    var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
    App.Modules.DomainServices.AddDomainServices(services);
    services.Should().Contain(d => d.ServiceType == typeof(IWithdrawalReceiptService) && d.ImplementationType == typeof(WithdrawalReceiptService));
    // the email asks for it through a source that renders in a DI scope of its own (its own DbContext), never on the caller's
    services.Should().Contain(d => d.ServiceType == typeof(IWithdrawalReceiptPdfSource) && d.ImplementationType == typeof(ScopedWithdrawalReceiptPdfSource)
      && d.Lifetime == Microsoft.Extensions.DependencyInjection.ServiceLifetime.Singleton);
    services.Should().Contain(d => d.ServiceType == typeof(IWithdrawalEmailService) && d.ImplementationType == typeof(WithdrawalEmailService));
    typeof(WithdrawalEmailService).GetConstructors().Single().GetParameters()
      .Should().Contain(p => p.ParameterType == typeof(IWithdrawalReceiptPdfSource)).And.NotContain(p => p.ParameterType == typeof(IWithdrawalReceiptService));
  }

  [Fact]
  public async Task Each_card_line_carries_the_arn_of_its_refund()
  {
    var h = Harness(Completed(), [new(60m, "visa", "4242", "74000000000000000000001"), new(37.5m, "mastercard", "1111", "74000000000000000000002")]);
    await h.Effects.TryDeliver(Id);
    h.Smtp.Messages.Should().ContainSingle();
    Vars(h.Renderer).Should().Contain("\"arn\":\"74000000000000000000001\"").And.Contain("\"arn\":\"74000000000000000000002\"");
  }

  [Fact]
  public async Task A_refund_settled_just_now_without_an_arn_holds_the_completion_email_but_an_old_one_does_not()
  {
    var fresh = Harness(Completed(), [new(60m, "visa", "4242", null, DateTime.UtcNow), new(37.5m, "mastercard", "1111", "74000000000000000000002", DateTime.UtcNow)]);
    await fresh.Effects.TryDeliver(Id);
    fresh.Smtp.Messages.Should().BeEmpty("the first refund has no ARN yet");
    fresh.World.Withdrawal.Principal.PayoutEmailClaimedAt.Should().BeNull();
    var old = Harness(Completed(), [new(60m, "visa", "4242", null, DateTime.UtcNow.AddDays(-2)), new(37.5m, "mastercard", "1111", null, DateTime.UtcNow.AddDays(-2))]);
    await old.Effects.TryDeliver(Id);
    old.Smtp.Messages.Should().ContainSingle("history is not held");
  }

  [Fact]
  public async Task Replays_retries_and_the_admin_endpoint_send_exactly_one_email()
  {
    var h = Harness(Completed());

    await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => h.Effects.TryDeliver(Id)));
    (await h.Effects.Regenerate(Id)).IsSuccess().Should().BeTrue("a claimed email is simply done");
    await h.Effects.TryDeliver(Id);

    h.Smtp.Messages.Should().ContainSingle();
  }

  [Fact]
  public async Task An_unknown_card_is_called_your_card_not_guessed()
  {
    var h = Harness(Completed(), [new(97.5m, null, null)]);

    await h.Effects.TryDeliver(Id);

    h.Smtp.Messages.Should().ContainSingle();
    Vars(h.Renderer).Should().Contain("\"label\":\"Card\"").And.Contain("97.50");
  }

  [Fact]
  public async Task A_card_withdrawal_completed_before_the_email_existed_is_never_sent_by_anything()
  {
    var h = Harness(Completed(due: false));

    await h.Effects.TryDeliver(Id);
    (await h.Effects.Regenerate(Id)).IsFailure().Should().BeTrue("the admin retry endpoint must refuse an old row");
    (await h.World.Claim(Id, WithdrawalEmailKind.Completed) != null).Should().BeFalse("not even the claim itself accepts an old row");

    h.Smtp.Messages.Should().BeEmpty();
    h.Renderer.Template.Should().BeNull();
    h.World.Withdrawal.Principal.PayoutEmailClaimedAt.Should().BeNull();
  }

  [Fact]
  public async Task Opted_out_or_addressless_customers_get_nothing()
  {
    var optOut = Harness(Completed(optIn: false));
    await optOut.Effects.TryDeliver(Id);
    optOut.Smtp.Messages.Should().BeEmpty();
    optOut.World.Withdrawal.Principal.PayoutEmailClaimedAt.Should().BeNull();

    foreach (var email in new string?[] { null, "", "  " })
    {
      var none = Harness(Completed(email: email));
      await none.Effects.TryDeliver(Id);
      none.Smtp.Messages.Should().BeEmpty();
    }
  }

  [Fact]
  public async Task A_template_failure_does_not_burn_the_claim_and_the_retry_sends_once()
  {
    var h = Harness(Completed());
    h.Renderer.Fail = true;
    await h.Effects.TryDeliver(Id);
    h.World.Withdrawal.Principal.PayoutEmailClaimedAt.Should().BeNull();
    h.Smtp.Messages.Should().BeEmpty();

    h.Renderer.Fail = false;
    await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => h.Effects.TryDeliver(Id)));

    h.Smtp.Messages.Should().ContainSingle();
  }

  [Fact]
  public async Task An_smtp_failure_is_contained_and_never_triggers_an_automatic_duplicate()
  {
    var h = Harness(Completed());
    h.Smtp.Fail = true;

    await h.Effects.TryDeliver(Id); // must not throw: the money is already committed

    h.World.Withdrawal.Principal.Status.Status.Should().Be(WithdrawStatus.Completed);
    h.Smtp.Fail = false;
    await h.Effects.TryDeliver(Id);
    h.Smtp.Messages.Should().BeEmpty("delivery after a claim is uncertain: at-most-once, like the PayNow email");
  }

  [Fact]
  public async Task Lines_that_do_not_add_up_to_the_net_withdrawal_are_never_emailed()
  {
    var h = Harness(Completed(), [new(60m, "visa", "4242")]);

    await h.Effects.TryDeliver(Id);
    (await h.Effects.Regenerate(Id)).IsFailure().Should().BeTrue();

    h.Smtp.Messages.Should().BeEmpty();
    h.World.Withdrawal.Principal.PayoutEmailClaimedAt.Should().BeNull();
  }

  [Fact]
  public async Task A_post_settlement_failure_is_never_announced_as_a_completed_refund()
  {
    var w = Completed();
    w = w with { Principal = w.Principal with { Payout = w.Principal.Payout! with { PostSettlementFailure = true } } };
    var h = Harness(w);

    await h.Effects.TryDeliver(Id);

    h.Smtp.Messages.Should().BeEmpty();
  }
}
