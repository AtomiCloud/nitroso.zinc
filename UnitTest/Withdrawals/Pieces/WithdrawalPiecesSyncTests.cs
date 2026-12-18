using App.Modules.Withdrawals.Data;
using Domain.Payment;
using Domain.Withdrawal.Pieces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using static UnitTest.Withdrawals.Pieces.PieceFixtures;
using static UnitTest.Withdrawals.Pieces.PieceWorld;

namespace UnitTest.Withdrawals.Pieces;

// The per-user sync: 60 s cache, SyncTimeoutSeconds budget, last-known fallback
public class WithdrawalPiecesSyncTests
{
  private sealed class FakeSource : IPaymentSyncSource
  {
    public int Calls { get; private set; }
    public List<bool> Fresh { get; } = [];
    public Func<IReadOnlyCollection<string>, CancellationToken, Task<IReadOnlyDictionary<string, GatewayIntentFact>>> Behave { get; set; } =
      (ids, _) => Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(ids.ToDictionary(i => i, i => Fact(i, 10m)));

    public Task<IReadOnlyDictionary<string, GatewayIntentFact>> Fetch(Guid walletId, IReadOnlyCollection<string> intentIds, bool fresh, CancellationToken ct = default)
    {
      Calls++;
      Fresh.Add(fresh);
      return Behave(intentIds, ct);
    }
  }

  private static (WithdrawalPiecesSync Sync, FakeSource Source, DateTime[] Clock) Make(TimeSpan? timeout = null)
  {
    var source = new FakeSource();
    var now = new[] { Now };
    var sync = new WithdrawalPiecesSync(source, new MemoryCache(new MemoryCacheOptions()),
      new FakePiecesConfig { SyncTimeout = timeout ?? TimeSpan.FromSeconds(5) },
      NullLogger<WithdrawalPiecesSync>.Instance, new MovableClock(now));
    return (sync, source, now);
  }

  private sealed class MovableClock(DateTime[] now) : TimeProvider
  {
    public override DateTimeOffset GetUtcNow() => new(now[0], TimeSpan.Zero);
  }

  private static readonly string[] One = ["int_1"];

  [Fact]
  public async Task A_verified_read_is_cached_for_the_user_and_fresh_bypasses_it()
  {
    var (sync, source, _) = Make();
    var a = await sync.Sync(WalletId0, "u", One, false);
    var b = await sync.Sync(WalletId0, "u", One, false);
    source.Calls.Should().Be(1);
    (a.Verified, a.SyncedAt).Should().Be((true, Now));
    b.Should().BeSameAs(a);

    await sync.Sync(WalletId0, "u", One, true);
    source.Calls.Should().Be(2);
    source.Fresh.Should().Equal(false, true);
  }

  [Fact]
  public async Task A_different_set_of_intents_never_reuses_the_cached_answer()
  {
    var (sync, source, _) = Make();
    await sync.Sync(WalletId0, "u", One, false);
    var two = await sync.Sync(WalletId0, "u", ["int_1", "int_2"], false);
    source.Calls.Should().Be(2);
    two.Facts.Keys.Should().BeEquivalentTo("int_1", "int_2");
  }

  [Fact]
  public async Task Timeout_with_nothing_known_is_unverified_with_no_facts()
  {
    var (sync, source, _) = Make(TimeSpan.FromMilliseconds(50));
    source.Behave = async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return null!; };
    var r = await sync.Sync(WalletId0, "u", One, false);
    r.Verified.Should().BeFalse();
    r.Facts.Should().BeEmpty();
  }

  [Fact]
  public async Task Timeout_falls_back_to_last_known_facts_flagged_unverified_with_their_own_time()
  {
    var (sync, source, clock) = Make(TimeSpan.FromMilliseconds(50));
    await sync.Sync(WalletId0, "u", One, false); // verified at Now
    clock[0] = Now.AddMinutes(5);
    source.Behave = async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return null!; };

    var r = await sync.Sync(WalletId0, "u", One, true);
    r.Verified.Should().BeFalse();
    r.SyncedAt.Should().Be(Now); // when the data was really read
    r.Facts["int_1"].Should().Match<GatewayIntentFact>(f => !f.Verified && f.CapturedAmount == 10m);

    // and the stale verified answer is not served from the fresh cache afterwards
    source.Behave = (ids, _) => Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(ids.ToDictionary(i => i, i => Fact(i, 8m)));
    var again = await sync.Sync(WalletId0, "u", One, false);
    (again.Verified, again.Facts["int_1"].CapturedAmount).Should().Be((true, 8m));
  }

  [Fact]
  public async Task A_source_failure_falls_back_the_same_way()
  {
    var (sync, source, _) = Make();
    source.Behave = (_, _) => throw new InvalidOperationException("boom with provider text");
    var r = await sync.Sync(WalletId0, "u", One, false);
    (r.Verified, r.Facts.Count).Should().Be((false, 0));
  }

  [Fact]
  public async Task An_unverified_or_missing_intent_makes_the_result_unverified_and_uncached()
  {
    var (sync, source, _) = Make();
    source.Behave = (_, _) => Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(
      new Dictionary<string, GatewayIntentFact> { ["int_1"] = Fact("int_1", 10m, verified: false) });
    var r = await sync.Sync(WalletId0, "u", ["int_1", "int_2"], false);
    r.Verified.Should().BeFalse();
    await sync.Sync(WalletId0, "u", ["int_1", "int_2"], false);
    source.Calls.Should().Be(2); // never serve an unverified read as a cache hit
  }

  [Fact]
  public async Task The_callers_own_cancellation_is_not_swallowed()
  {
    var (sync, source, _) = Make();
    source.Behave = async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return null!; };
    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
    var act = () => sync.Sync(WalletId0, "u", One, false, cts.Token);
    await act.Should().ThrowAsync<OperationCanceledException>();
  }
}
