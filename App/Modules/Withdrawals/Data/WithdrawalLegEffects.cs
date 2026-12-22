using App.StartUp.Options;
using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Withdrawal;
using Microsoft.Extensions.Options;

namespace App.Modules.Withdrawals.Data;

public class WithdrawalLegEffects(
  IWithdrawalRepository withdrawals, IWithdrawalLegRepository legs,
  ITransactionManager transactions, IWithdrawalPayoutLock payoutLock,
  IWithdrawalStorage storage, IPayNowPayoutReceipt pdf,
  IOptionsMonitor<WithdrawalOption> options, ILogger<WithdrawalLegEffects> logger,
  IWithdrawalLegNotifications? notifications = null) : IWithdrawalLegEffects
{
  public async Task TryDeliver(Guid withdrawalId)
  {
    var result = await Regenerate(withdrawalId);
    if (result.IsFailure()) logger.LogError(result.FailureOrDefault(),
      "Withdrawal leg receipt/email delivery failed for {WithdrawalId}; money remains committed", withdrawalId);
  }

  public async Task<Result<Unit>> Regenerate(Guid id, WithdrawalEmailKey? only = null)
  {
    try
    {
      // Failure callbacks take the same advisory lock before their money
      // transaction. A PDF and email can only claim the exact paid transfer.
      await using var held = await payoutLock.Lock(id);
      var read = await withdrawals.Get(id, null).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.Get();
      if (w.Principal.Flow != WithdrawalFlow.Pieces)
        return new WithdrawalPiecesException("pieces_required", 409, "This receipt path requires a pieces withdrawal.");
      var receipts = new Dictionary<Guid, byte[]>();
      Exception? firstFailure = null;
      foreach (var leg in w.Principal.Legs.Where(l => l.Rail == WithdrawalLegRail.PayNow
        && l.Status == WithdrawalLegStatus.Completed && !l.AbsorbedByFee && !l.PostSettlementFailure
        && l.Payout is { PostSettlementFailure: false, ConfirmationNumber: not null }
        && l.Payout.GatewayStatus?.ToUpperInvariant() is "PAID" or "SETTLED" && l.Receipt == null))
      {
        // Each paid transfer can receive its PDF independently. A sibling's
        // renderer/storage failure must not suppress delivery for this leg.
        Result<byte[]> delivered;
        try { delivered = await DeliverReceipt(w, leg); }
        catch (Exception error) { delivered = error; }
        if (delivered.IsSuccess()) receipts[leg.Id] = delivered.Get();
        else
        {
          firstFailure ??= delivered.FailureOrDefault();
          logger.LogError(delivered.FailureOrDefault(), "Receipt delivery failed for withdrawal {WithdrawalId} leg {LegId}", id, leg.Id);
        }
      }
      var fresh = await withdrawals.Get(id, null).NullToError(id.ToString());
      if (fresh.IsFailure()) return fresh.FailureOrDefault();
      var principal = fresh.Get().Principal;
      var allReceipts = principal.Legs.Where(l => l.Rail == WithdrawalLegRail.PayNow
        && !l.AbsorbedByFee && l.Status == WithdrawalLegStatus.Completed && l.Receipt == null)
        .All(l => receipts.ContainsKey(l.Id));
      // The receipts (and the post-settlement guard) belong to the Completed email only: a retry of ONE other email (a returned
      // card leg) must not wait for an unrelated PayNow receipt.
      var needsReceipts = only is not { Kind: not WithdrawalEmailKind.Completed };
      if (notifications != null
        && (!needsReceipts || (!principal.Legs.Any(l => l.PostSettlementFailure || l.Payout?.PostSettlementFailure == true)
          && (principal.Status.Status != WithdrawStatus.Completed || allReceipts))))
        await notifications.TryNotify(fresh.Get(), receipts, only);
      return firstFailure == null ? new Unit() : firstFailure;
    }
    catch (Exception error) { return error; }
  }

  private static bool IsPdf(byte[] content) => content.AsSpan().StartsWith("%PDF-"u8);

  private async Task<Result<byte[]>> DeliverReceipt(Withdrawal w, WithdrawalLeg leg)
  {
    if (leg.PayoutReceipt is { } existing)
    {
      var loaded = await storage.ReadPayoutReceipt(existing);
      if (loaded.IsSuccess() && IsPdf(loaded.Get())) return loaded.Get();
      // A failed read is not evidence that the stored object disappeared.
      // Only a definitive missing object or observed invalid bytes permits
      // repair; timeouts/auth/bucket failures preserve the existing metadata.
      if (loaded.IsFailure() && loaded.FailureOrDefault() is not (FileNotFoundException or Minio.Exceptions.ObjectNotFoundException))
        return loaded.FailureOrDefault();
    }
    var projected = w with { Principal = w.Principal with {
      Record = w.Principal.Record with { Amount = leg.Gross, PayeeName = leg.PayNowFullName, PayNowNumber = leg.PayNowPhone },
      Payout = leg.Payout,
      Complete = new WithdrawalComplete { CompletedAt = leg.CompletedAt!.Value,
        CompleterId = null, Note = "PayNow leg settled.", Receipt = null },
    } };
    var bytes = pdf.Render(projected, options.CurrentValue.SenderBusinessName, leg.GetRequestId());
    if (!IsPdf(bytes)) return new InvalidDataException("The payout renderer did not return a PDF.");
    using var stream = new MemoryStream(bytes, writable: false);
    var stored = await storage.SavePayoutReceipt(leg.Payout!.ConfirmationNumber!, stream);
    if (stored.IsFailure()) return stored.FailureOrDefault();
    var saved = await transactions.Start<Unit>(async () => {
      var locked = await legs.Lock(w.Principal.Id).NullToError(w.Principal.Id.ToString());
      if (locked.IsFailure()) return locked.FailureOrDefault();
      var current = locked.Get().Principal;
      var match = current.Legs.Single(l => l.Id == leg.Id);
      if (match.Status != WithdrawalLegStatus.Completed || match.PostSettlementFailure
        || match.Receipt != null || match.Payout?.PostSettlementFailure == true
        || match.PayoutReceipt != leg.PayoutReceipt
        || match.Payout?.ConfirmationNumber != leg.Payout.ConfirmationNumber
        || match.Payout?.GatewayStatus?.ToUpperInvariant() is not ("PAID" or "SETTLED"))
        return new StalePayoutEventException("The leg no longer proves this exact transfer paid.");
      var update = await legs.Save(current with { Legs = current.Legs.Select(l => l.Id == leg.Id
        ? l with { PayoutReceipt = stored.Get() } : l).ToArray() });
      return update.Then(_ => new Unit(), Errors.MapNone);
    });
    return saved.IsFailure() ? saved.FailureOrDefault() : bytes;
  }
}
