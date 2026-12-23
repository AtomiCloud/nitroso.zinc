using System.Collections.Immutable;
using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Payment;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using UnitTest.Withdrawals.Pieces;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;
using DomainWithdrawal = Domain.Withdrawal.Withdrawal;
using DomainTx = Domain.Transaction.Transaction;

namespace UnitTest.Withdrawals;

// Shared Z6 fake-service harness (Z6b + Z6c): the REAL WithdrawalLegService, WithdrawalPiecesService,
// WithdrawalPiecesService, WithdrawalQuoter, LotEngine and TransactionGenerator.
// Only the edges are fakes: storage, gateways, per-user sync and the three
// repositories (backed by an in-memory LotState so every step can assert that
// the pieces still equal the wallet). All data is synthetic; nothing external.
// The real-Postgres twin of the headline cases lives in WithdrawalLegLiveTests.

// ---------------------------------------------------------------- harness

internal sealed class LegGateway : IRefundGateway, IPayoutGateway, IWithdrawalStorage
{
  public List<RefundRequest> RefundCalls { get; } = [];
  public List<PayoutRequest> PayoutCalls { get; } = [];
  public Func<RefundRequest, Result<RefundConfirmation>>? RefundBehavior { get; set; }
  public Func<PayoutRequest, Result<PayoutConfirmation>>? PayoutBehavior { get; set; }
  public Func<string, Task<Result<RefundStatus>>>? RefundStatusAnswer { get; set; }
  public Func<string, string?, Task<Result<PayoutStatus>>>? PayoutStatusAnswer { get; set; }
  public Func<PayoutRequest, Task<Result<PayoutConfirmation>>>? AsyncPayoutBehavior { get; set; }
  public Func<RefundRequest, Task<Result<RefundConfirmation>>>? AsyncRefundBehavior { get; set; }
  public Func<string, Task<Result<List<GatewayRefund>>>>? ListRefundsAnswer { get; set; }
  public Dictionary<string, RefundStatus> RefundStatuses { get; } = [];
  public Dictionary<string, PayoutStatus> PayoutStatuses { get; } = [];
  // refund id -> request, i.e. what the gateway really holds (idempotent by request id)
  public Dictionary<string, RefundRequest> Refunds { get; } = [];
  public int Saved { get; private set; }

  // what the gateway refund listing states for a refund: FAILED once the gateway proved it failed
  public string ListedStatus(string refundId) =>
    RefundStatuses.TryGetValue(refundId, out var s) && s.Outcome == PayoutOutcome.Failed ? "FAILED" : "ACCEPTED";
  public static string RefundId(string requestId) => $"rfd_{requestId}";
  public static string TransferId(string requestId) => $"trf_{requestId}";
  public void ConfirmFailedRefund(string refundId) => RefundStatuses[refundId] = new RefundStatus {
    Outcome = PayoutOutcome.Failed, ConfirmationNumber = refundId, AcquirerReferenceNumber = null, GatewayStatus = "FAILED",
  };

  public Task<Result<RefundConfirmation>> CreateRefund(RefundRequest request)
  {
    RefundCalls.Add(request);
    if (AsyncRefundBehavior != null) return AsyncRefundBehavior(request);
    var forced = RefundBehavior?.Invoke(request);
    if (forced != null) return Task.FromResult(forced.Value);
    Refunds[RefundId(request.RequestId)] = request;
    return Task.FromResult<Result<RefundConfirmation>>(new RefundConfirmation { Id = RefundId(request.RequestId) });
  }

  // every refund id read through GetRefundStatus (a hand-pay makes exactly one)
  public List<string> RefundLookups { get; } = [];

  // runs once the lookup is made (outside every lock): lets a test land another admin action between a hand-pay's first read and its lock
  public Func<string, Task>? AfterRefundLookup { get; set; }

  public async Task<Result<RefundStatus>> GetRefundStatus(string refundId)
  {
    RefundLookups.Add(refundId);
    var answer = await GetRefundStatusCore(refundId);
    if (AfterRefundLookup is { } hook) { AfterRefundLookup = null; await hook(refundId); }
    return answer;
  }

