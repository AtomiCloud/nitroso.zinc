using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using CSharp_Result;
using Domain.Exceptions;
using Domain.Audit;
using Domain.Transaction;
using Domain.Wallet;
using Domain.Wallet.Lots;
using Domain.Withdrawal.Pieces;

namespace Domain.Withdrawal;

// v1: Picks. v2 (contract v2.0, single-source): Source + Amount and no picks; the
// server allocates the picks (oldest piece first inside that source).
public record CreatePiecesWithdrawal(IReadOnlyList<QuotePick> Picks, string? QuoteHash,
  string? PayNowFullName, string? PayNowPhone, Guid? ClientRequestId = null,
  string? Source = null, decimal? Amount = null)
{
  public bool SingleSource => Source != null || Amount != null;

  // A v1 picks body (contract v2.0): it may only REPLAY a withdrawal created before the
  // upgrade under the same clientRequestId; anything else is refused with use_sources.
  public bool ReplayOnly { get; init; }

  // set only by the remake tool (WithdrawalRemakeService): the legacy withdrawal this one replaces. The create then
  // writes the `withdrawal.create_for_user` audit row INSIDE its own money transaction (a pieces create by an
  // admin otherwise leaves none), with the original id, the legs, the fee and the net.
  public Guid? RemadeFrom { get; init; }

  public static CreatePiecesWithdrawal FromSource(string? source, decimal amount, string? quoteHash,
    string? payNowFullName, string? payNowPhone, Guid? clientRequestId) =>
    new([], quoteHash, payNowFullName, payNowPhone, clientRequestId, source ?? string.Empty, amount);
}

public record CreatedPiecesWithdrawal(WithdrawalPrincipal Principal, bool Replayed);

public interface IWithdrawalLegService
{
  Task<Result<WithdrawalPrincipal>> Create(string userId, CreatePiecesWithdrawal request, CancellationToken ct = default);
  async Task<Result<CreatedPiecesWithdrawal>> CreateWithOutcome(string userId, CreatePiecesWithdrawal request, CancellationToken ct = default) =>
    (await Create(userId, request, ct)).Then(p => new CreatedPiecesWithdrawal(p, false), Errors.MapNone);
  Task<Result<WithdrawalPrincipal>> Approve(Guid id, string? payeeName = null);
  Task<Result<WithdrawalPrincipal>> Approve(Guid id, string? payeeName, IReadOnlyList<ExpectedWithdrawalLeg>? expectedLegs) => Approve(id, payeeName);
  Task<Result<WithdrawalPrincipal>> Cancel(Guid id, string userId, string note);
  Task<Result<WithdrawalPrincipal>> Reject(Guid id, string completerId, string note);
  Task<Result<WithdrawalPrincipal>> Sync(Guid id);
  Task<Result<WithdrawalPrincipal>> SetPayNowDetails(Guid id, string userId, string? name, string? phone);
  Task<Result<WithdrawalPrincipal>> SwitchToPayNow(Guid id, Guid legId, bool isOwner, string? note);
  Task<Result<WithdrawalPrincipal>> MarkPaid(Guid id, Guid legId, string completerId, Stream receipt, HandPayment? cashOut = null);
  // pay ONE pending leg outside Airwallex (an admin paid the customer, or refunded the card, by hand) with its receipt
  Task<Result<WithdrawalPrincipal>> PayByHand(Guid id, Guid legId, string adminId, HandPayment payment, Stream receipt);
  // #13: durable admin claim of a failed single-source card leg BEFORE paying it by hand (suppresses the automatic return)
  Task<Result<WithdrawalPrincipal>> ClaimManualResolution(Guid id, Guid legId, string claimedBy, string note, bool isOwner);
  Task<Result<WithdrawalPrincipal>> ReleaseManualResolution(Guid id, Guid legId, string releasedBy, bool isOwner = false);
  Task<Result<WithdrawalPrincipal>> StartHandPay(Guid id, Guid legId, string adminId, string? paidVia = null, bool isOwner = false);
  Task<Result<WithdrawalPrincipal>> ReleaseHandPay(Guid id, Guid legId, string releasedBy, bool isOwner);
  Task<Result<WithdrawalPrincipal>> FailHandRefund(Guid id, Guid legId, string refundId, string? gatewayStatus);
  Task<Result<WithdrawalPrincipal>> LateHandRefund(Guid id, Guid legId, string refundId, string? arn);
  // OWNER only: closes the "paid after failing" parking of a held PayNow part (Airwallex paid a transfer that had failed): the part
  // is completed as paid by Airwallex and the withdrawal goes on. Needs a fresh read that proves the transfer PAID.
  Task<Result<WithdrawalPrincipal>> ResolvePaidAfterFailure(Guid id, Guid legId, string resolvedBy, string note, bool isOwner);
  // #14: closes the finance incident of a refund that settled after its leg went back to the wallet
  Task<Result<WithdrawalPrincipal>> ResolveLateSettlement(Guid id, Guid legId, string resolvedBy, string note, bool isOwner = false, string? overrideRequestKey = null);
  Task<Result<WithdrawalPrincipal>> Reconcile(Guid id);
  Task<Result<WithdrawalPrincipal>> Reconcile(Guid id, bool countInconclusive) => Reconcile(id);
  // allRails (the automatic reconcile worker only): a non-counting reconcile that also re-checks card
  // legs, which a webhook poke leaves to the refund.* events
  Task<Result<WithdrawalPrincipal>> Reconcile(Guid id, bool countInconclusive, bool allRails) => Reconcile(id, countInconclusive);
  Task<Result<WithdrawalPrincipal>> ObserveRefund(Guid id, int legNo, int attempt, string refundId,
    PayoutOutcome outcome, string? status, string? arn = null);
  Task<Result<WithdrawalPrincipal>> ObservePayout(Guid id, int legNo, int attempt, string transferId,
    PayoutOutcome outcome, string? status, string? reason = null);
}

