using CSharp_Result;
using Domain.Exceptions;
using Domain.Wallet;

namespace Domain.Payment;

// Reads the gateway (GET only). Never throws: a call that timed out or failed
// comes back as the last-known facts with Verified=false, or is simply
// missing from the result when nothing was ever read for that intent.
public interface IPaymentSyncSource
{
  // fresh=true bypasses the per-wallet short-lived cache (apply mode)
  Task<IReadOnlyDictionary<string, GatewayIntentFact>> Fetch(
    Guid walletId,
    IReadOnlyCollection<string> intentIds,
    bool fresh,
    CancellationToken ct = default
  );
}

// a stored payment plus whether its Deposit ledger row exists
public record SyncPaymentRow
{
  public required PaymentPrincipal Payment { get; init; }

  public required bool HasDepositRow { get; init; }
}

public interface IPaymentSyncRepository
{
  Task<Result<IEnumerable<SyncPaymentRow>>> ListForSync(Guid walletId);

  // wallets that own at least one payment
  Task<Result<IEnumerable<Guid>>> WalletIdsWithPayments();
}

public record SyncResult
{
  public required DateTime SyncedAt { get; init; }

  // every intent was freshly read from the gateway
  public required bool Verified { get; init; }

  public required IReadOnlyList<PaymentRepair> Repairs { get; init; }

  public required IReadOnlyDictionary<string, decimal> RefundRoomByIntent { get; init; }

  // restore-succeeded repairs written (apply mode only)
  public int Applied { get; init; }
}

public record ResyncReport
{
  public required string Scope { get; init; }

  public required bool DryRun { get; init; }

  public required DateTime SyncedAt { get; init; }

  public required bool Verified { get; init; }

  public required int WalletsScanned { get; init; }

  public required IReadOnlyList<PaymentRepair> Repairs { get; init; }

  public required int Applied { get; init; }

  public required string ConfirmToken { get; init; }
}

public interface IPaymentSyncService
{
  Task<Result<SyncResult>> SyncWallet(Guid walletId, bool apply);

  // scope: "all" or a user id. dryRun reports and returns a confirm token;
  // applying needs dryRun=false and that token (a fresh dry run must hash to it)
  Task<Result<ResyncReport>> Resync(string scope, bool dryRun, string? confirm);
}

