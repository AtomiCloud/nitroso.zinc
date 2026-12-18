using System.Text.Json.Serialization;

namespace App.Error.V1;

// Problem of the withdrawal-by-pieces endpoints; `code` is the contract's
// problem code (piece_not_found, amount_invalid, pieces_not_enabled, ...)
public class WithdrawalPiecesProblem(string code, string detail) : IDomainProblem
{
  [JsonIgnore] public string Id => code;
  [JsonIgnore] public string Title => "Withdrawal pieces problem";
  [JsonIgnore] public string Version => "v1";
  public string Code => code;
  public string Detail => detail;
}
