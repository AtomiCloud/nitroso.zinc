using System.Text.RegularExpressions;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;
using UnitTest.Wallets;

namespace UnitTest.Withdrawals;

// The receipt PDF on the Completed email, end to end on live PostgreSQL: the REAL receipt service, rendered in a DI scope of its own
// (own DbContext) by the REAL ScopedWithdrawalReceiptPdfSource, the real claim repository, the real retrier. Synthetic rows only.
public partial class LegacyWithdrawalLiveTests
{
  private const string Arn1 = "74123456789012345678901";

  private sealed class At : TimeProvider { public DateTimeOffset Now = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }

  // a slow query on the receipt's own context (what a DB stall looks like to the receipt read)
  private sealed class SlowCards(MainDbContext db, double seconds) : IReceiptCardReader
  {
    public async Task<IReadOnlyDictionary<Guid, ReceiptCardInfo>> Read(IReadOnlyCollection<Guid> ids)
    {
      if (seconds > 0) await db.Database.ExecuteSqlRawAsync($"SELECT pg_sleep({seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
      return await new ReceiptCardReader(db).Read(ids);
    }
  }

  private sealed class SlowPdf(int ms) : IWithdrawalReceiptPdf
  {
    private readonly WithdrawalReceiptPdf real = new();
    public WithdrawalReceiptContent Content(Withdrawal w, IReadOnlyDictionary<Guid, ReceiptCardInfo> p) => real.Content(w, p);
    public byte[] Render(Withdrawal w, IReadOnlyDictionary<Guid, ReceiptCardInfo> p, string s) { Thread.Sleep(ms); return real.Render(w, p, s); }
  }

  private sealed class CountingSource(IWithdrawalReceiptPdfSource inner) : IWithdrawalReceiptPdfSource
  {
    public int Calls;
    public Task<Result<WithdrawalReceiptFile>> Render(Guid id) { Calls++; return inner.Render(id); }
  }

  // the production source over its own DI container: every Render opens a scope with a fresh DbContext on the live database
  private IWithdrawalReceiptPdfSource ReceiptSource(double dbSeconds = 0, IWithdrawalReceiptPdf? pdf = null)
  {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddScoped(_ => postgres.Context());
    services.AddScoped<IWithdrawalRepository>(sp => new WithdrawalRepository(sp.GetRequiredService<MainDbContext>(), NullLogger<WithdrawalRepository>.Instance));
    services.AddScoped<IReceiptCardReader>(sp => new SlowCards(sp.GetRequiredService<MainDbContext>(), dbSeconds));
    services.AddSingleton<IWithdrawalReceiptPdf>(pdf ?? new WithdrawalReceiptPdf());
    services.AddSingleton<IOptionsMonitor<WithdrawalOption>>(new MailMonitor<WithdrawalOption>(new()));
    services.AddScoped<IWithdrawalReceiptService, WithdrawalReceiptService>();
    return new ScopedWithdrawalReceiptPdfSource(services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>());
  }

  private static WithdrawalEmailService NewMailer(MainDbContext db, Rig rig, IWithdrawalReceiptPdfSource receipt, TimeSpan? timeout, TimeProvider? clock) =>
    new(rig.Mail, rig.Mail, new MailMonitor<DomainOptions>(new()), new WithdrawalEmailClaimRepository(db, time: clock), time: clock,
      receiptPdf: receipt, receiptPdfTimeout: timeout);

  private static WithdrawalSettlementEffects EffectsWith(MainDbContext db, Rig rig, IWithdrawalReceiptPdfSource receipt, TimeSpan? timeout, TimeProvider? clock = null) =>
    new(new WithdrawalPayoutDeliveryRepository(db), rig.Gateway, new PayNowPayoutReceipt(),
      new WithdrawalCompletedEmail(rig.Mail, rig.Mail, new MailMonitor<DomainOptions>(new())), new MailMonitor<WithdrawalOption>(new()),
      NullLogger<WithdrawalSettlementEffects>.Instance, NewMailer(db, rig, receipt, timeout, clock));

