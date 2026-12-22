using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain;
using Domain.Exceptions;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace App.Modules.Withdrawals.Data;

public record WithdrawalReceiptFile(byte[] Pdf, string FileName);

public interface IWithdrawalReceiptService
{
  // onlyUserId: the caller's own user id (a customer sees only their own withdrawals; a withdrawal of
  // someone else is NotFound). null = staff, who may read any. Rendered on demand from current state.
  Task<Result<WithdrawalReceiptFile>> Get(Guid id, string? onlyUserId);
}

// Renders the receipt PDF in a DI scope of its own (so its own DbContext and connection). The email must never share
// the caller's context with a read that can stall: the claim runs on that context.
public interface IWithdrawalReceiptPdfSource
{
  Task<Result<WithdrawalReceiptFile>> Render(Guid withdrawalId);
}

public class ScopedWithdrawalReceiptPdfSource(IServiceScopeFactory scopes) : IWithdrawalReceiptPdfSource
{
  // null user: staff view of the committed state, the same render GET Withdrawal/{id}/receipt serves
  public async Task<Result<WithdrawalReceiptFile>> Render(Guid withdrawalId)
  {
    await using var scope = scopes.CreateAsyncScope();
    return await scope.ServiceProvider.GetRequiredService<IWithdrawalReceiptService>().Get(withdrawalId, null);
  }
}

// The card (brand, last 4, phone wallet) of the funding payments behind a classic card refund.
public interface IReceiptCardReader
{
  Task<IReadOnlyDictionary<Guid, ReceiptCardInfo>> Read(IReadOnlyCollection<Guid> paymentIds);
}

public class ReceiptCardReader(MainDbContext db) : IReceiptCardReader
{
  public async Task<IReadOnlyDictionary<Guid, ReceiptCardInfo>> Read(IReadOnlyCollection<Guid> paymentIds) =>
    paymentIds.Count == 0
      ? new Dictionary<Guid, ReceiptCardInfo>()
      : (await db.Payments.AsNoTracking().Where(x => paymentIds.Contains(x.Id))
          .Select(x => new { x.Id, x.CardBrand, x.CardLast4, x.Method }).ToListAsync())
        .ToDictionary(x => x.Id, x => new ReceiptCardInfo(x.CardBrand, x.CardLast4, x.Method));
}

public class WithdrawalReceiptService(
  IWithdrawalRepository withdrawals,
  IReceiptCardReader cards,
  IWithdrawalReceiptPdf pdf,
  IOptionsMonitor<WithdrawalOption> options,
  ILogger<WithdrawalReceiptService> logger
) : IWithdrawalReceiptService
{
  public async Task<Result<WithdrawalReceiptFile>> Get(Guid id, string? onlyUserId)
  {
    try
    {
      var read = await withdrawals.Get(id, onlyUserId).NullToError(id.ToString());
      if (read.IsFailure()) return read.FailureOrDefault();
      var w = read.Get();
      if (WithdrawalReceiptBuilder.Unavailable(w) is { } problem)
        return new WithdrawalPiecesException(problem, 409, "This withdrawal is not final yet, so it has no receipt.");

      var payments = await cards.Read(w.Refunds.Select(r => r.PaymentId).Distinct().ToArray());
      var bytes = pdf.Render(w, payments, options.CurrentValue.SenderBusinessName);
      return new WithdrawalReceiptFile(bytes, $"withdrawal-receipt-{id}.pdf");
    }
    catch (WithdrawalReceiptUnavailableException e)
    {
      return new WithdrawalPiecesException(e.Code, 409, e.Message);
    }
    catch (Exception e)
    {
      // the withdrawal id only: nothing about the customer, card or payee goes into the log
      logger.LogError(e, "Withdrawal receipt could not be rendered for {WithdrawalId}", id);
      return e;
    }
  }
}
