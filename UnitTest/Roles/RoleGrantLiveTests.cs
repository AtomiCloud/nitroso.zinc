using App.Modules.Admin.Data;
using App.Modules.Roles.Data;
using App.Modules.Users.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Audit;
using Domain.Roles;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Admin;
using UnitTest.Wallets;

namespace UnitTest.Roles;

// Zinc-managed staff roles (!A174) on REAL Postgres (opt-in: ZINC_TEST_POSTGRES_BIN): grant / revoke,
// the last-owner guard (including two owners revoking each other at the same moment), and one admin
// audit trail row per change, written in the change's own transaction.
public class RoleGrantLiveTests(WalletPiecesLivePostgres pg) : IClassFixture<WalletPiecesLivePostgres>
{
  private static RoleGrantRepository Repo(MainDbContext db, string actor, IAdminAuditLog? log = null) =>
    new(db, log ?? AdminAuditKit.Log(db, new TestAuditActor { Id = actor }), NullLogger<RoleGrantRepository>.Instance);

  // every test starts from no grants / sightings (the guard counts table-wide)
  private async Task<string[]> Fresh(int users)
  {
    await using var db = pg.Context();
    await db.Database.ExecuteSqlRawAsync("DELETE FROM \"UserRoleGrants\"; DELETE FROM \"RoleSightings\";");
    var ids = Enumerable.Range(0, users).Select(i => $"u{i}-{Guid.NewGuid():N}").ToArray();
    foreach (var id in ids) db.Users.Add(new UserData { Id = id, Username = id });
    await db.SaveChangesAsync();
    return ids;
  }

  // default actor: a Descope (JWT) owner bootstrapping zinc grants
  private async Task<Result<RoleGrant>> Grant(string user, string role, string actor = "boot", bool actorJwtOwner = true)
  {
    await using var db = pg.Context();
    return await Repo(db, actor).Grant(user, role, actor, actorJwtOwner, "because");
  }

  private async Task<Result<RoleGrant>> Revoke(string user, string role, string actor, bool actorJwtOwner = false)
  {
    await using var db = pg.Context();
    return await Repo(db, actor).Revoke(user, role, actor, actorJwtOwner, "done");
  }

  private async Task<string[]> Active(string user)
  {
    await using var db = pg.Context();
    return (await Repo(db, "x").ActiveRoles(user)).Get();
  }

  private async Task<List<AdminAuditEventData>> Audit(string user)
  {
    await using var db = pg.Context();
    return await AdminAuditKit.Rows(db, q => q.Where(x => x.UserId == user && x.Type.StartsWith("role.")));
  }

  private static RoleGrantException Refusal<T>(Result<T> r)
  {
    r.IsFailure().Should().BeTrue();
    return r.FailureOrDefault().Should().BeOfType<RoleGrantException>().Subject;
  }

  [LocalPostgresFact]
  public async Task Grant_and_revoke_write_the_grant_history_and_one_audit_row_each()
  {
    var u = await Fresh(1);
    var granted = (await Grant(u[0], "ADMIN", "owner-1")).Get();
    granted.Role.Should().Be(StaffRoles.Admin);
    (await Active(u[0])).Should().Equal(StaffRoles.Admin);

    var revoked = (await Revoke(u[0], StaffRoles.Admin, "owner-1", actorJwtOwner: true)).Get();
    revoked.RevokedBy.Should().Be("owner-1");
    revoked.RevokeReason.Should().Be("done");
    (await Active(u[0])).Should().BeEmpty();

    await using (var db = pg.Context())
      (await db.UserRoleGrants.AsNoTracking().CountAsync(x => x.UserId == u[0])).Should().Be(1, "revoke stamps, never deletes");

    var rows = await Audit(u[0]);
    rows.Select(r => (r.Type, r.ActorId, r.SubjectId, r.Reason)).Should().Equal(
      (AdminAuditTypes.RoleGrant, "owner-1", (Guid?)granted.Id, "because"),
      (AdminAuditTypes.RoleRevoke, "owner-1", (Guid?)granted.Id, "done"));
    rows.Should().AllSatisfy(r => r.Details.Should().Contain(StaffRoles.Admin));
  }

