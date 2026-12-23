using App.Modules.Withdrawals.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using App.Modules.Common;
using App.StartUp.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using UnitTest.Wallets;
using UnitTest.Withdrawals.Pieces;


namespace UnitTest.Withdrawals;

// Shared rig for the real-Postgres service tests (Z6b create/cancel, Z6c execution): the REAL
// WithdrawalLegService, WithdrawalPiecesService, quoter and every repository (wallet, transaction,
// withdrawal, leg, pieces, refund) on a throwaway Unix-socket PostgreSQL; opt-in with
// ZINC_TEST_POSTGRES_BIN. Only gateways, storage, per-user sync and withdrawal settings are fakes.
// Synthetic rows only. Every call builds a fresh DbContext + service graph, like one request scope.
public abstract class WithdrawalLegLiveBase(WalletPiecesLivePostgres postgres)
{
  private protected readonly WalletPiecesLivePostgres pg = postgres;
  private protected readonly LegLiveKit kit = new(postgres);


  private protected sealed class Rig(WithdrawalLegLiveBase t, Guid wallet, string user)
  {
    public Guid Wallet { get; } = wallet;
    public string User { get; } = user;
    public LegGateway Gateway { get; } = new();
    public FakePiecesConfig Config { get; } = new();
    public Dictionary<string, decimal> Captured { get; } = [];
    public WithdrawalSettingsRecord? Settings { get; set; } = new() { CardRefundEnabled = true, PayNowMode = PayNowMode.Enabled, SweepEnabled = false };
    public Func<Task>? BeforeSettings { get; set; }
    // the same hook for the withdrawal LEG SERVICE's own settings reads (Approve's gateway-read phase, then its claim under the lock)
    public Func<Task>? BeforeServiceSettings { get; set; }
    // Arm it right before starting a call: Reached completes when the NEXT leg-lock request is made (the call is about to
    // block behind whoever holds the row locks); with pause = true that call also waits, BEFORE asking for the lock,
    // until Release(). Deterministic: no polling of the database.
    // beforeTransaction = true: the call stops BEFORE it opens its locking transaction (before the wallet lock), so a change committed while it
    // waits is inside the snapshot it then reads, like a change made between its outside-the-lock reads and its locked re-check
    public LegLockProbe ProbeNextLegLock(bool pause = false, bool beforeTransaction = false) { var p = new LegLockProbe(pause, beforeTransaction); Volatile.Write(ref probe, p); return p; }
    private LegLockProbe? probe;
    private LegLockProbe? Take(bool atWallet)
    {
      var p = Volatile.Read(ref probe);
      return p != null && p.BeforeTransaction == atWallet ? Interlocked.CompareExchange(ref probe, null, p) == p ? p : null : null;
    }
    public Func<MainDbContext, IWithdrawalLegEffects>? EffectsFactory { get; set; }
    // the fee queue the pieces service reads: null = a fixed 2.5% fake; a real FeeRepository makes the
    // test read the fee exactly as the app does (the newest effective "Fees" row)
    public Func<MainDbContext, IFeeRepository>? FeesFactory { get; set; }
    // who the admin audit trail sees as the caller (every live rig writes the real trail)
    public UnitTest.Admin.TestAuditActor Actor { get; } = new();
    // D1 review: wire IWalletPiecesSettler into the pieces repository and the create (as DI does)
    public bool UseSettler { get; set; }
    public App.Modules.Wallets.Data.Lots.WalletPiecesSettler NewSettler() => new(() => t.pg.Context(),
      Microsoft.Extensions.Options.Options.Create(new App.StartUp.Options.AppOption { WalletPiecesEnabled = true }),
      NullLogger<App.Modules.Wallets.Data.Lots.WalletPiecesSettler>.Instance);

    public async Task<LegLiveKit.Fund> Card(decimal amount, string method = "card", string brand = "visa", string last4 = "4242",
      string? fingerprint = null)
    {
      var fund = await t.kit.Deposit(Wallet, amount, LotSource.Card, method, brand, last4, fingerprint);
      Captured[fund.Intent!] = amount;
      return fund;
    }
    public Task<LegLiveKit.Fund> PayNow(decimal amount) => t.kit.Deposit(Wallet, amount, LotSource.PayNow);

