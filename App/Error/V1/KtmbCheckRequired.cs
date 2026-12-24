using System.ComponentModel;
using System.Text.Json.Serialization;

namespace App.Error.V1;

[Description(
  "The booking is in manual intervention and KTMB may hold a paid ticket for it. A check of our KTMB account was started; the booking can be cancelled with a refund once KTMB confirms it has no ticket"
)]
public class KtmbCheckRequired : IDomainProblem
{
  public KtmbCheckRequired() { }

  public KtmbCheckRequired(string detail, string bookingId, string? lastCheck)
  {
    this.Detail = detail;
    this.BookingId = bookingId;
    this.LastCheck = lastCheck;
  }

  [JsonIgnore]
  public string Id { get; } = "ktmb_check_required";

  [JsonIgnore]
  public string Title { get; } = "KTMB Check Required";

  [JsonIgnore]
  public string Version { get; } = "v1";

  public string Detail { get; } = string.Empty;

  [Description("The booking being checked")]
  public string BookingId { get; } = string.Empty;

  [Description(
    "The answer of the last KTMB check before this request (Pending, Found, NotFound, Departed, Error); null if it was never checked. NotFound means that answer is too old to use"
  )]
  public string? LastCheck { get; }
}
