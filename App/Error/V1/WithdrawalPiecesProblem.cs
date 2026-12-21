using System.Text.Json.Serialization;

namespace App.Error.V1;

// Problem of the withdrawal-by-pieces endpoints; `code` is the contract's
// problem code (piece_not_found, amount_invalid, pieces_not_enabled, ...)
public class WithdrawalPiecesProblem(string code, string detail,
  App.Modules.Withdrawals.API.V1.WithdrawalQuoteRes? quote = null, Guid? withdrawalId = null, decimal? available = null, bool? legacyWithdrawal = null) : IDomainProblem
{
  // pieces_unavailable (D1): this wallet's pieces cannot be built exactly, so it keeps the classic
  // withdrawal form (POST Withdrawal with method + amount, no source)
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public bool? LegacyWithdrawal => legacyWithdrawal;
  // amount_exceeds_available on a source quote / create: what the source holds
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public decimal? Available => available;
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public Guid? WithdrawalId => withdrawalId;
  [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
  public App.Modules.Withdrawals.API.V1.WithdrawalQuoteRes? Quote => quote;
  [JsonIgnore] public string Id => code;
  [JsonIgnore] public string Title => "Withdrawal pieces problem";
  [JsonIgnore] public string Version => "v1";
  public string Code => code;
  public string Detail => detail;
}
