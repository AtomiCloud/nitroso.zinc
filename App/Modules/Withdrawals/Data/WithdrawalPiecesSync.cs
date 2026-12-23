using System.Collections.Concurrent;
using Domain.Payment;
using Domain.Withdrawal.Pieces;
using Microsoft.Extensions.Caching.Memory;

namespace App.Modules.Withdrawals.Data;

// The per-user Airwallex sync of the pieces / quote endpoints. GET only: it
// delegates to the Z2 IPaymentSyncSource (which itself caps every gateway call)
// and adds
//   - a 60 s cache. It is kept PER INTENT, newest read wins: a result is served
//     from it only when every requested intent was read verified less than 60 s
//     ago (fresh = true bypasses it). Per intent, so a refresh of one set of
//     intents can never be undone by an older answer for another set;
//   - a SyncTimeoutSeconds budget for waiting for the wallet's turn and the
//     same again for the read itself;
//   - the fallback: on timeout / failure / an unread intent, the LAST-KNOWN
//     fact of each intent (never one the source alone vouches for, since only
//     our own record carries its read time) with Verified = false, stamped with
//     the time the OLDEST fact used was really read. An intent never read has
//     no fact at all.
// A fact is stamped with the time its read STARTED (it is at least that fresh,
// never fresher), and a read never overwrites a newer fact, so batches that
// finish out of order cannot resurrect an older answer. A failed refresh marks
// what it was meant to refresh as suspect: still usable as last-known, never a
// cache hit again until a successful read.
// The source is always asked fresh = true: stacking its own cache under this
// one would let a result be older than the time it is stamped with.
// Never throws, except when the caller itself cancels.
public class WithdrawalPiecesSync(
  IPaymentSyncSource source,
  IMemoryCache cache,
  IWithdrawalPiecesConfig config,
  ILogger<WithdrawalPiecesSync> logger,
  TimeProvider? clock = null
) : IWithdrawalPiecesSync
{
  public static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan LastKnownFor = TimeSpan.FromHours(24);

  // A fact the gateway vouched for (Verified) and when its read STARTED.
  // FailedSeq: the start of the latest refresh of this intent that FAILED. A fact
  // is vouched for only if no refresh that started after it has failed: then it
  // may be stale, so it is last-known (never fresh) until a newer read succeeds.
  // The failure is kept apart from the fact so it counts even when it happens
  // before the fact is published (a slower earlier read finishing afterwards).
  // Order is decided by a process-wide sequence taken when a read STARTS, never
  // by the wall clock (which may step backwards); the wall clock only ages a fact.
  // Age is measured on the monotonic clock (TimeProvider.GetTimestamp), so a wall
  // clock correction can neither extend nor shorten a fact's 60 s; ReadAt (wall
  // time) is only what the answer reports as syncedAt.
  private record Known(GatewayIntentFact Fact, DateTime ReadAt, long Stamp, long Seq, long? FailedSeq = null)
  {
    public bool Vouched => this.FailedSeq is not { } f || f <= this.Seq;
  }

  private static long sequence;

  // serialises every check-then-set
  private static readonly object Gate = new();

  private TimeProvider Clock => clock ?? TimeProvider.System;

  private static string KnownKey(Guid walletId, string intentId) => $"pieces-sync:known:{walletId}:{intentId}";

  private static string AttemptKey(Guid walletId, string intentId) => $"pieces-sync:attempt:{walletId}:{intentId}";

  private static string FailedKey(Guid walletId, string intentId) => $"pieces-sync:failed:{walletId}:{intentId}";

  private TimeSpan? Age(long from, long to) => this.Clock.GetElapsedTime(from, to);

  // ONE consistent look at what is known: decisions and the answer are made
  // from this snapshot, never from separate re-reads of the cache
  private Dictionary<string, Known> Snapshot(Guid walletId, IReadOnlyCollection<string> intentIds)
  {
    var snap = new Dictionary<string, Known>(StringComparer.Ordinal);
    lock (Gate)
      foreach (var id in intentIds)
        if (cache.TryGetValue(KnownKey(walletId, id), out Known? k) && k != null)
          snap[id] = cache.TryGetValue(FailedKey(walletId, id), out long failed) ? k with { FailedSeq = failed } : k;
    return snap;
  }

  // keeps the newest read: an older batch finishing late cannot overwrite it
  private void Remember(Guid walletId, string intentId, GatewayIntentFact fact, DateTime readAt, long stamp, long seq)
  {
    lock (Gate)
    {
      cache.TryGetValue(KnownKey(walletId, intentId), out Known? existing);
      if (existing == null || existing.Seq <= seq)
        cache.Set(KnownKey(walletId, intentId), new Known(fact, readAt, stamp, seq), LastKnownFor);
    }
  }

  // a refresh of this intent with sequence `seq` failed
  private void Fail(Guid walletId, string intentId, long seq)
  {
    lock (Gate)
    {
      var latest = cache.TryGetValue(FailedKey(walletId, intentId), out long f) && f > seq ? f : seq;
      cache.Set(FailedKey(walletId, intentId), latest, LastKnownFor);
    }
  }

  // The facts we hold for these intents, from one snapshot. `justRead` says
  // which intents a read just vouched for; everything else (and any fact with a
  // later failed refresh) is last-known and flagged unverified.
  private static PiecesSyncResult Assemble(
    Dictionary<string, Known> snap,
    IReadOnlyCollection<string> intentIds,
    DateTime now,
    Func<string, bool> justRead
  )
  {
    var facts = new Dictionary<string, GatewayIntentFact>(StringComparer.Ordinal);
    var times = new List<DateTime>();
    var verified = true;
    foreach (var id in intentIds)
    {
      if (!snap.TryGetValue(id, out var k))
      {
        verified = false;
        continue;
      }
      var ok = justRead(id) && k.Vouched;
      facts[id] = ok ? k.Fact : k.Fact with { Verified = false };
      verified &= ok;
      times.Add(k.ReadAt);
    }
    return new PiecesSyncResult
    {
      SyncedAt = times.Count == 0 ? now : times.Min(),
      Verified = verified,
      Facts = facts,
      FetchedAt = snap.Where(kv => facts.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value.ReadAt, StringComparer.Ordinal),
    };
  }

  // reads of one wallet go through the gateway ONE AT A TIME, so the order in
  // which their sequence numbers are taken IS the order the gateway was
  // observed in (a later sequence is a later look, never an older one)
  private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> ReadLocks = new();

  // intents read in parallel per source call, and the multiple of SyncTimeout
  // one such call may take at most (an intent is up to three sequential gateway calls)
  private const int ReadConcurrency = 4;
  private const int ChunkBackstop = 4;

  public async Task<PiecesSyncResult> Sync(
    Guid walletId,
    string userId,
    IReadOnlyCollection<string> intentIds,
    bool fresh,
    CancellationToken ct = default,
    bool exhaustive = false
  )
  {
    if (!fresh && this.TryServeFresh(walletId, intentIds) is { } hit)
      return hit;

    // Waiting for the wallet's turn has a budget of its own, and the read gets
    // a full one once it has the turn: queueing behind another request can never
    // leave a request with only a few milliseconds to read (and so never makes
    // the intents it reaches look like they failed)
    using var waitDeadline = new CancellationTokenSource(config.SyncTimeout, this.Clock);
    using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, waitDeadline.Token);
    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var readLock = ReadLocks.GetOrAdd(walletId, _ => new SemaphoreSlim(1, 1));
    var held = false;
    long seq = 0;
    try
    {
      await readLock.WaitAsync(waiting.Token);
      held = true;
      // somebody may have refreshed while we waited for our turn
      if (!fresh && this.TryServeFresh(walletId, intentIds) is { } meanwhile)
        return meanwhile;

      var start = this.Clock.GetUtcNow().UtcDateTime;
      var stamp = this.Clock.GetTimestamp();
      seq = Interlocked.Increment(ref sequence);
      // One intent at a time (the source serialises per wallet anyway), each on
      // its own and REMEMBERED the moment it is read: when the budget runs out or
      // the caller leaves, the intents already read are kept, not thrown away.
      // Oldest knowledge first (never-read, then least recently read), and a
      // non-forced sync skips what is still fresh: repeated requests therefore
      // always make progress through a long list instead of re-reading its head.
      var before = this.Snapshot(walletId, intentIds);
      var stillFresh = fresh
        ? new HashSet<string>()
        : intentIds.Where(id => before.TryGetValue(id, out var k) && k.Vouched && this.Age(k.Stamp, stamp) is { } age && age >= TimeSpan.Zero && age < FreshFor).ToHashSet();
      // least recently ATTEMPTED first (a failed attempt counts): an intent that
      // keeps timing out cannot starve the ones behind it
      var order = intentIds
        .Where(id => !stillFresh.Contains(id))
        .OrderBy(id => cache.TryGetValue(AttemptKey(walletId, id), out long at) ? at : 0L)
        .ThenBy(id => before.TryGetValue(id, out var k) ? k.Stamp : long.MinValue)
        .ToArray();
      var facts = new Dictionary<string, GatewayIntentFact>(StringComparer.Ordinal);
      // Four intents at a time: the source reads the intents of ONE call in
      // parallel (its own gate of 4, each gateway call under its own 5 s timeout,
      // an unreadable intent comes back unverified, never as an exception). The
      // chunk's own deadline is only a backstop for a source that hangs outright.
      // Customer reads are time-boxed SOFTLY: once SyncTimeout has passed no NEW
      // chunk is started, but one already in flight is allowed to finish (to its
      // backstop) so a slow sibling cannot throw away what its chunk-mates read.
      // An exhaustive (approve) read has no overall deadline at all.
      var startedAt = this.Clock.GetTimestamp();
      foreach (var chunk in order.Chunk(ReadConcurrency))
      {
        if (!exhaustive && this.Clock.GetElapsedTime(startedAt, this.Clock.GetTimestamp()) >= config.SyncTimeout)
          break; // out of time: the rest is not read, the next request carries on
        foreach (var id in chunk)
          cache.Set(AttemptKey(walletId, id), Interlocked.Increment(ref sequence), LastKnownFor);
        using var chunkDeadline = new CancellationTokenSource(config.SyncTimeout * (exhaustive ? ChunkBackstop : 2), this.Clock);
        using var chunkBudget = CancellationTokenSource.CreateLinkedTokenSource(budget.Token, chunkDeadline.Token);
        try
        {
          var got = await source.Fetch(walletId, chunk, true, chunkBudget.Token);
          foreach (var id in chunk)
            if (got.TryGetValue(id, out var f))
            {
              facts[id] = f;
              if (f.Verified)
                this.Remember(walletId, id, f, start, stamp, seq); // when the read began, not when it ended
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
          logger.LogWarning("Withdrawal pieces sync could not read intents of wallet '{WalletId}': {ErrorType}", walletId, e.GetType().Name);
          if (!exhaustive)
            break; // a customer read that hit its backstop gives up on the rest
        }
      }
      var now = this.Clock.GetUtcNow().UtcDateTime;
      foreach (var id in order)
        if (!(facts.TryGetValue(id, out var fact) && fact.Verified))
          this.Fail(walletId, id, seq);
      ct.ThrowIfCancellationRequested(); // the caller gave up: what was read is kept, nothing is answered
      // every intent we hold a fact for: just read (verified) or last-known (flagged)
      return Assemble(
        this.Snapshot(walletId, intentIds),
        intentIds,
        now,
        id =>
          // what this batch read is as old as the batch's START: a batch that outlasts
          // the 60 s (SyncTimeoutSeconds can be set up to 60) must not report it verified
          (facts.TryGetValue(id, out var f) && f.Verified && this.Age(stamp, this.Clock.GetTimestamp()) is { } batchAge && batchAge >= TimeSpan.Zero && batchAge < FreshFor)
          // a fact skipped as fresh must STILL be fresh now: a slow batch can age it out
          || (stillFresh.Contains(id) && before.TryGetValue(id, out var kept) && this.Age(kept.Stamp, this.Clock.GetTimestamp()) is { } age && age >= TimeSpan.Zero && age < FreshFor)
      );
    }
    catch (Exception e) when (e is OperationCanceledException && ct.IsCancellationRequested)
    {
      // the caller gave up: nothing is answered, but a refresh that did not
      // complete means these facts may be stale: they stop being fresh
      this.FailAll(walletId, intentIds, seq);
      throw;
    }
    catch (Exception e)
    {
      // timeout (our budget) or a failure: last-known data, never "verified".
      // type only: an exception message may quote provider text
      logger.LogWarning(
        "Withdrawal pieces sync for wallet '{WalletId}' fell back to last-known data: {ErrorType}",
        walletId,
        e.GetType().Name
      );
      this.FailAll(walletId, intentIds, seq);
      return Assemble(this.Snapshot(walletId, intentIds), intentIds, this.Clock.GetUtcNow().UtcDateTime, _ => false);
    }
    finally
    {
      if (held)
        readLock.Release();
    }
  }

  // seq 0 = the read never started (e.g. waiting for its turn timed out): the
  // failure then takes the next number, which is later than every read finished so far
  private void FailAll(Guid walletId, IReadOnlyCollection<string> intentIds, long seq)
  {
    var at = seq != 0 ? seq : Interlocked.Increment(ref sequence);
    foreach (var id in intentIds)
      this.Fail(walletId, id, at);
  }

  private PiecesSyncResult? TryServeFresh(Guid walletId, IReadOnlyCollection<string> intentIds)
  {
    var snap = this.Snapshot(walletId, intentIds);
    // sampled AFTER the snapshot (which may have waited for the lock)
    var now = this.Clock.GetUtcNow().UtcDateTime;
    var stamp = this.Clock.GetTimestamp();
    return intentIds.All(id => snap.TryGetValue(id, out var k) && k.Vouched && this.Age(k.Stamp, stamp) is { } age && age >= TimeSpan.Zero && age < FreshFor)
      ? Assemble(snap, intentIds, now, _ => true)
      : null;
  }
}
