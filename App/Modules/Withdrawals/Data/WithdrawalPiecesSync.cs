using System.Security.Cryptography;
using System.Text;
using Domain.Payment;
using Domain.Withdrawal.Pieces;
using Microsoft.Extensions.Caching.Memory;

namespace App.Modules.Withdrawals.Data;

// The per-user Airwallex sync of the pieces / quote endpoints. GET only: it
// delegates to the Z2 IPaymentSyncSource (which itself caps every gateway call
// and keeps its own per-intent cache), and adds
//   - a 60 s per-user cache of a fully verified result (fresh = true bypasses it),
//   - an overall SyncTimeoutSeconds budget for the whole read,
//   - the fallback: on timeout / failure / an unread intent the LAST-KNOWN
//     facts are answered with Verified = false and the time they were read.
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

  private TimeProvider Clock => clock ?? TimeProvider.System;

  // the key names the wallet AND the exact set of intents: a new card deposit
  // changes the set and so never reuses an older answer
  private static string Key(string kind, Guid walletId, IReadOnlyCollection<string> intentIds)
  {
    var ids = string.Join('|', intentIds.Order(StringComparer.Ordinal));
    var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ids)));
    return $"pieces-sync:{kind}:{walletId}:{digest}";
  }

  public async Task<PiecesSyncResult> Sync(
    Guid walletId,
    string userId,
    IReadOnlyCollection<string> intentIds,
    bool fresh,
    CancellationToken ct = default
  )
  {
    var freshKey = Key("fresh", walletId, intentIds);
    var lastKey = Key("last", walletId, intentIds);
    if (!fresh && cache.TryGetValue(freshKey, out PiecesSyncResult? cached) && cached is { Verified: true })
      return cached;

    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
    budget.CancelAfter(config.SyncTimeout);
    try
    {
      var facts = await source.Fetch(walletId, intentIds, fresh, budget.Token);
      var verified = intentIds.All(id => facts.TryGetValue(id, out var f) && f.Verified);
      var result = new PiecesSyncResult
      {
        SyncedAt = this.Clock.GetUtcNow().UtcDateTime,
        Verified = verified,
        Facts = facts,
      };
      cache.Set(lastKey, result, LastKnownFor);
      if (verified)
        cache.Set(freshKey, result, FreshFor);
      else
        cache.Remove(freshKey);
      return result;
    }
    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      // timeout (our budget) or a failure: last-known data, never "verified"
      // type only: an exception message may quote provider text
      logger.LogWarning("Withdrawal pieces sync for wallet '{WalletId}' fell back to last-known data: {ErrorType}", walletId, e.GetType().Name);
      cache.Remove(freshKey);
      if (cache.TryGetValue(lastKey, out PiecesSyncResult? known) && known is not null)
        return new PiecesSyncResult
        {
          SyncedAt = known.SyncedAt,
          Verified = false,
          Facts = known.Facts.ToDictionary(x => x.Key, x => x.Value with { Verified = false }),
        };
      return new PiecesSyncResult
      {
        SyncedAt = this.Clock.GetUtcNow().UtcDateTime,
        Verified = false,
        Facts = new Dictionary<string, GatewayIntentFact>(),
      };
    }
  }
}