  private Task<Result<RefundStatus>> GetRefundStatusCore(string refundId) =>
    RefundStatusAnswer?.Invoke(refundId) ?? Task.FromResult<Result<RefundStatus>>(RefundStatuses.TryGetValue(refundId, out var s) ? s
      : new RefundStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = refundId, AcquirerReferenceNumber = null });

  public Task<Result<List<GatewayRefund>>> ListRefunds(DateTime fromUtc, DateTime toUtc) =>
    Task.FromResult<Result<List<GatewayRefund>>>(new List<GatewayRefund>());

  public Task<Result<List<GatewayRefund>>> ListRefundsByPaymentIntent(string paymentIntentId) =>
    ListRefundsAnswer?.Invoke(paymentIntentId) ?? Task.FromResult<Result<List<GatewayRefund>>>(Refunds.Where(r => r.Value.PaymentIntentId == paymentIntentId)
      .Select(r => new GatewayRefund {
        Id = r.Key, PaymentIntentId = paymentIntentId, Amount = r.Value.Amount, Outcome = PayoutOutcome.InFlight,
        AcquirerReferenceNumber = null, CreatedAt = Now, UpdatedAt = Now, RequestId = r.Value.RequestId,
      }).ToList());

  public Task<Result<PayoutConfirmation>> CreatePayout(PayoutRequest request)
  {
    PayoutCalls.Add(request);
    if (AsyncPayoutBehavior != null) return AsyncPayoutBehavior(request);
    var forced = PayoutBehavior?.Invoke(request);
    if (forced != null) return Task.FromResult(forced.Value);
    return Task.FromResult<Result<PayoutConfirmation>>(new PayoutConfirmation { Id = TransferId(request.RequestId), GatewayStatus = "PROCESSING" });
  }

  // runs once the lookup is made (outside every lock): lets a test land a gateway event between a read and a later lock
  public Func<Task>? AfterPayoutLookup { get; set; }

  public async Task<Result<PayoutStatus>> GetPayoutStatus(string requestId, string? confirmationNumber)
  {
    var answer = await (PayoutStatusAnswer?.Invoke(requestId, confirmationNumber) ?? Task.FromResult<Result<PayoutStatus>>(PayoutStatuses.TryGetValue(requestId, out var s) ? s
      : new PayoutStatus { Outcome = PayoutOutcome.InFlight, ConfirmationNumber = confirmationNumber }));
    if (AfterPayoutLookup is { } hook) { AfterPayoutLookup = null; await hook(); }
    return answer;
  }

  // Legacy absence proof: the transfers the gateway holds, by request id (an id
  // not present lists empty), and every request id / transfer id it was asked for.
  public Dictionary<string, List<GatewayPayout>> Transfers { get; } = [];
  public Func<string, Task<Result<IReadOnlyList<GatewayPayout>>>>? ListPayoutsAnswer { get; set; }
  public List<string> ListedRequestIds { get; } = [];
  public List<string> LookedUpTransferIds { get; } = [];

  public List<(string OwnerPrefix, DateTime From)> ListingScopes { get; } = [];
  public Task<Result<IReadOnlyList<GatewayPayout>>> ListPayoutsByRequestId(string requestId, string ownerPrefix, DateTime createdFromUtc)
  {
    lock (ListingScopes) ListingScopes.Add((ownerPrefix, createdFromUtc));
    lock (ListedRequestIds) ListedRequestIds.Add(requestId);
    if (ListPayoutsAnswer != null) return ListPayoutsAnswer(requestId);
    return Task.FromResult<Result<IReadOnlyList<GatewayPayout>>>(
      Transfers.TryGetValue(requestId, out var held) ? held.ToArray() : Array.Empty<GatewayPayout>());
  }

  public Task<Result<GatewayPayout?>> GetPayoutByTransferId(string transferId)
  {
    lock (LookedUpTransferIds) LookedUpTransferIds.Add(transferId);
    return Task.FromResult<Result<GatewayPayout?>>(Transfers.Values.SelectMany(x => x).FirstOrDefault(t => t.Id == transferId));
  }

  public Task<Result<string>> Save(Stream stream) { Saved++; return Task.FromResult<Result<string>>($"receipt-{Saved}"); }
  public Task<Result<string>> Get(string key) => Task.FromResult<Result<string>>($"https://synthetic.invalid/{key}");
  public Task<Result<string>> Get(string key, TimeSpan expiry) => Get(key);
}

internal sealed class LegSettings(Func<WithdrawalSettingsRecord?> read) : IWithdrawalSettingsRepository
{
  public LegSettings(WithdrawalSettingsRecord? record) : this(() => record) { }
  public Task<Result<WithdrawalSettingsPrincipal?>> GetCurrent() =>
    Task.FromResult<Result<WithdrawalSettingsPrincipal?>>(read() is not { } record ? null : new WithdrawalSettingsPrincipal {
      Id = Guid.NewGuid(), CreatedAt = Now, Record = record,
    });
  public Task<Result<WithdrawalSettingsPrincipal>> Create(WithdrawalSettingsRecord r) => throw new NotSupportedException();
}

// One synthetic wallet with in-memory persistence. Money state (lots, ledger,
// withdrawals, fragments) is snapshotted and restored when a transaction fails,
// which is the guarantee the real TransactionScope gives and the live tests prove.
internal sealed class LegWorld
{
  public const string UserId = "user-1";
  public const string Name = "TAN AH KOW";
  public const string Phone = "+65 9123 4567";
  public const string StoredPhone = "+65-91234567";

