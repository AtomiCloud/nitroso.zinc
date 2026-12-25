using System.Net.Mime;
using App.Error.V1;
using App.Modules.Common;
using App.StartUp.Options;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain.ServiceSwitch;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace App.Modules.ServiceSwitches.API.V1;

// GET Service/switches
public record ServiceStatusRes(bool DepositsEnabled, bool NewBookingsEnabled);

// one switch as stored: a missing row = enabled with nulls
public record ServiceSwitchRes(bool Enabled, DateTime? ChangedAt, string? ChangedBy, string? Reason);

// Action: "paused" or "resumed"; Key: "deposits" or "new_bookings"
public record ServiceSwitchHistoryItemRes(string Key, bool Enabled, string Action, DateTime ChangedAt, string ChangedBy, string Reason);

public record ServiceSwitchViewRes(
  ServiceSwitchRes Deposits,
  ServiceSwitchRes NewBookings,
  IReadOnlyList<ServiceSwitchHistoryItemRes> History
);

public record SetServiceSwitchReq(bool? Enabled, string? Reason);

public static class ServiceSwitchMapper
{
  public static ServiceSwitchRes ToRes(this ServiceSwitchState s) => new(s.Enabled, s.ChangedAt, s.ChangedBy, s.Reason);

  public static ServiceSwitchViewRes ToRes(this ServiceSwitchView v) => new(
    v.Deposits.ToRes(), v.NewBookings.ToRes(),
    v.History.Select(h => new ServiceSwitchHistoryItemRes(h.Key, h.Enabled, h.Action, h.ChangedAt, h.ChangedBy, h.Reason)).ToArray());
}

// The pause buttons. Config (Payment:DepositsEnabled / Booking:NewBookingsEnabled) stays a hard floor: config
// off = closed whatever the database says. The switches are read by exactly two guards (start of a top-up,
// purchase by a customer) and the two reads that tell the client about them; nothing else ever looks.
[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/[controller]")]
public class ServiceController(IServiceSwitchStore store, IServiceStatusReader status, IAuthHelper h)
  : AtomiControllerBase(h)
{
  // Anonymous (the web app polls it before sign-in): the effective value, a 5 s per-pod cache.
  [AllowAnonymous, HttpGet("switches")]
  public async Task<ActionResult<ServiceStatusRes>> Switches(
    [FromServices] IOptionsSnapshot<PaymentOption> payment,
    [FromServices] IOptionsSnapshot<BookingOption> booking
  )
  {
    var s = await status.Status();
    return this.Ok(new ServiceStatusRes(
      payment.Value.DepositsEnabled && s.DepositsEnabled,
      booking.Value.NewBookingsEnabled && s.NewBookingsEnabled));
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpGet("switches/history")]
  public async Task<ActionResult<ServiceSwitchViewRes>> History()
  {
    var x = await store.View(ServiceSwitchRules.MaxHistory)
      .Then(v => v.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  [Authorize(Policy = AuthPolicies.OnlyAdmin), HttpPut("switches/{key}")]
  public async Task<ActionResult<ServiceSwitchViewRes>> Set(string key, [FromBody] SetServiceSwitchReq req)
  {
    var actor = this.Sub();
    var x = await Task.FromResult(Validate(key, req, actor))
      .ThenAwait(v => store.Flip(v.Key, v.Enabled, v.Reason, actor!))
      .ThenAwait(_ =>
      {
        // this pod answers the next public read from the database (other pods catch up within 5 s)
        status.Invalidate();
        return store.View(ServiceSwitchRules.MaxHistory);
      })
      .Then(v => v.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  private static Result<(string Key, bool Enabled, string Reason)> Validate(string key, SetServiceSwitchReq? req, string? actor)
  {
    var errors = new Dictionary<string, string[]>();
    if (string.IsNullOrWhiteSpace(actor)) errors["Actor"] = ["The caller has no subject"];
    if (!ServiceSwitchKeys.IsKnown(key))
      errors["Key"] = [$"The switch must be one of: {string.Join(", ", ServiceSwitchKeys.All)}"];
    if (req?.Enabled == null) errors["Enabled"] = ["enabled (true or false) is required"];
    var reason = ServiceSwitchRules.CleanReason(req?.Reason);
    if (reason == null)
      errors["Reason"] = [$"A reason of {ServiceSwitchRules.MinReason} to {ServiceSwitchRules.MaxReason} characters is required"];
    return errors.Count == 0
      ? (key, req!.Enabled!.Value, reason!)
      : new ValidationError("Invalid service switch change", errors).ToException();
  }
}