  [LocalPostgresFact]
  public async Task Refusals_change_nothing_and_write_no_audit_row()
  {
    var u = await Fresh(1);
    Refusal(await Grant("nobody-" + Guid.NewGuid(), StaffRoles.Admin)).Code.Should().Be(RoleGrantCodes.UserNotFound);
    Refusal(await Grant(u[0], "superuser")).Code.Should().Be(RoleGrantCodes.InvalidRole);
    (await Grant(u[0], StaffRoles.Admin)).IsSuccess().Should().BeTrue();
    Refusal(await Grant(u[0], StaffRoles.Admin)).Code.Should().Be(RoleGrantCodes.AlreadyGranted);
    Refusal(await Revoke(u[0], StaffRoles.Owner, "o", actorJwtOwner: true)).Code.Should().Be(RoleGrantCodes.NotGranted);
    (await Audit(u[0])).Should().ContainSingle(r => r.Type == AdminAuditTypes.RoleGrant);
  }

  [LocalPostgresFact]
  public async Task A_failed_audit_write_rolls_the_grant_back()
  {
    var u = await Fresh(1);
    await using (var db = pg.Context())
      (await Repo(db, "o", new FailingAuditLog()).Grant(u[0], StaffRoles.Owner, "o", true, null)).IsFailure().Should().BeTrue();
    (await Active(u[0])).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task The_last_owner_zinc_can_see_cannot_be_revoked()
  {
    var u = await Fresh(2);
    await Grant(u[0], StaffRoles.Owner);
    Refusal(await Revoke(u[0], StaffRoles.Owner, u[0])).Code.Should().Be(RoleGrantCodes.LastOwner);
    (await Active(u[0])).Should().Equal(StaffRoles.Owner);
    (await Audit(u[0])).Should().NotContain(r => r.Type == AdminAuditTypes.RoleRevoke);

    // an admin grant is never guarded
    await Grant(u[1], StaffRoles.Admin);
    (await Revoke(u[1], StaffRoles.Admin, u[0])).IsSuccess().Should().BeTrue();

    // with a second zinc owner the first can go
    await Grant(u[1], StaffRoles.Owner);
    (await Revoke(u[0], StaffRoles.Owner, u[1])).IsSuccess().Should().BeTrue();
    Refusal(await Revoke(u[1], StaffRoles.Owner, u[1])).Code.Should().Be(RoleGrantCodes.LastOwner);
  }

  [LocalPostgresFact]
  public async Task A_caller_whose_own_jwt_is_owner_or_a_recently_seen_jwt_owner_counts()
  {
    var u = await Fresh(2);
    await Grant(u[0], StaffRoles.Owner);
    // the Descope owner calling: they stay an owner whatever zinc revokes
    (await Revoke(u[0], StaffRoles.Owner, "descope-owner", actorJwtOwner: true)).IsSuccess().Should().BeTrue();

    await Grant(u[0], StaffRoles.Owner);
    await using (var db = pg.Context())
    {
      // a JWT owner seen 40 days ago is too stale to count…
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"INSERT INTO \"RoleSightings\" (\"Id\", \"UserId\", \"Role\", \"LastSeenAt\") VALUES ({Guid.NewGuid()}, {u[1]}, 'owner', {DateTime.UtcNow.AddDays(-40)})");
    }
    Refusal(await Revoke(u[0], StaffRoles.Owner, u[0])).Code.Should().Be(RoleGrantCodes.LastOwner);

    // …one seen just now (the auth pipeline's upsert) does
    await using (var db = pg.Context())
      (await Repo(db, "x").RecordSightings(u[1], ["Owner", "admin", "tin"])).IsSuccess().Should().BeTrue();
    (await Revoke(u[0], StaffRoles.Owner, u[0])).IsSuccess().Should().BeTrue();

    await using (var db = pg.Context())
      (await db.RoleSightings.AsNoTracking().Where(x => x.UserId == u[1]).Select(x => x.Role).OrderBy(x => x).ToListAsync())
        .Should().Equal(StaffRoles.Admin, StaffRoles.Owner);
  }

