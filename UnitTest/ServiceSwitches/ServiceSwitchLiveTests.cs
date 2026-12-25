using App.Modules.Admin.Data;
using App.Modules.ServiceSwitches.Data;
using App.Modules.Users.Data;
using App.StartUp.Database;
using CSharp_Result;
using Domain.Audit;
using Domain.ServiceSwitch;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using UnitTest.Admin;
using UnitTest.Wallets;

namespace UnitTest.ServiceSwitches;

// The pause buttons on REAL Postgres (opt-in: ZINC_TEST_POSTGRES_BIN): one transaction per flip (row + audit row),
// the fresh primary-key read the guards use, the history, and what happens when the audit write or the read fails.
public class ServiceSwitchLiveTests(WalletPiecesLivePostgres pg) : IClassFixture<WalletPiecesLivePostgres>
{
  private static ServiceSwitchStore Store(MainDbContext db, string actor, IAdminAuditLog? log = null) =>
    new(db, log ?? AdminAuditKit.Log(db, new TestAuditActor { Id = actor }), NullLogger<ServiceSwitchStore>.Instance);

  // the audit trail is append-only, so every test uses its own actor id and starts with empty switches
  private async Task<string> Fresh()
  {
    await using var db = pg.Context();
    await db.Database.ExecuteSqlRawAsync("DELETE FROM \"ServiceSwitches\"");
    return $"actor-{Guid.NewGuid():N}";
  }

  private async Task<Result<ServiceSwitchState>> Flip(string actor, string key, bool enabled, string reason = "because")
  {
    await using var db = pg.Context();
    return await Store(db, actor).Flip(key, enabled, reason, actor);
  }

  private async Task<bool> IsOpen(string key)
  {
    await using var db = pg.Context();
    return await Store(db, "x").IsOpen(key);
  }

  private async Task<List<AdminAuditEventData>> Audit(string actor)
  {
    await using var db = pg.Context();
    return await AdminAuditKit.Rows(db, q => q.Where(x => x.ActorId == actor));
  }

  [LocalPostgresFact]
  public async Task With_no_row_both_switches_are_open_and_the_view_shows_nulls()
  {
    await Fresh();
    (await IsOpen(ServiceSwitchKeys.Deposits)).Should().BeTrue();
    (await IsOpen(ServiceSwitchKeys.NewBookings)).Should().BeTrue();
    await using var db = pg.Context();
    (await Store(db, "x").ReadStatus()).Get().Should().Be(ServiceStatus.Open);
    var view = (await Store(db, "x").View(50)).Get();
    view.Deposits.Should().Be(ServiceSwitchState.Open("deposits"));
    view.NewBookings.Should().Be(ServiceSwitchState.Open("new_bookings"));
  }

  [LocalPostgresFact]
  public async Task A_pause_and_a_resume_each_write_the_row_and_one_audit_row_with_who_and_why()
  {
    var actor = await Fresh();
    (await Flip(actor, ServiceSwitchKeys.Deposits, false, "gateway maintenance")).IsSuccess().Should().BeTrue();
    (await IsOpen(ServiceSwitchKeys.Deposits)).Should().BeFalse("the very next read sees the pause: no cache");
    (await IsOpen(ServiceSwitchKeys.NewBookings)).Should().BeTrue();

    await using (var db = pg.Context())
    {
      var row = await db.Set<ServiceSwitchData>().AsNoTracking().SingleAsync(x => x.Key == "deposits");
      (row.Enabled, row.Reason, row.ChangedBy).Should().Be((false, "gateway maintenance", actor));
      row.ChangedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
    }

    (await Flip(actor, ServiceSwitchKeys.Deposits, true, "all clear")).IsSuccess().Should().BeTrue();
    (await IsOpen(ServiceSwitchKeys.Deposits)).Should().BeTrue();

    var rows = await Audit(actor);
    rows.Select(r => (r.Type, r.ActorId, r.Reason, r.SubjectKind)).Should().Equal(
      (AdminAuditTypes.ServiceDepositsPaused, actor, "gateway maintenance", "ServiceSwitch"),
      (AdminAuditTypes.ServiceDepositsResumed, actor, "all clear", "ServiceSwitch"));
    rows[0].Type.Should().Be("service.deposits_paused");
    rows[1].Type.Should().Be("service.deposits_resumed");
    rows[0].Details.Should().Contain("\"key\": \"deposits\"").And.Contain("\"enabled\": \"false\"");
  }

  [LocalPostgresFact]
  public async Task The_bookings_switch_uses_its_own_audit_types_and_leaves_deposits_alone()
  {
    var actor = await Fresh();
    (await Flip(actor, ServiceSwitchKeys.NewBookings, false, "pause")).IsSuccess().Should().BeTrue();
    (await Flip(actor, ServiceSwitchKeys.NewBookings, true, "resume")).IsSuccess().Should().BeTrue();
    (await Audit(actor)).Select(r => r.Type).Should().Equal("service.bookings_paused", "service.bookings_resumed");
    (await IsOpen(ServiceSwitchKeys.Deposits)).Should().BeTrue();
  }

