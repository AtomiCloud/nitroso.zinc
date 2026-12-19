using App.Modules.Admin.Data;
using App.Modules.Bookings.Data;
using App.Modules.Costs.Data;
using App.Modules.Discounts.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Audit;
using Domain.Booking;
using Domain.Cost;
using Domain.Discount;
using Domain.Timings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Wallets;
using TransactionManager = App.Modules.System.TransactionManager;

namespace UnitTest.Admin;

// Pricing configuration an admin changes (costs, cost policies, discounts, priority settings and allowlist,
// KTMB cost and FX): one audit row per change, written in the change's own transaction, on REAL Postgres
// (opt-in: ZINC_TEST_POSTGRES_BIN). A failed audit write rolls the change back; a change that did nothing
// (unknown id, already allowlisted) writes no row.
public class PricingAuditLiveTests(WalletPiecesLivePostgres pg) : IClassFixture<WalletPiecesLivePostgres>
{
  private TransactionManager Manager(MainDbContext db) =>
    new(NullLogger<TransactionManager>.Instance, db, Options.Create(new AppOption { WalletPiecesEnabled = true }));

  private CostService Costs(MainDbContext db, IAdminAuditLog? audit) => new(
    new CostRepository(db, NullLogger<CostRepository>.Instance),
    new CostPolicyRepository(db, NullLogger<CostPolicyRepository>.Instance),
    new DiscountRepository(db, NullLogger<DiscountRepository>.Instance),
    new DiscountMatcher(NullLogger<DiscountMatcher>.Instance), new DiscountCalculator(),
    NullLogger<CostService>.Instance, Manager(db), audit);

  private DiscountService Discounts(MainDbContext db, IAdminAuditLog? audit) =>
    new(new DiscountRepository(db, NullLogger<DiscountRepository>.Instance), Manager(db), audit);

  private PricingConfigService Config(MainDbContext db, IAdminAuditLog? audit) => new(
    new PrioritySettingsRepository(db, NullLogger<PrioritySettingsRepository>.Instance),
    new PriorityAccessRepository(db, NullLogger<PriorityAccessRepository>.Instance),
    new KtmbCostRepository(db, NullLogger<KtmbCostRepository>.Instance),
    new KtmbFxRateRepository(db, NullLogger<KtmbFxRateRepository>.Instance),
    Manager(db), audit);

  private static IAdminAuditLog Log(MainDbContext db, string actor = "admin-pricing-1") =>
    AdminAuditKit.Log(db, new TestAuditActor { Id = actor });

  private async Task<List<AdminAuditEventData>> Rows(Guid? subject = null, string? type = null, string? user = null)
  {
    await using var db = pg.Context();
    return await AdminAuditKit.Rows(db, q => q.Where(x =>
      (subject == null || x.SubjectId == subject) && (type == null || x.Type == type) && (user == null || x.UserId == user)));
  }

  private static async Task<T> Ok<T>(Task<Result<T>> call)
  {
    var r = await call;
    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
    return r.SuccessOrDefault();
  }

  private static KeyValuePair<string, string?> KV(string key, string? value) => new(key, value);

  private static Dictionary<string, string?> Det(AdminAuditEventData row) =>
    System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string?>>(row.Details)!;

  private static CostPolicyRecord Policy(string name, decimal amount) => new()
  {
    Name = name, Enabled = true, MatchDate = null, MatchTime = new TimeOnly(8, 30), MatchDayOfWeek = DayOfWeek.Friday,
    MatchDirection = TrainDirection.JToW, LeadTimeUnderHours = 24, Amount = amount, IsPercentage = false,
    EffectiveAt = null, ExpiresAt = null,
  };

  private static DiscountRecord DiscountRec(string name, decimal amount) => new()
  {
    Name = name, Description = "test", Amount = amount, Type = DiscountType.Flat,
  };

  private static DiscountTarget Target(string role) => new()
  {
    MatchMode = DiscountMatchMode.Any,
    Matches = [new DiscountMatch { Type = DiscountMatchType.Role, Value = role }],
  };

  // ------------------------------------------------------------------ costs and cost policies

  [LocalPostgresFact]
  public async Task Base_cost_change_writes_one_row_with_the_new_cost()
  {
    CostPrincipal made;
    await using (var db = pg.Context()) made = await Ok(Costs(db, Log(db)).Create(new CostRecord { Cost = 17.5m }));

    var row = (await Rows(made.Id)).Should().ContainSingle().Subject;
    (row.Type, row.Outcome, row.SubjectKind, row.Amount, row.ActorId).Should()
      .Be((AdminAuditTypes.PricingCostCreate, "created", "Cost", 17.5m, "admin-pricing-1"));
    Det(row)["cost"].Should().Be("17.50");
  }