  private static string PdfText(byte[] pdf)
  {
    using var doc = PdfDocument.Open(pdf);
    return Regex.Replace(string.Join(" ", doc.GetPages().SelectMany(p => p.GetWords()).Select(w => w.Text)), @"\s+", " ");
  }

  // completed, email owed, not sent yet
  private async Task<(Rig Rig, WithdrawalPrincipal W)> OwedCard(string? arn = "74000000000000000000001")
  {
    var (rig, w) = await ApprovedTwoCard();
    rig.Emails = false;
    foreach (var i in new[] { 0, 1 }) Rig.Ok(await rig.Run(s => s.SettleRefundFragment(w.Id, $"{w.Id}-1-{i}", RefundId(w.Id, 1, i), 1, arn)));
    await rig.Execute($"UPDATE \"Withdrawals\" SET \"CardRefundEmailDueAt\" = now() WHERE \"Id\" = {w.Id}");
    await rig.Execute($"DELETE FROM \"WithdrawalEmailDeliveries\"");
    return (rig, w);
  }

  private async Task<string?> DeliveryState(Guid id)
  {
    await using var db = postgres.Context();
    return await db.WithdrawalEmailDeliveries.AsNoTracking().Where(x => x.WithdrawalId == id).Select(x => x.State + "/" + x.LastError).SingleOrDefaultAsync();
  }

  private async Task<(string Word, int Calls)> RetryNow(Rig rig, Guid id, At clock)
  {
    await using var db = postgres.Context();
    var repo = new WithdrawalEmailClaimRepository(db, UnitTest.Admin.AdminAuditKit.Log(db, new UnitTest.Admin.TestAuditActor()), time: clock);
    var receipt = new CountingSource(ReceiptSource());
    var due = (await repo.Due(clock.Now.UtcDateTime, 50)).Where(x => x.Key.WithdrawalId == id).ToArray();
    if (due.Length == 0) return ("not_due", 0);
    var word = await new WithdrawalEmailRetrier(new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance), repo, repo,
      NewMailer(db, rig, receipt, null, clock), new WithdrawalRedelivery(null!, EffectsWith(db, rig, receipt, null, clock), null!),
      NullLogger<WithdrawalEmailRetrier>.Instance, clock).Retry(due[0]);
    return (word, receipt.Calls);
  }

  [LocalPostgresFact]
  public async Task The_attached_pdf_is_the_one_the_customer_downloads()
  {
    var (rig, w) = await OwedCard();
    await using var db = postgres.Context();
    await EffectsWith(db, rig, ReceiptSource(), null).TryDeliver(w.Id);
    var att = rig.Mail.Messages.Single().Attachments.Single();
    await using var other = postgres.Context();
    var download = (await new WithdrawalReceiptService(new WithdrawalRepository(other, NullLogger<WithdrawalRepository>.Instance), new ReceiptCardReader(other),
      new WithdrawalReceiptPdf(), new MailMonitor<WithdrawalOption>(new()), NullLogger<WithdrawalReceiptService>.Instance).Get(w.Id, rig.User)).Get();
    PdfText(att.Content).Should().Be(PdfText(download.Pdf), "same receipt: compare the text, the bytes differ per render");
    att.FileName.Should().Be(download.FileName);
    PdfText(att.Content).Should().Contain("74000000000000000000001");
    att.Content.Length.Should().BeLessThan(2_000_000);
  }