  public LotState State { get; set; } = new(WalletId0);
  public List<TransactionRecord> Ledger { get; set; } = [];
  public Dictionary<Guid, WithdrawalPrincipal> Store { get; set; } = [];
  public Dictionary<Guid, WithdrawalRefundFragment> Fragments { get; set; } = [];
  public Dictionary<Guid, PiecePayment> Payments { get; } = [];
  public LegGateway Gateway { get; } = new();
  public FakePiecesConfig Config { get; } = new();
  public FakePiecesSync Sync { get; } = new();
  public bool SyncVerified { get; set; } = true;
  // intents the gateway sync cannot read right now (timeout, outage, budget): no fact at all
  public HashSet<string> Unread { get; } = new(StringComparer.Ordinal);
  // review #3: an unresolved refund / dispute zinc did not make is recorded on this wallet
  public bool Frozen { get => Losses.Frozen; set => Losses.Frozen = value; }
  public FakeFundingLosses Losses { get; } = new();
  public decimal ExternalRefunded { get; set; }
  public string? ExternalRefundIntent { get; set; }
  public WithdrawalSettingsRecord? Settings { get; set; }
  public FeeSpec Fees { get; set; } = TwoAndHalf;
  public IWithdrawalLegService Svc { get; }
  public IWithdrawalPayoutLock? SendLock { get; set; }
  // set in the seed to pace the late-settlement gateway reads like a background tick does
  public Domain.Payment.GatewayCallPacer? Pacer { get; set; }
  public ILateSettlementWatch LateWatch => new WorldLateWatch(this);
  public IWithdrawalLegEffects? Effects { get; set; }
  public bool ThrowReads { get; set; }
  public IWithdrawalPiecesService Pieces { get; }
  private readonly SemaphoreSlim gate = new(1, 1);

  // the admin audit trail the service writes (in-memory; rolls back with the fake transaction)
  public UnitTest.Admin.RecordingAuditLog Audit { get; }
  public bool InTx { get; private set; }

  public LegWorld(Action<LegWorld>? seed = null)
  {
    Audit = new UnitTest.Admin.RecordingAuditLog(() => InTx);
    seed?.Invoke(this);
    var fees = new App.Modules.Withdrawals.FeeCalculator(new FakeFees(Fees));
    var piecesRepo = new WorldPiecesRepo(this);
    Sync.Answer = intents => new PiecesSyncResult {
      SyncedAt = Now.AddSeconds(-20), Verified = SyncVerified,
      Facts = intents.Where(i => !Unread.Contains(i)).ToDictionary(i => i, i => new GatewayIntentFact {
        IntentId = i, Status = "SUCCEEDED", Verified = SyncVerified,
        CapturedAmount = Payments.Values.Single(p => p.IntentId == i).CapturedAmount,
        Refunds = Gateway.Refunds.Where(r => r.Value.PaymentIntentId == i)
          .Select(r => new GatewayRefundFact { Amount = r.Value.Amount, Status = Gateway.ListedStatus(r.Key), Id = r.Key, RequestId = r.Value.RequestId })
          .Concat(i == ExternalRefundIntent && ExternalRefunded > 0
            ? [new GatewayRefundFact { Amount = ExternalRefunded, Status = "SUCCEEDED", Id = "rfd_manual", RequestId = null }] : []).ToArray(),
      }),
    };
    Pieces = new WithdrawalPiecesService(piecesRepo, Sync, new LegSettings(() => Settings), fees, Config, new FixedClock(Now), Losses);
    Svc = Build(fees, piecesRepo);
  }

  // a second service over the SAME world with its own send lock: the test's interleaving point
  public IWithdrawalLegService RebuildWithLock(IWithdrawalPayoutLock? sendLock)
  {
    SendLock = sendLock;
    return Build(null!, new WorldPiecesRepo(this));
  }

  private IWithdrawalLegService Build(IFeeCalculator _, WorldPiecesRepo piecesRepo)
  {
    var repo = new WorldLegRepo(this);
    return new WithdrawalLegService(repo, Pieces, piecesRepo, Sync, Config, new WorldWallet(this),
      new WorldTransactions(this), new TransactionGenerator(), new WorldManager(this), new WorldRefunds(this),
      Gateway, Gateway, Gateway, new LegSettings(() => Settings), new WorldWithdrawals(this), new FixedClock(Now), effects: Effects, payoutLock: SendLock, fundingLoss: Losses, lateWatch: new WorldLateWatch(this), pacer: Pacer, audit: Audit);
  }

  // ----- funding

