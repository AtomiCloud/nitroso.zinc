using System.Text.Json.Serialization;

namespace App.Error.V1;

// A refused staff role grant / revoke (!A174). Code is one of Domain.Roles.RoleGrantCodes, e.g.
// role_last_owner when the revoke would leave no owner zinc can see.
public class RoleGrantProblem(string code, string detail) : IDomainProblem
{
  [JsonIgnore] public string Id => code;
  [JsonIgnore] public string Title => "Role change refused";
  [JsonIgnore] public string Version => "v1";
  public string Code => code;
  public string Detail => detail;
}
