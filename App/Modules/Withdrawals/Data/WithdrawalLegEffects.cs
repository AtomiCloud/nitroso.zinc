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

  public async Task<Result<Unit>> Regenerate(Guid id)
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
      foreach (var leg in w.Principal.Legs.Where(l => l.Rail == WithdrawalLegRail.PayNow
        && l.Status == WithdrawalLegStatus.Completed && !l.AbsorbedByFee && !l.PostSettlementFailure
        && l.Payout is { PostSettlementFailure: false, ConfirmationNumber: not null }
        && l.Payout.GatewayStatus?.ToUpperInvariant() is "PAID" or "SETTLED" && l.Receipt == null))
      {
        if (leg.PayoutReceipt is { } existing)
        {
          var loaded = await storage.ReadPayoutReceipt(existing);
          if (loaded.IsFailure()) return loaded.FailureOrDefault();
          receipts[leg.Id] = loaded.Get();
          continue;
        }
        // The existing #87 renderer receives this immutable leg's actual
        // amount, beneficiary, transfer, and payment time.
        var projected = w with { Principal = w.Principal with {
          Record = w.Principal.Record with { Amount = leg.Gross, PayeeName = leg.PayNowFullName, PayNowNumber = leg.PayNowPhone },
          Payout = leg.Payout,
          Complete = new WithdrawalComplete { CompletedAt = leg.CompletedAt!.Value,
            CompleterId = null, Note = "PayNow leg settled.", Receipt = null },
        } };
        var bytes = pdf.Render(projected, options.CurrentValue.SenderBusinessName);
        using var stream = new MemoryStream(bytes, writable: false);
        var stored = await storage.SavePayoutReceipt(leg.Payout!.ConfirmationNumber!, stream);
        if (stored.IsFailure()) return stored.FailureOrDefault();
        var saved = await transactions.Start<Unit>(async () => {
          var locked = await legs.Lock(id).NullToError(id.ToString());
          if (locked.IsFailure()) return locked.FailureOrDefault();
          var current = locked.Get().Principal;
          var match = current.Legs.Single(l => l.Id == leg.Id);
          if (match.Status != WithdrawalLegStatus.Completed || match.PostSettlementFailure
            || match.Receipt != null || match.Payout?.PostSettlementFailure == true
            || match.Payout?.ConfirmationNumber != leg.Payout.ConfirmationNumber
            || match.Payout?.GatewayStatus?.ToUpperInvariant() is not ("PAID" or "SETTLED"))
            return new StalePayoutEventException("The leg no longer proves this exact transfer paid.");
          var update = await legs.Save(current with { Legs = current.Legs.Select(l => l.Id == leg.Id
            ? l with { PayoutReceipt = stored.Get() } : l).ToArray() });
          return update.Then(_ => new Unit(), Errors.MapNone);
        });
        if (saved.IsFailure()) return saved.FailureOrDefault();
        receipts[leg.Id] = bytes;
      }
      var fresh = await withdrawals.Get(id, null).NullToError(id.ToString());
      if (fresh.IsFailure()) return fresh.FailureOrDefault();
      if (notifications != null) await notifications.TryNotify(fresh.Get(), receipts);
      return new Unit();
    }
    catch (Exception error) { return error; }
  }
}
