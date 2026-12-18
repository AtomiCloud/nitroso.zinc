using System.Security.Cryptography;
using System.Text;
using Domain.Payment;
using Domain.Withdrawal.Pieces;
using Microsoft.Extensions.Caching.Memory;

namespace App.Modules.Withdrawals.Data;

// The per-user Airwallex sync of the pieces / quote endpoints. GET only: it
// delegates to the Z2 IPaymentSyncSource (which itself caps every gateway call)
// and adds
//   - ONE 60 s per-user cache of a fully verified result (fresh = true
//     bypasses it). The source is always asked fresh = true, so its own
//     per-intent cache never makes a result older than its stamp says;
//   - an overall SyncTimeoutSeconds budget for the whole read;
//   - the fallback: on timeout / failure / an unread intent, the LAST-KNOWN
//     fact of EACH intent (kept per intent, so a new card deposit does not lose
//     what is known about the older ones) with Verified = false, stamped with
//     the time the oldest of them was really read.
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

  private record Known(GatewayIntentFact Fact, DateTime ReadAt);

  private TimeProvider Clock => clock ?? TimeProvider.System;

  // the key names the wallet AND the exact set of intents: a new card deposit
  // changes the set and so never reuses an older answer
  private static string FreshKey(Guid walletId, IReadOnlyCollection<string> intentIds)
  {
    var ids = string.Join('|', intentIds.Order(StringComparer.Ordinal));
    var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ids)));
    return $"pieces-sync:fresh:{walletId}:{digest}";
  }

  private static string KnownKey(Guid walletId, string intentId) => $"pieces-sync:known:{walletId}:{intentId}";

  public async Task<PiecesSyncResult> Sync(
    Guid walletId,
    string userId,
    IReadOnlyCollection<string> intentIds,
    bool fresh,
    CancellationToken ct = default
  )
  {
    var freshKey = FreshKey(walletId, intentIds);
    if (!fresh && cache.TryGetValue(freshKey, out PiecesSyncResult? cached) && cached is { Verified: true })
      return cached;

    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
    budget.CancelAfter(config.SyncTimeout);
    try
    {
      // fresh: always. This cache is the 60 s cache; stacking the source's own
      // would let a result stamped "now" be up to a minute older than that
      var facts = await source.Fetch(walletId, intentIds, true, budget.Token);
      var now = this.Clock.GetUtcNow().UtcDateTime;
      var result = new Dictionary<string, GatewayIntentFact>(StringComparer.Ordinal);
      var times = new List<DateTime>();
      foreach (var id in intentIds)
      {
        var known = cache.TryGetValue(KnownKey(walletId, id), out Known? k) ? k : null;
        if (facts.TryGetValue(id, out var fact) && fact.Verified)
        {
          result[id] = fact;
          times.Add(now);
          cache.Set(KnownKey(walletId, id), new Known(fact, now), LastKnownFor);
        }
        else if (known != null)
        {
          // the read failed: our own last-known fact, flagged, with ITS time
          result[id] = known.Fact with { Verified = false };
          times.Add(known.ReadAt);
        }
        else if (fact != null)
          result[id] = fact with { Verified = false };
      }
      var verified = intentIds.All(id => result.TryGetValue(id, out var f) && f.Verified);
      var synced = new PiecesSyncResult
      {
        SyncedAt = times.Count == 0 ? now : times.Min(),
        Verified = verified,
        Facts = result,
      };
      if (verified)
        cache.Set(freshKey, synced, FreshFor);
      else
        cache.Remove(freshKey);
      return synced;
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
      cache.Remove(freshKey);
      var result = new Dictionary<string, GatewayIntentFact>(StringComparer.Ordinal);
      var times = new List<DateTime>();
      foreach (var id in intentIds)
        if (cache.TryGetValue(KnownKey(walletId, id), out Known? known) && known != null)
        {
          result[id] = known.Fact with { Verified = false };
          times.Add(known.ReadAt);
        }
      return new PiecesSyncResult
      {
        SyncedAt = times.Count == 0 ? this.Clock.GetUtcNow().UtcDateTime : times.Min(),
        Verified = false,
        Facts = result,
      };
    }
  }
}
