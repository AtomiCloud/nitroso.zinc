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
  // the replay as it was before D1 (no Bookings-table outcomes) and as it is now
  public ConversionSide Before { get; init; } = new();
  public ConversionSide After { get; init; } = new();
  public ConversionBucket NewlyConvertible { get; init; } = new();
  // must stay empty: D1 never refuses a wallet the old replay accepted
  public ConversionBucket NewlyRefused { get; init; } = new();
  // after D1: wallets that convert only thanks to an interchangeable (FIFO) or outcome-linked match
  public ConversionBucket ConvertibleViaInterchangeable { get; init; } = new();
  public ConversionBucket ConvertibleViaOutcome { get; init; } = new();
  // after D1: refused-for-lineage wallets grouped by the shape of their first ambiguous row (counts and
  // enum words only), to see whether any remaining group could be settled safely
  public SortedDictionary<string, ConversionBucket> RefusedShapes { get; init; } = new(StringComparer.Ordinal);
}

// D1: how many wallets the pieces backfill would activate, before vs after the Bookings-table linking.
// READ-ONLY by construction: every page runs in its own REPEATABLE READ transaction that first sets
// itself READ ONLY (any write would fail in PostgreSQL) and is always rolled back. Nothing tracked,
// nothing saved. Prints counts and money totals only: no ids, names or ledger text (reasons are the
// replay's fixed issue texts with every number and id masked).
public class WalletPiecesConversionCount(MainDbContext db)
{
  private static readonly Regex Masked = new(@"[0-9a-fA-F]{8}-[0-9a-fA-F-]{27}|\d+(\.\d+)?", RegexOptions.CultureInvariant);

  public async Task<WalletPiecesConversionReport> Run(int pageSize = 200, Action<string>? progress = null, CancellationToken ct = default)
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
        var withLots = (await db.WalletLots.Where(l => slice.Contains(l.WalletId)).Select(l => l.WalletId).Distinct().ToArrayAsync(ct)).ToHashSet();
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
          var before = Classify(WalletPiecesReplay.Build(input, bookingFacts: false), wallet);
          for (var i = 0; i < original.Length; i++) input.Dated[i].WithdrawalId = original[i];
          var afterLoaded = WalletPiecesReplay.Build(input, bookingFacts: true);
          var after = Classify(afterLoaded, wallet);
          r = r with { Before = Count(r.Before, before, money), After = Count(r.After, after, money) };
          if (before != null && after == null) r = r with { NewlyConvertible = r.NewlyConvertible.Add(money) };
          if (before == null && after != null) r = r with { NewlyRefused = r.NewlyRefused.Add(money) };
          if (after == null && afterLoaded.Replay.Issues.Any(i => i.Reason == LedgerReplay.InterchangeableReason))
            r = r with { ConvertibleViaInterchangeable = r.ConvertibleViaInterchangeable.Add(money) };
          else if (after == null && afterLoaded.Replay.Issues.Any(i => i.Reason == LedgerReplay.OutcomeReason))
            r = r with { ConvertibleViaOutcome = r.ConvertibleViaOutcome.Add(money) };
          if (after != null && afterLoaded.Replay.Issues.FirstOrDefault(i => i.Reason.StartsWith(LedgerReplay.ShapePrefix, StringComparison.Ordinal)) is { } shape)
          {
            var shapes = new SortedDictionary<string, ConversionBucket>(r.RefusedShapes, StringComparer.Ordinal);
            var key = shape.Reason[LedgerReplay.ShapePrefix.Length..];
            shapes[key] = (shapes.TryGetValue(key, out var b) ? b : new ConversionBucket()).Add(money);
            r = r with { RefusedShapes = shapes };
          }
        }
        return r;
      }, ct);
      progress?.Invoke($"page {page + 1}: {Math.Min((page + 1) * pageSize, ids.Length)}/{ids.Length} wallets");
    }
    return report;
  }

  // null = the backfill would activate this wallet; otherwise why it is refused (masked, no data)
  internal static string? Classify(LoadedPiecesReplay loaded, WalletData wallet)
  {
    static string Clean(string reason) => Masked.Replace(reason.Split(';')[0], "#");
    if (loaded.MetadataIssues.Count > 0) return "metadata: " + Clean(loaded.MetadataIssues[0].Reason);
    if (!loaded.Replay.Succeeded) return "replay failed: " + Clean(loaded.Replay.Issues.LastOrDefault()?.Reason ?? "unknown");
    var blocking = loaded.Replay.Issues.FirstOrDefault(i => i.Reason.StartsWith("Ambiguous", StringComparison.Ordinal)
      || i.Reason.StartsWith("Amount-only", StringComparison.Ordinal));
    if (blocking != null) return "lineage: " + Clean(blocking.Reason);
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
