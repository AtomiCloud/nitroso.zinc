using System.ComponentModel;
using System.Text.Json.Serialization;

namespace App.Error.V1;

[Description("The wallet already has the maximum number of unpaid payment intents")]
public class TooManyOutstandingPayments : IDomainProblem
{
  public TooManyOutstandingPayments() { }

  public TooManyOutstandingPayments(string detail, int limit, int outstanding)
  {
    this.Detail = detail;
    this.Limit = limit;
    this.Outstanding = outstanding;
  }

  [JsonIgnore]
  public string Id { get; } = "too_many_outstanding_payments";

  [JsonIgnore]
  public string Title { get; } = "Too Many Outstanding Payments";

  [JsonIgnore]
  public string Version { get; } = "v1";

  public string Detail { get; } = string.Empty;

  [Description("The most unpaid payment intents a wallet may hold")]
  public int Limit { get; }

  [Description("How many unpaid payment intents the wallet holds now")]
  public int Outstanding { get; }
}
