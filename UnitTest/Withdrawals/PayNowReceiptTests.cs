using App.Modules.Withdrawals.Data;
using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.User;
using Domain.Wallet;
using Domain.Withdrawal;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PdfSharp.Pdf.IO;
namespace UnitTest.Withdrawals;

public class PayNowReceiptTests
{
  private static Withdrawal Paid(bool notifications = true) => new()
  {
    Principal = new()
    {
      Id = Guid.Parse("22a4d164-ce43-47de-b54d-d64d4c648c8c"),
      CreatedAt = DateTime.UtcNow,
      Status = new() { Status = WithdrawStatus.Completed },
      Record = new() { Amount = 100, Method = WithdrawalMethod.PayNow, PayNowNumber = "91234567", PayeeName = "Jane Ann Tan" },
      Payout = new()
      {
        ConfirmationNumber = "9b16d1d4-716c-4c4e-87ac-aafc5a352720",
        Attempt = 1,
        Fee = 4,
        GatewayStatus = "PAID",
        Reference = "BB reference",
        Remarks = "BUNNYBOOKER WITHDRAWAL $100.00 MINUS 4% FEES 22a4d164-ce43-47de-b54d-d64d4c648c8c"
      },
      Complete = new() { CompletedAt = new DateTime(2026, 12, 17, 18, 30, 0, DateTimeKind.Utc), CompleterId = null, Note = "Paid", Receipt = null },
    },
    User = new() { Id = "user-1", Record = new() { Username = "Jane", Email = "jane@example.com", EmailNotifications = notifications } },
    Wallet = new() { Id = Guid.NewGuid(), UserId = "user-1", Record = new() { Usable = 0, BookingReserve = 0, WithdrawReserve = 0 } },
    Completer = null,
  };

  [Theory]
  [InlineData("Jane Ann Tan")]
  [InlineData("陈 伟")]
  [InlineData("अजय")]
  [InlineData("अजय Singh")]
  [InlineData("தமிழ்")]
  public void Real_pdf_renders_cross_platform_with_embedded_font(string name)
  {
    var w = Paid();
    w = w with { Principal = w.Principal with { Record = w.Principal.Record with { PayeeName = name } } };
    var bytes = new PayNowPayoutReceipt().Render(w, "BunnyBooker");
    global::System.Text.Encoding.ASCII.GetString(bytes[..5]).Should().Be("%PDF-");
    using var doc = PdfReader.Open(new MemoryStream(bytes), PdfDocumentOpenMode.Import);
    foreach (var character in name.Where(c => !char.IsWhiteSpace(c)))
    {
      var font = new PdfSharp.Drawing.XFont(PayNowPayoutReceipt.FontFamilyFor(character), 11);
      PdfSharp.Fonts.GlyphHelper.GlyphIndexFromCodePoint(character, font).Should().NotBe((ushort)0,
        $"legal-name character {character} must not render as a missing glyph");
    }
    doc.PageCount.Should().Be(1);
    doc.Info.Subject.Should().Contain(Paid().Principal.Id.ToString()).And.Contain("9b16d1d4");
    PayNowPayoutReceipt.DateSgt(Paid().Principal.Complete!.CompletedAt).Should().Be("18 Dec 2026 02:30:00 SGT");
    PayNowTransferFields.Mask("+6591234567").Should().Be("****4567");
  }

  [Fact]
  public void Unsupported_name_glyphs_fail_explicitly_without_issuing_a_corrupted_receipt()
  {
    var w = Paid();
    w = w with { Principal = w.Principal with { Record = w.Principal.Record with { PayeeName = "علي" } } };
    var render = () => new PayNowPayoutReceipt().Render(w, "BunnyBooker");
    render.Should().Throw<NotSupportedException>().WithMessage("*glyph*");
  }

