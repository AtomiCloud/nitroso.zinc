using System.Transactions;
using CSharp_Result;
using Domain;
using App.StartUp.Database;
using App.StartUp.Options;
using Microsoft.Extensions.Options;

namespace App.Modules.System;

public class TransactionManager(ILogger<TransactionManager> logger, MainDbContext? db = null,
  IOptions<AppOption>? options = null) : ITransactionManager
{
  public async Task<Result<T>> Start<T>(Func<Task<Result<T>>> func)
  {
    try
    {
      using var scope = new TransactionScope(
        TransactionScopeOption.Required,
        new TransactionOptions() { IsolationLevel = IsolationLevel.RepeatableRead },
        TransactionScopeAsyncFlowOption.Enabled
      );
      var r = await func();
      if (r.IsSuccess())
      {
        // force eval
        var s = r.Get();
        scope.Complete();
        return s;
      }

      var e = r.FailureOrDefault();
      logger.LogError(e, "Transaction failed");
      DiscardFailedPieceState();
      return e;
    }
    catch { DiscardFailedPieceState(); throw; }
  }

  // A database rollback cannot roll back EF's identity map. A subsequent
  // operation in this request must never flush abandoned wallet/lot changes.
  // The disabled feature retains the existing legacy transaction behavior.
  private void DiscardFailedPieceState()
  {
    if (options?.Value.WalletPiecesEnabled == true) db?.ChangeTracker.Clear();
  }
}
