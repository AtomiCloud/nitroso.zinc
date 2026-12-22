using App.Modules.Admin.Data;
using App.Modules.Payments.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Admin;
using Domain.Audit;
using Domain.Withdrawal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using UnitTest.Wallets;
using UnitTest.Withdrawals;

namespace UnitTest.Admin;

// The admin money audit trail (!A162) on REAL Postgres (opt-in: ZINC_TEST_POSTGRES_BIN): one row per admin
// action, written in the action's own transaction (none when it rolls back, no action without its row), the
// table refusing UPDATE / DELETE / TRUNCATE at the database, and no beneficiary name or phone stored.
public class AdminAuditLiveTests(WalletPiecesLivePostgres postgres)
  : WithdrawalLegLiveBase(postgres), IClassFixture<WalletPiecesLivePostgres>
{
  private App.Modules.System.TransactionManager Manager(MainDbContext db) =>
    new(NullLogger<App.Modules.System.TransactionManager>.Instance, db,
      Options.Create(new AppOption { WalletPiecesEnabled = true }));

  private AdminService Admin(MainDbContext db, IAdminAuditLog audit) =>
    new(kit.Wallets(db), kit.Txs(db), LegLiveKit.Generator, Manager(db), audit);

  private async Task<List<AdminAuditEventData>> ForWallet(Guid wallet)
  {
    await using var db = pg.Context();
    return await AdminAuditKit.Rows(db, q => q.Where(x => x.WalletId == wallet));
  }

  private async Task<List<AdminAuditEventData>> ForWithdrawal(Guid id)
  {
    await using var db = pg.Context();
    return await AdminAuditKit.Rows(db, q => q.Where(x => x.WithdrawalId == id));
  }

  // a staff user row (withdrawal completers reference Users)
  private async Task<string> Staff()
  {
    var id = $"admin-{Guid.NewGuid():N}";
    await using var db = pg.Context();
    db.Users.Add(new App.Modules.Users.Data.UserData { Id = id, Username = id });
    await db.SaveChangesAsync();
    return id;
  }

  private async Task<(decimal Usable, int Ledger)> Books(Guid wallet)
  {
    await using var db = pg.Context();
    var usable = await db.Wallets.AsNoTracking().Where(w => w.Id == wallet).Select(w => w.Usable).SingleAsync();
    return (usable, await db.Transactions.CountAsync(t => t.WalletId == wallet));
  }

  // ------------------------------------------------------------------ (1) admin wallet credits / debits

  [LocalPostgresFact]
  public async Task Admin_inflow_outflow_and_promo_each_write_exactly_one_row_bound_to_their_ledger_row()
  {
    var (wallet, user) = await kit.NewWallet();
    var actor = new TestAuditActor { Id = "admin-ops-1" };
    await using (var db = pg.Context())
      (await Admin(db, AdminAuditKit.Log(db, actor)).TransferIn(user, 25m, "goodwill credit, ticket T-1")).IsSuccess().Should().BeTrue();
    await using (var db = pg.Context())
      (await Admin(db, AdminAuditKit.Log(db, actor)).Promo(user, 5m, "launch promo")).IsSuccess().Should().BeTrue();
    await using (var db = pg.Context())
      (await Admin(db, AdminAuditKit.Log(db, actor)).TransferOut(user, 7.5m, "clawback, ticket T-2")).IsSuccess().Should().BeTrue();

    var rows = await ForWallet(wallet);
    rows.Select(r => (r.Type, r.Direction, r.Amount, r.Reason)).Should().Equal(
      (AdminAuditTypes.WalletAdminInflow, AdminAuditDirections.Credit, 25m, "goodwill credit, ticket T-1"),
      (AdminAuditTypes.WalletPromo, AdminAuditDirections.Credit, 5m, "launch promo"),
      (AdminAuditTypes.WalletAdminOutflow, AdminAuditDirections.Debit, 7.5m, "clawback, ticket T-2"));
    rows.Should().AllSatisfy(r =>
    {
      (r.ActorId, r.ActorKind, r.UserId, r.Outcome).Should().Be(("admin-ops-1", AdminAuditActorKinds.Admin, user, "applied"));
      r.LedgerTransactionId.Should().NotBeNull();
      r.OccurredAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(2));
    });
    await using var check = pg.Context();
    foreach (var r in rows)
    {
      var ledger = await check.Transactions.AsNoTracking().SingleAsync(t => t.Id == r.LedgerTransactionId);
      (ledger.WalletId, ledger.Amount).Should().Be((wallet, r.Amount!.Value));
    }
  }

  [LocalPostgresFact]
  public async Task A_failed_admin_debit_writes_no_row_and_no_ledger()
  {
    var (wallet, user) = await kit.NewWallet();
    await using (var db = pg.Context())
      (await Admin(db, AdminAuditKit.Log(db, new TestAuditActor())).TransferOut(user, 1000m, "more than the wallet holds"))
        .IsFailure().Should().BeTrue();

    (await ForWallet(wallet)).Should().BeEmpty();
    (await Books(wallet)).Should().Be((0m, 0));
  }

  [LocalPostgresFact]
  public async Task A_failed_audit_write_rolls_the_admin_credit_back()
  {
    var (wallet, user) = await kit.NewWallet();
    var failing = new FailingAuditLog();
    await using (var db = pg.Context())
      (await Admin(db, failing).TransferIn(user, 40m, "credit that must not land unaudited")).IsFailure().Should().BeTrue();

    failing.Calls.Should().Be(1);
    (await Books(wallet)).Should().Be((0m, 0), "no money moves without its audit row");
  }

  [LocalPostgresFact]
  public async Task A_row_written_inside_a_transaction_that_then_fails_is_rolled_back_with_it()
  {
    var subject = Guid.NewGuid();
    await using (var db = pg.Context())
    {
      var log = AdminAuditKit.Log(db, new TestAuditActor());
      var failed = await Manager(db).Start<int>(async () =>
      {
        (await log.Record(new AdminAuditEntry { Type = AdminAuditTypes.FeeAdd, SubjectId = subject })).IsSuccess().Should().BeTrue();
        return new InvalidOperationException("the action failed after its audit row");
      });
      failed.IsFailure().Should().BeTrue();
    }
    await using var check = pg.Context();
    (await check.AdminAuditEvents.CountAsync(x => x.SubjectId == subject)).Should().Be(0);
  }

  [LocalPostgresFact]
  public async Task Recording_outside_a_transaction_is_refused_and_writes_nothing()
  {
    var subject = Guid.NewGuid();
    await using (var db = pg.Context())
    {
      var r = await AdminAuditKit.Log(db, new TestAuditActor()).Record(new AdminAuditEntry { Type = AdminAuditTypes.FeeAdd, SubjectId = subject });
      r.FailureOrDefault().Should().BeOfType<InvalidOperationException>();
    }
    await using var check = pg.Context();
    (await check.AdminAuditEvents.CountAsync(x => x.SubjectId == subject)).Should().Be(0);
  }

  // ------------------------------------------------------------------ immutability

  [LocalPostgresFact]
  public async Task The_database_refuses_update_delete_and_truncate_of_audit_rows()
  {
    var subject = Guid.NewGuid();
    await using (var db = pg.Context())
      (await Manager(db).Start(() => AdminAuditKit.Log(db, new TestAuditActor()).Record(new AdminAuditEntry
      {
        Type = AdminAuditTypes.FeeAdd, SubjectId = subject, Amount = 1m, Reason = "original",
      }))).IsSuccess().Should().BeTrue();

    foreach (var sql in new[]
    {
      $"UPDATE \"AdminAuditEvents\" SET \"Reason\" = 'tampered' WHERE \"SubjectId\" = '{subject}'",
      $"DELETE FROM \"AdminAuditEvents\" WHERE \"SubjectId\" = '{subject}'",
      "TRUNCATE \"AdminAuditEvents\"",
    })
    {
      await using var db = pg.Context();
      var act = () => db.Database.ExecuteSqlRawAsync(sql);
      (await act.Should().ThrowAsync<PostgresException>()).Which.MessageText.Should().Contain("append-only");
    }
    await using var check = pg.Context();
    var row = await check.AdminAuditEvents.AsNoTracking().SingleAsync(x => x.SubjectId == subject);
    (row.Reason, row.Amount).Should().Be(("original", 1m));
  }

  // ------------------------------------------------------------------ (2) withdrawal decisions, pieces flow

  [LocalPostgresFact]
  public async Task A_pieces_paynow_approve_writes_one_row_with_a_beneficiary_hash_and_no_name_or_phone()
  {
    var rig = await NewRig();
    rig.Actor.Id = "admin-approver";
    await rig.PayNow(40m);
    var p = await rig.CreateSource(WithdrawalSource.PayNowKey, 40m);
    (await ForWithdrawal(p.Id)).Should().BeEmpty("creating a withdrawal is not an admin action");

    await rig.ApproveOk(p.Id);

    var row = (await ForWithdrawal(p.Id)).Should().ContainSingle().Subject;
    (row.Type, row.Outcome, row.ActorId, row.ActorKind).Should().Be((AdminAuditTypes.WithdrawalApprove, "approved", "admin-approver", AdminAuditActorKinds.Admin));
    (row.WalletId, row.UserId, row.Amount).Should().Be((rig.Wallet, rig.User, 40m));
    row.BeneficiaryHash.Should().MatchRegex("^[0-9a-f]{64}$");
    var leg = (await rig.Read(p.Id)).Legs.Single();
    row.LegId.Should().Be(leg.Id);
    row.Details.Should().Contain(leg.Id.ToString());

    await using var db = pg.Context();
    var raw = await AdminAuditKit.RawText(db, rig.Wallet, p.Id);
    raw.Should().NotBeEmpty();
    // (letters outside hex and the full number: a random uuid can never match them)
    foreach (var pii in new[] { "TAN AH", "KOW", "91234567", "+65" })
      raw.Should().NotContain(pii, "audit rows never store a beneficiary name or phone");
  }

  [LocalPostgresFact]
  public async Task Pieces_reject_by_an_admin_writes_one_row_and_a_cancel_by_the_owner_writes_none()
  {
    var rig = await NewRig();
    await rig.PayNow(60m);
    var rejected = await rig.CreateSource(WithdrawalSource.PayNowKey, 20m);
    var cancelled = await rig.CreateSource(WithdrawalSource.PayNowKey, 20m);
    var byAdmin = await rig.CreateSource(WithdrawalSource.PayNowKey, 20m);

    var admin = await Staff();
    await rig.Do(s => s.Reject(rejected.Id, admin, "duplicate request"));
    rig.Actor.Kind = AdminAuditActorKinds.User;
    rig.Actor.Id = rig.User;
    await rig.Do(s => s.Cancel(cancelled.Id, rig.User, "changed my mind"));
    rig.Actor.Kind = AdminAuditActorKinds.Admin;
    rig.Actor.Id = "admin-2";
    await rig.Do(s => s.Cancel(byAdmin.Id, rig.User, "cancelled for the user"));

    var reject = (await ForWithdrawal(rejected.Id)).Should().ContainSingle().Subject;
    (reject.Type, reject.Outcome, reject.Reason).Should().Be((AdminAuditTypes.WithdrawalReject, "rejected", "duplicate request"));
    reject.LedgerTransactionId.Should().NotBeNull();
    (await ForWithdrawal(cancelled.Id)).Should().BeEmpty("the owner cancelling is self-service, not an admin action");
    var cancel = (await ForWithdrawal(byAdmin.Id)).Should().ContainSingle().Subject;
    (cancel.Type, cancel.ActorId).Should().Be((AdminAuditTypes.WithdrawalCancel, "admin-2"));
  }

  [LocalPostgresFact]
  public async Task A_refused_pieces_action_writes_no_row()
  {
    var rig = await NewRig();
    await rig.PayNow(20m);
    var p = await rig.CreateSource(WithdrawalSource.PayNowKey, 20m);
    var admin = await Staff();
    await rig.Do(s => s.Reject(p.Id, admin, "first"));

    (await rig.Run(s => s.Reject(p.Id, admin, "again"))).IsFailure().Should().BeTrue();
    (await rig.Run(s => s.Approve(p.Id, null, []))).IsFailure().Should().BeTrue();

    (await ForWithdrawal(p.Id)).Select(r => r.Type).Should().Equal(AdminAuditTypes.WithdrawalReject);
  }

  // ------------------------------------------------------------------ (3) funding loss

  [LocalPostgresFact]
  public async Task Resolving_a_funding_loss_writes_one_row_in_its_transaction()
  {
    var (wallet, _) = await kit.NewWallet();
    var id = Guid.NewGuid();
    await using (var seed = pg.Context())
    {
      seed.FundingLosses.Add(new FundingLossData
      {
        Id = id, Kind = 0, GatewayObjectId = $"rfd_{id:N}", PaymentIntentId = $"int_{id:N}", WalletId = wallet, Amount = 12m,
        Currency = "SGD", Status = "SUCCEEDED", LastEventName = "refund.succeeded", FirstSeenAt = DateTime.UtcNow,
        LastSeenAt = DateTime.UtcNow, Freezes = true,
      });
      await seed.SaveChangesAsync();
    }
    await using (var db = pg.Context())
    {
      var losses = new FundingLossRepository(db, NullLogger<FundingLossRepository>.Instance,
        AdminAuditKit.Log(db, new TestAuditActor { Id = "finance-admin" }));
      (await losses.Resolve(id, "finance-admin", "debited by hand, ticket F-9")).Get().Should().NotBeNull();
    }
    var row = (await ForWallet(wallet)).Should().ContainSingle().Subject;
    (row.Type, row.SubjectId, row.Amount, row.Reason, row.ActorId)
      .Should().Be((AdminAuditTypes.FundingLossResolve, id, 12m, "debited by hand, ticket F-9", "finance-admin"));

    // and with the audit store down, the resolution does not commit
    var other = Guid.NewGuid();
    await using (var seed = pg.Context())
    {
      seed.FundingLosses.Add(new FundingLossData
      {
        Id = other, Kind = 0, GatewayObjectId = $"rfd_{other:N}", PaymentIntentId = $"int_{other:N}", WalletId = wallet, Amount = 3m,
        Currency = "SGD", Status = "SUCCEEDED", LastEventName = "refund.succeeded", FirstSeenAt = DateTime.UtcNow,
        LastSeenAt = DateTime.UtcNow, Freezes = true,
      });
      await seed.SaveChangesAsync();
    }
    await using (var db = pg.Context())
      (await new FundingLossRepository(db, NullLogger<FundingLossRepository>.Instance, new FailingAuditLog())
        .Resolve(other, "finance-admin", "x")).IsFailure().Should().BeTrue();
    await using var check = pg.Context();
    (await check.FundingLosses.AsNoTracking().SingleAsync(x => x.Id == other)).ResolvedAt.Should().BeNull();
  }

  // ------------------------------------------------------------------ (3) fees and withdrawal settings

  [LocalPostgresFact]
  public async Task Queueing_and_cancelling_a_fee_change_each_write_one_row_with_the_fee_event()
  {
    var actor = new TestAuditActor { Id = $"fee-admin-{Guid.NewGuid():N}" };
    App.Modules.Fees.API.V1.FeeController Fees(MainDbContext db) => new(null!,
      new App.Modules.Withdrawals.Data.FeeRepository(db, NullLogger<App.Modules.Withdrawals.Data.FeeRepository>.Instance),
      new App.Modules.Fees.API.V1.AddFeeReqValidator(), Manager(db), AdminAuditKit.Log(db, actor), null!)
    {
      ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() },
    };

    Guid id;
    await using (var db = pg.Context())
    {
      var added = await Fees(db).Add(Domain.FeeType.Withdrawal, new(2.5m, 0.5m, DateTime.UtcNow.AddDays(3), 10m));
      id = added.Result.Should().BeOfType<Microsoft.AspNetCore.Mvc.OkObjectResult>().Which.Value
        .Should().BeOfType<App.Modules.Fees.API.V1.FeeEventRes>().Subject.Id;
    }
    await using (var db = pg.Context())
      (await Fees(db).Cancel(id)).Result.Should().BeOfType<Microsoft.AspNetCore.Mvc.OkObjectResult>();
    await using (var db = pg.Context())
      (await Fees(db).Cancel(id)).Result.Should().NotBeOfType<Microsoft.AspNetCore.Mvc.OkObjectResult>("already cancelled");

    await using var check = pg.Context();
    var rows = await AdminAuditKit.Rows(check, q => q.Where(x => x.ActorId == actor.Id));
    rows.Select(r => (r.Type, r.SubjectId)).Should().Equal((AdminAuditTypes.FeeAdd, id), (AdminAuditTypes.FeeCancel, id));
    rows[0].Details.Should().Contain("Withdrawal").And.Contain("2.50");
  }

  [LocalPostgresFact]
  public async Task Replacing_the_withdrawal_settings_writes_one_row()
  {
    var actor = new TestAuditActor { Id = $"settings-admin-{Guid.NewGuid():N}" };
    await using (var db = pg.Context())
    {
      var svc = new WithdrawalService(null!, null!, null!, null!, null!, Manager(db), null!, null!, null!, null!,
        new App.Modules.Withdrawals.Data.WithdrawalSettingsRepository(db, NullLogger<App.Modules.Withdrawals.Data.WithdrawalSettingsRepository>.Instance),
        null!,
        audit: AdminAuditKit.Log(db, actor));
      (await svc.CreateSettings(new WithdrawalSettingsRecord { CardRefundEnabled = false, PayNowMode = PayNowMode.Enabled, SweepEnabled = true }))
        .IsSuccess().Should().BeTrue();
    }
    await using var check = pg.Context();
    var row = (await AdminAuditKit.Rows(check, q => q.Where(x => x.ActorId == actor.Id))).Should().ContainSingle().Subject;
    (row.Type, row.SubjectKind).Should().Be((AdminAuditTypes.WithdrawalSettingsCreate, "WithdrawalSettings"));
    row.Details.Should().Contain("\"cardRefundEnabled\": \"false\"").And.Contain("Enabled");
  }

  // ------------------------------------------------------------------ read side

  [LocalPostgresFact]
  public async Task Search_filters_by_wallet_withdrawal_actor_and_time_and_pages_newest_first()
  {
    var (wallet, user) = await kit.NewWallet();
    for (var i = 1; i <= 5; i++)
    {
      await using var db = pg.Context();
      var actor = new TestAuditActor { Id = i % 2 == 0 ? "admin-even" : "admin-odd" };
      (await Admin(db, AdminAuditKit.Log(db, actor)).TransferIn(user, i, $"credit {i}")).IsSuccess().Should().BeTrue();
    }

    await using var read = pg.Context();
    var log = AdminAuditKit.Log(read, new TestAuditActor());
    var first = (await log.Search(new AdminAuditQuery { WalletId = wallet, Limit = 2 })).Get();
    first.Items.Select(x => x.Amount).Should().Equal(5m, 4m);
    first.NextCursor.Should().NotBeNull();
    var second = (await log.Search(new AdminAuditQuery { WalletId = wallet, Limit = 2, Cursor = first.NextCursor })).Get();
    second.Items.Select(x => x.Amount).Should().Equal(3m, 2m);
    var last = (await log.Search(new AdminAuditQuery { WalletId = wallet, Limit = 2, Cursor = second.NextCursor })).Get();
    last.Items.Select(x => x.Amount).Should().Equal(1m);
    last.NextCursor.Should().BeNull();

    (await log.Search(new AdminAuditQuery { WalletId = wallet, ActorId = "admin-even" })).Get().Items.Select(x => x.Amount)
      .Should().Equal(4m, 2m);
    (await log.Search(new AdminAuditQuery { WalletId = wallet, From = DateTime.UtcNow.AddMinutes(1) })).Get().Items.Should().BeEmpty();
    (await log.Search(new AdminAuditQuery { WalletId = wallet, To = DateTime.UtcNow.AddMinutes(1) })).Get().Items.Should().HaveCount(5);
    (await log.Search(new AdminAuditQuery { WithdrawalId = Guid.NewGuid() })).Get().Items.Should().BeEmpty();
    first.Items[0].Details.Should().NotBeNull();
  }

  [LocalPostgresFact]
  public async Task Search_types_filter_is_exact_combines_with_other_filters_and_pages_before_the_limit()
  {
    var (wallet, user) = await kit.NewWallet();
    var (otherWallet, otherUser) = await kit.NewWallet();
    // newest first: out(1.5), in(4), out(3), in(2), in(1) on `wallet`; one inflow on the other wallet
    var steps = new (string Kind, decimal Amount)[] { ("in", 1), ("in", 2), ("out", 3), ("in", 4), ("out", 1.5m) };
    foreach (var (kind, amount) in steps)
    {
      await using var db = pg.Context();
      var svc = Admin(db, AdminAuditKit.Log(db, new TestAuditActor()));
      (await (kind == "in" ? svc.TransferIn(user, amount, $"credit {amount}") : svc.TransferOut(user, amount, $"debit {amount}")))
        .IsSuccess().Should().BeTrue();
    }
    await using (var db = pg.Context())
      (await Admin(db, AdminAuditKit.Log(db, new TestAuditActor())).TransferIn(otherUser, 9, "other")).IsSuccess().Should().BeTrue();

    await using var read = pg.Context();
    var log = AdminAuditKit.Log(read, new TestAuditActor());
    async Task<AdminAuditPage> Search(AdminAuditQuery q) => (await log.Search(q)).Get();

    (await Search(new AdminAuditQuery { WalletId = wallet, Types = [AdminAuditTypes.WalletAdminInflow] })).Items
      .Select(x => x.Amount).Should().Equal(4m, 2m, 1m);
    (await Search(new AdminAuditQuery { WalletId = wallet, Types = [AdminAuditTypes.WalletAdminInflow, AdminAuditTypes.WalletAdminOutflow] })).Items
      .Should().HaveCount(5);
    (await Search(new AdminAuditQuery { WalletId = wallet, Types = ["wallet.nope"] })).Items.Should().BeEmpty();
    // exact, not a prefix or case-insensitive match
    (await Search(new AdminAuditQuery { WalletId = wallet, Types = ["wallet", "WALLET.ADMIN_INFLOW"] })).Items.Should().BeEmpty();
    // AND with the wallet filter: the other wallet's inflow is not in it
    (await Search(new AdminAuditQuery { WalletId = otherWallet, Types = [AdminAuditTypes.WalletAdminInflow] })).Items
      .Select(x => x.Amount).Should().Equal(9m);
    (await Search(new AdminAuditQuery { WalletId = otherWallet, Types = [AdminAuditTypes.WalletAdminOutflow] })).Items.Should().BeEmpty();
    // empty / null list = no filter
    (await Search(new AdminAuditQuery { WalletId = wallet, Types = [] })).Items.Should().HaveCount(5);

    // keyset paging: the filter applies before the limit, so a page is full of matches only
    var first = await Search(new AdminAuditQuery { WalletId = wallet, Types = [AdminAuditTypes.WalletAdminInflow], Limit = 2 });
    first.Items.Select(x => x.Amount).Should().Equal(4m, 2m);
    first.NextCursor.Should().NotBeNull();
    var second = await Search(new AdminAuditQuery { WalletId = wallet, Types = [AdminAuditTypes.WalletAdminInflow], Limit = 2, Cursor = first.NextCursor });
    second.Items.Select(x => x.Amount).Should().Equal(1m);
    second.NextCursor.Should().BeNull();
  }
}
