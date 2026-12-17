using System.Text.Json.Serialization;
namespace App.Error.V1;
public class PayoutGatewayProblem(string detail) : IDomainProblem
{
  [JsonIgnore] public string Id => "payout_gateway_error";
  [JsonIgnore] public string Title => "PayNow payout needs review";
  [JsonIgnore] public string Version => "v1";
  public string Detail => detail;
}
