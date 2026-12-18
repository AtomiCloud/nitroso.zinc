namespace Domain.Exceptions;

// A problem with a withdrawal-by-pieces request (pieces / quote). Code is the
// stable problem code of docs/withdrawal-pieces-api.md (e.g. piece_not_found);
// Status is the HTTP status the API layer answers with.
public class WithdrawalPiecesException(string code, int status, string message) : Exception(message)
{
  public string Code => code;
  public int Status => status;
}
