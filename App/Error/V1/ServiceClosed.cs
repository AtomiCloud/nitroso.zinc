using System.ComponentModel;
using System.Text.Json.Serialization;

namespace App.Error.V1;

// BunnyBooker wind-down kill switch: a feature the operator has switched off in config
// (Payment:DepositsEnabled / Booking:NewBookingsEnabled). Answers 409 with a stable code.
[Description("A feature has been switched off by the operator (top-ups or new bookings)")]
public class ServiceClosed : IDomainProblem
{
  public const string DepositsDisabled = "deposits_disabled";
  public const string BookingsDisabled = "bookings_disabled";

  public ServiceClosed() : this(DepositsDisabled, string.Empty) { }

  public ServiceClosed(string code, string detail)
  {
    this.Code = code;
    this.Detail = detail;
  }

  public static ServiceClosed Deposits() =>
    new(DepositsDisabled, "Top-ups are closed. Withdrawals, cancellations and existing bookings still work.");

  public static ServiceClosed Bookings() =>
    new(BookingsDisabled, "New bookings are closed. Withdrawals, cancellations and existing bookings still work.");

  [JsonIgnore]
  public string Id => this.Code;

  [JsonIgnore]
  public string Title => "Service closed";

  [JsonIgnore]
  public string Version => "v1";

  [Description("deposits_disabled or bookings_disabled")]
  public string Code { get; }

  public string Detail { get; }
}
