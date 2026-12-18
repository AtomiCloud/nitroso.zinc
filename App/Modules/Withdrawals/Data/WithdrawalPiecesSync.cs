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
//   - an overall SyncTimeoutSeconds budget for the whole read;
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

  // a fact the gateway vouched for (Verified) and when we read it
  private record Known(GatewayIntentFact Fact, DateTime ReadAt, bool Suspect = false);

  // serialises the check-then-set of a fact
  private static readonly object Gate = new();

  private TimeProvider Clock => clock ?? TimeProvider.System;

  private static string KnownKey(Guid walletId, string intentId) => $"pieces-sync:known:{walletId}:{intentId}";

  private Known? Recall(Guid walletId, string intentId) =>
    cache.TryGetValue(KnownKey(walletId, intentId), out Known? k) ? k : null;

  // keeps the newest read: an older batch finishing late cannot overwrite it
  private void Remember(Guid walletId, string intentId, GatewayIntentFact fact, DateTime readAt)
  {
    lock (Gate)
    {
      var existing = this.Recall(walletId, intentId);
      if (existing == null || existing.ReadAt <= readAt)
        cache.Set(KnownKey(walletId, intentId), new Known(fact, readAt), LastKnownFor);
    }
  }

  // a refresh of this intent failed: keep the fact as last-known, stop serving it as fresh
  private void Suspect(Guid walletId, string intentId, DateTime startedAt)
  {
    lock (Gate)
    {
      var existing = this.Recall(walletId, intentId);
      if (existing != null && existing.ReadAt <= startedAt && !existing.Suspect)
        cache.Set(KnownKey(walletId, intentId), existing with { Suspect = true }, LastKnownFor);
    }
  }

  // the facts we hold for these intents; `isFresh` says which were just vouched
  // for (they stay Verified), the rest are last-known (flagged unverified)
  private PiecesSyncResult FromKnown(Guid walletId, IReadOnlyCollection<string> intentIds, DateTime now, Func<string, bool> isFresh)
  {
    var facts = new Dictionary<string, GatewayIntentFact>(StringComparer.Ordinal);
    var times = new List<DateTime>();
    foreach (var id in intentIds)
      if (this.Recall(walletId, id) is { } k)
      {
        facts[id] = isFresh(id) ? k.Fact : k.Fact with { Verified = false };
        times.Add(k.ReadAt);
      }
    return new PiecesSyncResult
    {
      SyncedAt = times.Count == 0 ? now : times.Min(),
      Verified = intentIds.All(id => isFresh(id) && facts.ContainsKey(id)),
      Facts = facts,
    };
  }

  public async Task<PiecesSyncResult> Sync(
    Guid walletId,
    string userId,
    IReadOnlyCollection<string> intentIds,
    bool fresh,
    CancellationToken ct = default
  )
  {
    var start = this.Clock.GetUtcNow().UtcDateTime;
    if (
      !fresh
      && intentIds.All(id => this.Recall(walletId, id) is { Suspect: false } k && start - k.ReadAt < FreshFor && start >= k.ReadAt)
    )
      return this.FromKnown(walletId, intentIds, start, _ => true);

    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
    budget.CancelAfter(config.SyncTimeout);
    try
    {
      var facts = await source.Fetch(walletId, intentIds, true, budget.Token);
      var now = this.Clock.GetUtcNow().UtcDateTime;
      foreach (var id in intentIds)
        if (facts.TryGetValue(id, out var fact) && fact.Verified)
          this.Remember(walletId, id, fact, start); // when the read began, not when it ended
        else
          this.Suspect(walletId, id, start);
      // every intent we hold a fact for: just read (verified) or last-known (flagged)
      return this.FromKnown(walletId, intentIds, now, id => facts.TryGetValue(id, out var f) && f.Verified && this.Recall(walletId, id) is { Suspect: false } k && k.ReadAt >= start);
    }
    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      // timeout (our budget) or a failure: last-known data, never "verified".
      // type only: an exception message may quote provider text
      logger.LogWarning(
        "Withdrawal pieces sync for wallet '{WalletId}' fell back to last-known data: {ErrorType}",
        walletId,
        e.GetType().Name
      );
      foreach (var id in intentIds)
        this.Suspect(walletId, id, start);
      return this.FromKnown(walletId, intentIds, this.Clock.GetUtcNow().UtcDateTime, _ => false);
    }
  }
}
