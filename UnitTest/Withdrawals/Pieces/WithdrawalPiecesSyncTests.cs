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

  // wall time can be moved anywhere (even backwards); the monotonic timestamp
  // only ever moves forward, like Stopwatch
  private sealed class MovableClock(DateTime[] now) : TimeProvider
  {
    private long mono;
    public override DateTimeOffset GetUtcNow() => new(now[0], TimeSpan.Zero);
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => mono = Math.Max(mono, now[0].Ticks);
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
    b.Should().BeEquivalentTo(a);

    await sync.Sync(WalletId0, "u", One, true);
    source.Calls.Should().Be(2);
    source.Fresh.Should().OnlyContain(f => f); // the source's own cache is never stacked under this one
  }

  [Fact]
  public async Task The_cache_lasts_sixty_seconds_by_the_clock()
  {
    var (sync, source, clock) = Make();
    await sync.Sync(WalletId0, "u", One, false);
    clock[0] = Now.AddSeconds(59);
    await sync.Sync(WalletId0, "u", One, false);
    source.Calls.Should().Be(1);
    clock[0] = Now.AddSeconds(61);
    var r = await sync.Sync(WalletId0, "u", One, false);
    source.Calls.Should().Be(2);
    r.SyncedAt.Should().Be(Now.AddSeconds(61));
  }

  [Fact]
  public async Task A_newer_read_of_one_set_is_never_undone_by_an_older_answer_for_another_set()
  {
    var (sync, source, clock) = Make();
    await sync.Sync(WalletId0, "u", ["int_A"], false); // A at Now: captured 10
    clock[0] = Now.AddSeconds(30);
    source.Behave = (ids, _) => Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(
      ids.ToDictionary(i => i, i => Fact(i, i == "int_A" ? 4m : 10m))); // a dashboard refund on A shows up
    await sync.Sync(WalletId0, "u", ["int_A", "int_B"], false);
    clock[0] = Now.AddSeconds(40);
    var back = await sync.Sync(WalletId0, "u", ["int_A"], false); // back to {A} inside the 60 s
    back.Facts["int_A"].CapturedAmount.Should().Be(4m); // the newest read, not the stale {A} answer
    back.SyncedAt.Should().Be(Now.AddSeconds(30));
  }

  [Fact]
  public async Task A_batch_finishing_late_never_overwrites_a_newer_read()
  {
    var (sync, source, clock) = Make();
    var release = new TaskCompletionSource();
    var slow = true;
    source.Behave = async (ids, _) =>
    {
      if (slow)
      {
        slow = false;
        await release.Task; // the OLD batch: started at Now, finishes last, carries the pre-refund fact
        return ids.ToDictionary(i => i, i => Fact(i, 10m));
      }
      return ids.ToDictionary(i => i, i => Fact(i, 3m)); // the newer batch sees the dashboard refund
    };
    var old = sync.Sync(WalletId0, "u", One, true);
    clock[0] = Now.AddSeconds(10);
    var newer = await sync.Sync(WalletId0, "u", One, true);
    newer.Facts["int_1"].CapturedAmount.Should().Be(3m);
    release.SetResult();
    await old;
    clock[0] = Now.AddSeconds(11);
    var served = await sync.Sync(WalletId0, "u", One, false);
    served.Facts["int_1"].CapturedAmount.Should().Be(3m);
    served.SyncedAt.Should().Be(Now.AddSeconds(10));
    source.Calls.Should().Be(2);
  }

  [Fact]
  public async Task A_failed_refresh_stops_the_old_fact_being_served_as_a_fresh_cache_hit()
  {
    var (sync, source, clock) = Make(TimeSpan.FromMilliseconds(50));
    await sync.Sync(WalletId0, "u", One, false); // verified at 0
    clock[0] = Now.AddSeconds(20);
    var good = source.Behave;
    source.Behave = async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return null!; };
    (await sync.Sync(WalletId0, "u", One, true)).Verified.Should().BeFalse(); // the forced refresh times out
    clock[0] = Now.AddSeconds(21);
    source.Behave = good;
    var again = await sync.Sync(WalletId0, "u", One, false);
    source.Calls.Should().Be(3); // not served from the old entry
    (again.Verified, again.SyncedAt).Should().Be((true, Now.AddSeconds(21)));
  }

  [Fact]
  public async Task A_slow_success_cannot_clear_the_failure_of_a_refresh_that_started_after_it()
  {
    var (sync, source, clock) = Make();
    var release = new TaskCompletionSource();
    var first = true;
    source.Behave = async (ids, _) =>
    {
      if (first)
      {
        first = false;
        await release.Task; // read A: started at Now, publishes late, pre-refund fact
        return ids.ToDictionary(i => i, i => Fact(i, 50m));
      }
      throw new InvalidOperationException("the gateway failed"); // read B
    };
    var a = sync.Sync(WalletId0, "u", One, true);
    clock[0] = Now.AddSeconds(10);
    (await sync.Sync(WalletId0, "u", One, true)).Verified.Should().BeFalse(); // B failed
    release.SetResult();
    await a;
    clock[0] = Now.AddSeconds(11);
    source.Behave = (_, _) => throw new InvalidOperationException("still down");
    var served = await sync.Sync(WalletId0, "u", One, false);
    served.Verified.Should().BeFalse(); // the old SGD 50 is not served as fresh
    served.Facts["int_1"].Verified.Should().BeFalse();
  }

  [Fact]
  public async Task A_backwards_clock_step_does_not_make_an_older_fact_win()
  {
    var (sync, source, clock) = Make();
    await sync.Sync(WalletId0, "u", One, false); // captured 10 at Now
    clock[0] = Now.AddSeconds(50); // 50 s later (monotonic and wall agree)
    await sync.Sync(WalletId0, "u", One, false);
    source.Calls.Should().Be(1); // still fresh

    clock[0] = Now.AddSeconds(-40); // the WALL clock is corrected backwards; the monotonic one never is
    source.Behave = (ids, _) => Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(ids.ToDictionary(i => i, i => Fact(i, 2m)));
    (await sync.Sync(WalletId0, "u", One, false)).Facts["int_1"].CapturedAmount.Should().Be(10m); // 50 s old: still fresh
    source.Calls.Should().Be(1);

    clock[0] = Now.AddSeconds(75); // 75 s of real time: expired, whatever the wall clock did meanwhile
    (await sync.Sync(WalletId0, "u", One, false)).Facts["int_1"].CapturedAmount.Should().Be(2m);
    source.Calls.Should().Be(2);
  }

  [Fact]
  public async Task A_caller_cancelling_mid_refresh_still_stops_the_old_fact_being_served_as_fresh()
  {
    var (sync, source, clock) = Make();
    await sync.Sync(WalletId0, "u", One, false);
    clock[0] = Now.AddSeconds(5);
    source.Behave = async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return null!; };
    using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
    var act = () => sync.Sync(WalletId0, "u", One, true, cts.Token);
    await act.Should().ThrowAsync<OperationCanceledException>();
    clock[0] = Now.AddSeconds(6);
    source.Behave = (_, _) => throw new InvalidOperationException("down");
    (await sync.Sync(WalletId0, "u", One, false)).Verified.Should().BeFalse();
  }

  [Fact]
  public async Task Facts_are_stamped_when_the_read_began_not_when_the_batch_ended()
  {
    var (sync, source, clock) = Make();
    source.Behave = (ids, _) =>
    {
      clock[0] = Now.AddSeconds(5); // the batch takes 5 s
      return Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(ids.ToDictionary(i => i, i => Fact(i, 10m)));
    };
    var r = await sync.Sync(WalletId0, "u", ["int_A", "int_B"], false);
    r.SyncedAt.Should().Be(Now);
    clock[0] = Now.AddSeconds(62);
    source.Behave = (ids, _) => Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(ids.ToDictionary(i => i, i => Fact(i, 10m)));
    await sync.Sync(WalletId0, "u", ["int_A"], false);
    source.Calls.Should().Be(2); // 62 s after the START: A is no longer fresh
  }

  [Fact]
  public async Task A_fact_only_the_source_vouches_for_carries_no_time_so_it_is_not_used()
  {
    var (sync, source, _) = Make();
    source.Behave = (_, _) => Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(
      new Dictionary<string, GatewayIntentFact> { ["int_1"] = Fact("int_1", 10m, verified: false) });
    var r = await sync.Sync(WalletId0, "u", One, false);
    (r.Verified, r.Facts.Count).Should().Be((false, 0));
    r.SyncedAt.Should().Be(Now); // the time of the attempt, nothing was read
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
  public async Task A_timeout_after_a_new_intent_still_uses_what_is_known_about_the_old_ones_with_their_own_time()
  {
    var (sync, source, clock) = Make(TimeSpan.FromMilliseconds(50));
    await sync.Sync(WalletId0, "u", ["int_1"], false); // int_1 read at Now
    clock[0] = Now.AddSeconds(40);
    source.Behave = async (_, ct) => { await Task.Delay(TimeSpan.FromSeconds(30), ct); return null!; };

    var r = await sync.Sync(WalletId0, "u", ["int_1", "int_2"], false); // a new card deposit appeared
    r.Verified.Should().BeFalse();
    r.Facts.Keys.Should().BeEquivalentTo("int_1"); // int_2 was never read
    r.Facts["int_1"].Verified.Should().BeFalse();
    r.SyncedAt.Should().Be(Now);
  }

  [Fact]
  public async Task A_partly_failed_read_keeps_the_verified_facts_and_falls_back_for_the_rest()
  {
    var (sync, source, clock) = Make();
    await sync.Sync(WalletId0, "u", ["int_1", "int_2"], false); // both verified at Now
    clock[0] = Now.AddSeconds(90);
    source.Behave = (_, _) => Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(new Dictionary<string, GatewayIntentFact>
    {
      ["int_1"] = Fact("int_1", 11m),
      ["int_2"] = Fact("int_2", 99m, verified: false),
    });
    var r = await sync.Sync(WalletId0, "u", ["int_1", "int_2"], true);
    r.Verified.Should().BeFalse();
    r.Facts["int_1"].Should().Match<GatewayIntentFact>(f => f.Verified && f.CapturedAmount == 11m);
    r.Facts["int_2"].Should().Match<GatewayIntentFact>(f => !f.Verified && f.CapturedAmount == 10m); // OUR last-known, not the source's
    r.Facts["int_1"].Verified.Should().BeTrue(); // the intent that was read stays verified
    r.SyncedAt.Should().Be(Now); // the oldest fact used
  }

  [Fact]
  public void The_quote_key_is_derived_from_the_encryption_secret_and_differs_from_it()
  {
    WithdrawalPiecesConfig Make(string secret) => new(
      Microsoft.Extensions.Options.Options.Create(new App.StartUp.Options.AppOption()),
      new Snap(new App.StartUp.Options.WithdrawalOption()),
      Microsoft.Extensions.Options.Options.Create(new App.StartUp.Options.EncryptionOption { Secret = secret }));
    var a = Make("secret-one-secret-one-secret-one!").QuoteKey;
    a.Should().HaveCount(32).And.Equal(Make("secret-one-secret-one-secret-one!").QuoteKey);
    a.Should().NotEqual(Make("secret-two-secret-two-secret-two!").QuoteKey);
    a.Should().NotEqual(System.Text.Encoding.UTF8.GetBytes("secret-one-secret-one-secret-one!"));
  }

  private sealed class Snap(App.StartUp.Options.WithdrawalOption v) : Microsoft.Extensions.Options.IOptionsSnapshot<App.StartUp.Options.WithdrawalOption>
  {
    public App.StartUp.Options.WithdrawalOption Value => v;
    public App.StartUp.Options.WithdrawalOption Get(string? name) => v;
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