public class PaymentSyncService(
  IPaymentSyncRepository syncRepo,
  IPaymentService paymentService,
  IPaymentSyncSource source,
  IWalletRepository walletRepo
) : IPaymentSyncService
{
  public const string AllScope = "all";
  private const int WalletConcurrency = 4;

  private record WalletWork(
    Guid WalletId,
    IReadOnlyList<SyncPaymentRow> Rows,
    PaymentSyncPlan Plan,
    bool Verified
  );

  // DB-free: gateway reads + the pure plan (safe to run concurrently)
  private async Task<WalletWork> Plan(Guid walletId, IReadOnlyList<SyncPaymentRow> rows, bool fresh)
  {
    var intentIds = rows
      .Select(x => x.Payment.Reference.ExternalReference)
      .Distinct(StringComparer.Ordinal)
      .ToArray();
    var facts = await source.Fetch(walletId, intentIds, fresh);
    var plan = PaymentSync.Plan(
      rows.Select(x => new StoredPaymentFact
      {
        PaymentId = x.Payment.Reference.Id,
        IntentId = x.Payment.Reference.ExternalReference,
        Status = x.Payment.Record.Status,
        Amount = x.Payment.Record.Amount,
        CapturedAmount = x.Payment.Record.CapturedAmount,
        HasDepositRow = x.HasDepositRow,
      }),
      facts
    );
    var verified = intentIds.All(id => facts.TryGetValue(id, out var f) && f.Verified);
    return new WalletWork(walletId, rows, plan, verified);
  }

  // writes ONLY verified restore-succeeded repairs, through
  // IPaymentService.UpdateById (row lock, RepeatableRead) so the
  // status guard and the status history apply
  private async Task<Result<int>> Apply(WalletWork work)
  {
    var applied = 0;
    foreach (var repair in work.Plan.Repairs.Where(x => x.IsApplicable))
    {
      var row = work.Rows.First(x => x.Payment.Reference.Id == repair.PaymentId);
      var record = row.Payment.Record with
      {
        Status = repair.NewStatus,
        CapturedAmount = repair.NewCaptured,
        LastUpdated = DateTime.UtcNow,
      };
      var r = await paymentService.UpdateById(repair.PaymentId, record);
      if (!r.IsSuccess())
        return r.FailureOrDefault()!;
      var updated = r.Get();
      if (
        updated is not null
        && string.Equals(
          updated.Principal.Record.Status,
          repair.NewStatus,
          StringComparison.OrdinalIgnoreCase
        )
        && updated.Principal.Record.CapturedAmount == repair.NewCaptured
      )
        applied++;
    }

    return applied;
  }

  public async Task<Result<SyncResult>> SyncWallet(Guid walletId, bool apply)
  {
    var rows = await syncRepo.ListForSync(walletId);
    if (!rows.IsSuccess())
      return rows.FailureOrDefault()!;

    var work = await this.Plan(walletId, rows.Get().ToArray(), fresh: apply);
    var applied = 0;
    if (apply)
    {
      var a = await this.Apply(work);
      if (!a.IsSuccess())
        return a.FailureOrDefault()!;
      applied = a.Get();
    }

    return new SyncResult
    {
      SyncedAt = DateTime.UtcNow,
      Verified = work.Verified,
      Repairs = work.Plan.Repairs,
      RefundRoomByIntent = work.Plan.RefundRoomByIntent,
      Applied = applied,
    };
  }

  public async Task<Result<ResyncReport>> Resync(string scope, bool dryRun, string? confirm)
  {
    var key = scope.Trim();
    var isAll = string.Equals(key, AllScope, StringComparison.OrdinalIgnoreCase);

    var walletIds = new List<Guid>();
    if (isAll)
    {
      var ids = await syncRepo.WalletIdsWithPayments();
      if (!ids.IsSuccess())
        return ids.FailureOrDefault()!;
      walletIds.AddRange(ids.Get());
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

    // 1. DB reads, one wallet at a time (one DbContext); wallets with no
    //    payments are skipped
    var loaded = new List<(Guid WalletId, IReadOnlyList<SyncPaymentRow> Rows)>();
    foreach (var id in walletIds)
    {
      var rows = await syncRepo.ListForSync(id);
      if (!rows.IsSuccess())
        return rows.FailureOrDefault()!;
      var list = rows.Get().ToArray();
      if (list.Length > 0)
        loaded.Add((id, list));
    }

    // 2. gateway reads + planning: no DB, so wallets run concurrently
    //    (bounded; the source additionally gates every gateway call)
    // apply reads fresh so the diff it compares is not a cached one
    var fresh = !dryRun;
    using var gate = new SemaphoreSlim(WalletConcurrency);
    var works = await Task.WhenAll(
      loaded.Select(async w =>
      {
        await gate.WaitAsync();
        try
        {
          return await this.Plan(w.WalletId, w.Rows, fresh);
        }
        finally
        {
          gate.Release();
        }
      })
    );

    var repairs = works
      .SelectMany(w => w.Plan.Repairs)
      .OrderBy(r => r.IntentId, StringComparer.Ordinal)
      .ThenBy(r => r.PaymentId)
      .ToArray();
    var token = PaymentSync.ConfirmToken(key, repairs);
    var syncedAt = DateTime.UtcNow;
    var verified = works.All(w => w.Verified);

    if (dryRun)
      return new ResyncReport
      {
        Scope = key,
        DryRun = true,
        SyncedAt = syncedAt,
        Verified = verified,
        WalletsScanned = works.Length,
        Repairs = repairs,
        Applied = 0,
        ConfirmToken = token,
      };

    if (string.IsNullOrWhiteSpace(confirm) || !string.Equals(confirm.Trim(), token, StringComparison.Ordinal))
      return new ResyncConfirmMismatchException(
        "Confirm token does not match a fresh dry run of this scope: the data changed or "
          + "the dry run was not reviewed. Run a dry run again and echo its confirm token."
      );

    // 3. writes, one wallet at a time
    var applied = 0;
    foreach (var work in works)
    {
      var a = await this.Apply(work);
      if (!a.IsSuccess())
        return a.FailureOrDefault()!;
      applied += a.Get();
    }

    return new ResyncReport
    {
      Scope = key,
      DryRun = false,
      SyncedAt = syncedAt,
      Verified = verified,
      WalletsScanned = works.Length,
      Repairs = repairs,
      Applied = applied,
      ConfirmToken = token,
    };
  }
}