    private sealed class ServiceSettings(Rig rig) : IWithdrawalSettingsRepository
    {
      public async Task<Result<WithdrawalSettingsPrincipal?>> GetCurrent()
      {
        if (rig.BeforeServiceSettings != null) await rig.BeforeServiceSettings();
        return await new LegSettings(rig.Settings).GetCurrent();
      }
      public Task<Result<WithdrawalSettingsPrincipal>> Create(WithdrawalSettingsRecord record) => throw new NotSupportedException();
    }

    private sealed class HookSettings(Rig rig) : IWithdrawalSettingsRepository
    {
      public async Task<Result<WithdrawalSettingsPrincipal?>> GetCurrent()
      {
        if (rig.BeforeSettings != null) await rig.BeforeSettings();
        return await new LegSettings(rig.Settings).GetCurrent();
      }
      public Task<Result<WithdrawalSettingsPrincipal>> Create(WithdrawalSettingsRecord record) => throw new NotSupportedException();
    }

    // one fresh DbContext + service graph per call, like one request scope
    // the fakes behind every pieces service of this rig: the gateway sync, the withdrawal settings, the fee and the funding losses
    public (FakePiecesSync Sync, IWithdrawalSettingsRepository Settings, App.Modules.Withdrawals.FeeCalculator Fees, App.Modules.Payments.Data.FundingLossRepository Losses) Parts(MainDbContext db)
    {
      var sync = new FakePiecesSync {
        OnSync = (fresh, exhaustive) => { lock (SyncModes) SyncModes.Add((fresh, exhaustive)); },
        Answer = intents => new PiecesSyncResult {
          // the read is stamped by the SAME clock the service uses (a test that moves time forward must not make a fresh read look a day old)
          SyncedAt = (Clock ?? TimeProvider.System).GetUtcNow().UtcDateTime, Verified = Verified,
          Facts = intents.Where(i => !Unread.Contains(i)).ToDictionary(i => i, i => new GatewayIntentFact {
            IntentId = i, Status = "SUCCEEDED", Verified = Verified, CapturedAmount = Captured[i],
            Refunds = Gateway.Refunds.Where(r => r.Value.PaymentIntentId == i).Select(r => new GatewayRefundFact {
              Amount = r.Value.Amount, Status = Gateway.ListedStatus(r.Key), Id = r.Key, RequestId = r.Value.RequestId })
              .Concat(External.TryGetValue(i, out var manual) ? [new GatewayRefundFact { Amount = manual, Status = "SETTLED", Id = "rfd_manual_" + i, RequestId = null }] : [])
              .ToArray(),
          }),
        },
      };
      var settings = new HookSettings(this);
      var fees = new App.Modules.Withdrawals.FeeCalculator(FeesFactory?.Invoke(db) ?? new FakeFees(PieceFixtures.TwoAndHalf));
      var losses = new App.Modules.Payments.Data.FundingLossRepository(db, NullLogger<App.Modules.Payments.Data.FundingLossRepository>.Instance,
        UnitTest.Admin.AdminAuditKit.Log(db, Actor));
      return (sync, settings, fees, losses);
    }

