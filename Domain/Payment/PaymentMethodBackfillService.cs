using CSharp_Result;
using Domain.Exceptions;
using Domain.Wallet;

namespace Domain.Payment;

// A planned write ends as written or as left alone (the row changed since).
public record MethodBackfillWriteResult
{
  public const string ChangedSincePlan = "changed since plan";

  public required bool Written { get; init; }

  public string? Reason { get; init; }

  public static MethodBackfillWriteResult Done() => new() { Written = true };

  public static MethodBackfillWriteResult Skip(string reason = ChangedSincePlan) =>
    new() { Written = false, Reason = reason };
}

public interface IPaymentMethodBackfillRepository
{
  // up to `take` distinct wallet ids owning a candidate (Method null AND a
  // linked Deposit ledger row), ascending, strictly after `after`
  Task<Result<IReadOnlyList<Guid>>> WalletIdsWithMethodCandidates(
    Guid? after,
    int take,
    CancellationToken ct = default
  );

  // read-only snapshot of one wallet's candidates
  Task<Result<IReadOnlyList<MethodBackfillRow>>> ListMethodCandidates(
    Guid walletId,
    CancellationToken ct = default
  );

  // The ONLY write: one atomic conditional UPDATE of Method / CardBrand /
  // CardLast4 / CardFingerprint, applied only while the row STILL has a null
  // Method and a linked Deposit ledger row (an existing card value is kept).
  // Never touches status, amounts, wallets or the ledger. Zero rows matched =
  // skipped ("changed since plan").
  Task<Result<MethodBackfillWriteResult>> WriteMethodIfNull(
    Guid paymentId,
    string intentId,
    CapturedMethod method,
    CancellationToken ct = default
  );
}

public record MethodBackfillSkipped
{
  public required Guid PaymentId { get; init; }

  public required string IntentId { get; init; }

  public required string Reason { get; init; }
}

public record MethodBackfillReport
{
  public required string Scope { get; init; }

  public required bool DryRun { get; init; }

  public required DateTime SyncedAt { get; init; }

  // every candidate's gateway read was fresh and verified
  public required bool Verified { get; init; }

  public required int WalletsScanned { get; init; }

  public required IReadOnlyList<MethodBackfillItem> Items { get; init; }

  public required int Applied { get; init; }

  public IReadOnlyList<MethodBackfillSkipped> Skipped { get; init; } = [];

  public required string ConfirmToken { get; init; }

  public string? NextCursor { get; init; }

  public int PageSize { get; init; }
}

public interface IPaymentMethodBackfillService
{
  // Same contract as IPaymentSyncService.Resync: scope "all" (paged by wallet
  // id) or a user id (one page); dryRun reports and returns a confirm token;
  // applying needs dryRun=false and the token of a dry run of the same scope /
  // cursor / pageSize (see ResyncToken), at most 30 minutes old, matching a
  // FRESH plan of the page.
  Task<Result<MethodBackfillReport>> Backfill(
    string scope,
    bool dryRun,
    string? confirm,
    string? cursor = null,
    int? pageSize = null,
    CancellationToken ct = default
  );
}

