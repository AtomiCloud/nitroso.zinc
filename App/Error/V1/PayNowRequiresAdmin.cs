using System.ComponentModel;
using System.Text.Json.Serialization;

namespace App.Error.V1;

[Description("A PayNow withdrawal can only be approved by a human admin, not by the machine identity (tin)")]
public class PayNowRequiresAdmin : IDomainProblem
{
  public PayNowRequiresAdmin() { }

  public PayNowRequiresAdmin(string detail) => this.Detail = detail;

  [JsonIgnore]
  public string Id => "paynow_requires_admin";

  [JsonIgnore]
  public string Title => "PayNow approval requires an admin";

  [JsonIgnore]
  public string Version => "v1";

  public string Code => this.Id;

  public string Detail { get; } = string.Empty;
}
