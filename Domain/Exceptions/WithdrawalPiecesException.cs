namespace Domain.Exceptions;

// A problem with a withdrawal-by-pieces request (pieces / quote). Code is the
// stable problem code of docs/withdrawal-pieces-api.md (e.g. piece_not_found);
// Status is the HTTP status the API layer answers with.
public class WithdrawalPiecesException(string code, int status, string message,
  Domain.Withdrawal.Pieces.WithdrawalQuote? quote = null, Guid? withdrawalId = null, decimal? available = null, bool? legacyWithdrawal = null) : Exception(message)
{
  // pieces_unavailable (D1): true when this wallet keeps the classic withdrawal form instead
  public bool? LegacyWithdrawal => legacyWithdrawal;
  // amount_exceeds_available on a source quote: what the source holds (data.available)
  public decimal? Available => available;
  public Guid? WithdrawalId => withdrawalId;
  public Domain.Withdrawal.Pieces.WithdrawalQuote? Quote => quote;
  public string Code => code;
  public int Status => status;
}