  [LocalPostgresFact]
  public async Task The_same_state_again_is_a_409_unchanged_and_writes_no_audit_row()
  {
    var actor = await Fresh();
    // open -> "resume" is unchanged, with no row at all
    var first = await Flip(actor, ServiceSwitchKeys.Deposits, true);
    var e = first.FailureOrDefault().Should().BeOfType<ServiceSwitchException>().Subject;
    (e.Status, e.Code).Should().Be((409, "unchanged"));

    (await Flip(actor, ServiceSwitchKeys.Deposits, false)).IsSuccess().Should().BeTrue();
    (await Flip(actor, ServiceSwitchKeys.Deposits, false)).FailureOrDefault().Should().BeOfType<ServiceSwitchException>()
      .Which.Status.Should().Be(409);
    (await Audit(actor)).Should().ContainSingle(r => r.Type == AdminAuditTypes.ServiceDepositsPaused);
    (await Audit(actor)).Should().HaveCount(1);
  }

  [LocalPostgresFact]
  public async Task A_failed_audit_write_rolls_the_flip_back()
  {
    var actor = await Fresh();
    await using (var db = pg.Context())
      (await Store(db, actor, new FailingAuditLog()).Flip(ServiceSwitchKeys.Deposits, false, "x y z", actor)).IsFailure().Should().BeTrue();
    (await IsOpen(ServiceSwitchKeys.Deposits)).Should().BeTrue("the pause did not commit without its audit row");
    await using (var db = pg.Context())
      (await db.Set<ServiceSwitchData>().CountAsync()).Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task Two_flips_at_the_same_moment_one_wins_and_one_is_unchanged()
  {
    var actor = await Fresh();
    var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Flip(actor, ServiceSwitchKeys.Deposits, false, "race")));
    results.Count(r => r.IsSuccess()).Should().Be(1);
    results.Where(r => r.IsFailure()).Select(r => r.FailureOrDefault()).Should().AllBeOfType<ServiceSwitchException>();
    (await Audit(actor)).Should().ContainSingle();
    (await IsOpen(ServiceSwitchKeys.Deposits)).Should().BeFalse();
  }

  [LocalPostgresFact]
  public async Task The_view_lists_both_switches_and_the_flips_newest_first_with_usernames_where_known()
  {
    var actor = await Fresh();
    await using (var db = pg.Context())
    {
      db.Users.Add(new UserData { Id = actor, Username = "Alice Admin" });
      await db.SaveChangesAsync();
    }
    await Flip(actor, ServiceSwitchKeys.Deposits, false, "first");
    await Flip(actor, ServiceSwitchKeys.NewBookings, false, "second");
    await Flip(actor, ServiceSwitchKeys.Deposits, true, "third");

    await using var read = pg.Context();
    var view = (await Store(read, "x").View(50)).Get();
    view.Deposits.Enabled.Should().BeTrue();
    (view.Deposits.Reason, view.Deposits.ChangedBy).Should().Be(("third", "Alice Admin"));
    view.NewBookings.Enabled.Should().BeFalse();
    view.NewBookings.ChangedAt.Should().NotBeNull().And.Subject.Value.Kind.Should().Be(DateTimeKind.Utc);

    var mine = view.History.Where(h => h.ChangedBy == "Alice Admin").ToArray();
    mine.Select(h => (h.Key, h.Enabled, h.Action, h.Reason)).Should().Equal(
      ("deposits", true, "resumed", "third"),
      ("new_bookings", false, "paused", "second"),
      ("deposits", false, "paused", "first"));
    mine.Select(h => h.ChangedAt).Should().BeInDescendingOrder();
    view.History.Should().HaveCountLessThanOrEqualTo(50);
  }

  [LocalPostgresFact]
  public async Task An_actor_without_a_user_row_shows_as_the_user_id()
  {
    var actor = await Fresh();
    await Flip(actor, ServiceSwitchKeys.Deposits, false, "no profile");
    await using var read = pg.Context();
    var view = (await Store(read, "x").View(50)).Get();
    view.Deposits.ChangedBy.Should().Be(actor);
    view.History.Should().Contain(h => h.ChangedBy == actor && h.Reason == "no profile");
  }

  [LocalPostgresFact]
  public async Task The_history_is_capped_at_fifty()
  {
    var actor = await Fresh();
    foreach (var i in Enumerable.Range(0, 3))
    {
      await Flip(actor, ServiceSwitchKeys.Deposits, false, $"pause {i}");
      await Flip(actor, ServiceSwitchKeys.Deposits, true, $"resume {i}");
    }
    await using var read = pg.Context();
    (await Store(read, "x").View(2)).Get().History.Should().HaveCount(2);
    (await Store(read, "x").View(500)).Get().History.Count.Should().BeLessThanOrEqualTo(50);
  }

  [LocalPostgresFact]
  public async Task A_read_that_fails_is_logged_and_counts_as_open()
  {
    var actor = await Fresh();
    await Flip(actor, ServiceSwitchKeys.Deposits, false, "paused");
    var db = pg.Context();
    var store = Store(db, "x");
    await db.DisposeAsync();
    (await store.IsOpen(ServiceSwitchKeys.Deposits)).Should().BeTrue("a database blip never closes sales by itself");
  }
}
