using System.Text.Json.Serialization;

namespace App.Error.V1;

// A refused cash float change (exclude / put back a wallet). Code is one of Domain.CashFloat.CashFloatCodes.
public class CashFloatProblem(string code, string detail) : IDomainProblem
{
  [JsonIgnore] public string Id => code;
  [JsonIgnore] public string Title => "Cash float change refused";
  [JsonIgnore] public string Version => "v1";
  public string Code => code;
  public string Detail => detail;
}
