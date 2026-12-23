using App.Modules.Withdrawals.Data;
using Domain.Payment;
using FluentAssertions;
using UnitTest.Common;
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
    await sync.Sync(WalletId0, "u", ["int_A", "int_B"], true);
    clock[0] = Now.AddSeconds(40);
    var back = await sync.Sync(WalletId0, "u", ["int_A"], false); // back to {A} inside the 60 s
    back.Facts["int_A"].CapturedAmount.Should().Be(4m); // the newest read, not the stale {A} answer
    back.SyncedAt.Should().Be(Now.AddSeconds(30));
  }

  [Fact]
  public async Task Reads_of_one_wallet_are_serialised_so_a_later_sequence_is_a_later_look()
  {
    var (sync, source, clock) = Make();
    var release = new TaskCompletionSource();
    var order = new List<string>();
    var first = true;
    source.Behave = async (ids, _) =>
    {
      var me = first ? "A" : "B";
      first = false;
      order.Add(me + ":start");
      if (me == "A")
        await release.Task; // A is slow
      order.Add(me + ":end");
      return ids.ToDictionary(i => i, i => Fact(i, me == "A" ? 10m : 3m));
    };
    var a = sync.Sync(WalletId0, "u", One, true);
    SpinWait.SpinUntil(() => order.Contains("A:start"), 10000).Should().BeTrue(); // A really holds the turn
    clock[0] = Now.AddSeconds(10);
    var b = sync.Sync(WalletId0, "u", One, true); // B must wait for A: it can never look BEFORE A and win
    await Task.Delay(30);
    order.Should().Equal("A:start");
    release.SetResult();
    await a;
    var rb = await b;
    order.Should().Equal("A:start", "A:end", "B:start", "B:end");
    rb.Facts["int_1"].CapturedAmount.Should().Be(3m); // the LATER look is what is kept and served
    clock[0] = Now.AddSeconds(11);
    (await sync.Sync(WalletId0, "u", One, false)).Facts["int_1"].CapturedAmount.Should().Be(3m);
  }

  [Fact]
  public async Task Waiting_for_the_wallets_turn_longer_than_the_budget_falls_back_and_marks_stale()
  {
    var (sync, source, clock) = Make(TimeSpan.FromMilliseconds(80));
    await sync.Sync(WalletId0, "u", One, false); // known, fresh
    var gate = new TaskCompletionSource();
    source.Behave = async (_, ct) => { await gate.Task; return null!; };
    var blocker = sync.Sync(WalletId0, "u", One, true); // holds the wallet's turn until it is released
    SpinWait.SpinUntil(() => source.Calls >= 2, 10000).Should().BeTrue(); // it is inside the gateway read
    clock[0] = Now.AddSeconds(5);
    var waiting = await sync.Sync(WalletId0, "u", One, true); // times out waiting for the turn
    waiting.Verified.Should().BeFalse();
    gate.SetResult();
    await blocker;
    source.Behave = (_, _) => throw new InvalidOperationException("down");
    (await sync.Sync(WalletId0, "u", One, false)).Verified.Should().BeFalse();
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
  public async Task When_the_budget_runs_out_the_intents_already_read_are_kept()
  {
    var (sync, source, _) = Make(TimeSpan.FromMilliseconds(80));
    source.Behave = async (ids, ct) =>
    {
      if (ids.Contains("int_E"))
        await Task.Delay(TimeSpan.FromSeconds(30), ct); // the second chunk never answers in time
      return ids.ToDictionary(i => i, i => Fact(i, 7m));
    };
    var r = await sync.Sync(WalletId0, "u", ["int_A", "int_B", "int_C", "int_D", "int_E"], false);
    r.Verified.Should().BeFalse();
    r.Facts.Keys.Should().BeEquivalentTo("int_A", "int_B", "int_C", "int_D"); // the first chunk of four: kept, verified
    r.Facts.Values.Should().OnlyContain(f => f.Verified && f.CapturedAmount == 7m);

    source.Behave = (ids, _) => Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(ids.ToDictionary(i => i, i => Fact(i, 1m)));
    var onlyA = await sync.Sync(WalletId0, "u", ["int_A"], false); // A is still fresh from that partial read
    (onlyA.Verified, onlyA.Facts["int_A"].CapturedAmount).Should().Be((true, 7m));
  }

  [Fact]
  public async Task A_caller_cancelling_keeps_what_was_already_read()
  {
    var (sync, source, clock) = Make();
    using var cts = new CancellationTokenSource();
    source.Behave = async (ids, ct) =>
    {
      if (ids.Contains("int_E"))
      {
        cts.Cancel(); // the caller leaves while the second chunk is in flight
        await Task.Delay(TimeSpan.FromSeconds(30), ct);
      }
      return ids.ToDictionary(i => i, i => Fact(i, 4m)); // A: a reduced room
    };
    var act = () => sync.Sync(WalletId0, "u", ["int_A", "int_B", "int_C", "int_D", "int_E"], true, cts.Token);
    await act.Should().ThrowAsync<OperationCanceledException>();
    source.Behave = (_, _) => throw new InvalidOperationException("down");
    clock[0] = Now.AddSeconds(100);
    var r = await sync.Sync(WalletId0, "u", ["int_A"], false); // refresh fails: falls back to what A reported
    (r.Verified, r.Facts["int_A"].CapturedAmount).Should().Be((false, 4m));
  }

  [Fact]
  public async Task Repeated_requests_make_progress_through_a_long_list_instead_of_rereading_its_head()
  {
    var (sync, source, clock) = Make(TimeSpan.FromSeconds(5));
    var spent = TimeSpan.Zero;
    source.Behave = (ids, _) =>
    {
      spent += TimeSpan.FromSeconds(3); // every chunk of four "takes" 3 s of the 5 s budget (fake clock, no real waiting)
      clock[0] = Now + spent;
      return Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(ids.ToDictionary(i => i, i => Fact(i, 5m)));
    };
    var all = Enumerable.Range(1, 9).Select(i => $"int_{i}").ToArray();
    var first = await sync.Sync(WalletId0, "u", all, false);
    first.Verified.Should().BeFalse(); // chunks 1 and 2 ran (0 s, 3 s), the third would start at 6 s: out of time
    first.Facts.Count.Should().Be(8);
    clock[0] = Now.AddSeconds(7);
    var second = await sync.Sync(WalletId0, "u", all, false);
    second.Verified.Should().BeTrue(); // the first eight are still fresh and skipped: the ninth got its turn
    second.Facts.Keys.Should().BeEquivalentTo(all);
  }

  [Fact]
  public async Task An_exhaustive_sync_reads_every_intent_four_at_a_time_without_an_overall_deadline()
  {
    var (sync, source, clock) = Make(TimeSpan.FromSeconds(5));
    var chunks = new List<int>();
    var spent = TimeSpan.Zero;
    source.Behave = (ids, _) =>
    {
      chunks.Add(ids.Count);
      spent += TimeSpan.FromSeconds(1); // 3 chunks x 1 s on the fake clock...
      return Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(ids.ToDictionary(i => i, i => Fact(i, 5m)));
    };
    var all = Enumerable.Range(1, 10).Select(i => $"int_{i}").ToArray();
    var r = await sync.Sync(WalletId0, "u", all, true, exhaustive: true);
    r.Verified.Should().BeTrue();
    r.Facts.Keys.Should().BeEquivalentTo(all);
    chunks.Should().Equal(4, 4, 2); // four at a time
    r.FetchedAt.Keys.Should().BeEquivalentTo(all);
    r.FetchedAt.Values.Should().OnlyContain(t => t == Now);

    // exhaustive has NO overall deadline: even when the (fake) clock runs far past SyncTimeout it reads on
    var (long1, long1Source, longClock) = Make(TimeSpan.FromSeconds(5));
    var t = TimeSpan.Zero;
    long1Source.Behave = (ids, _) =>
    {
      t += TimeSpan.FromSeconds(60);
      longClock[0] = Now + t;
      return Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(ids.ToDictionary(i => i, i => Fact(i, 5m)));
    };
    (await long1.Sync(WalletId0, "u", all, true, exhaustive: true)).Facts.Count.Should().Be(10);
    // while the same list time-boxed (customer) stops starting chunks once SyncTimeout has passed
    var (boxed, boxedSource, boxedClock) = Make(TimeSpan.FromSeconds(5));
    var b = TimeSpan.Zero;
    boxedSource.Behave = (ids, _) =>
    {
      b += TimeSpan.FromSeconds(60);
      boxedClock[0] = Now + b;
      return Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(ids.ToDictionary(i => i, i => Fact(i, 5m)));
    };
    var boxedResult = await boxed.Sync(WalletId0, "u", all, true);
    boxedResult.Verified.Should().BeFalse();
    boxedResult.Facts.Count.Should().Be(4); // only the first chunk ran
  }

  [Fact]
  public async Task An_exhaustive_sync_reuses_what_was_read_less_than_sixty_seconds_ago_and_refreshing_one_intent_spares_the_others()
  {
    var (sync, source, clock) = Make();
    string[] all = ["int_A", "int_B", "int_C"];
    await sync.Sync(WalletId0, "u", all, true, exhaustive: true); // all read at Now
    clock[0] = Now.AddSeconds(30);
    var seen = new List<string>();
    source.Behave = (ids, _) =>
    {
      seen.AddRange(ids);
      return Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(ids.ToDictionary(i => i, i => Fact(i, 9m)));
    };
    await sync.Sync(WalletId0, "u", ["int_B"], true); // a forced refresh of B only
    seen.Should().Equal("int_B");
    clock[0] = Now.AddSeconds(45);
    seen.Clear();
    var r = await sync.Sync(WalletId0, "u", all, false, exhaustive: true); // A and C are 45 s old, B is 15 s: all fresh
    seen.Should().BeEmpty();
    (r.Verified, r.FetchedAt["int_A"], r.FetchedAt["int_B"]).Should().Be((true, Now, Now.AddSeconds(30)));
  }

  [Fact]
  public async Task A_fact_skipped_as_fresh_that_ages_out_during_a_slow_batch_is_not_reported_verified()
  {
    var (sync, source, clock) = Make();
    await sync.Sync(WalletId0, "u", ["int_A"], false); // A read at Now
    clock[0] = Now.AddSeconds(59);
    source.Behave = (ids, _) =>
    {
      clock[0] = Now.AddSeconds(62); // B takes 3 s: A is now 62 s old
      return Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(ids.ToDictionary(i => i, i => Fact(i, 5m)));
    };
    var r = await sync.Sync(WalletId0, "u", ["int_A", "int_B"], false);
    r.Facts["int_B"].Verified.Should().BeTrue();
    r.Facts["int_A"].Verified.Should().BeFalse();
    r.Verified.Should().BeFalse();
  }

  [Fact]
  public async Task An_intent_the_gateway_cannot_answer_does_not_spoil_its_chunk_mates_and_is_retried_alone()
  {
    var (sync, source, clock) = Make();
    var calls = new List<string[]>();
    source.Behave = (ids, _) =>
    {
      calls.Add(ids.OrderBy(i => i).ToArray());
      // the source answers an unreadable intent as an UNVERIFIED last-known fact, never an exception
      return Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(
        ids.ToDictionary(i => i, i => Fact(i, 5m, verified: i != "int_A")));
    };
    var first = await sync.Sync(WalletId0, "u", ["int_A", "int_B", "int_C", "int_D", "int_E"], false);
    first.Verified.Should().BeFalse();
    first.Facts["int_B"].Verified.Should().BeTrue();
    first.Facts.Keys.Should().BeEquivalentTo("int_B", "int_C", "int_D", "int_E"); // the unreadable one has no usable fact
    clock[0] = Now.AddSeconds(1);
    await sync.Sync(WalletId0, "u", ["int_A", "int_B", "int_C", "int_D", "int_E"], false); // the four healthy ones are fresh: only A is retried, alone
    calls.Last().Should().Equal("int_A");
  }

  [Fact]
  public async Task Queueing_for_the_wallet_does_not_eat_the_reads_own_budget()
  {
    // VIRTUAL time (ControllableTime): the 3 s wait budget and the read's own budget only move when the test advances them
    var time = new ControllableTime();
    var source = new FakeSource();
    var sync = new WithdrawalPiecesSync(source, new MemoryCache(new MemoryCacheOptions()),
      new FakePiecesConfig { SyncTimeout = TimeSpan.FromSeconds(3) }, NullLogger<WithdrawalPiecesSync>.Instance, time);
    var release = new TaskCompletionSource();
    var first = true;
    source.Behave = async (ids, ct) =>
    {
      if (first)
      {
        first = false;
        await release.Task; // the request in front holds the turn for a while
      }
      else
        await Task.Delay(TimeSpan.FromMilliseconds(120), time, ct); // a read that needs 120 ms
      return ids.ToDictionary(i => i, i => Fact(i, 5m));
    };
    // test-owned token for both calls + both tasks: the finally can always stop and drain them, so a failed check can never
    // leave the queued read holding the (static, shared) wallet lock on a clock nobody advances
    using var cts = new CancellationTokenSource();
    Task<PiecesSyncResult>? front = null;
    Task<PiecesSyncResult>? queued = null;
    try
    {
      front = sync.Sync(WalletId0, "u", ["int_A"], true, cts.Token);
      // front in its read: its wait budget and its chunk budget are armed
      await ControllableTime.Until(() => source.Calls >= 1 && time.ArmedTimers == 2);
      queued = sync.Sync(WalletId0, "u", ["int_B"], true, cts.Token);
      await ControllableTime.Until(() => time.ArmedTimers == 3); // the queued one is waiting for the turn with its own wait budget
      time.Advance(TimeSpan.FromMilliseconds(2900)); // it has waited almost all of ITS wait budget
      release.TrySetResult();
      await front.WaitAsync(TimeSpan.FromMinutes(1));
      // the queued one now holds the turn: wait budget (still armed), its own read budget, and the 120 ms read
      await ControllableTime.Until(() => source.Calls >= 2 && time.ArmedTimers >= 3);
      time.Advance(TimeSpan.FromMilliseconds(120)); // the read ends, past the point where the shared wait budget would have run out
      var r = await queued.WaitAsync(TimeSpan.FromMinutes(1));
      r.Facts["int_B"].Verified.Should().BeTrue(); // and still got its own full read budget
    }
    finally
    {
      release.TrySetResult(); // never leaves the front request parked behind a failed assertion
      cts.Cancel(); // and stops a queued read that took the turn but waits on a clock that will not move
      foreach (var task in new[] { front, queued })
      {
        if (task is null)
          continue;
        try
        {
          await task.WaitAsync(TimeSpan.FromMinutes(1)); // bounded drain: the wallet lock is free again when this returns
        }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException) { }
      }
    }
  }

  [Fact]
  public async Task A_batch_that_outlasts_sixty_seconds_does_not_report_its_early_reads_verified()
  {
    var (sync, source, clock) = Make();
    source.Behave = (ids, _) =>
    {
      if (ids.Contains("int_B"))
        clock[0] = Now.AddSeconds(61); // the batch drags on
      return Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(ids.ToDictionary(i => i, i => Fact(i, 5m)));
    };
    var r = await sync.Sync(WalletId0, "u", ["int_A", "int_B"], true);
    r.Verified.Should().BeFalse();
    r.Facts["int_A"].Verified.Should().BeFalse();
  }

  [Fact]
  public async Task A_slow_chunk_mate_does_not_throw_away_what_its_siblings_read_for_a_customer()
  {
    var (sync, source, clock) = Make(TimeSpan.FromSeconds(5));
    source.Behave = (ids, _) =>
    {
      clock[0] = Now.AddSeconds(8); // the chunk runs past the 5 s customer budget (but is not cancelled)
      return Task.FromResult<IReadOnlyDictionary<string, GatewayIntentFact>>(ids.ToDictionary(i => i, i => Fact(i, 6m)));
    };
    var r = await sync.Sync(WalletId0, "u", ["int_A", "int_B", "int_C", "int_D"], false);
    r.Verified.Should().BeTrue();
    r.Facts.Keys.Should().BeEquivalentTo("int_A", "int_B", "int_C", "int_D");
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
    source.Calls.Should().Be(2); // int_1 is still fresh and is not re-read: only the new intent is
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
    source.Calls.Should().Be(2); // never serve an unverified read as a cache hit (one chunk per sync)
  }

  [Fact]
  public async Task A_timeout_after_a_new_intent_still_uses_what_is_known_about_the_old_ones_with_their_own_time()
  {
    var (sync, source, clock) = Make(TimeSpan.FromMilliseconds(50));
    await sync.Sync(WalletId0, "u", ["int_1"], false); // int_1 read at Now
    clock[0] = Now.AddSeconds(100);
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
