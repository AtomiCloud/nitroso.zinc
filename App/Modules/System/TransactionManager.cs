using System.Data.Common;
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
  private const int SerializableAttempts = 5;

  public Task<Result<T>> Start<T>(Func<Task<Result<T>>> func) => this.Run(func, IsolationLevel.RepeatableRead);

  public async Task<Result<T>> StartSerializable<T>(Func<Task<Result<T>>> func)
  {
    for (var attempt = 1; ; attempt++)
    {
      Exception conflict;
      try
      {
        var r = await this.Run(func, IsolationLevel.Serializable);
        if (r.IsSuccess() || !IsConflict(r.FailureOrDefault()) || attempt == SerializableAttempts) return r;
        conflict = r.FailureOrDefault()!;
      }
      // a conflict found at COMMIT is thrown when the scope is disposed
      catch (Exception e) when (IsConflict(e))
      {
        if (attempt == SerializableAttempts) return e;
        conflict = e;
      }

      logger.LogInformation(conflict, "Serializable transaction lost to a concurrent one, attempt {Attempt}", attempt);
      // the next attempt must read the database, not the rows this one left tracked
      db?.ChangeTracker.Clear();
      await Task.Delay(Random.Shared.Next(10, 50) * attempt);
    }
  }

  private async Task<Result<T>> Run<T>(Func<Task<Result<T>>> func, IsolationLevel isolation)
  {
    try
    {
      using var scope = new TransactionScope(
        TransactionScopeOption.Required,
        new TransactionOptions() { IsolationLevel = isolation },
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

  // serialization failure or deadlock, however deep EF or the scope wrapped it
  private static bool IsConflict(Exception? e)
  {
    for (; e != null; e = e.InnerException)
      if (e is DbException { SqlState: "40001" or "40P01" }) return true;
    return false;
  }

  // A database rollback cannot roll back EF's identity map. A subsequent
  // operation in this request must never flush abandoned wallet/lot changes.
  // The disabled feature retains the existing legacy transaction behavior.
  private void DiscardFailedPieceState()
  {
    if (options?.Value.WalletPiecesEnabled == true) db?.ChangeTracker.Clear();
  }
}