  [LocalPostgresFact]
  public async Task Cost_policy_create_update_delete_each_write_one_row_and_update_delete_carry_the_old_values()
  {
    CostPolicyPrincipal made;
    await using (var db = pg.Context()) made = await Ok(Costs(db, Log(db)).CreatePolicy(Policy("peak", 3m)));
    await using (var db = pg.Context()) (await Ok(Costs(db, Log(db)).UpdatePolicy(made.Id, Policy("peak v2", 4.5m))))!.Id.Should().Be(made.Id);
    await using (var db = pg.Context()) (await Ok(Costs(db, Log(db)).DeletePolicy(made.Id))).Should().NotBeNull();

    var rows = await Rows(made.Id);
    rows.Select(r => r.Type).Should().Equal(
      AdminAuditTypes.PricingCostPolicyCreate, AdminAuditTypes.PricingCostPolicyUpdate, AdminAuditTypes.PricingCostPolicyDelete);
    Det(rows[0]).Should().Contain(KV("name", "peak")).And.Contain(KV("amount", "3.00"));
    Det(rows[1]).Should().Contain(KV("name", "peak v2")).And.Contain(KV("amount", "4.50"))
      .And.Contain(KV("before.name", "peak")).And.Contain(KV("before.amount", "3.00"));
    Det(rows[2]).Should().Contain(KV("before.name", "peak v2")).And.Contain(KV("before.amount", "4.50"));
  }

  [LocalPostgresFact]
  public async Task Updating_or_deleting_an_unknown_cost_policy_changes_nothing_and_writes_no_row()
  {
    var ghost = Guid.NewGuid();
    await using (var db = pg.Context()) (await Ok(Costs(db, Log(db)).UpdatePolicy(ghost, Policy("ghost", 1m)))).Should().BeNull();
    await using (var db = pg.Context()) (await Ok(Costs(db, Log(db)).DeletePolicy(ghost))).Should().BeNull();
    (await Rows(ghost)).Should().BeEmpty();
  }

  [LocalPostgresFact]
  public async Task A_failed_audit_write_rolls_the_pricing_change_back()
  {
    var failing = new FailingAuditLog();
    int before;
    await using (var db = pg.Context()) before = (await Ok(Costs(db, null).History())).Count();
    await using (var db = pg.Context()) (await Costs(db, failing).Create(new CostRecord { Cost = 99m })).IsFailure().Should().BeTrue();
    CostPolicyPrincipal kept;
    await using (var db = pg.Context()) kept = await Ok(Costs(db, null).CreatePolicy(Policy("keep", 2m)));
    await using (var db = pg.Context()) (await Costs(db, failing).UpdatePolicy(kept.Id, Policy("changed", 9m))).IsFailure().Should().BeTrue();
    await using (var db = pg.Context()) (await Costs(db, failing).DeletePolicy(kept.Id)).IsFailure().Should().BeTrue();

    failing.Calls.Should().Be(3);
    await using var check = pg.Context();
    (await Ok(Costs(check, null).History())).Count().Should().Be(before, "the cost row rolled back with its failed audit row");
    var still = (await Ok(Costs(check, null).ListPolicies())).Single(p => p.Id == kept.Id);
    still.Record.Name.Should().Be("keep", "the update and the delete both rolled back");
  }

  // ------------------------------------------------------------------ discounts

  [LocalPostgresFact]
  public async Task Discount_create_update_delete_each_write_one_row_and_update_delete_carry_the_old_values()
  {
    DiscountPrincipal made;
    await using (var db = pg.Context()) made = await Ok(Discounts(db, Log(db)).Create(DiscountRec("early", 2m), Target("student")));
    await using (var db = pg.Context())
      await Ok(Discounts(db, Log(db)).Update(made.Id, new DiscountStatus { Disabled = true }, DiscountRec("early v2", 3m), Target("senior")));
    await using (var db = pg.Context()) (await Ok(Discounts(db, Log(db)).Delete(made.Id))).Should().NotBeNull();

    var rows = await Rows(made.Id);
    rows.Select(r => r.Type).Should().Equal(
      AdminAuditTypes.PricingDiscountCreate, AdminAuditTypes.PricingDiscountUpdate, AdminAuditTypes.PricingDiscountDelete);
    Det(rows[0]).Should().Contain(KV("name", "early")).And.Contain(KV("amount", "2.00")).And.Contain(KV("matches", "Role:student")).And.Contain(KV("disabled", "false"));
    Det(rows[1]).Should().Contain(KV("name", "early v2")).And.Contain(KV("disabled", "true")).And.Contain(KV("matches", "Role:senior"))
      .And.Contain(KV("before.name", "early")).And.Contain(KV("before.matches", "Role:student"));
    Det(rows[2]).Should().Contain(KV("before.name", "early v2")).And.Contain(KV("before.amount", "3.00"));
  }