public partial class WithdrawalLegService(
  IWithdrawalLegRepository legsRepo,
  IWithdrawalPiecesService piecesService,
  IWithdrawalPiecesRepository piecesRepo,
  IWithdrawalPiecesSync piecesSync,
  IWithdrawalPiecesConfig config,
  IWalletRepository walletRepo,
  ITransactionRepository transactions,
  ITransactionGenerator generator,
  ITransactionManager transactionManager,
  IWithdrawalRefundRepository refunds,
  IRefundGateway refundGateway,
  IPayoutGateway payoutGateway,
  IWithdrawalStorage storage,
  IWithdrawalSettingsRepository settingsRepo,
  IWithdrawalRepository withdrawals,
  TimeProvider? clock = null,
  IWithdrawalLegEffects? effects = null,
  IWithdrawalPayoutLock? payoutLock = null,
  ILogger<WithdrawalLegService>? logger = null,
  Domain.Payment.IFundingLossRepository? fundingLoss = null,
  ILateSettlementWatch? lateWatch = null,
  Domain.Payment.GatewayCallPacer? pacer = null,
  Domain.Audit.IAdminAuditLog? audit = null,
  IWalletPiecesSettler? piecesSettler = null
) : IWithdrawalLegService
{
  private DateTime Now => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
  private static WithdrawalPiecesException Problem(string code, int status, string detail) => new(code, status, detail);

  private async Task<Result<T>> Money<T>(Func<Task<Result<T>>> body)
  {
    for (var attempt = 0; ; attempt++)
    {
      try
      {
        var result = await transactionManager.Start(body);
        if (!RetryableMoney(result.FailureOrDefault())) return result;
      }
      catch (WithdrawalPiecesException problem) { return problem; }
      catch (Exception e) when (RetryableMoney(e)) { }
      if (attempt >= 2) return Problem("wallet_busy", 409, "The wallet changed concurrently. Reload and retry.");
    }
  }

  private static bool RetryableMoney(Exception? e) => e != null &&
    (e is System.Data.Common.DbException { SqlState: "40001" or "40P01" }
      || RetryableMoney(e.InnerException));

  private async Task<Result<WithdrawalPrincipal>> AfterCommit(Result<WithdrawalPrincipal> result, Guid? withdrawalId = null)
  {
    var id = result.IsSuccess() ? result.Get().Id : withdrawalId;
    if (id != null && effects != null)
    {
      try
      {
        await effects.TryDeliver(id.Value);
        if (result.IsSuccess())
        {
          var fresh = await withdrawals.Get(id.Value, null);
          if (fresh.IsSuccess() && fresh.Get() is { } w) return w.Principal;
          if (fresh.IsFailure()) logger?.LogError(fresh.FailureOrDefault(), "Post-commit withdrawal refresh failed for {WithdrawalId}", id);
        }
      }
      catch (Exception error) { logger?.LogError(error, "Post-commit withdrawal effects or refresh failed for {WithdrawalId}; committed result retained", id); }
    }
    return result;
  }

  public async Task<Result<WithdrawalPrincipal>> Create(string userId, CreatePiecesWithdrawal request, CancellationToken ct = default) =>
    (await CreateWithOutcome(userId, request, ct)).Then(p => p.Principal, Errors.MapNone);

  public Task<Result<CreatedPiecesWithdrawal>> CreateWithOutcome(string userId, CreatePiecesWithdrawal request, CancellationToken ct = default)
  {
    if (!config.Enabled)
      return Task.FromResult<Result<CreatedPiecesWithdrawal>>(Problem(PiecesProblem.NotEnabled, 400, "Withdrawal by pieces is not enabled."));
    if (request.ClientRequestId is null || request.ClientRequestId == Guid.Empty)
      return Task.FromResult<Result<CreatedPiecesWithdrawal>>(Problem(PiecesProblem.AmountInvalid, 400, "A nonempty clientRequestId UUID is required."));
    if (request.SingleSource && request.Picks.Count > 0)
      return Task.FromResult<Result<CreatedPiecesWithdrawal>>(Problem(PiecesProblem.UseSources, 400, "Withdraw from one source: send source and amount, not picks."));
    // A card source never takes PayNow details: nothing of it can be paid by PayNow.
    var sourceKey = request.Source?.Trim();
    var payNowSource = sourceKey == WithdrawalSource.PayNowKey;
    if (request.SingleSource && !payNowSource)
      request = request with { PayNowFullName = null, PayNowPhone = null };
    return SettleRefused(userId, CreateMoney(userId, request, sourceKey, ct), ct);
  }

  // D1 review #1: an exact pieces reserve on a wallet EnsureLots refuses (sums match, but e.g. ledger rows
  // without movements) answers 409 pieces_unavailable, and its rollback undoes the PiecesBroken that
  // EnsureLots set. Settle the wallet in its own committed transaction instead: once it is broken for
  // good the 409 carries legacyWithdrawal: true and the classic form (WalletPiecesFallback) accepts it.
  private async Task<Result<CreatedPiecesWithdrawal>> SettleRefused(string userId,
    Task<Result<CreatedPiecesWithdrawal>> create, CancellationToken ct)
  {
    var result = await create;
    if (piecesSettler == null
        || result.FailureOrDefault() is not WithdrawalPiecesException { Code: PiecesProblem.PiecesUnavailable, LegacyWithdrawal: not true })
      return result;
    var settled = await piecesSettler.Settle(userId, ct);
    return settled.IsSuccess() && settled.Get() == PiecesSettled.Broken
      ? PiecesFallbackProblem.LegacyWithdrawal()
      : result;
  }

  private Task<Result<CreatedPiecesWithdrawal>> CreateMoney(string userId, CreatePiecesWithdrawal request, string? sourceKey,
    CancellationToken ct)
  {
    return Money<CreatedPiecesWithdrawal>(async () =>
    {
      var locked = await legsRepo.LockWallet(userId).NullToError(userId);
      if (locked.IsFailure()) return locked.FailureOrDefault();
      var existing = await legsRepo.FindByClientRequestId(locked.Get().Id, request.ClientRequestId.Value);
      if (existing.IsFailure()) return existing.FailureOrDefault();
      if (request.ReplayOnly && existing.Get() == null)
        return Problem(PiecesProblem.UseSources, 400, "Withdraw from one source: send source and amount, not picks.");
      // #14: a wallet with an unresolved late settlement withdraws nothing new (a replay above still answers)
      var frozen = await legsRepo.HasOpenLateSettlement(locked.Get().Id);
      if (frozen.IsFailure()) return frozen.FailureOrDefault();
      if (frozen.Get() && existing.Get() == null) return WithdrawalsFrozen();
      var detailsR = Details(request.PayNowFullName, request.PayNowPhone, false);
      if (detailsR.IsFailure())
        return existing.Get() is { Principal: var saved }
          ? new WithdrawalPiecesException("idempotency_conflict", 409,
            "This clientRequestId was already used with a different withdrawal request.", withdrawalId: saved.Id)
          : detailsR.FailureOrDefault();
      var bodyHash = request.SingleSource
        ? CreateSourceBodyHash(sourceKey, request.Amount ?? 0m, detailsR.Get().Name, detailsR.Get().Phone)
        : CreateBodyHash(request.Picks, detailsR.Get().Name, detailsR.Get().Phone);
      if (existing.Get() is { Principal: var original })
      {
        if (original.ClientRequestHash != bodyHash)
          return new WithdrawalPiecesException("idempotency_conflict", 409,
            "This clientRequestId was already used with a different withdrawal request.", withdrawalId: original.Id);
        return new CreatedPiecesWithdrawal(original, true);
      }
      // Read the quote AFTER taking the wallet row lock, so racing creates
      // cannot both quote and reserve the same usable piece.
      var inputR = request.SingleSource
        ? await piecesService.BuildSourceQuoteInput(userId, sourceKey, request.Amount ?? 0m, true, ct)
        : await piecesService.BuildQuoteInput(userId, request.Picks, true, ct);
      if (inputR.IsFailure()) return inputR.FailureOrDefault();
      var input = inputR.Get();
      var check = WithdrawalQuoter.Check(request.QuoteHash, input, Now, out var quote);
      if (check != QuoteTokenCheck.Valid)
      {
        var freshR = WithdrawalQuoter.Quote(input with { IssuedAt = Now });
        if (freshR.IsFailure()) return freshR.FailureOrDefault();
        return new WithdrawalPiecesException("quote_changed", 409, "The withdrawal quote changed. Review the fresh quote.", freshR.Get());
      }
      var q = quote!;
      var details = Details(request.PayNowFullName, request.PayNowPhone, q.NeedsPayNowDetails);
      if (details.IsFailure()) return details.FailureOrDefault();
      var (name, phone) = details.Get();
      var snapshotR = await piecesRepo.Load(userId, ct).NullToError(userId);
      if (snapshotR.IsFailure()) return snapshotR.FailureOrDefault();
      var snapshot = snapshotR.Get();
      var id = Guid.NewGuid();
      WithdrawalLegSlice Slice(Guid lotId, decimal amount) {
        var lot = snapshot.Lots.Single(l => l.Id == lotId);
        var intent = lot.PaymentId is Guid paymentId && snapshot.Payments.TryGetValue(paymentId, out var payment)
          ? payment.IntentId : null;
        return new(lotId, amount, 0, lot.Source, lot.CreatedAt, lot.PaymentId, intent);
      }
      var legs = q.CardLegs.Select(c => new WithdrawalLeg {
        Id = Guid.NewGuid(), WithdrawalId = id, Rail = WithdrawalLegRail.Card,
        Gross = c.Gross, Fee = c.Fee, Net = c.Net, AbsorbedByFee = c.AbsorbedByFee,
        Status = c.AbsorbedByFee ? WithdrawalLegStatus.Skipped : WithdrawalLegStatus.Pending,
        Verified = c.Verified, Card = c.Card, CardVia = c.Via, Slices = [Slice(c.LotId, c.Gross) with { Fee = c.Fee }],
      }).ToList();
      if (q.PayNowLeg is { } pn)
      {
        var remainingFee = pn.Fee;
        // Within the PayNow leg, retain a deterministic fee lineage. The
        // contract allocates to this rail first; newest funding goes first.
        var slices = pn.Parts.Select(p => Slice(p.LotId, p.Amount))
          .OrderByDescending(s => s.PieceCreatedAt).ThenBy(s => s.LotId).Select(s => {
            var fee = Math.Min(s.Amount, remainingFee); remainingFee -= fee;
            return s with { Fee = fee };
          }).ToArray();
        legs.Add(new WithdrawalLeg {
          Id = Guid.NewGuid(), WithdrawalId = id, Rail = WithdrawalLegRail.PayNow,
          Gross = pn.Gross, Fee = pn.Fee, Net = pn.Net, AbsorbedByFee = pn.AbsorbedByFee,
          Status = pn.AbsorbedByFee ? WithdrawalLegStatus.Skipped : WithdrawalLegStatus.Pending,
          Verified = pn.Verified, Slices = slices,
        });
      }
      legs = legs.Select((leg, index) => leg with { LegNo = index + 1 }).ToList();
      var principal = new WithdrawalPrincipal {
        Id = id, CreatedAt = Now, Flow = WithdrawalFlow.Pieces, QuoteHash = q.QuoteHash, Source = q.Source,
        ClientRequestId = request.ClientRequestId, ClientRequestHash = bodyHash,
        SyncedAt = q.SyncedAt, Verified = q.Verified, Legs = legs, FeeSpec = q.FeeSpec,
        Record = new WithdrawalRecord { Amount = q.TotalGross, Method = WithdrawalMethod.Pieces,
          PayeeName = name, PayNowNumber = phone },
        Status = new WithdrawalStatus { Status = WithdrawStatus.Pending }, Complete = null, Payout = null,
      };
      var wallet = locked.Get();
      var ledger = generator.CreateWithdrawalRequest(principal.Record) with { WithdrawalId = id };
      var reserved = await walletRepo.PrepareWithdraw(wallet.Id, q.TotalGross,
        new WalletMutation(ledger) { Picks = input.Picks.Select(p => new LotPick(p.LotId, p.Amount)).ToArray() }).NullToError(wallet.Id.ToString());
      if (reserved.IsFailure()) return reserved.FailureOrDefault();
      var recorded = await transactions.Create(wallet.Id, ledger);
      if (recorded.IsFailure()) return recorded.FailureOrDefault();
      var stored = await legsRepo.Create(wallet.Id, principal);
      if (stored.IsFailure()) return stored.FailureOrDefault();
      // same transaction as the reserve and the row: the trail commits with the withdrawal or not at all
      if (request.RemadeFrom is Guid remadeFrom)
      {
        var audited = await audit.RecordOrSkip(RemadeAudit(wallet, userId, principal, remadeFrom, recorded.Get().Id));
        if (audited.IsFailure()) return audited.FailureOrDefault()!;
      }
      return new CreatedPiecesWithdrawal(stored.Get(), false);
    });
  }

  // ids, amounts and enum words, plus each card leg as "legNo gross fee net". Never a card brand, last4 or fingerprint
  // (docs/admin-audit-trail.md: the table is append-only, so a stored card detail could never be removed). The new
  // withdrawal's own legs, found by its id, hold the card.
  private static AdminAuditEntry RemadeAudit(WalletPrincipal wallet, string userId, WithdrawalPrincipal principal,
    Guid remadeFrom, Guid ledgerId)
  {
    var inv = System.Globalization.CultureInfo.InvariantCulture;
    var legs = principal.Legs.Where(l => l.Rail == WithdrawalLegRail.Card).OrderBy(l => l.LegNo).Select(l =>
      $"{l.LegNo} {l.Gross.ToString("0.00", inv)} {l.Fee.ToString("0.00", inv)} {l.Net.ToString("0.00", inv)}").ToArray();
    var fee = principal.Legs.Sum(l => l.Fee);
    return new AdminAuditEntry
    {
      Type = AdminAuditTypes.WithdrawalCreateForUser, Outcome = "created", WithdrawalId = principal.Id,
      WalletId = wallet.Id, UserId = userId, Amount = principal.Record.Amount, Fee = fee, LedgerTransactionId = ledgerId,
      SubjectId = remadeFrom, SubjectKind = "withdrawal",
      StaffOnly = true, SelfServiceUserId = userId,
      Details = new Dictionary<string, string?>
      {
        ["method"] = principal.Record.Method.ToString(), ["flow"] = WithdrawalFlow.Pieces.ToString(),
        ["remadeFrom"] = remadeFrom.ToString(), ["source"] = principal.Source?.Key,
        ["net"] = principal.Legs.Sum(l => l.AbsorbedByFee ? 0m : l.Net).ToString("0.00", inv),
        ["fee"] = fee.ToString("0.00", inv), ["legs"] = string.Join("; ", legs),
      },
    };
  }

  private static string CreateBodyHash(IReadOnlyList<QuotePick> picks, string? name, string? phone) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new {
      Picks = picks.OrderBy(p => p.LotId).Select(p => new { p.LotId, Amount = p.Amount.ToString("G29", System.Globalization.CultureInfo.InvariantCulture) }),
      Name = name, Phone = phone,
    }))));

  // Single-source idempotency fingerprint: source + amount + normalised name/phone
  // (contract v2.0). The quoteHash is not part of it, so a refreshed-quote retry replays.
  private static string CreateSourceBodyHash(string? source, decimal amount, string? name, string? phone) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new {
      V = 2, Source = source, Amount = amount.ToString("0.########", System.Globalization.CultureInfo.InvariantCulture),
      Name = name, Phone = phone,
    }))));

  public static Result<(string? Name, string? Phone)> Details(string? name, string? phone, bool required)
  {
    name = name?.Trim().Normalize();
    phone = phone?.Trim();
    if (!required && string.IsNullOrEmpty(name) && string.IsNullOrEmpty(phone))
      return ((string?)null, (string?)null);
    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(phone))
      return Problem("paynow_details_required", 400, "The legal PayNow name and mobile number are required.");
    if (!PayNowTransferFields.ValidPayeeName(name))
      return Problem("payee_name_invalid", 400, "The PayNow name must contain 2–140 valid name characters.");
    // Accept only the four documented formats; never silently discard
    // arbitrary punctuation or country prefixes from a beneficiary number.
    var match = Regex.Match(phone, @"\A(?:\+65[ -]?)?([89][0-9]{3}) ?([0-9]{4})\z");
    if (!match.Success)
      return Problem("paynow_phone_invalid", 400, "Use a Singapore mobile number starting with 8 or 9.");
    return (name, $"+65-{match.Groups[1].Value}{match.Groups[2].Value}");
  }
}
