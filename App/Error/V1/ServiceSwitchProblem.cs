using System.Text.Json.Serialization;

namespace App.Error.V1;

// A refused pause / resume (same state again: 409 'unchanged'). Code is one of Domain.ServiceSwitch.ServiceSwitchCodes.
public class ServiceSwitchProblem(string code, string detail) : IDomainProblem
{
  [JsonIgnore] public string Id => code;
  [JsonIgnore] public string Title => "Service switch change refused";
  [JsonIgnore] public string Version => "v1";
  public string Code => code;
  public string Detail => detail;
}
