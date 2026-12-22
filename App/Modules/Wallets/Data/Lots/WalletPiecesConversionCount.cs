using System.Data;
using System.Text.RegularExpressions;
using App.StartUp.Database;
using Domain.Wallet.Lots;
using Microsoft.EntityFrameworkCore;

namespace App.Modules.Wallets.Data.Lots;

public record ConversionBucket
{
  public int Wallets { get; init; }
  public int WalletsWithMoney { get; init; }
  public decimal Money { get; init; }

  public ConversionBucket Add(decimal money) => this with
  {
    Wallets = this.Wallets + 1, WalletsWithMoney = this.WalletsWithMoney + (money != 0 ? 1 : 0), Money = this.Money + money,
  };
}

public record ConversionSide
{
  public ConversionBucket Convertible { get; init; } = new();
  public ConversionBucket Refused { get; init; } = new();
  public SortedDictionary<string, ConversionBucket> RefusedByReason { get; init; } = new(StringComparer.Ordinal);
}

public record WalletPiecesConversionReport
{
  public int Wallets { get; init; }
  public ConversionBucket AlreadyHasLots { get; init; } = new();
  // the replay of an earlier release (by default the previous one: no proof pass) and the replay as it is now
  public ConversionSide Before { get; init; } = new();
  public ConversionSide After { get; init; } = new();
  public ConversionBucket NewlyConvertible { get; init; } = new();
  // must stay empty: a new rule never refuses a wallet the previous replay accepted
  public ConversionBucket NewlyRefused { get; init; } = new();
  // must stay empty: wallets the earlier replay accepts whose lots, movements or links are now different
  public ConversionBucket AcceptedDiffers { get; init; } = new();
  // now: wallets that convert thanks to an interchangeable (FIFO), outcome-linked or twins match, or to
  // the proof pass (ProvenBy: by which of its rules; a wallet can use several)
  public ConversionBucket ConvertibleViaInterchangeable { get; init; } = new();
  public ConversionBucket ConvertibleViaOutcome { get; init; } = new();
  public ConversionBucket ConvertibleViaIdentical { get; init; } = new();
  public ConversionBucket ConvertibleViaProofs { get; init; } = new();
  public SortedDictionary<string, ConversionBucket> ProvenBy { get; init; } = new(StringComparer.Ordinal);
  // newly convertible wallets a money operation already marked PiecesBroken (they need the backfill's
  // ReactivateBroken), and those with a withdrawal not final yet (ReactivateBroken waits for it)
  public ConversionBucket NewlyConvertibleBroken { get; init; } = new();
  public ConversionBucket NewlyConvertibleOpenWithdrawal { get; init; } = new();
  // must stay empty: newly convertible wallets whose lots, movements or links change when every twin
  // match takes the NEWEST candidate instead of the oldest (the twins rule claims the choice is moot)
  public ConversionBucket TwinChoiceDiffers { get; init; } = new();
  // now: refused-for-lineage wallets grouped by the shape of their first ambiguous row (counts and
  // enum words only), to see whether any remaining group could be settled safely
  public SortedDictionary<string, ConversionBucket> RefusedShapes { get; init; } = new(StringComparer.Ordinal);
  // the previous replay's refused-for-lineage shapes, and how many of each the replay now converts
  public SortedDictionary<string, ShapeOutcome> ShapesBefore { get; init; } = new(StringComparer.Ordinal);
}

public record ShapeOutcome
{
  public ConversionBucket Refused { get; init; } = new();
  public ConversionBucket NowConvertible { get; init; } = new();
}

// How many wallets the pieces backfill would activate with an earlier release's replay (before) and with
// this one (after).
// READ-ONLY by construction: every page runs in its own REPEATABLE READ transaction that first sets
// itself READ ONLY (any write would fail in PostgreSQL) and is always rolled back. Nothing tracked,
// nothing saved. Prints counts and money totals only: no ids, names or ledger text (reasons are the
// replay's fixed issue texts with every number and id masked).
public class WalletPiecesConversionCount(MainDbContext db)
{
  private static readonly Regex Masked = new(@"[0-9a-fA-F]{8}-[0-9a-fA-F-]{27}|\d+(\.\d+)?", RegexOptions.CultureInvariant);