  [LocalPostgresFact]
  public async Task Updating_or_deleting_an_unknown_discount_writes_no_row_and_a_failed_audit_rolls_back()
  {
    var ghost = Guid.NewGuid();
    await using (var db = pg.Context()) (await Ok(Discounts(db, Log(db)).Update(ghost, null, DiscountRec("g", 1m), null))).Should().BeNull();
    await using (var db = pg.Context()) (await Ok(Discounts(db, Log(db)).Delete(ghost))).Should().BeNull();
    (await Rows(ghost)).Should().BeEmpty();

    DiscountPrincipal kept;
    await using (var db = pg.Context()) kept = await Ok(Discounts(db, null).Create(DiscountRec("keep", 1m), Target("x")));
    var failing = new FailingAuditLog();
    await using (var db = pg.Context()) (await Discounts(db, failing).Create(DiscountRec("never", 1m), Target("x"))).IsFailure().Should().BeTrue();
    await using (var db = pg.Context()) (await Discounts(db, failing).Update(kept.Id, null, DiscountRec("changed", 5m), null)).IsFailure().Should().BeTrue();
    await using (var db = pg.Context()) (await Discounts(db, failing).Delete(kept.Id)).IsFailure().Should().BeTrue();

    await using var check = pg.Context();
    var all = await Ok(Discounts(check, null).Search(new DiscountSearch()));
    all.Should().ContainSingle(d => d.Id == kept.Id).Which.Record.Name.Should().Be("keep");
    all.Should().NotContain(d => d.Record.Name == "never");
  }

  // ------------------------------------------------------------------ priority settings, allowlist, KTMB

  [LocalPostgresFact]
  public async Task Priority_settings_write_one_row_with_the_rules_and_the_ones_they_replaced()
  {
    var first = new PrioritySettingsRecord { Policies = [new PriorityPolicyRecord { Name = "vip", Allow = true, FeeKind = PriorityFeeKind.Flat, FeeValue = 3m }] };
    var second = new PrioritySettingsRecord { Policies = [new PriorityPolicyRecord { Name = "all", Allow = true, FeeKind = PriorityFeeKind.Percent, FeeValue = 10m, SlotCap = 2 }, new PriorityPolicyRecord { Name = "deny", Allow = false }] };
    await using (var db = pg.Context()) await Ok(Config(db, Log(db)).SetPrioritySettings(first));
    PrioritySettingsPrincipal saved;
    await using (var db = pg.Context()) saved = await Ok(Config(db, Log(db)).SetPrioritySettings(second));

    var row = (await Rows(saved.Id)).Should().ContainSingle().Subject;
    (row.Type, row.SubjectKind).Should().Be((AdminAuditTypes.PricingPrioritySettings, "PrioritySettings"));
    Det(row)["policyCount"].Should().Be("2");
    Det(row)["policies"].Should().Contain("\"FeeKind\":\"Percent\"").And.Contain("\"Name\":\"all\"").And.Contain("\"FeeValue\":10").And.Contain("\"SlotCap\":2");
    Det(row)["before.policies"].Should().Contain("\"Name\":\"vip\"").And.Contain("\"FeeValue\":3");
  }

  [LocalPostgresFact]
  public async Task Priority_allowlist_add_and_remove_each_write_one_row_and_no_ops_write_none()
  {
    var user = $"prio-{Guid.NewGuid():N}";
    await using (var db = pg.Context()) { db.Users.Add(new App.Modules.Users.Data.UserData { Id = user, Username = user }); await db.SaveChangesAsync(); }
    await using (var db = pg.Context()) await Ok(Config(db, Log(db)).AddPriorityAccess(user));
    await using (var db = pg.Context()) await Ok(Config(db, Log(db)).AddPriorityAccess(user)); // already allowlisted
    await using (var db = pg.Context()) (await Ok(Config(db, Log(db)).RemovePriorityAccess(user))).Should().NotBeNull();
    await using (var db = pg.Context()) (await Ok(Config(db, Log(db)).RemovePriorityAccess(user))).Should().BeNull(); // not allowlisted

    (await Rows(user: user)).Select(r => r.Type).Should().Equal(
      AdminAuditTypes.PricingPriorityAccessAdd, AdminAuditTypes.PricingPriorityAccessRemove);
  }

