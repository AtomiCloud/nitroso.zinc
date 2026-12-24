using CSharp_Result;

namespace Domain;

public interface ITransactionManager
{
  Task<Result<T>> Start<T>(Func<Task<Result<T>>> func);

  // For a check over rows this transaction does not write (a count against a cap): two such transactions at once
  // give the same result as one after the other. The losing one runs again and sees what the winner committed,
  // so func must do nothing outside the database.
  Task<Result<T>> StartSerializable<T>(Func<Task<Result<T>>> func) => this.Start(func);
}
