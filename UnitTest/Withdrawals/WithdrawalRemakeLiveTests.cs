using System.Reflection;
using System.Text.Json;
using App.Modules.Admin.Data;
using App.Modules.Wallets.Data.Lots;
using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using App.StartUp.Email;
using App.StartUp.Options;
using App.StartUp.Smtp;
using CSharp_Result;
using Domain.Audit;
using Domain.Exceptions;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Wallets;
using UnitTest.Withdrawals.Pieces;

namespace UnitTest.Withdrawals;

// The remake tool on real Postgres (opt-in: ZINC_TEST_POSTGRES_BIN): the REAL legacy service (cancel), pieces
// service (quote + create), wallet / ledger / lot / audit repositories, claim repository, the as-if-cancelled
// planner and the tool itself. Only the gateways, the per-user sync and the mailbox are fakes.
// Every step of the tool gets a fresh DbContext + service graph, exactly like a fresh DI scope. Synthetic rows only.
public class WithdrawalRemakeLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  private sealed class MailBox : IEmailRenderer, ISmtpClientFactory, ISmtpClient
  {
    public bool FailSend;
    public List<(string Template, string Json)> Rendered { get; } = [];
    public List<SmtpEmailMessage> Messages { get; } = [];
    public string Mailbox => "transactional";
    public ISmtpClient Get(string mailbox) => this;
    public Task<Result<string>> RenderEmail(string id, object variables)
    {
      lock (this.Rendered)
        this.Rendered.Add((id, JsonSerializer.Serialize(variables, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));
      return Task.FromResult<Result<string>>("<p>Upgraded</p>");
    }
    public Task<Result<Unit>> SendAsync(SmtpEmailMessage email, CancellationToken cancellationToken = default)
    {
      if (this.FailSend) return Task.FromResult<Result<Unit>>(new IOException("smtp down"));
      lock (this.Messages) this.Messages.Add(email);
      return Task.FromResult<Result<Unit>>(new Unit());
    }
  }

  private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
  {
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
  }

  private sealed class OpenGate : IUpgradeCancelGate { public bool Open => true; }

  private sealed class LiveScope(WithdrawalRemakeLiveTests t, Rig rig, MailBox mail) : IRemakeScope
  {
    // runs inside the cancel step, right before the real cancel (a customer acting at the worst moment)
    public Func<Guid, Task>? BeforeCancel { get; set; }
    // makes the pieces create fail with an exception (an outage right after the cancel)
    public bool FailCreate { get; set; }
    public int Steps;

    public async Task<T> Run<T>(Func<IRemakeUnit, Task<T>> work)
    {
      Interlocked.Increment(ref this.Steps);
      var (legs, _, db) = rig.Build();
      await using var _ = db;
      using var strict = PiecesStrictMode.Enter();
      var manager = new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance, db,
        Options.Create(new AppOption { WalletPiecesEnabled = true }));
      var legacy = new WithdrawalService(
        new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance), t.kit.Wallets(db), t.kit.Txs(db), LegLiveKit.Generator,
        rig.Gateway, manager, new App.Modules.Withdrawals.FeeCalculator(new FakeFees(PieceFixtures.TwoAndHalf)), rig.Gateway,
        new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance), rig.Gateway, new LegSettings(rig.Settings),
        new PayNowRoomReader(db, NullLogger<WithdrawalRepository>.Instance, NullLogger<WithdrawalRefundRepository>.Instance),
        payoutLock: new WithdrawalPayoutDeliveryRepository(db), legService: legs, piecesConfig: rig.Config,
        audit: UnitTest.Admin.AdminAuditKit.Log(db, rig.Actor));
      var (sync, settings, fees, losses) = rig.Parts(db);
      IWithdrawalPiecesService Over(IWithdrawalPiecesRepository repo) => new WithdrawalPiecesService(repo, sync, settings, fees, rig.Config, fundingLoss: losses);
      var claims = new WithdrawalEmailClaimRepository(db);
      var email = new WithdrawalEmailService(mail, mail, new Monitor<DomainOptions>(new()), claims);
      IWithdrawalService withdrawals = legacy;
      if (this.BeforeCancel != null)
      {
        var p = DispatchProxy.Create<IWithdrawalService, CancelHook>();
        ((CancelHook)(object)p).Inner = legacy;
        ((CancelHook)(object)p).Before = this.BeforeCancel;
        withdrawals = p;
      }
      IWithdrawalLegService lg = legs;
      if (this.FailCreate)
      {
        var p = DispatchProxy.Create<IWithdrawalLegService, FailingLegs>();
        ((FailingLegs)(object)p).Inner = legs;
        lg = p;
      }
      return await work(new RemakeUnit(db, withdrawals, lg, email,
        new WithdrawalPiecesRepository(db, NullLogger<WithdrawalPiecesRepository>.Instance), Over));
    }
  }

  private class CancelHook : DispatchProxy
  {
    public IWithdrawalService Inner { get; set; } = null!;
    public Func<Guid, Task> Before { get; set; } = null!;
    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
      try
      {
        if (m!.Name == nameof(IWithdrawalService.Cancel)) Before((Guid)a![0]!).GetAwaiter().GetResult();
        return m.Invoke(this.Inner, a);
      }
      catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
    }
  }

  private class FailingLegs : DispatchProxy
  {
    public IWithdrawalLegService Inner { get; set; } = null!;
    protected override object? Invoke(MethodInfo? m, object?[]? a)
    {
      if (m!.Name is nameof(IWithdrawalLegService.Create) or nameof(IWithdrawalLegService.CreateWithOutcome))
        throw new IOException("the database went away");
      try { return m.Invoke(this.Inner, a); }
      catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
    }
  }

  private sealed class Env
  {
    public required Rig Rig;
    public required MailBox Mail;
    public required LiveScope Scope;
    public required IWithdrawalRemakeService Service;
    public Guid Wallet => this.Rig.Wallet;
  }

  private async Task<Env> NewEnv(bool email = true)
  {
    var rig = await NewRig();
    if (email)
    {
      await using var db = pg.Context();
      await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Users\" SET \"Email\" = {$"{rig.User}@example.com"}, \"EmailNotifications\" = false WHERE \"Id\" = {rig.User}");
    }
    var mail = new MailBox();
    var scope = new LiveScope(this, rig, mail);
    return new Env { Rig = rig, Mail = mail, Scope = scope, Service = new WithdrawalRemakeService(scope, new OpenGate(), new WithdrawalPiecesFlowProbe()) };
  }

  // A Pending legacy withdrawal exactly as an older zinc stored it: FIFO reserve, ledger row, withdrawal row.
  private async Task<Guid> SeedLegacy(Env env, decimal amount, WithdrawalMethod method = WithdrawalMethod.CardRefund)
  {
    var record = new WithdrawalRecord { Amount = amount, Method = method, PayNowNumber = null };
    var id = Guid.NewGuid();
    await using var db = pg.Context();
    var manager = new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance, db,
      Options.Create(new AppOption { WalletPiecesEnabled = true }));
    var done = await manager.Start<WithdrawalPrincipal>(async () =>
    {
      var ledger = LegLiveKit.Generator.CreateWithdrawalRequest(record) with { WithdrawalId = id };
      var reserved = await kit.Wallets(db).PrepareWithdraw(env.Wallet, amount, new WalletMutation(ledger));
      if (reserved.IsFailure()) return reserved.FailureOrDefault()!;
      var tx = await kit.Txs(db).Create(env.Wallet, ledger);
      if (tx.IsFailure()) return tx.FailureOrDefault()!;
      return await new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance).Create(env.Wallet, record, id);
    });
    done.IsSuccess().Should().BeTrue(done.FailureOrDefault()?.ToString());
    return id;
  }

  private async Task Age(Guid lot, int days)
  {
    await using var raw = pg.Context();
    await raw.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"WalletLots\" SET \"CreatedAt\" = {DateTime.UtcNow.AddDays(-days)} WHERE \"Id\" = {lot}");
  }

  private static async Task<RemakeReport> Dry(Env env, params Guid[] ids) => (await env.Service.Run(ids, true, null)).Get();

  private static async Task<RemakeReport> Apply(Env env, params Guid[] ids)
  {
    var token = (await Dry(env, ids)).ConfirmToken;
    var r = await env.Service.Run(ids, false, token, notifyCustomers: true);
    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.Message);
    return r.Get();
  }

  // everything the tool must not touch in a dry run
  private async Task<string> Fingerprint(Guid wallet)
  {
    await using var db = pg.Context();
    var w = await db.Wallets.AsNoTracking().SingleAsync(x => x.Id == wallet);
    var lots = await db.WalletLots.AsNoTracking().Where(l => l.WalletId == wallet).OrderBy(l => l.Id)
      .Select(l => $"{l.Id}:{l.Usable}:{l.BookingReserve}:{l.WithdrawReserve}:{l.CreatedAt:O}").ToArrayAsync();
    var txs = await db.Transactions.AsNoTracking().CountAsync(t => t.WalletId == wallet);
    var moves = await db.LotMovements.AsNoTracking().CountAsync(m => m.Lot.WalletId == wallet);
    var wds = await db.Withdrawals.AsNoTracking().Where(x => x.WalletId == wallet).OrderBy(x => x.Id).Select(x => $"{x.Id}:{x.Status}:{x.RemadeEmailClaimedAt}").ToArrayAsync();
    var audits = await db.AdminAuditEvents.AsNoTracking().CountAsync(a => a.WalletId == wallet);
    return $"{w.Usable}/{w.WithdrawReserve}/{w.BookingReserve}/{w.PiecesVersion}|{string.Join(',', lots)}|{txs}|{moves}|{string.Join(',', wds)}|{audits}";
  }

  private async Task<List<Withdrawal>> AllWithdrawals(Guid wallet)
  {
    await using var db = pg.Context();
    var ids = await db.Withdrawals.AsNoTracking().Where(x => x.WalletId == wallet).OrderBy(x => x.CreatedAt).Select(x => x.Id).ToArrayAsync();
    var repo = new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance);
    var all = new List<Withdrawal>();
    foreach (var id in ids) all.Add((await repo.Get(id, null)).Get()!);
    return all;
  }

  private async Task<AdminAuditEventData[]> Audits(Guid wallet, string? type = null)
  {
    await using var db = pg.Context();
    return await db.AdminAuditEvents.AsNoTracking().Where(a => a.WalletId == wallet && (type == null || a.Type == type)).OrderBy(a => a.Seq).ToArrayAsync();
  }

  // P1: the pieces add up to the wallet; and every open withdrawal's reserve is exactly its legs
  private async Task P1(Env env)
  {
    await kit.AssertInvariant(env.Wallet);
    var open = (await AllWithdrawals(env.Wallet)).Where(w => w.Principal.Flow == WithdrawalFlow.Pieces
      && w.Principal.Status.Status is WithdrawStatus.Pending).ToArray();
    var books = await kit.Books(env.Wallet);
    var legSum = open.Sum(w => w.Principal.Legs.Sum(l => l.Gross));
    var legacyOpen = (await AllWithdrawals(env.Wallet)).Where(w => w.Principal.Flow == WithdrawalFlow.Legacy && w.Principal.Status.Status == WithdrawStatus.Pending)
      .Sum(w => w.Principal.Record.Amount);
    books.Wallet.WithdrawReserve.Should().Be(legSum + legacyOpen, "the wallet's withdraw reserve is exactly the open withdrawals' money");
  }

  // ------------------------------------------------------------------ the cases

  [LocalPostgresFact]
  public async Task A_card_funded_withdrawal_becomes_one_card_withdrawal_with_a_leg_per_top_up()
  {
    var env = await NewEnv();
    var a = await env.Rig.Card(40, brand: "visa", last4: "4242", fingerprint: "fp_a");
    var b = await env.Rig.Card(60, brand: "mastercard", last4: "5555", fingerprint: "fp_b");
    var old = await SeedLegacy(env, 100);
    await P1(env);

    var before = await Fingerprint(env.Wallet);
    var dry = (await Dry(env, old)).Entries.Single();
    dry.Outcome.Should().Be(RemakeOutcome.WouldRemake);
    dry.Plan!.CardAmount.Should().Be(100);
    dry.Plan.Legs.Select(l => (l.Label, l.Gross, l.Fee, l.Net)).Should().Equal(
      ("Visa •••• 4242", 40m, 0m, 40m), ("Mastercard •••• 5555", 60m, 2.5m, 57.5m));
    (dry.Plan.Fee, dry.Plan.Net, dry.Plan.Remainder).Should().Be((2.5m, 97.5m, 0m));
    (await Fingerprint(env.Wallet)).Should().Be(before, "a dry run writes nothing: no cancel, no reserve, no row, no audit");
    await P1(env);

    var applied = (await Apply(env, old)).Entries.Single();
    applied.Outcome.Should().Be(RemakeOutcome.Remade, applied.Reason);
    var all = await AllWithdrawals(env.Wallet);
    all.Should().HaveCount(2);
    var oldW = all.Single(w => w.Principal.Id == old).Principal;
    oldW.Status.Status.Should().Be(WithdrawStatus.Cancel);
    oldW.Complete!.Note.Should().Be("Remade as a new withdrawal");
    var made = all.Single(w => w.Principal.Id != old).Principal;
    (made.Flow, made.Status.Status, made.Source!.Key, made.Record.Amount).Should().Be((WithdrawalFlow.Pieces, WithdrawStatus.Pending, "card", 100m));
    made.ClientRequestId.Should().Be(WithdrawalRemakeService.CardRequestId(old));
    made.Legs.Select(l => (l.Rail, l.Gross, l.Slices.Single().LotId, l.Card!.Brand, l.Card.Last4)).Should().Equal(
      (WithdrawalLegRail.Card, 40m, a.Lot, "visa", "4242"), (WithdrawalLegRail.Card, 60m, b.Lot, "mastercard", "5555"));
    applied.NewWithdrawalId.Should().Be(made.Id);

    // wallet: pieces = wallet; the reserve is exactly the sum of the new legs
    var books = await kit.Books(env.Wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((0m, 100m));
    var lots = (await kit.Lots(env.Wallet)).ToDictionary(l => l.Id);
    (lots[a.Lot].WithdrawReserve, lots[b.Lot].WithdrawReserve).Should().Be((40m, 60m));
    await P1(env);
    books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawRequest).Should().Be(2);
    books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawCancelled).Should().Be(1);

    // audit: the cancel (normal path) and the create for the user, written inside the create's own transaction
    (await Audits(env.Wallet, AdminAuditTypes.WithdrawalCancel)).Should().ContainSingle().Which.WithdrawalId.Should().Be(old);
    var created = (await Audits(env.Wallet, AdminAuditTypes.WithdrawalCreateForUser)).Should().ContainSingle().Subject;
    (created.WithdrawalId, created.SubjectId, created.Amount, created.Fee).Should().Be((made.Id, old, 100m, 2.5m));
    var details = JsonSerializer.Deserialize<Dictionary<string, string>>(created.Details)!;
    details["remadeFrom"].Should().Be(old.ToString());
    // per leg: legNo gross fee net. Never a card brand, last4 or fingerprint: the table is append-only
    details["legs"].Should().Be("1 40.00 0.00 40.00; 2 60.00 2.50 57.50");
    // (the whole row holds random ids and timestamps that could contain any four digits: look at the free-text column,
    // and at words that cannot appear in a uuid or a timestamp)
    created.Details.Should().NotContain("4242").And.NotContain("5555").And.NotContain("visa").And.NotContain("mastercard");
    await using (var rawDb = pg.Context())
    {
      var raw = await UnitTest.Admin.AdminAuditKit.RawText(rawDb, env.Wallet, old);
      raw.Should().NotContain("visa").And.NotContain("mastercard").And.NotContain("fp_a").And.NotContain("fp_b");
    }
    (details["net"], details["fee"], details["source"], details["flow"]).Should().Be(("97.50", "2.50", "card", "Pieces"));
    (await Audits(env.Wallet)).Select(x => x.Type).Should().Equal(AdminAuditTypes.WithdrawalCancel, AdminAuditTypes.WithdrawalCreateForUser);

    // ONE email, to the customer
    applied.Email.Should().Be(EmailSendOutcome.Sent);
    env.Mail.Messages.Should().ContainSingle().Which.To.Should().Be($"{env.Rig.User}@example.com");
    var vars = env.Mail.Rendered.Single();
    vars.Template.Should().Be("withdrawal-remade");
    vars.Json.Should().Contain("Visa •••• 4242").And.Contain("Mastercard •••• 5555").And.Contain("\"fee\":\"2.50\"").And.Contain("\"hasRemainder\":false")
      .And.Contain("\"walletOnly\":false").And.Contain($"\"newWithdrawalId\":\"{made.Id}\"").And.Contain("Your withdrawal was upgraded");
    env.Mail.Messages.Single().Subject.Should().Be("BunnyBooker - Your withdrawal was upgraded");
    // the notice goes out even though the customer opted out of email notifications (it is about their money)
  }

  [LocalPostgresFact]
  public async Task A_paynow_funded_withdrawal_is_cancelled_and_stays_in_the_wallet_with_the_add_details_notice()
  {
    var env = await NewEnv();
    var pn = await env.Rig.PayNow(50);
    var old = await SeedLegacy(env, 50);

    var dry = (await Dry(env, old)).Entries.Single();
    dry.Plan!.CardAmount.Should().Be(0);
    dry.Plan.Remainder.Should().Be(50);
    dry.Plan.RemainderReasons.Should().Equal(PieceReason.PayNowDeposit);

    var applied = (await Apply(env, old)).Entries.Single();
    applied.Outcome.Should().Be(RemakeOutcome.WalletOnly, applied.Reason);
    applied.NewWithdrawalId.Should().BeNull();
    var all = await AllWithdrawals(env.Wallet);
    all.Should().ContainSingle().Which.Principal.Status.Status.Should().Be(WithdrawStatus.Cancel);
    var books = await kit.Books(env.Wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((50m, 0m));
    (await kit.Lots(env.Wallet)).Single(l => l.Id == pn.Lot).Usable.Should().Be(50m);
    await P1(env);
    (await Audits(env.Wallet)).Select(x => x.Type).Should().Equal(AdminAuditTypes.WithdrawalCancel);
    env.Mail.Messages.Should().ContainSingle();
    env.Mail.Rendered.Single().Json.Should().Contain("\"hasCardLegs\":false").And.Contain("\"hasRemainder\":true").And.Contain("\"remainder\":\"50.00\"")
      .And.Contain("\"walletOnly\":true").And.Contain("\"newWithdrawalId\":null");
    env.Mail.Messages.Single().Subject.Should().Be("BunnyBooker - Your withdrawal was cancelled and the money is back in your wallet");
  }

  [LocalPostgresFact]
  public async Task A_mixed_withdrawal_sends_the_card_part_back_and_keeps_the_rest_in_the_wallet()
  {
    var env = await NewEnv();
    var card = await env.Rig.Card(30, fingerprint: "fp_mix");
    var pn = await env.Rig.PayNow(20);
    var old = await SeedLegacy(env, 50);

    var applied = (await Apply(env, old)).Entries.Single();
    applied.Outcome.Should().Be(RemakeOutcome.RemadeCardOnly, applied.Reason);
    applied.Plan!.Remainder.Should().Be(20);
    applied.Plan.RemainderReasons.Should().Equal(PieceReason.PayNowDeposit);
    var made = (await AllWithdrawals(env.Wallet)).Single(w => w.Principal.Id != old).Principal;
    made.Record.Amount.Should().Be(30);
    made.Legs.Should().ContainSingle().Which.Slices.Single().LotId.Should().Be(card.Lot);
    var books = await kit.Books(env.Wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((20m, 30m));
    (await kit.Lots(env.Wallet)).Single(l => l.Id == pn.Lot).Usable.Should().Be(20m);
    await P1(env);
    env.Mail.Rendered.Single().Json.Should().Contain("\"remainder\":\"20.00\"").And.Contain("\"hasCardLegs\":true");
  }

  [LocalPostgresFact]
  public async Task A_card_top_up_is_card_money_at_176_days_and_stays_in_the_wallet_at_178()
  {
    var young = await NewEnv();
    var y = await young.Rig.Card(40, fingerprint: "fp_y");
    var oldY = await SeedLegacy(young, 40);
    await Age(y.Lot, 176);
    var dryY = (await Dry(young, oldY)).Entries.Single();
    dryY.Plan!.CardAmount.Should().Be(40, "176 days is inside the 177-day card window");
    (await Apply(young, oldY)).Entries.Single().Outcome.Should().Be(RemakeOutcome.Remade);
    await P1(young);

    var stale = await NewEnv();
    var s = await stale.Rig.Card(40, fingerprint: "fp_s");
    var oldS = await SeedLegacy(stale, 40);
    await Age(s.Lot, 178);
    var dryS = (await Dry(stale, oldS)).Entries.Single();
    dryS.Plan!.CardAmount.Should().Be(0, "178 days is past the card window");
    dryS.Plan.RemainderReasons.Should().Equal(PieceReason.TooOld);
    var appliedS = (await Apply(stale, oldS)).Entries.Single();
    appliedS.Outcome.Should().Be(RemakeOutcome.WalletOnly);
    (await kit.Books(stale.Wallet)).Wallet.Usable.Should().Be(40m);
    await P1(stale);
  }

  [LocalPostgresFact]
  public async Task Re_running_makes_no_second_withdrawal_and_no_second_email()
  {
    var env = await NewEnv();
    await env.Rig.Card(40, fingerprint: "fp_r");
    var old = await SeedLegacy(env, 40);
    (await Apply(env, old)).Entries.Single().Outcome.Should().Be(RemakeOutcome.Remade);
    var after = await Fingerprint(env.Wallet);

    var dry = (await Dry(env, old)).Entries.Single();
    dry.Outcome.Should().Be(RemakeOutcome.AlreadyRemade);
    var again = (await Apply(env, old)).Entries.Single();
    again.Outcome.Should().Be(RemakeOutcome.AlreadyRemade);
    again.Email.Should().Be(EmailSendOutcome.SkippedAlreadySent);
    (await AllWithdrawals(env.Wallet)).Should().HaveCount(2);
    env.Mail.Messages.Should().ContainSingle();
    (await Fingerprint(env.Wallet)).Should().Be(after);
    await P1(env);
  }

  [LocalPostgresFact]
  public async Task A_create_that_fails_after_the_cancel_leaves_the_money_usable_sends_nothing_and_a_re_run_finishes_it_once()
  {
    var env = await NewEnv();
    await env.Rig.Card(40, fingerprint: "fp_f");
    var old = await SeedLegacy(env, 40);
    var token = (await Dry(env, old)).ConfirmToken;

    env.Scope.FailCreate = true;
    var failed = (await env.Service.Run([old], false, token, notifyCustomers: true)).Get().Entries.Single();
    failed.Outcome.Should().Be(RemakeOutcome.CancelledNotRemade);
    failed.Reason.Should().Contain("back in the wallet");
    (await kit.Books(env.Wallet)).Wallet.Usable.Should().Be(40m, "the money is usable again");
    (await AllWithdrawals(env.Wallet)).Should().ContainSingle().Which.Principal.Status.Status.Should().Be(WithdrawStatus.Cancel);
    env.Mail.Messages.Should().BeEmpty("karlos decides: no email while the card withdrawal is missing");
    await P1(env);

    env.Scope.FailCreate = false;
    var resumed = (await Dry(env, old)).Entries.Single();
    resumed.Outcome.Should().Be(RemakeOutcome.WouldRemake);
    resumed.Plan!.CardAmount.Should().Be(40);
    var done = (await Apply(env, old)).Entries.Single();
    done.Outcome.Should().Be(RemakeOutcome.Remade, done.Reason);
    (await AllWithdrawals(env.Wallet)).Should().HaveCount(2);
    (await Audits(env.Wallet, AdminAuditTypes.WithdrawalCancel)).Should().ContainSingle("the cancel is not repeated");
    env.Mail.Messages.Should().ContainSingle();
    await P1(env);
    // and a third run changes nothing
    (await Apply(env, old)).Entries.Single().Outcome.Should().Be(RemakeOutcome.AlreadyRemade);
    env.Mail.Messages.Should().ContainSingle();
  }

  [LocalPostgresFact]
  public async Task A_customer_who_cancels_after_the_dry_run_makes_the_apply_refuse_and_no_money_moves_twice()
  {
    var env = await NewEnv();
    await env.Rig.Card(40, fingerprint: "fp_c");
    var old = await SeedLegacy(env, 40);
    var token = (await Dry(env, old)).ConfirmToken;

    // the customer cancels their own request
    await using (var db = pg.Context())
    {
      var cancel = await new WithdrawalService(new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance), kit.Wallets(db), kit.Txs(db),
        LegLiveKit.Generator, env.Rig.Gateway,
        new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance, db, Options.Create(new AppOption { WalletPiecesEnabled = true })),
        new App.Modules.Withdrawals.FeeCalculator(new FakeFees(PieceFixtures.TwoAndHalf)), env.Rig.Gateway,
        new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance), env.Rig.Gateway, new LegSettings(env.Rig.Settings),
        new PayNowRoomReader(db, NullLogger<WithdrawalRepository>.Instance, NullLogger<WithdrawalRefundRepository>.Instance),
        payoutLock: new WithdrawalPayoutDeliveryRepository(db), audit: UnitTest.Admin.AdminAuditKit.Log(db, env.Rig.Actor))
        .Cancel(old, env.Rig.User, "changed my mind");
      cancel.IsSuccess().Should().BeTrue(cancel.FailureOrDefault()?.ToString());
    }
    var before = await Fingerprint(env.Wallet);

    var refused = await env.Service.Run([old], false, token, notifyCustomers: true);
    refused.FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
    (await Fingerprint(env.Wallet)).Should().Be(before);
    (await kit.Books(env.Wallet)).Wallet.Usable.Should().Be(40m);
    env.Mail.Messages.Should().BeEmpty();
    // a fresh dry run says so plainly
    var fresh = (await Dry(env, old)).Entries.Single();
    fresh.Outcome.Should().Be(RemakeOutcome.NotEligible);
    fresh.Reason.Should().Contain("Cancel");
    await P1(env);
  }

  [LocalPostgresFact]
  public async Task A_customer_who_cancels_in_the_very_instant_of_the_cancel_step_is_reported_changed()
  {
    var env = await NewEnv();
    await env.Rig.Card(40, fingerprint: "fp_c2");
    var old = await SeedLegacy(env, 40);
    var token = (await Dry(env, old)).ConfirmToken;
    env.Scope.BeforeCancel = async id =>
    {
      // the customer's own cancel commits first
      await using var db = pg.Context();
      var manager = new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance, db, Options.Create(new AppOption { WalletPiecesEnabled = true }));
      var theirs = await new WithdrawalService(new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance), kit.Wallets(db), kit.Txs(db),
        LegLiveKit.Generator, env.Rig.Gateway, manager, new App.Modules.Withdrawals.FeeCalculator(new FakeFees(PieceFixtures.TwoAndHalf)), env.Rig.Gateway,
        new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance), env.Rig.Gateway, new LegSettings(env.Rig.Settings),
        new PayNowRoomReader(db, NullLogger<WithdrawalRepository>.Instance, NullLogger<WithdrawalRefundRepository>.Instance),
        payoutLock: new WithdrawalPayoutDeliveryRepository(db), audit: UnitTest.Admin.AdminAuditKit.Log(db, env.Rig.Actor))
        .Cancel(id, env.Rig.User, "changed my mind");
      theirs.IsSuccess().Should().BeTrue();
    };
    var e = (await env.Service.Run([old], false, token, notifyCustomers: true)).Get().Entries.Single();
    e.Outcome.Should().Be(RemakeOutcome.Changed, e.Reason);
    (await AllWithdrawals(env.Wallet)).Should().ContainSingle();
    var books = await kit.Books(env.Wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((40m, 0m), "released exactly once");
    books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawCancelled).Should().Be(1);
    env.Mail.Messages.Should().BeEmpty();
    await P1(env);
  }

  [LocalPostgresFact]
  public async Task Only_this_withdrawals_own_money_is_ever_taken_never_more_than_the_original()
  {
    var env = await NewEnv();
    var first = await env.Rig.Card(100, fingerprint: "fp_big");
    var second = await env.Rig.Card(100, fingerprint: "fp_big2");
    var old = await SeedLegacy(env, 40); // FIFO: 40 of the first piece
    var dry = (await Dry(env, old)).Entries.Single();
    dry.Plan!.CardAmount.Should().Be(40, "the card source holds 200 but only the 40 of this withdrawal may go");
    dry.Plan.Legs.Should().ContainSingle().Which.Gross.Should().Be(40);

    (await Apply(env, old)).Entries.Single().Outcome.Should().Be(RemakeOutcome.Remade);
    var lots = (await kit.Lots(env.Wallet)).ToDictionary(l => l.Id);
    (lots[first.Lot].Usable, lots[first.Lot].WithdrawReserve, lots[second.Lot].Usable, lots[second.Lot].WithdrawReserve).Should().Be((60m, 40m, 100m, 0m));
    await P1(env);
  }

  [LocalPostgresFact]
  public async Task Older_card_money_outside_the_withdrawal_comes_first_so_the_card_part_is_not_taken()
  {
    var env = await NewEnv();
    var mine = await env.Rig.Card(40, fingerprint: "fp_mine");
    var other = await env.Rig.Card(40, fingerprint: "fp_other");
    var old = await SeedLegacy(env, 40); // FIFO: all of `mine`
    await Age(other.Lot, 10);
    await Age(mine.Lot, 5); // `other` (not reserved) is now the OLDEST card piece
    var dry = (await Dry(env, old)).Entries.Single();
    dry.Plan!.CardAmount.Should().Be(0);
    dry.Plan.RemainderReasons.Should().Equal(RemakeReasons.OtherCardMoneyFirst);
    // it is card money: "add your PayNow details" would be the wrong email, so the id is left exactly as it is
    dry.Outcome.Should().Be(RemakeOutcome.NotEligible);
    dry.Plan.RemainderPayNowable.Should().BeFalse();
    var before = await Fingerprint(env.Wallet);
    var applied = (await Apply(env, old)).Entries.Single();
    applied.Outcome.Should().Be(RemakeOutcome.NotEligible);
    (await Fingerprint(env.Wallet)).Should().Be(before);
    (await kit.Books(env.Wallet)).Wallet.WithdrawReserve.Should().Be(40m, "the legacy withdrawal is still open");
    env.Mail.Messages.Should().BeEmpty();
    await P1(env);
  }

  [LocalPostgresFact]
  public async Task A_card_top_up_that_is_too_old_and_a_PayNow_deposit_are_still_cancelled_with_the_PayNow_notice()
  {
    var env = await NewEnv();
    var oldCard = await env.Rig.Card(30, fingerprint: "fp_old");
    await env.Rig.PayNow(20);
    var old = await SeedLegacy(env, 50);
    await Age(oldCard.Lot, 178);
    var dry = (await Dry(env, old)).Entries.Single();
    dry.Outcome.Should().Be(RemakeOutcome.WouldRemake);
    dry.Plan!.RemainderPayNowable.Should().BeTrue();
    dry.Plan.RemainderReasons.Should().BeEquivalentTo([PieceReason.TooOld, PieceReason.PayNowDeposit]);
    (await Apply(env, old)).Entries.Single().Outcome.Should().Be(RemakeOutcome.WalletOnly);
    env.Mail.Messages.Should().ContainSingle();
    await P1(env);
  }

  // a top-up whose card details are unknown (the gateway answered 404 for it): an Unknown piece
  private async Task<LegLiveKit.Fund> UnknownCard(Env env, decimal amount)
  {
    var fund = await env.Rig.Card(amount, fingerprint: "fp_unknown");
    await using var db = pg.Context();
    await db.Payments.Where(x => x.Id == fund.Payment).ExecuteUpdateAsync(p => p
      .SetProperty(x => x.Method, (string?)null).SetProperty(x => x.CardBrand, (string?)null)
      .SetProperty(x => x.CardLast4, (string?)null).SetProperty(x => x.CardFingerprint, (string?)null));
    await db.WalletLots.Where(l => l.Id == fund.Lot).ExecuteUpdateAsync(p => p.SetProperty(l => l.Source, (short)LotSource.Unknown));
    return fund;
  }

  [LocalPostgresFact]
  public async Task An_unknown_source_younger_than_177_days_is_blocked_and_one_older_is_PayNow_money()
  {
    // the SAME reason code for two pieces: only the rail tells them apart
    var young = await NewEnv();
    var y = await UnknownCard(young, 40);
    var oldY = await SeedLegacy(young, 40);
    var dryY = (await Dry(young, oldY)).Entries.Single();
    dryY.Plan!.RemainderReasons.Should().Contain(PieceReason.UnknownSource);
    dryY.Plan.RemainderPayNowable.Should().BeFalse();
    dryY.Outcome.Should().Be(RemakeOutcome.NotEligible);
    var before = await Fingerprint(young.Wallet);
    (await Apply(young, oldY)).Entries.Single().Outcome.Should().Be(RemakeOutcome.NotEligible);
    (await Fingerprint(young.Wallet)).Should().Be(before);
    young.Mail.Messages.Should().BeEmpty();

    var aged = await NewEnv();
    var a = await UnknownCard(aged, 40);
    var oldA = await SeedLegacy(aged, 40);
    await Age(a.Lot, 200);
    var dryA = (await Dry(aged, oldA)).Entries.Single();
    dryA.Plan!.RemainderReasons.Should().Contain(PieceReason.UnknownSource);
    dryA.Plan.RemainderPayNowable.Should().BeTrue();
    dryA.Outcome.Should().Be(RemakeOutcome.WouldRemake);
    await P1(young);
    await P1(aged);
  }

  [LocalPostgresFact]
  public async Task PayNow_switched_off_leaves_the_withdrawal_untouched()
  {
    var env = await NewEnv();
    await env.Rig.PayNow(40);
    var old = await SeedLegacy(env, 40);
    env.Rig.Settings = new() { CardRefundEnabled = true, PayNowMode = PayNowMode.Disabled, SweepEnabled = false };
    var dry = (await Dry(env, old)).Entries.Single();
    dry.Plan!.RemainderReasons.Should().Contain(PieceReason.PayNowDisabled);
    dry.Outcome.Should().Be(RemakeOutcome.NotEligible);
    var before = await Fingerprint(env.Wallet);
    (await Apply(env, old)).Entries.Single().Outcome.Should().Be(RemakeOutcome.NotEligible);
    (await Fingerprint(env.Wallet)).Should().Be(before);
    env.Mail.Messages.Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task A_card_part_below_the_minimum_is_card_money_and_the_id_is_left_alone()
  {
    var env = await NewEnv();
    await env.Rig.Card(5, fingerprint: "fp_tiny");
    var old = await SeedLegacy(env, 0.4m); // a PART of the card piece under the S$1 minimum: the card source refuses it
    var dry = (await Dry(env, old)).Entries.Single();
    dry.Plan!.CardAmount.Should().Be(0);
    dry.Plan.CardRefusal.Should().Be(PiecesProblem.AmountBelowMinimum);
    dry.Plan.RemainderPayNowable.Should().BeFalse();
    dry.Outcome.Should().Be(RemakeOutcome.NotEligible);
    var before = await Fingerprint(env.Wallet);
    (await Apply(env, old)).Entries.Single().Outcome.Should().Be(RemakeOutcome.NotEligible);
    (await Fingerprint(env.Wallet)).Should().Be(before);
    env.Mail.Messages.Should().BeEmpty();
  }

  // ------------------------------------------------------------------ finding 2: a re-run after cancelled_not_remade

  private async Task<(Env Env, Guid Old, LegLiveKit.Fund Piece)> CancelledNotRemade(decimal pieceAmount, decimal oldAmount)
  {
    var env = await NewEnv();
    var piece = await env.Rig.Card(pieceAmount, fingerprint: "fp_resume");
    var old = await SeedLegacy(env, oldAmount);
    var token = (await Dry(env, old)).ConfirmToken;
    env.Scope.FailCreate = true;
    (await env.Service.Run([old], false, token, notifyCustomers: true)).Get().Entries.Single().Outcome.Should().Be(RemakeOutcome.CancelledNotRemade);
    env.Scope.FailCreate = false;
    return (env, old, piece);
  }

  [LocalPostgresFact]
  public async Task Resume_after_the_customer_withdrew_the_money_themselves_does_not_reserve_it_a_second_time()
  {
    var (env, old, _) = await CancelledNotRemade(pieceAmount: 100, oldAmount: 40);
    // the customer asks for the 40 again themselves (a card withdrawal of their own)
    var theirs = await env.Rig.CreateSource("card", 40);
    var books = await kit.Books(env.Wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((60m, 40m));
    var before = await Fingerprint(env.Wallet);

    var dry = (await Dry(env, old)).Entries.Single();
    dry.Outcome.Should().Be(RemakeOutcome.NotEligible);
    dry.Reason.Should().Contain("moved").And.Contain("by hand");
    var applied = (await Apply(env, old)).Entries.Single();
    applied.Outcome.Should().Be(RemakeOutcome.NotEligible);

    (await Fingerprint(env.Wallet)).Should().Be(before, "no second reserve, nothing written");
    var after = await kit.Books(env.Wallet);
    (after.Wallet.Usable, after.Wallet.WithdrawReserve).Should().Be((60m, 40m), "ONE 40 reserved, the customer's own");
    (await AllWithdrawals(env.Wallet)).Where(w => w.Principal.Flow == WithdrawalFlow.Pieces).Should().ContainSingle().Which.Principal.Id.Should().Be(theirs.Id);
    env.Mail.Messages.Should().BeEmpty();
    await P1(env);
  }

  [LocalPostgresFact]
  public async Task Resume_after_the_customer_used_the_money_does_not_send_the_back_in_your_wallet_email()
  {
    var (env, old, _) = await CancelledNotRemade(pieceAmount: 40, oldAmount: 40);
    await env.Rig.CreateSource("card", 40); // all of it: usable is 0 now
    (await kit.Books(env.Wallet)).Wallet.Usable.Should().Be(0m);

    var dry = (await Dry(env, old)).Entries.Single();
    dry.Outcome.Should().Be(RemakeOutcome.NotEligible);
    var applied = (await Apply(env, old)).Entries.Single();
    applied.Outcome.Should().NotBe(RemakeOutcome.WalletOnly);
    applied.Outcome.Should().Be(RemakeOutcome.NotEligible);
    applied.Email.Should().BeNull();
    env.Mail.Messages.Should().BeEmpty();
    env.Mail.Rendered.Should().BeEmpty();
    await using var db = pg.Context();
    (await db.Withdrawals.AsNoTracking().SingleAsync(x => x.Id == old)).RemadeEmailClaimedAt.Should().BeNull("the notice claim stays free");
    await P1(env);
  }

  [LocalPostgresFact]
  public async Task Resume_is_refused_when_the_customer_withdrew_other_money_of_the_wallet_since()
  {
    var (env, old, _) = await CancelledNotRemade(pieceAmount: 40, oldAmount: 40);
    var other = await env.Rig.Card(30, fingerprint: "fp_other_piece");
    await env.Rig.Create((other, 30)); // a withdrawal of a different piece only
    var dry = (await Dry(env, old)).Entries.Single();
    dry.Outcome.Should().Be(RemakeOutcome.NotEligible);
    dry.Reason.Should().Contain("newer withdrawal");
    (await Apply(env, old)).Entries.Single().Outcome.Should().Be(RemakeOutcome.NotEligible);
    env.Mail.Messages.Should().BeEmpty();
    (await AllWithdrawals(env.Wallet)).Count(w => w.Principal.Flow == WithdrawalFlow.Pieces).Should().Be(1);
  }

  [LocalPostgresFact]
  public async Task Resume_is_refused_when_the_wallet_has_a_newer_booking()
  {
    var (env, old, _) = await CancelledNotRemade(pieceAmount: 40, oldAmount: 40);
    // a booking request of the wallet after the cancel's ledger row (a copy of that row, as a booking)
    await using (var db = pg.Context())
      await db.Database.ExecuteSqlInterpolatedAsync($@"
        CREATE TEMP TABLE t_clone AS SELECT * FROM ""Transactions"" WHERE ""WithdrawalId"" = {old} AND ""TransactionType"" = {(short)TransactionType.WithdrawCancelled} LIMIT 1;
        UPDATE t_clone SET ""Id"" = gen_random_uuid(), ""TransactionType"" = {(short)TransactionType.BookingRequest}, ""WithdrawalId"" = NULL, ""CreatedAt"" = now() + interval '5 second';
        INSERT INTO ""Transactions"" SELECT * FROM t_clone;
        DROP TABLE t_clone;");
    var dry = (await Dry(env, old)).Entries.Single();
    dry.Outcome.Should().Be(RemakeOutcome.NotEligible);
    dry.Reason.Should().Contain("newer booking");
    (await Apply(env, old)).Entries.Single().Outcome.Should().Be(RemakeOutcome.NotEligible);
    env.Mail.Messages.Should().BeEmpty();
  }

  // ------------------------------------------------------------------ finding 4: an open late settlement

  [LocalPostgresFact]
  public async Task A_wallet_with_an_open_late_settlement_is_left_alone_by_the_planner()
  {
    var env = await NewEnv();
    var first = await env.Rig.Card(10, fingerprint: "fp_late");
    var theirs = await env.Rig.Create((first, 10)); // reserves all of the first piece
    await env.Rig.Card(40, fingerprint: "fp_late2");
    var old = await SeedLegacy(env, 40);
    await using (var db = pg.Context())
      await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"WithdrawalLegs\" SET \"Status\" = {(int)WithdrawalLegStatus.Failed}, \"LateSettledAt\" = now(), \"LateResolvedAt\" = NULL WHERE \"WithdrawalId\" = {theirs.Id}");
    var dry = (await Dry(env, old)).Entries.Single();
    dry.Outcome.Should().Be(RemakeOutcome.NotEligible);
    dry.Reason.Should().Contain("late settlement");
    var before = await Fingerprint(env.Wallet);
    (await Apply(env, old)).Entries.Single().Outcome.Should().Be(RemakeOutcome.NotEligible);
    (await Fingerprint(env.Wallet)).Should().Be(before, "not cancelled, so no cancelled_not_remade and no PayNow email");
    env.Mail.Messages.Should().BeEmpty();
    // once resolved the same id goes through
    await using (var db = pg.Context())
      await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"WithdrawalLegs\" SET \"LateResolvedAt\" = now() WHERE \"WithdrawalId\" = {theirs.Id}");
    (await Apply(env, old)).Entries.Single().Outcome.Should().Be(RemakeOutcome.Remade);
  }

  // ------------------------------------------------------------------ races and failures the review found missing

  [LocalPostgresFact]
  public async Task Two_applies_at_once_with_one_token_make_one_withdrawal_one_cancel_and_one_email()
  {
    for (var round = 0; round < 4; round++)
    {
      var env = await NewEnv();
      await env.Rig.Card(40, fingerprint: $"fp_race_{round}");
      await env.Rig.Card(60, fingerprint: $"fp_race2_{round}");
      var old = await SeedLegacy(env, 100);
      var token = (await Dry(env, old)).ConfirmToken;
      var runs = await Task.WhenAll(
        Task.Run(() => env.Service.Run([old], false, token, notifyCustomers: true)),
        Task.Run(() => env.Service.Run([old], false, token, notifyCustomers: true))).WaitAsync(TimeSpan.FromSeconds(90));
      // a run that loads its plan after the other has moved the withdrawal is refused whole (token mismatch): also fine
      foreach (var refused in runs.Where(r => r.IsFailure()))
        refused.FailureOrDefault().Should().BeOfType<UpgradeCancelConfirmMismatchException>();
      var entries = runs.Where(r => r.IsSuccess()).Select(r => r.Get().Entries.Single()).ToArray();
      entries.Should().NotBeEmpty("the run that started first always gets through");
      entries.Count(e => e.Outcome == RemakeOutcome.Remade).Should().BeLessThanOrEqualTo(1, string.Join(" | ", entries.Select(e => e.Outcome + ": " + e.Reason)));
      entries.Should().OnlyContain(e => e.Outcome != RemakeOutcome.RemadeCardOnly && e.Outcome != RemakeOutcome.WalletOnly);

      // whatever the losers reported, one run of the tool finishes it; the money and the mail never double
      (await Apply(env, old)).Entries.Single().Outcome.Should().BeOneOf(RemakeOutcome.AlreadyRemade, RemakeOutcome.Remade);
      var all = await AllWithdrawals(env.Wallet);
      all.Count(w => w.Principal.Flow == WithdrawalFlow.Pieces).Should().Be(1, "one new withdrawal");
      all.Count(w => w.Principal.Status.Status == WithdrawStatus.Cancel).Should().Be(1);
      var books = await kit.Books(env.Wallet);
      books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawCancelled).Should().Be(1, "one cancel");
      (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((0m, 100m));
      (await Audits(env.Wallet, AdminAuditTypes.WithdrawalCreateForUser)).Should().ContainSingle();
      env.Mail.Messages.Should().ContainSingle("one email");
      await P1(env);
    }
  }

  [LocalPostgresFact]
  public async Task An_approve_that_wins_the_race_with_the_cancel_step_leaves_the_withdrawal_alone()
  {
    var env = await NewEnv();
    await env.Rig.Card(40, fingerprint: "fp_approve");
    var old = await SeedLegacy(env, 40);
    var token = (await Dry(env, old)).ConfirmToken;
    // the approve commits first (the withdrawal is Processing: its refunds are with the gateway)
    env.Scope.BeforeCancel = async id =>
    {
      await using var db = pg.Context();
      await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Withdrawals\" SET \"Status\" = {(byte)WithdrawStatus.Processing} WHERE \"Id\" = {id}");
    };
    var e = (await env.Service.Run([old], false, token, notifyCustomers: true)).Get().Entries.Single();
    e.Outcome.Should().Be(RemakeOutcome.Changed, e.Reason);
    e.Reason.Should().Contain("Processing").And.Contain("nothing was changed");
    var books = await kit.Books(env.Wallet);
    (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((0m, 40m), "the reserve stays with the approved withdrawal");
    books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawCancelled).Should().Be(0);
    (await AllWithdrawals(env.Wallet)).Should().ContainSingle();
    env.Mail.Messages.Should().BeEmpty();
    await using var db2 = pg.Context();
    (await db2.AdminAuditEvents.AsNoTracking().CountAsync(a => a.WalletId == env.Wallet)).Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task An_SMTP_failure_is_reported_the_money_stays_done_and_a_re_run_does_not_send_it_again()
  {
    var env = await NewEnv();
    await env.Rig.Card(40, fingerprint: "fp_smtp");
    var old = await SeedLegacy(env, 40);
    env.Mail.FailSend = true;
    var e = (await Apply(env, old)).Entries.Single();
    e.Outcome.Should().Be(RemakeOutcome.Remade, "the money side is done and final");
    e.Email.Should().BeNull();
    e.EmailError.Should().Be(WithdrawalRemakeService.DeliveryFailed, "no address or provider detail in the report");
    env.Mail.Messages.Should().BeEmpty();
    (await AllWithdrawals(env.Wallet)).Count(w => w.Principal.Flow == WithdrawalFlow.Pieces).Should().Be(1);
    await P1(env);

    // at most once: the claim was taken, so a re-run neither sends nor creates again (the owner contacts this customer by hand)
    env.Mail.FailSend = false;
    var again = (await Apply(env, old)).Entries.Single();
    again.Outcome.Should().Be(RemakeOutcome.AlreadyRemade);
    again.Email.Should().Be(EmailSendOutcome.SkippedAlreadySent);
    env.Mail.Messages.Should().BeEmpty();
    (await AllWithdrawals(env.Wallet)).Should().HaveCount(2);
  }

  [LocalPostgresFact]
  public async Task A_create_whose_audit_row_cannot_be_written_rolls_everything_back_and_a_re_run_writes_one_audit_row()
  {
    var env = await NewEnv();
    await env.Rig.Card(40, fingerprint: "fp_audit");
    var old = await SeedLegacy(env, 40);
    var token = (await Dry(env, old)).ConfirmToken;
    // the audit store refuses the create's row (a trigger on the real table)
    await using (var db = pg.Context())
      await db.Database.ExecuteSqlRawAsync(@"
        CREATE FUNCTION remake_audit_refuse() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN
          IF NEW.""Type"" = 'withdrawal.create_for_user' THEN RAISE EXCEPTION 'audit store down'; END IF; RETURN NEW; END $$;
        CREATE TRIGGER remake_audit_refuse BEFORE INSERT ON ""AdminAuditEvents"" FOR EACH ROW EXECUTE FUNCTION remake_audit_refuse();");
    try
    {
      var failed = (await env.Service.Run([old], false, token, notifyCustomers: true)).Get().Entries.Single();
      failed.Outcome.Should().Be(RemakeOutcome.CancelledNotRemade, failed.Reason);
      // the create's own transaction rolled back: no new withdrawal row, no reserve, no ledger row, no audit row
      (await AllWithdrawals(env.Wallet)).Should().ContainSingle().Which.Principal.Status.Status.Should().Be(WithdrawStatus.Cancel);
      var books = await kit.Books(env.Wallet);
      (books.Wallet.Usable, books.Wallet.WithdrawReserve).Should().Be((40m, 0m));
      books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawRequest).Should().Be(1, "only the legacy request");
      (await Audits(env.Wallet, AdminAuditTypes.WithdrawalCreateForUser)).Should().BeEmpty();
      env.Mail.Messages.Should().BeEmpty();
      await P1(env);
    }
    finally
    {
      await using var db = pg.Context();
      await db.Database.ExecuteSqlRawAsync(@"DROP TRIGGER remake_audit_refuse ON ""AdminAuditEvents""; DROP FUNCTION remake_audit_refuse();");
    }

    (await Apply(env, old)).Entries.Single().Outcome.Should().Be(RemakeOutcome.Remade);
    (await Audits(env.Wallet, AdminAuditTypes.WithdrawalCreateForUser)).Should().ContainSingle();
    (await AllWithdrawals(env.Wallet)).Should().HaveCount(2);
    await P1(env);
  }

  [LocalPostgresFact]
  public async Task A_gateway_read_that_cannot_be_verified_leaves_the_withdrawal_exactly_as_it_was()
  {
    var env = await NewEnv();
    await env.Rig.Card(40, fingerprint: "fp_u");
    var old = await SeedLegacy(env, 40);
    env.Rig.Verified = false; // Airwallex cannot be read right now
    var before = await Fingerprint(env.Wallet);
    var dry = (await Dry(env, old)).Entries.Single();
    dry.Outcome.Should().Be(RemakeOutcome.NotEligible);
    dry.Reason.Should().MatchRegex("blocked|not verified");
    var applied = (await env.Service.Run([old], false, (await Dry(env, old)).ConfirmToken, notifyCustomers: true)).Get().Entries.Single();
    applied.Outcome.Should().Be(RemakeOutcome.NotEligible);
    (await Fingerprint(env.Wallet)).Should().Be(before, "nothing was cancelled, created or sent");
    env.Mail.Messages.Should().BeEmpty();
    env.Rig.Verified = true;
    (await Apply(env, old)).Entries.Single().Outcome.Should().Be(RemakeOutcome.Remade);
    await P1(env);
  }

  [LocalPostgresFact]
  public async Task Wallet_activation_and_flow_gates_make_a_withdrawal_not_eligible()
  {
    var env = await NewEnv();
    await env.Rig.Card(40, fingerprint: "fp_g");
    var old = await SeedLegacy(env, 40);
    // not activated: the wallet's pieces version is reset
    await using (var db = pg.Context())
      await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Wallets\" SET \"PiecesVersion\" = 0 WHERE \"Id\" = {env.Wallet}");
    (await Dry(env, old)).Entries.Single().Reason.Should().Contain("not activated");
    await using (var db = pg.Context())
      await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Wallets\" SET \"PiecesVersion\" = 1, \"PiecesBroken\" = true WHERE \"Id\" = {env.Wallet}");
    (await Dry(env, old)).Entries.Single().Reason.Should().Contain("broken");
    (await Dry(env, Guid.NewGuid())).Entries.Single().Outcome.Should().Be(RemakeOutcome.NotFound);
  }

  [LocalPostgresFact]
  public async Task The_notice_claim_is_once_only_and_a_user_without_an_address_gets_none()
  {
    var env = await NewEnv(email: false);
    await env.Rig.Card(40, fingerprint: "fp_n");
    var old = await SeedLegacy(env, 40);
    var applied = (await Apply(env, old)).Entries.Single();
    applied.Outcome.Should().Be(RemakeOutcome.Remade);
    applied.Email.Should().Be(EmailSendOutcome.SkippedNoEmail);
    env.Mail.Messages.Should().BeEmpty();

    // the claim row itself: one winner, only for the cancelled original
    await using var db = pg.Context();
    var claims = new WithdrawalEmailClaimRepository(db);
    var made = (await AllWithdrawals(env.Wallet)).Single(w => w.Principal.Id != old).Principal.Id;
    (await claims.Claim(made, WithdrawalEmailKind.Remade) != null).Should().BeFalse("the new Pending withdrawal cannot carry the claim");
    (await claims.Claim(old, WithdrawalEmailKind.Remade) != null).Should().BeTrue();
    (await claims.Claim(old, WithdrawalEmailKind.Remade) != null).Should().BeFalse();
  }

  [LocalPostgresFact]
  public async Task The_audit_row_holds_ids_amounts_and_the_legs_but_no_name_phone_or_email()
  {
    var env = await NewEnv();
    await env.Rig.Card(40, fingerprint: "fp_p");
    var old = await SeedLegacy(env, 40);
    await Apply(env, old);
    await using var db = pg.Context();
    var raw = await UnitTest.Admin.AdminAuditKit.RawText(db, env.Wallet, old);
    raw.Should().NotContain("@example.com").And.NotContain("+65");
    // card details stay on the new withdrawal's legs, never in the immutable audit row
    raw.Should().NotContain("fp_p").And.NotContain("visa", "the audit row has no card brand either");
    var row = (await Audits(env.Wallet, AdminAuditTypes.WithdrawalCreateForUser)).Single();
    row.Details.Should().NotContain("4242");
    JsonSerializer.Deserialize<Dictionary<string, string>>(row.Details)!["legs"].Should().Be("1 40.00 1.00 39.00");
  }
}