  // replayAll: also replay the wallets that already have pieces, from their ledger, as if they had none
  // (only to compare the two replays over every wallet; such a wallet's real pieces are never touched)
  // earlier: which release's rules the "before" column replays with
  public async Task<WalletPiecesConversionReport> Run(int pageSize = 200, Action<string>? progress = null, CancellationToken ct = default,
    bool replayAll = false, ReplayRules earlier = ReplayRules.Twins)
  {
    db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
    var report = new WalletPiecesConversionReport();
    var ids = await ReadOnly(() => db.Wallets.OrderBy(w => w.Id).Select(w => w.Id).ToArrayAsync(ct), ct);
    report = report with { Wallets = ids.Length };
    for (var page = 0; page * pageSize < ids.Length; page++)
    {
      var slice = ids.Skip(page * pageSize).Take(pageSize).ToArray();
      report = await ReadOnly(async () =>
      {
        var wallets = await db.Wallets.Where(w => slice.Contains(w.Id)).ToDictionaryAsync(w => w.Id, ct);
        var lotted = (await db.WalletLots.Where(l => slice.Contains(l.WalletId)).Select(l => l.WalletId).Distinct().ToArrayAsync(ct)).ToHashSet();
        var withLots = replayAll ? [] : lotted;
        var inputs = await WalletPiecesReplay.Fetch(db, slice.Where(i => !withLots.Contains(i)).ToArray(), ct);
        var r = report;
        foreach (var id in slice)
        {
          // a copy is static; on a live database a wallet deleted since the id list is skipped
          if (!wallets.TryGetValue(id, out var wallet)) continue;
          var money = wallet.Usable + wallet.BookingReserve + wallet.WithdrawReserve;
          if (withLots.Contains(id))
          {
            r = r with { AlreadyHasLots = r.AlreadyHasLots.Add(money) };
            continue;
          }
          var input = inputs[id];
          // Build writes the inferred withdrawal identity onto the fetched rows: restore it between runs
          var original = input.Dated.Select(t => t.WithdrawalId).ToArray();
          void Restore() { for (var i = 0; i < original.Length; i++) input.Dated[i].WithdrawalId = original[i]; }
          var beforeLoaded = WalletPiecesReplay.Build(input, earlier);
          var before = Classify(beforeLoaded, wallet);
          Restore();
          var afterLoaded = WalletPiecesReplay.Build(input);
          var after = Classify(afterLoaded, wallet);
          r = r with { Before = Count(r.Before, before, money), After = Count(r.After, after, money) };
          if (before != null && after == null)
          {
            r = r with { NewlyConvertible = r.NewlyConvertible.Add(money) };
            // only a wallet without pieces can be (re)activated by the backfill
            if (wallet.PiecesBroken && !lotted.Contains(id)) r = r with { NewlyConvertibleBroken = r.NewlyConvertibleBroken.Add(money) };
            if (!lotted.Contains(id) && (wallet.WithdrawReserve != 0
                || input.Withdrawals.Any(w => !WalletPiecesBackfill.FinalWithdrawalStatuses.Contains(w.Status))))
              r = r with { NewlyConvertibleOpenWithdrawal = r.NewlyConvertibleOpenWithdrawal.Add(money) };
            Restore();
            var newest = WalletPiecesReplay.Build(input, twinsNewestFirst: true);
            // what is persisted only: the live hydrator always takes the OLDEST twin, so the newest-first
            // replay is never read back that way (CanActivate's HydrationAgrees covers the real choice)
            if (Classify(newest, wallet, hydration: false) != null || !SamePersisted(afterLoaded.Replay, newest.Replay))
              r = r with { TwinChoiceDiffers = r.TwinChoiceDiffers.Add(money) };
          }
          if (before == null && after != null) r = r with { NewlyRefused = r.NewlyRefused.Add(money) };
          if (before == null && !SamePersisted(beforeLoaded.Replay, afterLoaded.Replay)) r = r with { AcceptedDiffers = r.AcceptedDiffers.Add(money) };
          if (after == null && afterLoaded.Replay.Issues.Any(i => i.Reason == LedgerReplay.InterchangeableReason))
            r = r with { ConvertibleViaInterchangeable = r.ConvertibleViaInterchangeable.Add(money) };
          else if (after == null && afterLoaded.Replay.Issues.Any(i => i.Reason == LedgerReplay.OutcomeReason))
            r = r with { ConvertibleViaOutcome = r.ConvertibleViaOutcome.Add(money) };
          if (after == null && afterLoaded.Replay.Issues.Any(i => i.Reason == LedgerReplay.IdenticalReason))
            r = r with { ConvertibleViaIdentical = r.ConvertibleViaIdentical.Add(money) };
          if (after == null && afterLoaded.Replay.Proven)
          {
            var by = new SortedDictionary<string, ConversionBucket>(r.ProvenBy, StringComparer.Ordinal);
            foreach (var reason in afterLoaded.Replay.Issues.Select(i => i.Reason).Distinct().Where(LedgerReplay.ProofReasons.Contains))
              by[reason] = (by.TryGetValue(reason, out var b) ? b : new ConversionBucket()).Add(money);
            r = r with { ConvertibleViaProofs = r.ConvertibleViaProofs.Add(money), ProvenBy = by };
          }
          if (after != null && ShapeOf(afterLoaded) is { } shape)
          {
            var shapes = new SortedDictionary<string, ConversionBucket>(r.RefusedShapes, StringComparer.Ordinal);
            shapes[shape] = (shapes.TryGetValue(shape, out var b) ? b : new ConversionBucket()).Add(money);
            r = r with { RefusedShapes = shapes };
          }
          if (before != null && ShapeOf(beforeLoaded) is { } was)
          {
            var shapes = new SortedDictionary<string, ShapeOutcome>(r.ShapesBefore, StringComparer.Ordinal);
            var o = shapes.TryGetValue(was, out var known) ? known : new ShapeOutcome();
            shapes[was] = o with
            {
              Refused = o.Refused.Add(money), NowConvertible = after == null ? o.NowConvertible.Add(money) : o.NowConvertible,
            };
            r = r with { ShapesBefore = shapes };
          }
        }
        return r;
      }, ct);
      progress?.Invoke($"page {page + 1}: {Math.Min((page + 1) * pageSize, ids.Length)}/{ids.Length} wallets");
    }
    return report;
  }