  public LegWorld Card(int n, decimal amount, int ageDays = 1, string? fingerprint = null, string brand = "visa", string last4 = "4242", string method = "card")
  {
    var payment = Id(1000 + n);
    State = LotEngine.Deposit(State, Id(n), Now.AddDays(-ageDays), amount, LotSource.Card, payment).Get().State;
    Payments[payment] = new PiecePayment {
      PaymentId = payment, IntentId = $"int_{n}", Gateway = "Airwallex", Status = "SUCCEEDED",
      CapturedAmount = amount, CardBrand = brand, CardLast4 = last4, CardFingerprint = fingerprint, Method = method, Fragments = [],
    };
    return this;
  }

  // ----- single-source (contract v2.0)

  public async Task<WithdrawalSourcesView> Sources() => (await Pieces.Sources(UserId, true)).Get();

  public async Task<Result<WithdrawalQuote>> TryQuoteSource(string source, decimal amount) =>
    await Pieces.QuoteSource(UserId, source, amount, true);

  public async Task<Result<WithdrawalPrincipal>> TryCreateSource(string source, decimal amount, string? name = Name, string? phone = Phone, Guid? key = null)
  {
    var quote = await TryQuoteSource(source, amount);
    if (quote.IsFailure()) return quote.FailureOrDefault()!;
    return await Svc.Create(UserId, CreatePiecesWithdrawal.FromSource(source, amount, quote.Get().QuoteHash, name, phone, key ?? Guid.NewGuid()));
  }

  public async Task<WithdrawalPrincipal> CreateSource(string source, decimal amount, string? name = Name, string? phone = Phone)
  {
    var created = await TryCreateSource(source, amount, name, phone);
    created.IsSuccess().Should().BeTrue(created.FailureOrDefault()?.ToString());
    AssertPieces();
    return created.Get();
  }

  public LegWorld Other(int n, LotSource source, decimal amount, int ageDays = 1)
  {
    State = LotEngine.Deposit(State, Id(n), Now.AddDays(-ageDays), amount, source).Get().State;
    return this;
  }

  public LegWorld PayNow(int n, decimal amount, int ageDays = 1) => Other(n, LotSource.PayNow, amount, ageDays);

  // ----- actions

  public static IReadOnlyList<QuotePick> Picks(params (int Lot, decimal Amount)[] picks) =>
    picks.Select(p => new QuotePick(Id(p.Lot), p.Amount)).ToArray();

  public async Task<WithdrawalQuote> Quote(IReadOnlyList<QuotePick> picks) =>
    (await Pieces.Quote(UserId, picks, true)).Get();

  public async Task<Result<WithdrawalPrincipal>> TryCreate(IReadOnlyList<QuotePick> picks, string? name = Name, string? phone = Phone)
  {
    var quote = await Quote(picks);
    return await Svc.Create(UserId, new CreatePiecesWithdrawal(picks, quote.QuoteHash, name, phone, Guid.NewGuid()));
  }

  public async Task<WithdrawalPrincipal> Create(IReadOnlyList<QuotePick> picks, string? name = Name, string? phone = Phone)
  {
    var created = await TryCreate(picks, name, phone);
    created.IsSuccess().Should().BeTrue(created.FailureOrDefault()?.ToString());
    AssertPieces();
    return created.Get();
  }

  public WithdrawalPrincipal Now_(Guid id) => Store[id] with { Legs = Legs(Store[id]) };

  public async Task<WithdrawalPrincipal> Ok(Task<Result<WithdrawalPrincipal>> call)
  {
    var result = await call;
    result.IsSuccess().Should().BeTrue(result.FailureOrDefault()?.ToString());
    AssertPieces();
    return result.Get();
  }

  public async Task Settle(WithdrawalPrincipal p, int legNo)
  {
    var leg = Now_(p.Id).Legs.Single(l => l.LegNo == legNo);
    var request = leg.GetRequestId();
    if (leg.Rail == WithdrawalLegRail.Card)
      await Ok(Svc.ObserveRefund(p.Id, legNo, leg.Attempt, LegGateway.RefundId(request), PayoutOutcome.Settled, "SETTLED", "ARN-1"));
    else
      await Ok(Svc.ObservePayout(p.Id, legNo, leg.Attempt, LegGateway.TransferId(request), PayoutOutcome.Settled, "PAID"));
  }

  // ----- assertions / reads

  public void AssertPieces() =>
    LotEngine.Matches(State, State.Balance).Should().BeTrue("the pieces must always equal the wallet numbers");

