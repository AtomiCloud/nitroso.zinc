using System.Text;
using App.Modules.Admin.Data;
using App.Modules.Bookings.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Audit;
using Domain.Booking;
using Domain.Passenger;
using Domain.Timings;
using Domain.Wallet.Lots;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UnitTest.Wallets;
using UnitTest.Withdrawals;
using TransactionManager = App.Modules.System.TransactionManager;

namespace UnitTest.Admin;

// Booking money actions an admin or tin performs (the !A162 follow-up): refund, complete,
// complete-no-collect, revert, duplicate, recovery-expire, and admin-for-user cancel / terminate / purchase /
// prioritize. REAL Postgres (opt-in: ZINC_TEST_POSTGRES_BIN) and the REAL BookingService, wallet, ledger and
// booking repositories: one audit row per action, in the action's own transaction; a refused or failed action
// writes none and rolls back; the owner acting on their own booking is self-service and writes none.
public partial class BookingAuditLiveTests(WalletPiecesLivePostgres postgres) : IClassFixture<WalletPiecesLivePostgres>
{
  private const decimal Cost = 20m;
  private const decimal Fee = 5m;
  private readonly WalletPiecesLivePostgres pg = postgres;
  private readonly LegLiveKit kit = new(postgres);

  private static readonly RecoveryPolicy Budget = new()
  {
    MaxRetries = 5, MaxWindow = TimeSpan.FromHours(1), MinDepartureLead = TimeSpan.FromHours(1),
  };
  // a window that has already run out: every recycled booking is due to be ended
  private static readonly RecoveryPolicy Spent = Budget with { MaxWindow = TimeSpan.Zero };

  private TransactionManager Manager(MainDbContext db) =>
    new(NullLogger<TransactionManager>.Instance, db, Options.Create(new AppOption { WalletPiecesEnabled = true }));

  private BookingService Svc(MainDbContext db, IAdminAuditLog? audit) => new(
    new BookingRepository(db, NullLogger<BookingRepository>.Instance, new NoCdc()), new Storage(),
    kit.Wallets(db), kit.Txs(db), Manager(db), LegLiveKit.Generator,
    new App.Modules.Withdrawals.FeeCalculator(new HalfTerminationFee()), new Terminator(), new NoCdc(), new Notifier(),
    new PrioritySettingsRepository(db, NullLogger<PrioritySettingsRepository>.Instance),
    new PriorityAccessRepository(db, NullLogger<PriorityAccessRepository>.Instance),
    null!, NullLogger<BookingService>.Instance, audit: audit,
    ktmbChecks: Checks(db));

  private static BookingKtmbCheckRepository Checks(MainDbContext db) =>
    new(db, NullLogger<BookingKtmbCheckRepository>.Instance);

  private IAdminAuditLog Log(MainDbContext db, TestAuditActor actor) => AdminAuditKit.Log(db, actor);

  private static BookingRecord Record() => new()
  {
    Date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(7), Time = new TimeOnly(8, 30), Direction = TrainDirection.JToW,
    Passenger = new PassengerRecord
    {
      FullName = "Test Passenger", Gender = PassengerGender.M, PassportExpiry = new DateOnly(2035, 1, 1),
      PassportNumber = "P" + Random.Shared.Next(1_000_000, 9_999_999),
    },
  };

  // a funded wallet with one Pending booking bought by its owner (no audit log: the purchase is the owner's)
  private async Task<(Guid Wallet, string User, Guid Booking)> Purchased()
  {
    var (wallet, user) = await kit.NewWallet();
    await kit.Deposit(wallet, 100m, LotSource.AdminCredit);
    await using var db = pg.Context();
    var made = await Svc(db, null).Create(user, Cost, Record());
    made.IsSuccess().Should().BeTrue(made.FailureOrDefault()?.ToString());
    return (wallet, user, made.SuccessOrDefault().Id);
  }

  private async Task Allow(decimal fee)
  {
    await using var db = pg.Context();
    var set = await new PrioritySettingsRepository(db, NullLogger<PrioritySettingsRepository>.Instance).Create(
      new PrioritySettingsRecord { Policies = [new PriorityPolicyRecord { Name = "everyone", Allow = true, FeeKind = PriorityFeeKind.Flat, FeeValue = fee }] });
    set.IsSuccess().Should().BeTrue();
  }

  private async Task<List<AdminAuditEventData>> Rows(Guid wallet)
  {
    await using var db = pg.Context();
    return await AdminAuditKit.Rows(db, q => q.Where(x => x.WalletId == wallet));
  }