    // one fresh DbContext + service graph per call, like one request scope
    public (IWithdrawalLegService Svc, IWithdrawalPiecesService Pieces, MainDbContext Db) Build()
    {
      var db = t.pg.Context();
      var settler = UseSettler ? NewSettler() : null;
      var piecesRepo = new WithdrawalPiecesRepository(db, NullLogger<WithdrawalPiecesRepository>.Instance, settler);
      var (sync, settings, fees, losses) = Parts(db);
      var pieces = new WithdrawalPiecesService(piecesRepo, sync, settings, fees, Config, fundingLoss: losses);
      var manager = new App.Modules.System.TransactionManager(NullLogger<App.Modules.System.TransactionManager>.Instance,
        db, Microsoft.Extensions.Options.Options.Create(new App.StartUp.Options.AppOption { WalletPiecesEnabled = Config.Enabled }));
      IWithdrawalPiecesRepository serviceRepo = PiecesLoadFails ? new FailingPiecesRepo() : piecesRepo;
      var svc = new WithdrawalLegService(new WatchedLegs(t.kit.Legs(db), () => Take(false), () => Take(true)), pieces, serviceRepo, sync, Config, t.kit.Wallets(db), t.kit.Txs(db),
        LegLiveKit.Generator, manager, new WithdrawalRefundRepository(db, NullLogger<WithdrawalRefundRepository>.Instance),
        Gateway, Gateway, Gateway, new ServiceSettings(this),
        new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance), effects: EffectsFactory?.Invoke(db), payoutLock: new WithdrawalPayoutDeliveryRepository(db),
        lateWatch: new LateSettlementWatchRepository(db, NullLogger<LateSettlementWatchRepository>.Instance), fundingLoss: losses,
        audit: UnitTest.Admin.AdminAuditKit.Log(db, Actor), piecesSettler: settler, clock: Clock, pacer: Pacer);
      return (svc, pieces, db);
    }
    public List<(bool Fresh, bool Exhaustive)> SyncModes { get; } = [];

    // the gateway pacer the service AND the watch worker share (null = none, like a test that never rate-limits); set it before the call that should use it
    public GatewayCallPacer? Pacer { get; set; }

    // round 5 (2)(3): ONE tick of the REAL late-settlement watch worker (its production entry point: list, read at the gateway, stamp) on the real repository
    // and this rig service. Returns whether the tick ran. A test passes a logger factory to see the warnings.
    public async Task<bool> WatchTick(Microsoft.Extensions.Logging.ILoggerFactory? logs = null, params Guid[] alsoWallets)
    {
      Pacer ??= new GatewayCallPacer(GatewayPacing.None);
      var (svc, _, db) = Build();
      await using var _ = db;
      logs ??= NullLoggerFactory.Instance;
      var repo = new LateSettlementWatchRepository(db, logs.CreateLogger<LateSettlementWatchRepository>());
      var wallets = new[] { Wallet }.Concat(alsoWallets).ToArray();
      var mine = await db.Withdrawals.AsNoTracking().Where(w => wallets.Contains(w.WalletId)).Select(w => w.Id).ToListAsync();
      var watch = new OnlyThese(repo, mine);
      var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
        .AddLogging()
        .AddSingleton<IBackgroundJobLock>(new UnitTest.Payments.BackgroundJobTests.FakeLock())
        .AddSingleton<IWithdrawalPiecesConfig>(Config)
        .AddSingleton<ILateSettlementWatch>(watch)
        .AddSingleton(svc)
        .AddSingleton(Pacer)
        .BuildServiceProvider();
      var worker = new App.Modules.Withdrawals.LateSettlementWatchWorker(services.GetRequiredService<IServiceScopeFactory>(), UnitTest.Payments.BackgroundJobTests.NoDelay(),
        logs.CreateLogger<App.Modules.Withdrawals.LateSettlementWatchWorker>());
      return await worker.TickOnce(CancellationToken.None);
    }

    // the shared test database holds every earlier test of the class: the worker under test sees ONLY these withdrawals, in the repository own fair order
    private sealed class OnlyThese(LateSettlementWatchRepository inner, List<Guid> mine) : ILateSettlementWatch
    {
      public async Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIds(DateTime since, int limit)
      {
        var all = await inner.RecentlyReturnedWithdrawalIds(since, 100000);
        if (all.IsFailure()) return all;
        return new Result<IReadOnlyList<Guid>>((IReadOnlyList<Guid>)all.Get().Where(mine.Contains).Take(limit).ToList());
      }
      public Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIdsOfWallet(Guid walletId, DateTime since, int limit) => inner.RecentlyReturnedWithdrawalIdsOfWallet(walletId, since, limit);
      public Task<Result<Unit>> MarkChecked(IReadOnlyCollection<Guid> ids, DateTime at) => inner.MarkChecked(ids, at);
    }