  public decimal Sum(TransactionType type) => Ledger.Where(t => t.Type == type).Sum(t => t.Amount);
  public int Count(TransactionType type) => Ledger.Count(t => t.Type == type);
  public WalletLot Lot(int n) => State.Lots.Single(l => l.Id == Id(n));
  public IReadOnlyList<WithdrawalLeg> Legs(WithdrawalPrincipal p) =>
    p.Legs.Select(l => l.RefundFragmentId is Guid f && Fragments.TryGetValue(f, out var r) ? l with { Refund = r } : l).ToArray();

  public IReadOnlyList<(int Lot, decimal Usable, decimal Reserve)> Lots() =>
    State.Lots.OrderBy(l => l.Id).Select(l => (int.Parse(l.Id.ToString()[^12..]), l.Usable, l.WithdrawReserve)).ToArray();

  // ----- fakes bound to this world

  private sealed class Snapshot(LegWorld w)
  {
    private readonly LotState state = w.State;
    private readonly List<TransactionRecord> ledger = [.. w.Ledger];
    private readonly Dictionary<Guid, WithdrawalPrincipal> store = new(w.Store);
    private readonly Dictionary<Guid, WithdrawalRefundFragment> fragments = new(w.Fragments);
    private readonly List<Domain.Audit.AdminAuditEntry> audit = [.. w.Audit.Entries];
    public void Restore() { w.State = state; w.Ledger = ledger; w.Store = store; w.Fragments = fragments; w.Audit.Entries = audit; }
  }

  private sealed class WorldManager(LegWorld w) : ITransactionManager
  {
    public async Task<Result<T>> Start<T>(Func<Task<Result<T>>> func)
    {
      await w.gate.WaitAsync();
      var snapshot = new Snapshot(w);
      w.InTx = true;
      try
      {
        var result = await func();
        if (result.IsFailure()) snapshot.Restore();
        return result;
      }
      catch
      {
        snapshot.Restore();
        throw;
      }
      finally { w.InTx = false; w.gate.Release(); }
    }
  }

