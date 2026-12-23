using CSharp_Result;
using Domain;
using Domain.Payment;
using Domain.Wallet.Lots;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;

namespace UnitTest.Withdrawals.Pieces;

internal sealed class FixedClock(DateTime now) : TimeProvider
{
  public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
}

internal sealed class FakePiecesConfig : IWithdrawalPiecesConfig
{
  public bool Enabled { get; set; } = true;
  public bool PayByHandEnabled { get; set; } = true;
  public int CardRefundMaxAgeDays { get; set; } = 180;
  public int CardRefundSafetyDays { get; set; } = 3;
  public decimal MinWithdrawalAmount { get; set; } = 1.00m;
  public TimeSpan SyncTimeout { get; set; } = TimeSpan.FromSeconds(5);
  public byte[] QuoteKey { get; set; } = PieceFixtures.Key;
}

internal sealed class FakePiecesRepo(PiecesSnapshot? snapshot, Exception? failure = null) : IWithdrawalPiecesRepository
{
  public int Loads { get; private set; }

  public Task<Result<PiecesSnapshot?>> Load(string userId, CancellationToken ct = default)
  {
    Loads++;
    return Task.FromResult<Result<PiecesSnapshot?>>(failure != null ? failure : snapshot);
  }
}

internal sealed class FakePiecesSync(PiecesSyncResult? result = null) : IWithdrawalPiecesSync
{
  public List<string[]> Calls { get; } = [];
  // round 5 (1b iii): how each read was asked for (fresh, exhaustive), so a test can prove a decision did not use cached facts
  public Action<bool, bool>? OnSync { get; set; }
  public Func<IReadOnlyCollection<string>, PiecesSyncResult>? Answer { get; set; }

  public Task<PiecesSyncResult> Sync(Guid walletId, string userId, IReadOnlyCollection<string> intentIds, bool fresh, CancellationToken ct = default, bool exhaustive = false)
  {
    Calls.Add(intentIds.ToArray());
    OnSync?.Invoke(fresh, exhaustive);
    var answer = Answer?.Invoke(intentIds) ?? result!;
    if (answer.FetchedAt.Count == 0) answer = answer with { FetchedAt = answer.Facts.Keys.ToDictionary(i => i, _ => answer.SyncedAt) };
    return Task.FromResult(answer);
  }
}

internal sealed class FakeFees(FeeSpec spec) : IFeeRepository
{
  public Task<Result<FeeChange?>> GetCurrent(FeeType type) =>
    Task.FromResult<Result<FeeChange?>>(type != FeeType.Withdrawal ? null : new FeeChange
    {
      Id = Guid.NewGuid(), Type = type, Percentage = spec.Percentage, FlatAmount = spec.FlatAmount,
      Cap = spec.Cap, EffectiveAt = Now.AddYears(-1),
    });
  public Task<Result<IEnumerable<FeeChange>>> GetUpcoming(FeeType type) => throw new NotImplementedException();
  public Task<Result<FeeChange>> Add(FeeType type, decimal percentage, decimal flatAmount, decimal? cap, DateTime? effectiveAt) => throw new NotImplementedException();
  public Task<Result<FeeChange?>> CancelUpcoming(Guid id) => throw new NotImplementedException();
}

internal static class PieceWorld
{
  public static GatewayIntentFact Fact(string intent, decimal captured, bool verified = true, params GatewayRefundFact[] refunds) =>
    new()
    {
      IntentId = intent, Status = "SUCCEEDED", CapturedAmount = captured, Verified = verified, Refunds = refunds,
    };

  public static PiecePayment Payment(int n, decimal captured, params WithdrawalRefundFragment[] fragments) =>
    new()
    {
      PaymentId = Id(1000 + n), IntentId = $"int_{n}", Gateway = "Airwallex", Status = "SUCCEEDED",
      CapturedAmount = captured, CardBrand = "visa", CardLast4 = "4242", Fragments = fragments,
    };

  public static WithdrawalRefundFragment Fragment(int paymentN, decimal amount, string requestId,
    RefundFragmentStatus status = RefundFragmentStatus.Created, string? refundId = null) =>
    new()
    {
      Id = Guid.NewGuid(), WithdrawalId = Guid.NewGuid(), PaymentId = Id(1000 + paymentN), PaymentIntentId = $"int_{paymentN}",
      AirwallexRefundId = refundId, RequestId = requestId, Amount = amount, Status = status, CreatedAt = Now, SettledAt = null,
    };

  public static PiecesSnapshot Snapshot(IEnumerable<WalletLot> lots, params PiecePayment[] payments) =>
    new() { WalletId = Wallet0, Lots = lots.ToArray(), Payments = payments.ToDictionary(p => p.PaymentId) };

  public static readonly Guid Wallet0 = WalletId0;

  public static PiecesSyncResult Synced(bool verified, params GatewayIntentFact[] facts) =>
    new() { SyncedAt = Now.AddSeconds(-20), Verified = verified, Facts = facts.ToDictionary(f => f.IntentId) };

  public static WithdrawalPiecesService Service(
    PiecesSnapshot? snapshot, FakePiecesSync sync, FakePiecesConfig? config = null,
    WithdrawalSettingsRecord? settings = null, FeeSpec? fee = null, FakePiecesRepo? repo = null) =>
    new(
      repo ?? new FakePiecesRepo(snapshot), sync, new FakeWithdrawalSettingsRepository(settings),
      new App.Modules.Withdrawals.FeeCalculator(new FakeFees(fee ?? TwoAndHalf)),
      config ?? new FakePiecesConfig(), new FixedClock(Now));
}