  [LocalPostgresFact]
  public async Task Granting_and_removing_an_extra_role_write_one_row_each_and_no_ops_write_none()
  {
    var user = $"role-{Guid.NewGuid():N}";
    await using (var db = pg.Context())
    {
      db.Users.Add(new App.Modules.Users.Data.UserData { Id = user, Username = user });
      db.Wallets.Add(new App.Modules.Wallets.Data.WalletData { Id = Guid.NewGuid(), UserId = user });
      await db.SaveChangesAsync();
    }
    Domain.User.UserService Users(MainDbContext db, IAdminAuditLog audit) =>
      new(new App.Modules.Users.Data.UserRepository(db, NullLogger<App.Modules.Users.Data.UserRepository>.Instance), Manager(db), audit);

    var failing = new FailingAuditLog();
    await using (var db = pg.Context()) (await Users(db, failing).AddExtraRole(user, "student")).IsFailure().Should().BeTrue();
    await using (var db = pg.Context()) (await Ok(new App.Modules.Users.Data.UserRepository(db, NullLogger<App.Modules.Users.Data.UserRepository>.Instance).GetById(user)))!
      .Principal.Record.ExtraRoles.Should().BeEmpty("the grant rolled back with its failed audit row");

    await using (var db = pg.Context()) (await Ok(Users(db, Log(db)).AddExtraRole(user, "student"))).Should().NotBeNull();
    await using (var db = pg.Context()) (await Ok(Users(db, Log(db)).AddExtraRole(user, "student"))).Should().NotBeNull(); // already has it
    await using (var db = pg.Context()) (await Ok(Users(db, Log(db)).AddExtraRole("nobody-" + user, "student"))).Should().BeNull();
    await using (var db = pg.Context()) (await Ok(Users(db, Log(db)).RemoveExtraRole(user, "student"))).Should().NotBeNull();
    await using (var db = pg.Context()) (await Ok(Users(db, Log(db)).RemoveExtraRole(user, "student"))).Should().BeNull(); // not there

    var rows = await Rows(user: user);
    rows.Select(r => (r.Type, r.SubjectKind)).Should().Equal(
      (AdminAuditTypes.PricingExtraRoleGrant, "UserExtraRole"), (AdminAuditTypes.PricingExtraRoleRemove, "UserExtraRole"));
    Det(rows[0]).Should().Contain(KV("role", "student"));
  }

  [LocalPostgresFact]
  public async Task Ktmb_cost_and_fx_changes_each_write_one_row()
  {
    KtmbCostChange cost; KtmbFxRateChange fx;
    await using (var db = pg.Context()) cost = await Ok(Config(db, Log(db)).SetKtmbCost(TrainDirection.WToJ, 28.5m, null));
    await using (var db = pg.Context()) fx = await Ok(Config(db, Log(db)).SetKtmbFxRate(0.2987m, DateTime.UtcNow.AddDays(1)));

    var c = (await Rows(cost.Id)).Should().ContainSingle().Subject;
    (c.Type, c.Amount).Should().Be((AdminAuditTypes.PricingKtmbCost, 28.5m));
    Det(c).Should().Contain(KV("direction", "WToJ")).And.Contain(KV("cost", "28.50"));
    var f = (await Rows(fx.Id)).Should().ContainSingle().Subject;
    f.Type.Should().Be(AdminAuditTypes.PricingKtmbFx);
    Det(f)["rate"].Should().Be("0.2987");
  }

  [LocalPostgresFact]
  public async Task A_failed_audit_write_rolls_back_every_config_mutation()
  {
    var failing = new FailingAuditLog();
    var user = $"prio-{Guid.NewGuid():N}";
    await using (var db = pg.Context()) { db.Users.Add(new App.Modules.Users.Data.UserData { Id = user, Username = user }); await db.SaveChangesAsync(); }
    await using (var db = pg.Context()) (await Config(db, failing).AddPriorityAccess(user)).IsFailure().Should().BeTrue();
    await using (var db = pg.Context()) (await Config(db, failing).SetKtmbCost(TrainDirection.JToW, 31m, null)).IsFailure().Should().BeTrue();
    await using (var db = pg.Context()) (await Config(db, failing).SetKtmbFxRate(0.31m, null)).IsFailure().Should().BeTrue();
    await using (var db = pg.Context()) (await Config(db, failing).SetPrioritySettings(PrioritySettingsRecord.Default)).IsFailure().Should().BeTrue();

    failing.Calls.Should().Be(4);
    await using var check = pg.Context();
    (await Ok(new PriorityAccessRepository(check, NullLogger<PriorityAccessRepository>.Instance).Contains(user))).Should().BeFalse();
    (await Ok(new KtmbCostRepository(check, NullLogger<KtmbCostRepository>.Instance).List())).Should().NotContain(c => c.Cost == 31m);
    (await Ok(new KtmbFxRateRepository(check, NullLogger<KtmbFxRateRepository>.Instance).List())).Should().NotContain(c => c.Rate == 0.31m);
  }
}