  private sealed class WorldWallet(LegWorld w) : IWalletRepository
  {
    private WalletPrincipal Principal => new() { Id = WalletId0, UserId = UserId, Record = w.State.Balance };
    private Result<WalletPrincipal?> Apply(Result<LotChange> change)
    {
      if (change.IsFailure()) return change.FailureOrDefault()!;
      w.State = change.Get().State;
      return Principal;
    }
    public Task<Result<WalletPrincipal?>> PrepareWithdraw(Guid id, decimal amount, WalletMutation? m) =>
      Task.FromResult(Apply(LotEngine.PrepareWithdraw(w.State, m!.Ledger.Id, m.Ledger.WithdrawalId!.Value, m.Picks!)));
    public Task<Result<WalletPrincipal?>> Withdraw(Guid id, decimal amount, WalletMutation? m) =>
      Task.FromResult(Apply(m!.Slices != null
        ? LotEngine.WithdrawSlices(w.State, m.Ledger.Id, m.Ledger.WithdrawalId!.Value, m.Slices)
        : LotEngine.Withdraw(w.State, m.Ledger.Id, m.Ledger.WithdrawalId!.Value, amount)));
    public Task<Result<WalletPrincipal?>> CancelWithdraw(Guid id, decimal amount, WalletMutation? m) =>
      Task.FromResult(Apply(m!.Slices != null
        ? m.Ledger.Type == TransactionType.WithdrawReturned && m.Slices.Sum(s => s.Amount) == amount
          ? LotEngine.ReturnWithdrawSlices(w.State, m.Ledger.Id, m.Ledger.WithdrawalId!.Value, m.Slices)
          : new InvalidOperationException("exact return requires a WithdrawReturned ledger and matching slices")
        : CancelExactly(amount, LotEngine.CancelWithdraw(w.State, m.Ledger.Id, m.Ledger.WithdrawalId!.Value))));
    // the real wallet aborts when the amount differs from what the engine restores
    private Result<LotChange> CancelExactly(decimal amount, Result<LotChange> change) =>
      change.IsFailure() || change.Get().State.Balance.WithdrawReserve == w.State.Balance.WithdrawReserve - amount ? change
        : new InvalidOperationException("cancel amount must equal the remaining reserve");
    public Task<Result<IEnumerable<WalletPrincipal>>> Search(WalletSearch search) => throw new NotSupportedException();
    public Task<Result<Wallet?>> Get(Guid id, string? userId) => throw new NotSupportedException();
    public Task<Result<Wallet?>> GetByUserId(string userId) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Deposit(Guid id, decimal amount, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> Collect(Guid id, decimal amount, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> BookStart(Guid id, decimal amount, WalletMutation? m = null) => throw new NotSupportedException();
    public Task<Result<WalletPrincipal?>> BookEnd(Guid id, decimal revert, decimal collect, WalletMutation? m = null) => throw new NotSupportedException();
  }

  private sealed class WorldTransactions(LegWorld w) : ITransactionRepository
  {
    public Task<Result<TransactionPrincipal>> Create(Guid walletId, TransactionRecord record, Guid? paymentId = null)
    {
      w.Ledger.Add(record);
      return Task.FromResult<Result<TransactionPrincipal>>(new TransactionPrincipal { Id = record.Id, CreatedAt = Now, Record = record });
    }
    public Task<Result<IEnumerable<TransactionPrincipal>>> Search(TransactionSearch search) => throw new NotSupportedException();
    public Task<Result<DomainTx?>> Get(Guid id, string? userId) => throw new NotSupportedException();
    public Task<Result<Unit?>> Delete(Guid id) => throw new NotSupportedException();
  }

  private sealed class WorldLegRepo(LegWorld w) : IWithdrawalLegRepository
  {
    public Task<Result<DomainWithdrawal?>> FindByClientRequestId(Guid walletId, Guid key) =>
      Task.FromResult<Result<DomainWithdrawal?>>(walletId == WalletId0 && w.Store.Values.FirstOrDefault(p => p.ClientRequestId == key) is { } p ? w.Read(p) : null);
    public Task<Result<bool>> HasOpenLateSettlement(Guid walletId) =>
      Task.FromResult<Result<bool>>(walletId == WalletId0 && w.Store.Values.Any(p => p.Legs.Any(l => l.LateSettlementOpen)));
    public Task<Result<WalletPrincipal?>> LockWallet(string userId) =>
      Task.FromResult<Result<WalletPrincipal?>>(userId == UserId ? new WalletPrincipal { Id = WalletId0, UserId = UserId, Record = w.State.Balance } : null);

    public Task<Result<DomainWithdrawal?>> Lock(Guid id, string? userId = null) =>
      Task.FromResult<Result<DomainWithdrawal?>>(w.Store.TryGetValue(id, out var p) && (userId == null || userId == UserId) ? w.Read(p) : null);

    public Task<Result<WithdrawalPrincipal>> Create(Guid walletId, WithdrawalPrincipal principal)
    {
      w.Store.ContainsKey(principal.Id).Should().BeFalse();
      w.Store[principal.Id] = principal;
      return Task.FromResult<Result<WithdrawalPrincipal>>(principal);
    }

    public Task<Result<WithdrawalPrincipal>> Save(WithdrawalPrincipal principal)
    {
      w.Store.ContainsKey(principal.Id).Should().BeTrue();
      w.Store[principal.Id] = principal;
      return Task.FromResult<Result<WithdrawalPrincipal>>(principal with { Legs = w.Legs(principal) });
    }
  }

  private DomainWithdrawal Read(WithdrawalPrincipal p) => new() {
    Principal = p with { Legs = Legs(p) },
    Wallet = new WalletPrincipal { Id = WalletId0, UserId = UserId, Record = State.Balance },
    User = new UserPrincipal { Id = UserId, Record = new UserRecord { Username = UserId } },
    Completer = null,
    Refunds = Fragments.Values.Where(f => f.WithdrawalId == p.Id).ToArray(),
  };

  private sealed class WorldWithdrawals(LegWorld w) : IWithdrawalRepository
  {
    public Task<Result<Guid?>> FindIdByTransferId(string transferId) => Task.FromResult<Result<Guid?>>(
      w.Store.Values.FirstOrDefault(p => p.Payout?.ConfirmationNumber == transferId
        || p.Legs.Any(l => l.Rail == WithdrawalLegRail.PayNow && l.Payout?.ConfirmationNumber == transferId))?.Id);
    public Task<Result<int>> TouchGatewayCheckedAt(Guid id, int attempt) => Task.FromResult<Result<int>>(0);
    public Task<Result<int>> MarkCardRefundEmailDue(Guid id) => Task.FromResult<Result<int>>(0);
    public Task<Result<LegacyFunding>> LegacyFunding(Guid walletId, Guid? withdrawalId) =>
      Task.FromResult<Result<LegacyFunding>>(new LegacyFunding(0m, 1_000_000m, 0m, null));
    public Task<Result<IReadOnlyList<Guid>>> OpenPayoutIds(int limit) => Task.FromResult<Result<IReadOnlyList<Guid>>>(
      w.Store.Values.Where(p => p.Status.Status == WithdrawStatus.Processing || p.Legs.Any(l => l.Rail == WithdrawalLegRail.PayNow && l.Status == WithdrawalLegStatus.Processing))
        .OrderBy(p => p.CreatedAt).Take(limit).Select(p => p.Id).ToArray());
    public Task<Result<DomainWithdrawal?>> Get(Guid id, string? userId)
    {
      if (w.ThrowReads) throw new InvalidOperationException("synthetic post-commit read failure");
      return Task.FromResult<Result<DomainWithdrawal?>>(w.Store.TryGetValue(id, out var p) ? w.Read(p) : null);
    }
    public Task<Result<IEnumerable<WithdrawalPrincipal>>> Search(WithdrawalSearch search) => throw new NotSupportedException();
    public Task<Result<WithdrawalPrincipal>> Create(Guid walletId, WithdrawalRecord record, Guid? id = null) => throw new NotSupportedException();
    public Task<Result<WithdrawalPrincipal?>> Update(string? userId, Guid id, WithdrawalRecord? record, WithdrawalStatus? status,
      WithdrawalComplete? complete, WithdrawalPayout? payout = null) => throw new NotSupportedException();
    public Task<Result<Unit?>> Delete(Guid id) => throw new NotSupportedException();
    public Task<Result<int>> ClearReconcileAttempts(Guid id, int attempt) => throw new NotSupportedException();
  }

  // the fake twin of LateSettlementWatchRepository: every attempt of the wallet whose money reached the customer
  // another way and whose refund failed (the service applies the window)
  private sealed class WorldLateWatch(LegWorld w) : ILateSettlementWatch
  {
    private IReadOnlyList<Guid> Ids() => w.Store.Keys.Where(id => w.Now_(id).Legs.Any(l => l.Attempt > 0 && l.Refund?.Status == RefundFragmentStatus.Failed
      && l.LateSettledAt == null && (l.Status is WithdrawalLegStatus.ReturnedToWallet or WithdrawalLegStatus.Cancelled
        || l.Status == WithdrawalLegStatus.Completed && l.Receipt != null))).ToArray();
    public Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIds(DateTime since, int limit) => Task.FromResult<Result<IReadOnlyList<Guid>>>(Ids().Take(limit).ToArray());
    public Task<Result<IReadOnlyList<Guid>>> RecentlyReturnedWithdrawalIdsOfWallet(Guid walletId, DateTime since, int limit) =>
      Task.FromResult<Result<IReadOnlyList<Guid>>>(walletId == WalletId0 ? Ids().Take(limit).ToArray() : []);
  }

  private sealed class WorldRefunds(LegWorld w) : IWithdrawalRefundRepository
  {
    public Task<Result<List<FundingPayment>>> ListFundingPayments(Guid walletId, DateTime since) => throw new NotSupportedException();
    public Task<Result<List<WithdrawalRefundFragment>>> ListActiveRefundsByPayment(IEnumerable<Guid> paymentIds) =>
      Task.FromResult<Result<List<WithdrawalRefundFragment>>>(w.Fragments.Values
        .Where(f => paymentIds.Contains(f.PaymentId) && f.Status != RefundFragmentStatus.Failed).ToList());
    public Task<Result<List<WithdrawalRefundFragment>>> ListByWithdrawal(Guid withdrawalId) =>
      Task.FromResult<Result<List<WithdrawalRefundFragment>>>(w.Fragments.Values.Where(f => f.WithdrawalId == withdrawalId).OrderBy(f => f.CreatedAt).ToList());
    public Task<Result<WithdrawalRefundFragment?>> GetByRequestId(string requestId) =>
      Task.FromResult<Result<WithdrawalRefundFragment?>>(w.Fragments.Values.SingleOrDefault(f => f.RequestId == requestId));
    public Task<Result<List<WithdrawalRefundFragment>>> CreateMany(IEnumerable<WithdrawalRefundFragment> fragments)
    {
      var list = fragments.ToList();
      foreach (var f in list) w.Fragments.Add(f.Id, f);
      return Task.FromResult<Result<List<WithdrawalRefundFragment>>>(list);
    }
    public Task<Result<List<WithdrawalRefundFragment>>> ListSettledMissingArn(DateTime createdOnOrAfter, IEnumerable<Guid> excludeIds, int max) => throw new NotSupportedException();
    public Task<Result<List<WithdrawalRefundFragment>>> ListByAirwallexRefundIds(IEnumerable<string> refundIds) =>
      Task.FromResult<Result<List<WithdrawalRefundFragment>>>(w.Fragments.Values.Where(f => f.AirwallexRefundId != null && refundIds.Contains(f.AirwallexRefundId)).ToList());
    public Task<Result<List<PaymentIntentOwner>>> ListPaymentIntentOwners(IEnumerable<string> intentIds) => throw new NotSupportedException();
    public Task<Result<List<WithdrawalCandidate>>> ListCandidatesByWallets(IEnumerable<Guid> walletIds) => throw new NotSupportedException();
    public Task<Result<int>> CountUnbackfillableArn(DateTime createdBefore) => throw new NotSupportedException();
    public Task<Result<WithdrawalRefundFragment?>> RecordCreateError(Guid id, string error)
    {
      if (!w.Fragments.TryGetValue(id, out var f)) return Task.FromResult<Result<WithdrawalRefundFragment?>>((WithdrawalRefundFragment?)null);
      return Task.FromResult<Result<WithdrawalRefundFragment?>>(w.Fragments[id] = f with { LastError = error });
    }
    public Task<Result<WithdrawalRefundFragment?>> RecordGatewayProgress(Guid id, string gatewayStatus, DateTime checkedAt, string? acquirerReferenceNumber)
    {
      if (!w.Fragments.TryGetValue(id, out var f) || f.Status != RefundFragmentStatus.Created) return Task.FromResult<Result<WithdrawalRefundFragment?>>((WithdrawalRefundFragment?)null);
      return Task.FromResult<Result<WithdrawalRefundFragment?>>(w.Fragments[id] = f with {
        GatewayStatus = gatewayStatus, GatewayCheckedAt = checkedAt, AcquirerReferenceNumber = acquirerReferenceNumber ?? f.AcquirerReferenceNumber });
    }
    public Task<Result<WithdrawalRefundFragment?>> Update(Guid id, RefundFragmentStatus? status, string? airwallexRefundId,
      DateTime? settledAt, string? acquirerReferenceNumber)
    {
      if (!w.Fragments.TryGetValue(id, out var f)) return Task.FromResult<Result<WithdrawalRefundFragment?>>((WithdrawalRefundFragment?)null);
      return Task.FromResult<Result<WithdrawalRefundFragment?>>(w.Fragments[id] = f with {
        Status = status ?? f.Status, AirwallexRefundId = airwallexRefundId ?? f.AirwallexRefundId,
        SettledAt = settledAt ?? f.SettledAt, AcquirerReferenceNumber = acquirerReferenceNumber ?? f.AcquirerReferenceNumber,
      });
    }
  }

  private sealed class WorldPiecesRepo(LegWorld w) : IWithdrawalPiecesRepository
  {
    public Task<Result<PiecesSnapshot?>> Load(string userId, CancellationToken ct = default) =>
      Task.FromResult<Result<PiecesSnapshot?>>(userId != UserId ? null : new PiecesSnapshot {
        WalletId = WalletId0, Lots = w.State.Lots,
        Payments = w.Payments.ToDictionary(p => p.Key, p => p.Value with {
          Fragments = w.Fragments.Values.Where(f => f.PaymentId == p.Key).ToArray(),
        }),
      });
  }
}

// review #3: the funding-loss ledger as the services see it (the real one is FundingLossRepository)
internal sealed class FakeFundingLosses : IFundingLossRepository
{
  public bool Frozen { get; set; }
  public List<FundingLossObservation> Recorded { get; } = [];
  public int FrozenReads { get; private set; }
  // null = every intent is ours
  public HashSet<string>? OurIntents { get; set; }