  [LocalPostgresFact]
  public async Task A_stalled_receipt_read_neither_loses_the_email_nor_hangs_the_scope()
  {
    var (rig, w) = await OwedCard();
    var db = postgres.Context();
    var t = System.Diagnostics.Stopwatch.StartNew();
    // the receipt read stalls for 4 s on ITS context; the limit is 500 ms; the caller's context (claim, send) is untouched
    await Task.Run(() => EffectsWith(db, rig, ReceiptSource(dbSeconds: 4), TimeSpan.FromMilliseconds(500)).TryDeliver(w.Id)).WaitAsync(TimeSpan.FromSeconds(20));
    var email = rig.Mail.Messages.Should().ContainSingle("the email goes out without the PDF").Subject;
    email.Attachments.Should().BeEmpty();
    (await rig.Read(w.Id)).PayoutEmailClaimedAt.Should().NotBeNull("the claim was taken and the send recorded");
    t.ElapsedMilliseconds.Should().BeLessThan(4000, "the email did not wait for the stalled read");
    // the request scope (or the retry job's scope) ends: disposing the caller's context comes straight back, no advisory lock is left behind
    var dispose = Task.Run(async () => await db.DisposeAsync());
    (await Task.WhenAny(dispose, Task.Delay(10_000))).Should().Be(dispose);
    await Task.Delay(4500); // let the abandoned read end and dispose its own scope
    await using var look = postgres.Context();
    (await look.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE locktype = 'advisory'").SingleAsync()).Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task A_slow_pdf_render_is_bounded_too()
  {
    var (rig, w) = await OwedCard();
    await using var db = postgres.Context();
    var t = System.Diagnostics.Stopwatch.StartNew();
    await EffectsWith(db, rig, ReceiptSource(pdf: new SlowPdf(5000)), TimeSpan.FromMilliseconds(500)).TryDeliver(w.Id);
    rig.Mail.Messages.Should().ContainSingle().Subject.Attachments.Should().BeEmpty();
    t.ElapsedMilliseconds.Should().BeLessThan(4000);
  }

  [LocalPostgresFact]
  public async Task Old_style_held_for_the_arn_then_sent_once_with_the_arn_in_the_email_and_in_a_pdf_made_at_send_time()
  {
    var (rig, w) = await OwedCard(null);
    var clock = new At();
    await using (var db = postgres.Context())
    {
      var counting = new CountingSource(ReceiptSource());
      await EffectsWith(db, rig, counting, null, clock).TryDeliver(w.Id);
      counting.Calls.Should().Be(0, "nothing is rendered while the email is held");
    }
    (await DeliveryState(w.Id)).Should().StartWith("Held");
    rig.Mail.Messages.Should().BeEmpty();
    clock.Now = clock.Now.AddMinutes(6);
    (await RetryNow(rig, w.Id, clock)).Should().Be(("held", 0));
    await rig.Execute($"UPDATE \"WithdrawalRefunds\" SET \"AcquirerReferenceNumber\" = '74123456789012345678901' WHERE \"WithdrawalId\" = {w.Id}");
    clock.Now = clock.Now.AddMinutes(6);
    (await RetryNow(rig, w.Id, clock)).Should().Be(("sent", 1));
    var mail = rig.Mail.Messages.Should().ContainSingle().Subject;
    rig.Mail.Rendered.Last().Should().Contain($"\"arn\":\"{Arn1}\"").And.Contain("\"hasReceiptPdf\":true")
      .And.NotContain("once your bank's network publishes it", "the ARN is already shown");
    PdfText(mail.Attachments.Should().ContainSingle().Subject.Content).Should().Contain(Arn1).And.NotContain("pending");
    clock.Now = clock.Now.AddDays(2);
    (await RetryNow(rig, w.Id, clock)).Word.Should().Be("not_due");
    await using (var db = postgres.Context()) await EffectsWith(db, rig, ReceiptSource(), null, clock).TryDeliver(w.Id);
    rig.Mail.Messages.Should().ContainSingle("nothing more on later triggers");
  }

  [LocalPostgresFact]
  public async Task Without_an_arn_after_24_hours_it_goes_out_and_the_pdf_says_pending()
  {
    var (rig, w) = await OwedCard(null);
    var clock = new At();
    await using (var db = postgres.Context()) await EffectsWith(db, rig, ReceiptSource(), null, clock).TryDeliver(w.Id);
    clock.Now = clock.Now.AddHours(24).AddMinutes(1);
    (await RetryNow(rig, w.Id, clock)).Should().Be(("sent", 1));
    PdfText(rig.Mail.Messages.Should().ContainSingle().Subject.Attachments.Single().Content).Should().Contain("Bank reference (ARN): pending");
    rig.Mail.Rendered.Last().Should().Contain("once your bank's network publishes it");
  }
}