// Fills Payments.Method (+ card fields) on credited payments that never had
// them captured, from the gateway (GET only). Candidates: Method == null AND a
// Deposit ledger row (the rows the wallet pieces need). A payment with zero or
// several money-taking attempts, or an unreadable intent, is reported and left
// alone.
public class PaymentMethodBackfillService(
  IPaymentMethodBackfillRepository repo,
  IPaymentSyncSource source,
  IWalletRepository walletRepo,
  TimeProvider? clock = null
) : IPaymentMethodBackfillService
{
  // token scope is namespaced so a resync token can never be echoed here
  private const string TokenPrefix = "methods:";
  private const int WalletConcurrency = 4;

  private TimeProvider Clock => clock ?? TimeProvider.System;

  private record WalletWork(
    Guid WalletId,
    IReadOnlyList<MethodBackfillRow> Rows,
    IReadOnlyList<MethodBackfillItem> Items,
    bool Verified
  );

  public async Task<Result<MethodBackfillReport>> Backfill(
    string scope,
    bool dryRun,
    string? confirm,
    string? cursor = null,
    int? pageSize = null,
    CancellationToken ct = default
  )
  {
    var key = scope.Trim();
    var isAll = string.Equals(key, PaymentSyncService.AllScope, StringComparison.OrdinalIgnoreCase);
    var scopeKey = isAll ? PaymentSyncService.AllScope : key;
    var tokenScope = TokenPrefix + scopeKey;

    var size = 0;
    Guid? after = null;
    if (isAll)
    {
      size = pageSize ?? PaymentSyncService.DefaultPageSize;
      if (size < 1 || size > PaymentSyncService.MaxPageSize)
        return new InvalidResyncRequestException(
          $"pageSize must be between 1 and {PaymentSyncService.MaxPageSize}"
        );
      if (!string.IsNullOrEmpty(cursor))
      {
        if (!ResyncCursor.TryDecode(cursor, out var id))
          return new InvalidResyncRequestException("cursor is not a valid page cursor");
        after = id;
      }
    }
    else if (!string.IsNullOrEmpty(cursor))
      return new InvalidResyncRequestException("cursor is only valid with scope 'all'");

    var walletIds = new List<Guid>();
    string? nextCursor = null;
    if (isAll)
    {
      var ids = await repo.WalletIdsWithMethodCandidates(after, size + 1, ct);
      if (!ids.IsSuccess())
        return ids.FailureOrDefault()!;
      var page = ids.Get().Take(size).ToArray();
      walletIds.AddRange(page);
      if (ids.Get().Count > size)
        nextCursor = ResyncCursor.Encode(page[^1]);
    }
    else
    {
      var wallet = await walletRepo.GetByUserId(key);
      if (!wallet.IsSuccess())
        return wallet.FailureOrDefault()!;
      if (wallet.Get() is null)
        return new NotFoundException($"No wallet for user '{key}'", typeof(Wallet.Wallet), key);
      walletIds.Add(wallet.Get()!.Principal.Id);
    }

    var tokenCursor = isAll ? cursor ?? string.Empty : string.Empty;

    // an apply is refused before any gateway call when its token is unusable
    ResyncTokenData? presented = null;
    if (!dryRun)
    {
      if (!ResyncToken.TryParse(confirm, out var parsed))
        return Mismatch("Confirm token is missing or malformed: run a dry run and echo its confirm token.");
      if (!ResyncToken.IsFresh(parsed, this.Clock.GetUtcNow()))
        return Mismatch(
          $"Confirm token is older than {(int)ResyncToken.MaxAge.TotalMinutes} minutes: run a dry run again."
        );
      if (
        !string.Equals(parsed.Scope, tokenScope, StringComparison.Ordinal)
        || !string.Equals(parsed.Cursor, tokenCursor, StringComparison.Ordinal)
        || parsed.PageSize != size
      )
        return Mismatch("Confirm token was issued for a different scope, cursor or pageSize.");
      presented = parsed;
    }

    // 1. DB reads, one wallet at a time (one DbContext)
    var loaded = new List<(Guid WalletId, IReadOnlyList<MethodBackfillRow> Rows)>();
    foreach (var id in walletIds)
    {
      ct.ThrowIfCancellationRequested();
      var rows = await repo.ListMethodCandidates(id, ct);
      if (!rows.IsSuccess())
        return rows.FailureOrDefault()!;
      if (rows.Get().Count > 0)
        loaded.Add((id, rows.Get()));
    }

    // 2. gateway reads + planning: no DB, so wallets run concurrently
    //    (bounded; the source additionally gates every gateway call).
    //    An apply reads fresh so the diff it compares is not a cached one.
    var fresh = !dryRun;
    using var gate = new SemaphoreSlim(WalletConcurrency);
    var works = await Task.WhenAll(
      loaded.Select(async w =>
      {
        await gate.WaitAsync(ct);
        try
        {
          var intentIds = w
            .Rows.Select(x => x.IntentId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
          var facts = await source.Fetch(w.WalletId, intentIds, fresh, ct);
          var items = PaymentMethodBackfill.Plan(w.Rows, facts);
          var verified = intentIds.All(id => facts.TryGetValue(id, out var f) && f.Verified);
          return new WalletWork(w.WalletId, w.Rows, items, verified);
        }
        finally
        {
          gate.Release();
        }
      })
    );

    var items = works
      .SelectMany(w => w.Items)
      .OrderBy(i => i.IntentId, StringComparer.Ordinal)
      .ThenBy(i => i.PaymentId)
      .ToArray();
    var planHash = PaymentMethodBackfill.PlanHash(items);
    var syncedAt = this.Clock.GetUtcNow().UtcDateTime;
    var verifiedAll = works.All(w => w.Verified);

    if (dryRun)
      return new MethodBackfillReport
      {
        Scope = key,
        DryRun = true,
        SyncedAt = syncedAt,
        Verified = verifiedAll,
        WalletsScanned = works.Length,
        Items = items,
        Applied = 0,
        ConfirmToken = ResyncToken.Issue(
          this.Clock.GetUtcNow(),
          tokenScope,
          tokenCursor,
          size,
          planHash
        ),
        NextCursor = nextCursor,
        PageSize = size,
      };

    if (!string.Equals(presented!.PlanHash, planHash, StringComparison.Ordinal))
      return Mismatch(
        "Confirm token does not match a fresh plan of this page: the data changed since the dry run. "
          + "Run a dry run again and echo its confirm token."
      );

    // 3. writes. Freshness is enforced again: a slow fresh plan must not carry
    //    a token past its 30 minutes into the writes
    if (!ResyncToken.IsFresh(presented, this.Clock.GetUtcNow()))
      return Mismatch(
        $"Confirm token expired while the page was being planned (older than {(int)ResyncToken.MaxAge.TotalMinutes} minutes): run a dry run again."
      );
    var applied = 0;
    var skipped = new List<MethodBackfillSkipped>();
    foreach (var item in items.Where(x => x.IsApplicable))
    {
      ct.ThrowIfCancellationRequested();
      var r = await repo.WriteMethodIfNull(
        item.PaymentId,
        item.IntentId,
        new CapturedMethod(item.Method!, item.CardBrand, item.CardLast4, item.CardFingerprint),
        ct
      );
      if (!r.IsSuccess())
        return r.FailureOrDefault()!;
      if (r.Get().Written)
        applied++;
      else
        skipped.Add(
          new MethodBackfillSkipped
          {
            PaymentId = item.PaymentId,
            IntentId = item.IntentId,
            Reason = r.Get().Reason ?? MethodBackfillWriteResult.ChangedSincePlan,
          }
        );
    }

    return new MethodBackfillReport
    {
      Scope = key,
      DryRun = false,
      SyncedAt = syncedAt,
      Verified = verifiedAll,
      WalletsScanned = works.Length,
      Items = items,
      Applied = applied,
      Skipped = skipped,
      ConfirmToken = confirm!.Trim(),
      NextCursor = nextCursor,
      PageSize = size,
    };
  }

  private static ResyncConfirmMismatchException Mismatch(string message) => new(message);
}
