using System.Text.Json.Serialization;
namespace App.Error.V1;
public class PayeeNameProblem(string code, string detail) : IDomainProblem
{
  [JsonIgnore] public string Id => code;
  [JsonIgnore] public string Title => "Invalid payee name";
  [JsonIgnore] public string Version => "v1";
  public string Code => code;
  public string Detail => detail;
}