  [LocalPostgresFact]
  public async Task Two_owners_revoking_each_other_at_once_always_leave_one_owner()
  {
    for (var round = 0; round < 15; round++)
    {
      var u = await Fresh(2);
      await Grant(u[0], StaffRoles.Owner);
      await Grant(u[1], StaffRoles.Owner);

      var gate = new TaskCompletionSource();
      var a = Task.Run(async () => { await gate.Task; return await Revoke(u[1], StaffRoles.Owner, u[0]); });
      var b = Task.Run(async () => { await gate.Task; return await Revoke(u[0], StaffRoles.Owner, u[1]); });
      gate.SetResult();
      var results = await Task.WhenAll(a, b);

      results.Count(r => r.IsSuccess()).Should().Be(1, $"round {round}");
      // the loser was revoked by the winner before its turn under the lock
      Refusal(results.Single(r => r.IsFailure())).Code.Should().Be(RoleGrantCodes.ActorNotOwner);
      await using var db = pg.Context();
      (await db.UserRoleGrants.AsNoTracking().CountAsync(x => x.Role == StaffRoles.Owner && x.RevokedAt == null))
        .Should().Be(1, $"round {round}");
    }
  }

  [LocalPostgresFact]
  public async Task Concurrent_identical_grants_make_one_active_grant()
  {
    var u = await Fresh(1);
    var gate = new TaskCompletionSource();
    var tasks = Enumerable.Range(0, 4)
      .Select(_ => Task.Run(async () => { await gate.Task; return await Grant(u[0], StaffRoles.Admin); })).ToArray();
    gate.SetResult();
    var results = await Task.WhenAll(tasks);
    results.Count(r => r.IsSuccess()).Should().Be(1);
    results.Where(r => r.IsFailure()).Should().AllSatisfy(r => Refusal(r).Code.Should().Be(RoleGrantCodes.AlreadyGranted));
  }

  [LocalPostgresFact]
  public async Task Members_list_zinc_grants_and_recent_jwt_staff_roles()
  {
    var u = await Fresh(2);
    await Grant(u[0], StaffRoles.Owner);
    await using (var db = pg.Context())
      await Repo(db, "x").RecordSightings(u[1], [StaffRoles.Admin]);
    await using var db2 = pg.Context();
    var members = (await Repo(db2, "x").Members()).Get();
    members.Select(m => m.UserId).Should().BeEquivalentTo(u);
    members.Single(m => m.UserId == u[0]).Grants.Should().ContainSingle(g => g.Role == StaffRoles.Owner);
    members.Single(m => m.UserId == u[1]).JwtRoles.Should().ContainSingle(s => s.Role == StaffRoles.Admin);
    members.Single(m => m.UserId == u[1]).Username.Should().Be(u[1]);
  }

  [LocalPostgresFact]
  public async Task A_revoked_owner_with_a_stale_cache_cannot_regrant_or_revoke()
  {
    var u = await Fresh(3);
    await Grant(u[0], StaffRoles.Owner);
    await Grant(u[1], StaffRoles.Owner);
    (await Revoke(u[1], StaffRoles.Owner, u[0])).IsSuccess().Should().BeTrue();

    // u[1] still passes OnlyOwner on a pod whose 30 s cache predates the revoke
    Refusal(await Grant(u[1], StaffRoles.Owner, u[1], actorJwtOwner: false)).Code.Should().Be(RoleGrantCodes.ActorNotOwner);
    Refusal(await Grant(u[2], StaffRoles.Owner, u[1], actorJwtOwner: false)).Code.Should().Be(RoleGrantCodes.ActorNotOwner);
    Refusal(await Revoke(u[0], StaffRoles.Owner, u[1])).Code.Should().Be(RoleGrantCodes.ActorNotOwner);
    (await Active(u[1])).Should().BeEmpty();
    (await Active(u[0])).Should().Equal(StaffRoles.Owner);
    (await Audit(u[2])).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task Two_of_three_owners_revoking_each_other_at_once_lose_only_one()
  {
    for (var round = 0; round < 10; round++)
    {
      var u = await Fresh(3);
      foreach (var id in u) await Grant(id, StaffRoles.Owner);

      var gate = new TaskCompletionSource();
      var a = Task.Run(async () => { await gate.Task; return await Revoke(u[1], StaffRoles.Owner, u[0]); });
      var b = Task.Run(async () => { await gate.Task; return await Revoke(u[0], StaffRoles.Owner, u[1]); });
      gate.SetResult();
      var results = await Task.WhenAll(a, b);

      results.Count(r => r.IsSuccess()).Should().Be(1, $"round {round}");
      Refusal(results.Single(r => r.IsFailure())).Code.Should().Be(RoleGrantCodes.ActorNotOwner);
      await using var db = pg.Context();
      (await db.UserRoleGrants.AsNoTracking().CountAsync(x => x.Role == StaffRoles.Owner && x.RevokedAt == null))
        .Should().Be(2, $"round {round}");
    }
  }
}