    // N5: the pieces read of the service itself (the card-money check) cannot be answered
    public bool PiecesLoadFails { get; set; }
    private sealed class FailingPiecesRepo : IWithdrawalPiecesRepository
    {
      public Task<Result<PiecesSnapshot?>> Load(string userId, CancellationToken ct = default) =>
        Task.FromResult<Result<PiecesSnapshot?>>(new InvalidOperationException("pieces unreadable"));
    }
    public bool Verified { get; set; } = true;
    // null = the system clock; a test moves time forward with Later(...) (a stuck part is only offered a day after it was sent)
    public TimeProvider? Clock { get; set; }
    public void Later(TimeSpan by) => Clock = new ShiftedTime(((Clock as ShiftedTime)?.Offset ?? TimeSpan.Zero) + by);
    // intents the sync cannot read right now (no fact at all), and refunds made by hand on the dashboard
    public HashSet<string> Unread { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, decimal> External { get; } = new(StringComparer.Ordinal);

    public async Task<WithdrawalPrincipal> Create(params (LegLiveKit.Fund Piece, decimal Amount)[] picks) =>
      Ok(await TryCreate(null, picks));

    public async Task<Result<WithdrawalPrincipal>> TryCreate(string? name, params (LegLiveKit.Fund Piece, decimal Amount)[] picks)
    {
      var asked = picks.Select(p => new QuotePick(p.Piece.Lot, p.Amount)).ToArray();
      var (svc, pieces, db) = Build();
      await using var _ = db;
      var quote = (await pieces.Quote(User, asked, true)).Get();
      var withPayNow = quote.NeedsPayNowDetails;
      return await svc.Create(User, new CreatePiecesWithdrawal(asked, quote.QuoteHash,
        withPayNow ? "  TAN AH KOW " : null, withPayNow ? "+65 9123 4567" : null, Guid.NewGuid()));
    }

    // ----- single-source (contract v2.0)
    public async Task<WithdrawalSourcesView> Sources()
    {
      var (_, pieces, db) = Build();
      await using var _ = db;
      return (await pieces.Sources(User, true)).Get();
    }

    public async Task<Result<WithdrawalPrincipal>> TryCreateSource(string source, decimal amount, Guid? key = null)
    {
      var (svc, pieces, db) = Build();
      await using var _ = db;
      var quote = await pieces.QuoteSource(User, source, amount, true);
      if (quote.IsFailure()) return quote.FailureOrDefault()!;
      var payNow = source == WithdrawalSource.PayNowKey;
      return await svc.Create(User, CreatePiecesWithdrawal.FromSource(source, amount, quote.Get().QuoteHash,
        payNow ? "  TAN AH KOW " : null, payNow ? "+65 9123 4567" : null, key ?? Guid.NewGuid()));
    }

    public async Task<WithdrawalPrincipal> CreateSource(string source, decimal amount, Guid? key = null) =>
      Ok(await TryCreateSource(source, amount, key));

    // a definitive refund failure the gateway can prove (or not)
    public async Task FailCard(Guid id, int legNo, bool proven = true)
    {
      var leg = (await Read(id)).Legs.Single(l => l.LegNo == legNo);
      var refundId = LegGateway.RefundId(leg.GetRequestId());
      if (proven) Gateway.ConfirmFailedRefund(refundId);
      await Do(s => s.ObserveRefund(id, legNo, leg.Attempt, refundId, PayoutOutcome.Failed, "FAILED"));
    }

    public async Task<Result<WithdrawalPrincipal>> Run(Func<IWithdrawalLegService, Task<Result<WithdrawalPrincipal>>> call)
    {
      var (svc, _, db) = Build();
      await using var _ = db;
      return await call(svc);
    }

    public async Task<WithdrawalPrincipal> Do(Func<IWithdrawalLegService, Task<Result<WithdrawalPrincipal>>> call) => Ok(await Run(call));
    public async Task<Result<WithdrawalPrincipal>> Approve(Guid id, string? name = null)
    {
      var reviewed = (await Read(id)).Review(DateTime.UtcNow);
      return await Run(s => s.Approve(id, name, reviewed));
    }
    public async Task<WithdrawalPrincipal> ApproveOk(Guid id) => Ok(await Approve(id));

    public static WithdrawalPrincipal Ok(Result<WithdrawalPrincipal> r)
    {
      r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
      return r.Get();
    }

    public async Task<WithdrawalPrincipal> Read(Guid id)
    {
      await using var db = t.pg.Context();
      var read = await new WithdrawalRepository(db, NullLogger<WithdrawalRepository>.Instance).Get(id, null);
      return read.Get()!.Principal;
    }

    public async Task Settle(Guid id, int legNo)
    {
      var leg = (await Read(id)).Legs.Single(l => l.LegNo == legNo);
      if (leg.Rail == WithdrawalLegRail.Card)
        await Do(s => s.ObserveRefund(id, legNo, leg.Attempt, LegGateway.RefundId(leg.GetRequestId()), PayoutOutcome.Settled, "SETTLED", "ARN-1"));
      else
        await Do(s => s.ObservePayout(id, legNo, leg.Attempt, LegGateway.TransferId(leg.GetRequestId()), PayoutOutcome.Settled, "PAID"));
    }

  }

