using System.Net.Mime;
using App.Error.V1;
using App.Modules.Common;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain.CashFloat;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Modules.CashFloat.API.V1;

public record CashFloatTotalsRes(
  int WalletCount, decimal Usable, decimal WithdrawReserve, decimal BookingReserve, decimal Total,
  int UsableWallets, int WithdrawingWallets, int InBookingsWallets, int AnyMoneyWallets);

public record CashFloatExclusionRes(
  string UserId, string? Username, string? Email, string Note, string AddedBy, DateTime AddedAt, Guid? WalletId,
  decimal Usable, decimal WithdrawReserve, decimal BookingReserve);

public record CashFloatBalanceRes(string Currency, decimal Available, decimal Pending, decimal Total);

// Available=false: the gateway could not be read (the float above is still right)
public record AirwallexFloatRes(bool Available, DateTime? AsOf, IReadOnlyList<CashFloatBalanceRes> Balances);

public record CashFloatCoverRes(decimal AirwallexAvailable, decimal Owed, decimal Margin, bool Covers);

public record CashFloatRes(
  DateTime GeneratedAt, string Currency, CashFloatTotalsRes Customers, CashFloatTotalsRes Excluded,
  IReadOnlyList<CashFloatExclusionRes> Exclusions, AirwallexFloatRes Airwallex, CashFloatCoverRes? Cover);

// Identifier = a user id or an email
public record ExcludeWalletReq(string? Identifier, string? Note);

public static class CashFloatMapper
{
  public static CashFloatTotalsRes ToRes(this CashFloatTotals t) =>
    new(t.WalletCount, t.Usable, t.WithdrawReserve, t.BookingReserve, t.Total, t.UsableWallets, t.WithdrawingWallets,
      t.InBookingsWallets, t.AnyMoneyWallets);

  public static CashFloatExclusionRes ToRes(this CashFloatExclusion e) =>
    new(e.UserId, e.Username, e.Email, e.Note, e.AddedBy, e.AddedAt, e.WalletId, e.Usable, e.WithdrawReserve, e.BookingReserve);

  public static CashFloatRes ToRes(this CashFloatOverview o) => new(
    o.GeneratedAt, o.Currency, o.Customers.ToRes(), o.Excluded.ToRes(), o.Exclusions.Select(x => x.ToRes()).ToArray(),
    new AirwallexFloatRes(o.Airwallex.Available, o.Airwallex.AsOf,
      o.Airwallex.Balances.Select(b => new CashFloatBalanceRes(b.Currency, b.Available, b.Pending, b.Total)).ToArray()),
    o.Cover == null ? null : new CashFloatCoverRes(o.Cover.AirwallexAvailable, o.Cover.Owed, o.Cover.Margin, o.Cover.Covers));
}

// OWNER only: what customers hold in wallets (Usable / being withdrawn / in bookings), minus the wallets
// the owner excluded, next to the Airwallex balance. The trend by day is NOT offered: the ledger does not
// split a day's movements into the three parts exactly, and zinc will not show numbers it cannot prove.
[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/admin/cash-float")]
public class CashFloatController(ICashFloatRepository repo, IAirwallexBalanceSource gateway, IAuthHelper h)
  : AtomiControllerBase(h)
{
  [Authorize(Policy = AuthPolicies.OnlyOwner), HttpGet]
  public async Task<ActionResult<CashFloatRes>> Get()
  {
    var x = await this.GuardRoleIgnoreCaseAsync(AuthRoles.Owner)
      .ThenAwait(_ => repo.Overview(gateway, this.HttpContext.RequestAborted))
      .Then(o => o.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  [Authorize(Policy = AuthPolicies.OnlyOwner), HttpPost("exclusions")]
  public async Task<ActionResult<CashFloatExclusionRes>> Exclude([FromBody] ExcludeWalletReq req)
  {
    var actor = this.Sub();
    var x = await this.GuardRoleIgnoreCaseAsync(AuthRoles.Owner)
      .ThenAwait(_ => Task.FromResult(Validate(req, actor)))
      .ThenAwait(v => repo.Exclude(v.Identifier, v.Note, actor!))
      .Then(e => e.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  [Authorize(Policy = AuthPolicies.OnlyOwner), HttpDelete("exclusions/{userId}")]
  public async Task<ActionResult<CashFloatExclusionRes>> Include(string userId)
  {
    var actor = this.Sub();
    var x = await this.GuardRoleIgnoreCaseAsync(AuthRoles.Owner)
      .ThenAwait(_ => Task.FromResult(CheckActor(userId, actor)))
      .ThenAwait(id => repo.Include(id, actor!))
      .Then(e => e.ToRes(), Errors.MapNone);
    return this.ReturnResult(x);
  }

  private static Result<string> CheckActor(string userId, string? actor) =>
    string.IsNullOrWhiteSpace(actor)
      ? new ValidationError("Invalid request", new Dictionary<string, string[]> { ["Actor"] = ["The caller has no subject"] }).ToException()
      : userId;

  private static Result<(string Identifier, string Note)> Validate(ExcludeWalletReq req, string? actor)
  {
    var errors = new Dictionary<string, string[]>();
    if (string.IsNullOrWhiteSpace(actor)) errors["Actor"] = ["The caller has no subject"];
    if (string.IsNullOrWhiteSpace(req.Identifier) || req.Identifier.Length > 256)
      errors["Identifier"] = ["A user id or email is required (max 256)"];
    if (string.IsNullOrWhiteSpace(req.Note) || req.Note.Trim().Length > 512)
      errors["Note"] = ["A note is required (max 512)"];
    return errors.Count == 0
      ? (req.Identifier!.Trim(), req.Note!.Trim())
      : new ValidationError("Invalid cash float change", errors).ToException();
  }
}