  public Task<Result<bool>> KnowsIntent(string paymentIntentId, CancellationToken ct = default) =>
    Task.FromResult<Result<bool>>(this.OurIntents == null || this.OurIntents.Contains(paymentIntentId));

  public Task<Result<FundingLoss>> Record(FundingLossObservation o, CancellationToken ct = default)
  {
    Recorded.Add(o);
    Frozen |= FundingLossRules.Freezes(o.Kind, o.Status);
    return Task.FromResult<Result<FundingLoss>>(new FundingLoss {
      Id = Guid.NewGuid(), Kind = o.Kind, GatewayObjectId = o.GatewayObjectId, PaymentIntentId = o.PaymentIntentId,
      Amount = o.Amount, Currency = o.Currency, Status = FundingLossRules.Normalise(o.Status), LastEventName = o.EventName,
      FirstSeenAt = o.ObservedAt, LastSeenAt = o.ObservedAt, Freezes = FundingLossRules.Freezes(o.Kind, o.Status),
    });
  }

  public Task<Result<bool>> IsWalletFrozen(Guid walletId, CancellationToken ct = default)
  {
    FrozenReads++;
    return Task.FromResult<Result<bool>>(Frozen);
  }

  public Task<Result<IReadOnlyList<FundingLoss>>> List(bool unresolvedOnly, int limit, CancellationToken ct = default) => throw new NotSupportedException();
  public Task<Result<FundingLoss?>> Resolve(Guid id, string resolverId, string note, CancellationToken ct = default) => throw new NotSupportedException();
}

// an owner paying card money out as cash (the only way a card part is marked paid the old way)
internal static class HandPayments
{
  public static readonly Domain.Withdrawal.HandPayment CashOut = new()
  {
    PaidVia = "paynow", Note = "customer card is closed", AcknowledgeCardCashOut = true, IsOwner = true,
  };
}
