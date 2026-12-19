using System.Net.Mime;
using App.Error.V1;
using App.Modules.Common;
using App.StartUp.Options.Auth;
using App.StartUp.Registry;
using App.StartUp.Services.Auth;
using App.Utility;
using Asp.Versioning;
using CSharp_Result;
using Domain.Roles;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace App.Modules.Roles.API.V1;

public record MyRolesRes(string UserId, string[] Roles, bool Admin, bool Owner);

public record RoleGrantRes(
  Guid Id, string UserId, string Role, string GrantedBy, DateTime GrantedAt, string? Reason,
  string? RevokedBy, DateTime? RevokedAt, string? RevokeReason, bool Active);

public record RoleSightingRes(string Role, DateTime LastSeenAt);

// Grants = zinc grants (revocable here); JwtRoles = staff roles zinc saw on the user's validated Descope
// token in the last 2 days (read-only: only removable in Descope). Username / Email come from the
// user sync, which reads UNVERIFIED tokens: self-reported, never proof of identity — UserId (the validated
// JWT sub) is the identity.
public record RoleMemberRes(
  string UserId, string? Username, string? Email, RoleGrantRes[] Grants, RoleSightingRes[] JwtRoles,
  string[] EffectiveRoles);

public record GrantRoleReq(string? UserId, string? Role, string? Reason);

public static class RoleMapper
{
  public static RoleGrantRes ToRes(this RoleGrant g) => new(
    g.Id, g.UserId, g.Role, g.GrantedBy, g.GrantedAt, g.Reason, g.RevokedBy, g.RevokedAt, g.RevokeReason, g.Active);

  public static RoleMemberRes ToRes(this RoleMember m) => new(
    m.UserId, m.Username, m.Email, m.Grants.Select(g => g.ToRes()).ToArray(),
    m.JwtRoles.Select(s => new RoleSightingRes(s.Role, s.LastSeenAt)).ToArray(),
    StaffRoles.Effective(m.JwtRoles.Select(s => s.Role), m.Grants.Select(g => g.Role)));
}

// Staff role management inside zinc (owner decision !A174). Effective roles = Descope JWT roles ∪
// active zinc grants (owner ⇒ admin), applied per request by RoleGrantClaimsTransformation.
// Everything except /me is OWNER only. Limits (documented for the owner):
//  * zinc cannot remove a role that comes from the Descope JWT — only zinc grants are revocable here;
//  * a revoked zinc grant keeps working for up to RoleGrantCache.Ttl (30 s) in other pods for every
//    OTHER route — but never for granting / revoking: the repository re-checks the actor under its lock;
//  * the last-owner guard counts zinc owner grants, JWT owners zinc has seen on a validated token in
//    the last 2 days, and the caller's own JWT owner role — Descope owners zinc never saw don't count.
[ApiVersion(1.0)]
[ApiController]
[Consumes(MediaTypeNames.Application.Json)]
[Route("api/v{version:apiVersion}/roles")]
public class RoleController(
  IRoleGrantRepository repo,
  IRoleGrantCache cache,
  IOptionsMonitor<AuthOption> auth,
  IAuthHelper h
) : AtomiControllerBase(h)
{
  // the caller's EFFECTIVE staff roles (any signed-in user; the frontend uses it to show/hide pages)
  [Authorize, HttpGet("me")]
  public ActionResult<MyRolesRes> Me()
  {
    var roles = h.FieldToScope(this.User, AuthRoles.Field)
      .Select(StaffRoles.Normalize).OfType<string>().Distinct().ToArray();
    var effective = StaffRoles.Effective(roles, []);
    return this.Ok(new MyRolesRes(this.Sub() ?? "", effective,
      effective.Contains(StaffRoles.Admin), effective.Contains(StaffRoles.Owner)));
  }

  [Authorize(Policy = AuthPolicies.OnlyOwner), HttpGet]
  public async Task<ActionResult<IEnumerable<RoleMemberRes>>> Members()
  {
    var x = await repo.Members(this.HttpContext.RequestAborted)
      .Then(ms => ms.Select(m => m.ToRes()), Errors.MapNone);
    return this.ReturnResult(x);
  }

  [Authorize(Policy = AuthPolicies.OnlyOwner), HttpGet("grants")]
  public async Task<ActionResult<IEnumerable<RoleGrantRes>>> Grants([FromQuery] bool includeRevoked = false)
  {
    var x = await repo.List(includeRevoked, this.HttpContext.RequestAborted)
      .Then(gs => gs.Select(g => g.ToRes()), Errors.MapNone);
    return this.ReturnResult(x);
  }

  [Authorize(Policy = AuthPolicies.OnlyOwner), HttpPost("grants")]
  public async Task<ActionResult<RoleGrantRes>> Grant([FromBody] GrantRoleReq req)
  {
    var actor = this.Sub();
    var jwtOwner = this.User.JwtHasRole(auth.CurrentValue.Settings?.Issuer, AuthRoles.Owner);
    var x = await Task.FromResult(Validate(req.UserId, req.Role, req.Reason, actor))
      .ThenAwait(v => repo.Grant(v.UserId, v.Role, actor!, jwtOwner, req.Reason))
      .Then(g => { cache.Invalidate(g.UserId); return g.ToRes(); }, Errors.MapNone);
    return this.ReturnResult(x);
  }

  [Authorize(Policy = AuthPolicies.OnlyOwner), HttpDelete("grants/{userId}/{role}")]
  public async Task<ActionResult<RoleGrantRes>> Revoke(string userId, string role, [FromQuery] string? reason)
  {
    var actor = this.Sub();
    var jwtOwner = this.User.JwtHasRole(auth.CurrentValue.Settings?.Issuer, AuthRoles.Owner);
    var x = await Task.FromResult(Validate(userId, role, reason, actor))
      .ThenAwait(v => repo.Revoke(v.UserId, v.Role, actor!, jwtOwner, reason))
      .Then(g => { cache.Invalidate(g.UserId); return g.ToRes(); }, Errors.MapNone);
    return this.ReturnResult(x);
  }

  private static Result<(string UserId, string Role)> Validate(string? userId, string? role, string? reason,
    string? actor)
  {
    var errors = new Dictionary<string, string[]>();
    if (string.IsNullOrWhiteSpace(actor)) errors["Actor"] = ["The caller has no subject"];
    if (string.IsNullOrWhiteSpace(userId) || userId.Length > 128) errors["UserId"] = ["UserId is required (max 128)"];
    var canonical = StaffRoles.Normalize(role);
    if (canonical == null) errors["Role"] = ["Role must be admin or owner"];
    if (reason is { Length: > 1024 }) errors["Reason"] = ["Reason must be at most 1024 characters"];
    return errors.Count == 0
      ? (userId!.Trim(), canonical!)
      : new ValidationError("Invalid role change", errors).ToException();
  }
}