  private protected async Task<Rig> NewRig()
  {
    var (wallet, user) = await kit.NewWallet();
    return new Rig(this, wallet, user);
  }

  private protected static string Code(Result<WithdrawalPrincipal> r) => r.FailureOrDefault().Should().BeOfType<WithdrawalPiecesException>().Subject.Code;

  private protected async Task<(decimal Net, decimal Fee, int Completes, int Fees)> Ledger(Guid wallet)
  {
    var books = await kit.Books(wallet);
    return (books.Rows.Where(t => t.TransactionType == (short)TransactionType.WithdrawComplete).Sum(t => t.Amount),
      books.Rows.Where(t => t.TransactionType == (short)TransactionType.WithdrawFee).Sum(t => t.Amount),
      books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawComplete),
      books.Rows.Count(t => t.TransactionType == (short)TransactionType.WithdrawFee));
  }
}

internal sealed class ShiftedTime(TimeSpan offset) : TimeProvider
{
  public TimeSpan Offset { get; } = offset;
  public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Offset;
}

// the real leg repository, with a signal when somebody asks for the withdrawal lock (see Rig.NextLegLock)
internal sealed class LegLockProbe(bool pause, bool beforeTransaction = false)
{
  private readonly TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
  public bool BeforeTransaction { get; } = beforeTransaction;
  public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  public void Release() => gate.TrySetResult();
  public async Task Pass() { Reached.TrySetResult(); if (pause) await gate.Task; }
}

internal sealed class WatchedLegs(IWithdrawalLegRepository inner, Func<LegLockProbe?> take, Func<LegLockProbe?>? takeAtWallet = null) : IWithdrawalLegRepository
{
  public async Task<Result<WalletPrincipal?>> LockWallet(string userId)
  {
    if (takeAtWallet?.Invoke() is { } probe) await probe.Pass();
    return await inner.LockWallet(userId);
  }
  public async Task<Result<Withdrawal?>> Lock(Guid id, string? userId = null)
  {
    if (take() is { } probe) await probe.Pass();
    return await inner.Lock(id, userId);
  }
  public Task<Result<Withdrawal?>> FindByClientRequestId(Guid walletId, Guid key) => inner.FindByClientRequestId(walletId, key);
  public Task<Result<bool>> HasOpenLateSettlement(Guid walletId) => inner.HasOpenLateSettlement(walletId);
  public Task<Result<WithdrawalPrincipal>> Create(Guid walletId, WithdrawalPrincipal principal) => inner.Create(walletId, principal);
  public Task<Result<WithdrawalPrincipal>> Save(WithdrawalPrincipal principal) => inner.Save(principal);
}