  [Fact]
  public async Task Replays_generate_and_attach_exactly_once_preserving_admin_receipt()
  {
    var h = Harness(Paid());
    var first = await h.Effects.Regenerate(h.Repo.Withdrawal.Principal.Id);
    first.IsSuccess().Should().BeTrue();
    await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => h.Effects.TryDeliver(h.Repo.Withdrawal.Principal.Id)));
    h.Pdf.Calls.Should().Be(1);
    h.Storage.Saves.Should().Be(1);
    h.Smtp.Messages.Should().ContainSingle();
    var attachment = h.Smtp.Messages.Single().Attachments.Should().ContainSingle().Subject;
    attachment.ContentType.Should().Be("application/pdf");
    attachment.Content.Should().Equal(h.Pdf.Bytes);
    h.Repo.Withdrawal.Principal.Complete!.Receipt.Should().BeNull();
    h.Repo.Withdrawal.Principal.PayoutReceipt.Should().Contain("9b16d1d4");
    h.Renderer.Template.Should().Be("withdrawal-completed");
    var vars = global::System.Text.Json.JsonSerializer.Serialize(h.Renderer.Variables);
    vars.Should().Contain("4567").And.NotContain("91234567").And.NotContain("1234567");
    vars.Should().Contain("Jane A. T.").And.NotContain("Ann Tan").And.Contain("18 Dec 2026 02:30:00 SGT")
      .And.Contain("Withdrawal fee (4%)");
  }

  [Fact]
  public async Task Email_opt_out_keeps_the_receipt_and_skips_SMTP()
  {
    var h = Harness(Paid(notifications: false));
    await h.Effects.TryDeliver(h.Repo.Withdrawal.Principal.Id);
    h.Pdf.Calls.Should().Be(1);
    h.Smtp.Messages.Should().BeEmpty();
    h.Repo.Withdrawal.Principal.PayoutReceipt.Should().NotBeNull();
  }

  [Fact]
  public async Task Generation_failure_is_contained_and_admin_retry_recovers()
  {
    var h = Harness(Paid());
    h.Pdf.Fail = true;
    await h.Effects.TryDeliver(h.Repo.Withdrawal.Principal.Id);
    h.Repo.Withdrawal.Principal.Status.Status.Should().Be(WithdrawStatus.Completed);
    h.Repo.Withdrawal.Principal.PayoutReceipt.Should().BeNull();
    h.Smtp.Messages.Should().BeEmpty();
    h.Pdf.Fail = false;
    (await h.Effects.Regenerate(h.Repo.Withdrawal.Principal.Id)).IsSuccess().Should().BeTrue();
    h.Smtp.Messages.Should().ContainSingle();
  }

  [Fact]
  public async Task Template_failure_does_not_burn_the_email_claim()
  {
    var h = Harness(Paid());
    h.Renderer.Fail = true;
    await h.Effects.TryDeliver(h.Repo.Withdrawal.Principal.Id);
    h.Repo.Withdrawal.Principal.PayoutEmailClaimedAt.Should().BeNull();
    h.Smtp.Messages.Should().BeEmpty();
    h.Renderer.Fail = false;
    // Simulate a repeat after receipt creation but before email claim.
    // The bytes come from stored PDF; this fake returns the same bytes.
    (await h.Effects.Regenerate(h.Repo.Withdrawal.Principal.Id)).IsSuccess().Should().BeTrue();
    h.Smtp.Messages.Should().ContainSingle();
  }

  [Fact]
  public async Task Late_failure_during_email_render_prevents_a_paid_email()
  {
    var h = Harness(Paid());
    h.Renderer.OnRender = () => h.Repo.Withdrawal = h.Repo.Withdrawal with {
      Principal = h.Repo.Withdrawal.Principal with {
        Status = new() { Status = WithdrawStatus.RequireManualIntervention },
        Payout = h.Repo.Withdrawal.Principal.Payout! with { PostSettlementFailure = true, GatewayStatus = "FAILED" },
      },
    };
    await h.Effects.TryDeliver(h.Repo.Withdrawal.Principal.Id);
    h.Smtp.Messages.Should().BeEmpty();
    h.Repo.Withdrawal.Principal.PayoutEmailClaimedAt.Should().BeNull();
  }

  [Fact]
  public async Task Manual_receipt_is_preserved_and_never_gets_an_automatic_paid_receipt()
  {
    var w = Paid();
    w = w with { Principal = w.Principal with { Complete = w.Principal.Complete! with { Receipt = "admin-receipt.png" } } };
    var h = Harness(w);
    (await h.Effects.Regenerate(w.Principal.Id)).IsFailure().Should().BeTrue();
    h.Pdf.Calls.Should().Be(0);
    h.Smtp.Messages.Should().BeEmpty();
    h.Repo.Withdrawal.Principal.Complete!.Receipt.Should().Be("admin-receipt.png");
  }

  [Fact]
  public async Task Inflight_transfer_does_not_get_a_paid_receipt()
  {
    var w = Paid();
    w = w with { Principal = w.Principal with { Status = new() { Status = WithdrawStatus.Processing } } };
    var h = Harness(w);
    (await h.Effects.Regenerate(w.Principal.Id)).IsFailure().Should().BeTrue();
    h.Pdf.Calls.Should().Be(0);
    h.Smtp.Messages.Should().BeEmpty();
  }

  private static (WithdrawalSettlementEffects Effects, DeliveryRepo Repo, Pdf Pdf, Storage Storage, Smtp Smtp, Renderer Renderer) Harness(Withdrawal w)
  {
    var repo = new DeliveryRepo(w); var pdf = new Pdf(); var storage = new Storage(); var smtp = new Smtp(); var renderer = new Renderer();
    var email = new WithdrawalCompletedEmail(smtp, renderer, new Monitor<DomainOptions>(new()));
    var effects = new WithdrawalSettlementEffects(repo, storage, pdf, email, new Monitor<WithdrawalOption>(new()), NullLogger<WithdrawalSettlementEffects>.Instance);
    return (effects, repo, pdf, storage, smtp, renderer);
  }
  private sealed class DeliveryRepo(Withdrawal withdrawal) : IWithdrawalPayoutDeliveryRepository
  {
    public Withdrawal Withdrawal { get; set; } = withdrawal;
    private readonly SemaphoreSlim gate = new(1);
    public async Task<IAsyncDisposable> Lock(Guid id) { await gate.WaitAsync(); return new Unlock(gate); }
    private sealed class Unlock(SemaphoreSlim gate) : IAsyncDisposable { public ValueTask DisposeAsync() { gate.Release(); return ValueTask.CompletedTask; } }
    public Task<Withdrawal?> Get(Guid id) => Task.FromResult<Withdrawal?>(Withdrawal);
    public Task<bool> SaveReceipt(Guid id, string transferId, string key) {
      if (Withdrawal.Principal.Status.Status != WithdrawStatus.Completed || Withdrawal.Principal.Payout!.PostSettlementFailure) return Task.FromResult(false);
      Withdrawal = Withdrawal with { Principal = Withdrawal.Principal with { PayoutReceipt = key } }; return Task.FromResult(true); }
    public Task<IReadOnlyList<SettledCardRefund>> SettledCardRefunds(Guid id, int attempt) => Task.FromResult<IReadOnlyList<SettledCardRefund>>([]);
    public Task<DateTime?> ClaimEmail(Guid id, string transferId)
    {
      if (Withdrawal.Principal.Status.Status != WithdrawStatus.Completed || Withdrawal.Principal.Payout!.PostSettlementFailure || Withdrawal.Principal.Payout.ConfirmationNumber != transferId || Withdrawal.Principal.PayoutEmailClaimedAt != null) return Task.FromResult<DateTime?>(null);
      var now = DateTime.UtcNow;
      Withdrawal = Withdrawal with { Principal = Withdrawal.Principal with { PayoutEmailClaimedAt = now } };
      return Task.FromResult<DateTime?>(now);
    }
  }
  private sealed class Pdf : IPayNowPayoutReceipt
  {
    public int Calls; public bool Fail; public byte[] Bytes { get; } = "%PDF-fake"u8.ToArray();
    public byte[] Render(Withdrawal w, string sender, string? requestId = null) { Calls++; if (Fail) throw new IOException("render failed"); return Bytes; }
  }
  private sealed class Storage : IWithdrawalStorage
  {
    public int Saves;
    public Task<Result<string>> SavePayoutReceipt(string transferId, Stream stream) { Saves++; return Task.FromResult<Result<string>>($"withdrawal/payout/{transferId}.pdf"); }
    public Task<Result<byte[]>> ReadPayoutReceipt(string key) => Task.FromResult<Result<byte[]>>("%PDF-fake"u8.ToArray());
    public Task<Result<string>> Save(Stream stream) => throw new NotImplementedException();
    public Task<Result<string>> Get(string key) => Task.FromResult<Result<string>>("https://storage.example/receipt?signed");
    public Task<Result<string>> Get(string key, TimeSpan expiry) => Get(key);
  }
  private sealed class Renderer : IEmailRenderer
  {
    public string? Template; public object? Variables; public bool Fail; public Action? OnRender;
    public Task<Result<string>> RenderEmail(string id, object variables) { Template = id; Variables = variables; OnRender?.Invoke(); return Task.FromResult<Result<string>>(Fail ? new IOException("template render failed") : "<p>Paid</p>"); }
  }
  private sealed class Smtp : ISmtpClientFactory, ISmtpClient
  {
    public List<SmtpEmailMessage> Messages { get; } = [];
    public string Mailbox => "transactional";
    public ISmtpClient Get(string mailbox) => this;
    public Task<Result<Unit>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default) { Messages.Add(email); return Task.FromResult<Result<Unit>>(new Unit()); }
  }
  private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
  {
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
  }
}
