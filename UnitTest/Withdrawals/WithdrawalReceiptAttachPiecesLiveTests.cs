using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using App.StartUp.Email; using App.StartUp.Smtp; using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;
using UnitTest.Wallets;
using UnitTest.Withdrawals.Pieces;
namespace UnitTest.Withdrawals;
// The receipt PDF on the Completed email, new style (pieces) withdrawal through the engine; hold + PDF
public class WithdrawalReceiptAttachPiecesLiveTests(WalletPiecesLivePostgres postgres, Xunit.Abstractions.ITestOutputHelper output) : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  private sealed class M<T>(T v) : IOptionsMonitor<T> { public T CurrentValue => v; public T Get(string? n) => v; public IDisposable? OnChange(Action<T, string?> l) => null; }
  private sealed class At : TimeProvider { public DateTimeOffset Now = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }
  private sealed class Box : IEmailRenderer, ISmtpClientFactory, ISmtpClient
  {
    public List<string> Vars = []; public List<SmtpEmailMessage> Sent = [];
    public string Mailbox => "t"; public ISmtpClient Get(string m) => this;
    public Task<Result<string>> RenderEmail(string id, object v) { Vars.Add(System.Text.Json.JsonSerializer.Serialize(v)); return Task.FromResult<Result<string>>("<p/>"); }
    public Task<Result<Unit>> SendAsync(SmtpEmailMessage e, CancellationToken c = default) { Sent.Add(e); return Task.FromResult<Result<Unit>>(new Unit()); }
  }
  private WithdrawalLegEffects Effects(MainDbContext db, Rig rig, Box box, At clock) => new(
    new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance), new WithdrawalLegRepository(db, NullLogger<WithdrawalLegRepository>.Instance),
    new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance, db, Options.Create(new AppOption { WalletPiecesEnabled = true })),
    new WithdrawalPayoutDeliveryRepository(db), new Mem(), new PayNowPayoutReceipt(), new M<WithdrawalOption>(new()), NullLogger<WithdrawalLegEffects>.Instance,
    new WithdrawalLegNotifications(new WithdrawalEmailService(box, box, new M<DomainOptions>(new()), new WithdrawalEmailClaimRepository(db, time: clock), time: clock,
      receiptPdf: Source(box)),
      NullLogger<WithdrawalLegNotifications>.Instance));
  // the production source: every render opens a scope with a fresh DbContext on the live database
  private ScopedWithdrawalReceiptPdfSource Source(Box _)
  {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddScoped(_ => pg.Context());
    services.AddScoped<IWithdrawalRepository>(sp => new WithdrawalRepository(sp.GetRequiredService<MainDbContext>(), NullLogger<WithdrawalRepository>.Instance));
    services.AddScoped<IReceiptCardReader>(sp => new ReceiptCardReader(sp.GetRequiredService<MainDbContext>()));
    services.AddSingleton<IWithdrawalReceiptPdf, WithdrawalReceiptPdf>();
    services.AddSingleton<IOptionsMonitor<WithdrawalOption>>(new M<WithdrawalOption>(new()));
    services.AddScoped<IWithdrawalReceiptService, WithdrawalReceiptService>();
    return new ScopedWithdrawalReceiptPdfSource(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
  }
  private sealed class Mem : IWithdrawalStorage
  {
    private static readonly Dictionary<string, byte[]> Pdfs = [];
    public Task<Result<string>> Save(Stream stream) => throw new NotSupportedException();
    public async Task<Result<string>> SavePayoutReceipt(string id, Stream stream) { using var o = new MemoryStream(); await stream.CopyToAsync(o); Pdfs["p/" + id] = o.ToArray(); return "p/" + id; }
    public Task<Result<byte[]>> ReadPayoutReceipt(string key) => Task.FromResult<Result<byte[]>>(Pdfs[key]);
    public Task<Result<string>> Get(string key) => Task.FromResult<Result<string>>(key);
    public Task<Result<string>> Get(string key, TimeSpan expiry) => Get(key);
  }
  [LocalPostgresFact]
  public async Task Pieces_card_and_paynow_held_then_sent_once_with_the_arn_and_both_pdfs()
  {
    var rig = await NewRig(); var box = new Box(); var clock = new At();
    rig.EffectsFactory = db => Effects(db, rig, box, clock);
    await using (var db = pg.Context()) await db.Users.Where(x => x.Id == rig.User).ExecuteUpdateAsync(s => s.SetProperty(x => x.Email, "x@example.invalid").SetProperty(x => x.EmailNotifications, true));
    var card = await rig.Card(20); var paynow = await rig.PayNow(10);
    var p = await rig.ApproveOk((await rig.Create((card, 20), (paynow, 10))).Id);
    foreach (var leg in p.Legs)
      if (leg.Rail == WithdrawalLegRail.Card) await rig.Do(s => s.ObserveRefund(p.Id, leg.LegNo, leg.Attempt, LegGateway.RefundId(leg.GetRequestId()), PayoutOutcome.Settled, "SETTLED", null));
      else await rig.Settle(p.Id, leg.LegNo);
    (await rig.Read(p.Id)).Status.Status.Should().Be(WithdrawStatus.Completed);
    box.Sent.Should().BeEmpty();
    await using (var db = pg.Context()) (await db.WithdrawalEmailDeliveries.SingleAsync(x => x.WithdrawalId == p.Id)).State.Should().Be("Held");
    await using (var db = pg.Context()) await db.WithdrawalRefunds.Where(x => x.WithdrawalId == p.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.AcquirerReferenceNumber, "74123456789012345678901"));
    clock.Now = clock.Now.AddMinutes(6);
    await using (var db = pg.Context()) (await Effects(db, rig, box, clock).Regenerate(p.Id, new WithdrawalEmailKey(p.Id, WithdrawalEmailKind.Completed))).IsSuccess().Should().BeTrue();
    var mail = box.Sent.Should().ContainSingle().Subject;
    box.Vars.Last().Should().Contain("74123456789012345678901");
    mail.Attachments.Select(a => a.FileName).Should().HaveCount(2);
    using var doc = PdfDocument.Open(mail.Attachments.Last().Content);
    string.Join(" ", doc.GetPages().SelectMany(x => x.GetWords()).Select(x => x.Text)).Should().Contain("74123456789012345678901").And.Contain("PayNow payout");
    output.WriteLine("XX3 " + string.Join(", ", mail.Attachments.Select(a => a.FileName + ":" + a.Content.Length)));
  }
}