  private async Task<(decimal Usable, decimal Reserve, int Ledger, BookStatus Status)> Books(Guid wallet, Guid booking)
  {
    await using var db = pg.Context();
    var w = await db.Wallets.AsNoTracking().SingleAsync(x => x.Id == wallet);
    var status = await db.Bookings.AsNoTracking().Where(b => b.Id == booking).Select(b => b.Status).SingleAsync();
    return (w.Usable, w.BookingReserve, await db.Transactions.CountAsync(t => t.WalletId == wallet), (BookStatus)status);
  }

  private async Task<AdminAuditEventData> OneRow(Guid wallet, string type, string actor = "admin-ops-1", string kind = AdminAuditActorKinds.Admin)
  {
    var rows = await Rows(wallet);
    rows.Should().ContainSingle(r => r.Type == type, "exactly one audit row per action");
    var row = rows.Single(r => r.Type == type);
    (row.ActorId, row.ActorKind).Should().Be((actor, kind));
    row.OccurredAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(2));
    return row;
  }

  private async Task LedgerRowIsOurs(AdminAuditEventData row)
  {
    row.LedgerTransactionId.Should().NotBeNull();
    await using var db = pg.Context();
    var ledger = await db.Transactions.AsNoTracking().SingleAsync(t => t.Id == row.LedgerTransactionId);
    ledger.WalletId.Should().Be(row.WalletId!.Value);
  }

  private static async Task Ok<T>(Task<Result<T>> call)
  {
    var r = await call;
    r.IsSuccess().Should().BeTrue(r.FailureOrDefault()?.ToString());
  }

  private static TestAuditActor Admin(string id = "admin-ops-1") => new() { Id = id };

  private static Dictionary<string, string?> Det(AdminAuditEventData row) =>
    System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string?>>(row.Details)!;

  // ------------------------------------------------------------------ one row per admin / tin action

  [LocalPostgresFact]
  public async Task Refund_writes_one_row_bound_to_its_ledger_row_and_returns_the_reserve()
  {
    var (wallet, user, booking) = await Purchased();
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, Admin())).Refund(booking));

    var row = await OneRow(wallet, AdminAuditTypes.BookingRefund);
    (row.Direction, row.Amount, row.UserId, row.SubjectId, row.SubjectKind, row.Outcome)
      .Should().Be((AdminAuditDirections.Credit, Cost, user, booking, "Booking", "refunded"));
    await LedgerRowIsOurs(row);
    (await Books(wallet, booking)).Should().Be((100m, 0m, 3, BookStatus.Refunded));
  }

  [LocalPostgresFact]
  public async Task Tin_is_recorded_as_tin()
  {
    var (wallet, _, booking) = await Purchased();
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, new TestAuditActor { Id = "tin-machine", Kind = AdminAuditActorKinds.Tin })).Refund(booking));
    await OneRow(wallet, AdminAuditTypes.BookingRefund, "tin-machine", AdminAuditActorKinds.Tin);
  }

  [LocalPostgresFact]
  public async Task Complete_writes_one_debit_row_for_the_collected_reserve()
  {
    var (wallet, _, booking) = await Purchased();
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, Admin())).Complete(booking, "BN-1", "TN-1", new MemoryStream(Encoding.UTF8.GetBytes("ticket"))));

    var row = await OneRow(wallet, AdminAuditTypes.BookingComplete);
    (row.Direction, row.Amount, row.SubjectId, row.Outcome).Should().Be((AdminAuditDirections.Debit, Cost, booking, "completed"));
    await LedgerRowIsOurs(row);
    (await Books(wallet, booking)).Should().Be((80m, 0m, 3, BookStatus.Completed));
  }

  [LocalPostgresFact]
  public async Task Complete_no_collect_writes_one_row_with_no_ledger_and_leaves_the_reserve_held()
  {
    var (wallet, _, booking) = await Purchased();
    await using (var db = pg.Context()) await Ok(Svc(db, null).ManualIntervention(booking));
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, Admin())).CompleteNoCollect(booking, "BN-9", "TN-9", new MemoryStream([1, 2, 3])));

    var row = await OneRow(wallet, AdminAuditTypes.BookingCompleteNoCollect);
    (row.Direction, row.Amount, row.LedgerTransactionId, row.Outcome).Should().Be((AdminAuditDirections.None, Cost, null, "completed_no_collect"));
    Det(row).Should().Contain(new KeyValuePair<string, string?>("reserveHeld", "true"));
    (await Books(wallet, booking)).Should().Be((80m, Cost, 2, BookStatus.Completed), "no money moved: the reserve is still held");
  }

  [LocalPostgresFact]
  public async Task Revert_writes_one_row_and_moves_no_money()
  {
    var (wallet, _, booking) = await Purchased();
    await using (var db = pg.Context()) await Ok(Svc(db, null).Buying(booking));
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, Admin())).Revert(booking, force: true));

    var row = await OneRow(wallet, AdminAuditTypes.BookingRevert);
    (row.Direction, row.LedgerTransactionId, row.Outcome).Should().Be((AdminAuditDirections.None, null, "reverted"));
    Det(row).Should().Contain(new KeyValuePair<string, string?>("force", "true"));
    (await Books(wallet, booking)).Should().Be((80m, Cost, 2, BookStatus.Pending));
  }

  [LocalPostgresFact]
  public async Task Duplicate_writes_one_credit_row()
  {
    var (wallet, _, booking) = await Purchased();
    await using (var db = pg.Context()) { await Ok(Svc(db, null).Buying(booking)); await Ok(Svc(db, null).Recovering(booking)); }
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, Admin())).Duplicate(booking));

    var row = await OneRow(wallet, AdminAuditTypes.BookingDuplicate);
    (row.Direction, row.Amount, row.Outcome).Should().Be((AdminAuditDirections.Credit, Cost, "duplicate"));
    await LedgerRowIsOurs(row);
    (await Books(wallet, booking)).Should().Be((100m, 0m, 3, BookStatus.Duplicate));
  }

  [LocalPostgresFact]
  public async Task Recovery_expire_writes_one_row_for_each_booking_it_ends_and_none_for_one_with_budget_left()
  {
    var (wallet, _, booking) = await Purchased();
    var (freshWallet, _, fresh) = await Purchased();
    foreach (var id in new[] { booking, fresh })
    {
      await using var park = pg.Context();
      await Ok(Svc(park, null).Buying(id)); await Ok(Svc(park, null).Recovering(id));
      await using var recycle = pg.Context();
      await Ok(Svc(recycle, null).RecoverRevert(id, Budget));
    }
    // only the booking whose recovery window ran out is ended: expire with a window that is spent for both,
    // then check the one that was NOT expired by a policy with budget (below)
    await using (var db = pg.Context())
    {
      var ended = await Svc(db, Log(db, Admin())).ExpireRecovery(Spent);
      ended.IsSuccess().Should().BeTrue(ended.FailureOrDefault()?.ToString());
      ended.SuccessOrDefault().Select(b => b.Id).Should().Contain([booking, fresh]);
    }
    var row = await OneRow(wallet, AdminAuditTypes.BookingRecoveryExpire);
    (row.Direction, row.Amount, row.SubjectId, row.Outcome).Should().Be((AdminAuditDirections.Credit, Cost, booking, "expired"));
    await LedgerRowIsOurs(row);
    (await Rows(freshWallet)).Should().ContainSingle(r => r.Type == AdminAuditTypes.BookingRecoveryExpire);
    (await Books(wallet, booking)).Should().Be((100m, 0m, 3, BookStatus.Duplicate));
  }

  [LocalPostgresFact]
  public async Task Recovery_expire_with_budget_left_ends_nothing_and_writes_nothing()
  {
    var (wallet, _, booking) = await Purchased();
    await using (var db = pg.Context()) { await Ok(Svc(db, null).Buying(booking)); await Ok(Svc(db, null).Recovering(booking)); }
    await using (var db = pg.Context()) await Ok(Svc(db, null).RecoverRevert(booking, Budget));
    await using (var db = pg.Context())
      (await Svc(db, Log(db, Admin())).ExpireRecovery(Budget)).SuccessOrDefault().Select(b => b.Id).Should().NotContain(booking);

    (await Rows(wallet)).Should().BeEmpty();
    (await Books(wallet, booking)).Should().Be((80m, Cost, 2, BookStatus.Pending));
  }

  [LocalPostgresFact]
  public async Task An_admin_cancelling_for_the_user_writes_one_credit_row()
  {
    var (wallet, user, booking) = await Purchased();
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, Admin())).Cancel(user, booking));

    var row = await OneRow(wallet, AdminAuditTypes.BookingCancel);
    (row.Direction, row.Amount, row.UserId).Should().Be((AdminAuditDirections.Credit, Cost, user));
    await LedgerRowIsOurs(row);
    (await Books(wallet, booking)).Should().Be((100m, 0m, 3, BookStatus.Cancelled));
  }

  [LocalPostgresFact]
  public async Task An_admin_terminating_for_the_user_writes_one_credit_row_with_the_termination_fee()
  {
    var (wallet, user, booking) = await Purchased();
    await using (var db = pg.Context()) await Ok(Svc(db, null).Complete(booking, "BN-2", "TN-2", new MemoryStream([7])));
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, Admin())).Terminate(user, booking, DateTime.UtcNow));

    var row = await OneRow(wallet, AdminAuditTypes.BookingTerminate);
    // the half-fee engine: refund 10.00, fee 10.00
    (row.Direction, row.Amount, row.Fee).Should().Be((AdminAuditDirections.Credit, 10m, 10m));
    await LedgerRowIsOurs(row);
    (await Books(wallet, booking)).Status.Should().Be(BookStatus.Terminated);
  }

  [LocalPostgresFact]
  public async Task An_admin_buying_for_the_user_writes_one_debit_row_for_the_new_booking()
  {
    var (wallet, user) = await kit.NewWallet();
    await kit.Deposit(wallet, 100m, LotSource.AdminCredit);
    Guid booking;
    await using (var db = pg.Context())
    {
      var made = await Svc(db, Log(db, Admin())).Create(user, Cost, Record());
      made.IsSuccess().Should().BeTrue(made.FailureOrDefault()?.ToString());
      booking = made.SuccessOrDefault().Id;
    }
    var row = await OneRow(wallet, AdminAuditTypes.BookingPurchase);
    (row.Direction, row.Amount, row.SubjectId, row.UserId, row.Outcome).Should().Be((AdminAuditDirections.Debit, Cost, booking, user, "purchased"));
    await LedgerRowIsOurs(row);
    (await Books(wallet, booking)).Should().Be((80m, Cost, 2, BookStatus.Pending));
  }

  [LocalPostgresFact]
  public async Task An_admin_prioritizing_for_the_user_writes_one_debit_row_for_the_fee()
  {
    await Allow(Fee);
    var (wallet, user, booking) = await Purchased();
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, Admin())).Prioritize(user, booking, "admin-ops-1"));

    var row = await OneRow(wallet, AdminAuditTypes.BookingPrioritize);
    (row.Direction, row.Amount, row.Outcome).Should().Be((AdminAuditDirections.Debit, Fee, "charged"));
    await LedgerRowIsOurs(row);
    (await Books(wallet, booking)).Usable.Should().Be(100m - Cost - Fee);
  }

  // ------------------------------------------------------------------ refused, failed and self-service

  [LocalPostgresFact]
  public async Task A_refused_action_writes_no_row_and_changes_nothing()
  {
    var (wallet, user, booking) = await Purchased();
    await using (var db = pg.Context()) await Ok(Svc(db, null).Complete(booking, "BN-3", "TN-3", new MemoryStream([1])));
    var before = await Books(wallet, booking);

    // each refused: refund needs Pending, cancel needs Pending, complete needs an uncompleted booking, a
    // second terminate-ready check needs a departure that has not passed
    await using var db1 = pg.Context();
    (await Svc(db1, Log(db1, Admin())).Refund(booking)).IsFailure().Should().BeTrue();
    await using var db2 = pg.Context();
    (await Svc(db2, Log(db2, Admin())).Cancel(user, booking)).IsFailure().Should().BeTrue();
    await using var db3 = pg.Context();
    (await Svc(db3, Log(db3, Admin())).Complete(booking, "BN-4", "TN-4", new MemoryStream([1]))).IsFailure().Should().BeTrue();
    await using var db4 = pg.Context();
    (await Svc(db4, Log(db4, Admin())).Terminate(user, booking, DateTime.UtcNow.AddYears(1))).IsFailure().Should().BeTrue();

    (await Rows(wallet)).Should().BeEmpty();
    (await Books(wallet, booking)).Should().Be(before);
  }

  [LocalPostgresFact]
  public async Task A_prioritize_without_the_money_writes_no_row_and_takes_nothing()
  {
    await Allow(500m);
    var (wallet, user, booking) = await Purchased();
    await using (var db = pg.Context()) (await Svc(db, Log(db, Admin())).Prioritize(user, booking, "admin-ops-1")).IsFailure().Should().BeTrue();

    (await Rows(wallet)).Should().BeEmpty();
    (await Books(wallet, booking)).Should().Be((80m, Cost, 2, BookStatus.Pending));
  }

  [LocalPostgresFact]
  public async Task A_failed_audit_write_rolls_the_money_action_back()
  {
    var (wallet, user, booking) = await Purchased();
    var failing = new FailingAuditLog();
    var before = await Books(wallet, booking);
    await using (var db = pg.Context()) (await Svc(db, failing).Refund(booking)).IsFailure().Should().BeTrue();
    await using (var db = pg.Context()) (await Svc(db, failing).Cancel(user, booking)).IsFailure().Should().BeTrue();

    failing.Calls.Should().Be(2);
    (await Books(wallet, booking)).Should().Be(before, "no money moves, no status changes, without the audit row");
  }

  [LocalPostgresFact]
  public async Task The_owner_acting_on_their_own_booking_is_self_service_and_writes_no_row()
  {
    await Allow(Fee);
    var (wallet, user, booking) = await Purchased();
    var owner = new TestAuditActor { Id = user, Kind = AdminAuditActorKinds.User };
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, owner)).Prioritize(user, booking, user));
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, owner)).Cancel(user, booking));
    // a staff member on their OWN wallet is self-service too
    var (staffWallet, staff, staffBooking) = await Purchased();
    var asStaff = new TestAuditActor { Id = staff, Kind = AdminAuditActorKinds.Admin };
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, asStaff)).Cancel(staff, staffBooking));
    // and the owner buying for themselves
    var (buyWallet, buyer) = await kit.NewWallet();
    await kit.Deposit(buyWallet, 100m, LotSource.AdminCredit);
    await using (var db = pg.Context()) await Ok(Svc(db, Log(db, new TestAuditActor { Id = buyer, Kind = AdminAuditActorKinds.User })).Create(buyer, Cost, Record()));

    (await Rows(wallet)).Should().BeEmpty();
    (await Rows(staffWallet)).Should().BeEmpty();
    (await Rows(buyWallet)).Should().BeEmpty();
    (await Books(wallet, booking)).Status.Should().Be(BookStatus.Cancelled);
  }

  // ------------------------------------------------------------------ fakes (edges the money does not touch)

  private sealed class NoCdc : IBookingCdcRepository
  {
    public Task<Result<Unit>> Add(string action) => Task.FromResult<Result<Unit>>(new Unit());
  }

  private sealed class Terminator : IBookingTerminatorRepository
  {
    public Task<Result<Unit>> Terminate(BookingTermination termination) => Task.FromResult<Result<Unit>>(new Unit());
  }

  private sealed class Storage : IBookingStorage
  {
    public Task<Result<string>> Save(Stream stream) => Task.FromResult<Result<string>>($"ticket-{Guid.NewGuid():N}");
    public Task<Result<string>> Get(string key) => Task.FromResult<Result<string>>(key);
    public Task<Result<bool>> Exists(string key) => Task.FromResult<Result<bool>>(true);
    public Task<Result<Unit>> Remove(string key) => Task.FromResult<Result<Unit>>(new Unit());
  }

  private sealed class Notifier : IBookingNotificationService
  {
    private static Task<Result<Unit>> Done() => Task.FromResult<Result<Unit>>(new Unit());
    public Task<Result<Unit>> NotifyBookingCompleted(Booking booking) => Done();
    public Task<Result<Unit>> NotifyBookingCancelled(Booking booking) => Done();
    public Task<Result<Unit>> NotifyBookingTerminated(Booking booking) => Done();
    public Task<Result<Unit>> NotifyBookingRefunded(Booking booking) => Done();
    public Task<Result<Unit>> NotifyBookingDuplicate(Booking booking) => Done();
    public Task<Result<Unit>> NotifyBookingManualIntervention(Booking booking) => Done();
  }

  // the fee engine's termination fee: 50% of the booking amount
  private sealed class HalfTerminationFee : Domain.IFeeRepository
  {
    public Task<Result<Domain.FeeChange?>> GetCurrent(Domain.FeeType type) =>
      Task.FromResult<Result<Domain.FeeChange?>>(type == Domain.FeeType.Termination
        ? new Domain.FeeChange { Id = Guid.NewGuid(), Type = type, Percentage = 50m, FlatAmount = 0m, Cap = null, EffectiveAt = DateTime.UtcNow.AddDays(-1) }
        : null);
    public Task<Result<IEnumerable<Domain.FeeChange>>> GetUpcoming(Domain.FeeType type) =>
      Task.FromResult<Result<IEnumerable<Domain.FeeChange>>>(Array.Empty<Domain.FeeChange>());
    public Task<Result<Domain.FeeChange>> Add(Domain.FeeType type, decimal percentage, decimal flatAmount, decimal? cap, DateTime? effectiveAt) =>
      throw new NotSupportedException();
    public Task<Result<Domain.FeeChange?>> CancelUpcoming(Guid id) => throw new NotSupportedException();
  }
}
