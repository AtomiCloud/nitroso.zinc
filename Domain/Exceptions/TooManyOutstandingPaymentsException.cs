namespace Domain.Exceptions;

// The wallet already has the maximum number of unpaid payment intents (created within the
// window): pay or cancel one, or wait for them to age out, before creating another.
public class TooManyOutstandingPaymentsException(string? message, int limit, int outstanding)
  : Exception(message)
{
  public int Limit { get; } = limit;
  public int Outstanding { get; } = outstanding;
}