  private static string? ShapeOf(LoadedPiecesReplay loaded) =>
    loaded.Replay.Issues.FirstOrDefault(i => i.Reason.StartsWith(LedgerReplay.ShapePrefix, StringComparison.Ordinal)) is { } shape
      ? shape.Reason[LedgerReplay.ShapePrefix.Length..] : null;

  // what an activation persists: the lots, their movements and the lineage links
  internal static bool SamePersisted(ReplayReport a, ReplayReport b) =>
    a.Succeeded == b.Succeeded && a.State.Lots.SequenceEqual(b.State.Lots)
    && a.Movements.SequenceEqual(b.Movements) && a.Links.SequenceEqual(b.Links);

  // null = the backfill would activate this wallet; otherwise why it is refused (masked, no data)
  internal static string? Classify(LoadedPiecesReplay loaded, WalletData wallet, bool hydration = true)
  {
    static string Clean(string reason) => Masked.Replace(reason.Split(';')[0], "#");
    if (loaded.MetadataIssues.Count > 0) return "metadata: " + Clean(loaded.MetadataIssues[0].Reason);
    if (!loaded.Replay.Succeeded) return "replay failed: " + Clean(loaded.Replay.Issues.LastOrDefault()?.Reason ?? "unknown");
    var blocking = loaded.Replay.Issues.FirstOrDefault(LedgerReplay.Refuses);
    if (blocking != null) return "lineage: " + Clean(blocking.Reason);
    if (hydration && !WalletPiecesReplay.HydrationAgrees(loaded)) return "lineage: read back differently by the live hydrator";
    var state = loaded.Replay.State.Balance;
    if (LotEngine.Matches(loaded.Replay.State, wallet.ToRecord())) return null;
    var parts = new List<string>();
    if (state.Usable != wallet.Usable) parts.Add("usable");
    if (state.BookingReserve != wallet.BookingReserve) parts.Add("in bookings");
    if (state.WithdrawReserve != wallet.WithdrawReserve) parts.Add("held");
    return "mismatch: " + (parts.Count == 0 ? "pieces" : string.Join(" + ", parts));
  }

  private static ConversionSide Count(ConversionSide side, string? refused, decimal money)
  {
    if (refused == null) return side with { Convertible = side.Convertible.Add(money) };
    var reasons = new SortedDictionary<string, ConversionBucket>(side.RefusedByReason, StringComparer.Ordinal);
    reasons[refused] = (reasons.TryGetValue(refused, out var b) ? b : new ConversionBucket()).Add(money);
    return side with { Refused = side.Refused.Add(money), RefusedByReason = reasons };
  }

  private async Task<T> ReadOnly<T>(Func<Task<T>> body, CancellationToken ct)
  {
    await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
    await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
    try
    {
      return await body();
    }
    finally
    {
      await tx.RollbackAsync(CancellationToken.None);
      db.ChangeTracker.Clear();
    }
  }
}
