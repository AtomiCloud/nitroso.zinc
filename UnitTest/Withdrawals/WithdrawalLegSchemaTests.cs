using System.Reflection;
using App.Modules.Withdrawals.Data;
using App.Modules.Wallets.Data;
using App.StartUp.Database;
using App.StartUp.Options;
using CSharp_Result;
using Domain.Wallet.Lots;
using Domain.Wallet;
using Domain.Transaction;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace UnitTest.Withdrawals;

// These checks build the real PostgreSQL model and SQL without opening a
// connection. No application configuration, secrets or gateway is loaded.
public class WithdrawalLegSchemaTests
{
  [Fact]
  public void Refusal_and_dispatch_audit_model_matches_the_migration_snapshot_without_connecting()
  {
    using var db = Context(); db.Database.HasPendingModelChanges().Should().BeFalse();
  }
  [Theory]
  [InlineData(null, false)]
  [InlineData("former-manual-paying-admin", true)]
  public void Leg_completion_audit_and_create_refusal_round_trip(string? completerId, bool createRefused)
  {
    var leg = Example().Legs.Single() with { CompleterId = completerId, CreateRefused = createRefused };
    var data = new WithdrawalLegData { Id = leg.Id }.Update(leg);
    var mapped = data.ToDomain();
    mapped.CompleterId.Should().Be(completerId);
    mapped.CreateRefused.Should().Be(createRefused);
    mapped.PostSettlementFailure.Should().Be(leg.PostSettlementFailure);
  }

  [Fact]
  public void Leg_completion_audit_is_nullable_text_without_a_user_fk_and_refusal_defaults_false()
  {
    using var db = Context();
    var leg = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(WithdrawalLegData))!;
    leg.FindProperty("CompleterId")!.IsNullable.Should().BeTrue();
    leg.FindProperty("CompleterId")!.GetColumnType().Should().Be("text");
    leg.FindProperty("CompleterId")!.GetMaxLength().Should().BeNull();
    leg.GetForeignKeys().Should().NotContain(x => x.Properties.Any(p => p.Name == "CompleterId"));
    leg.FindProperty("CreateRefused")!.IsNullable.Should().BeFalse();
    leg.FindProperty("CreateRefused")!.GetDefaultValue().Should().Be(false);
    new WithdrawalLegData().CreateRefused.Should().BeFalse();
    Example().Legs.Single().CreateRefused.Should().BeFalse();
    db.Database.GetDbConnection().State.Should().Be(global::System.Data.ConnectionState.Closed);
  }

  [Fact]
  public void Manual_completion_retires_the_failure_signal_even_when_gateway_failure_evidence_is_retained()
  {
    var leg = Example().Legs.Single() with {
      Rail = WithdrawalLegRail.PayNow, Status = WithdrawalLegStatus.Failed, PostSettlementFailure = false,
      Payout = new WithdrawalPayout { ConfirmationNumber = "transfer-id", Fee = 1, Attempt = 1, GatewayStatus = "RETURNED" },
    };
    leg.DefinitivelyFailed.Should().BeTrue();
    (leg with { Status = WithdrawalLegStatus.Completed, Receipt = "manual-proof" }).DefinitivelyFailed.Should().BeFalse();
    (leg with { PostSettlementFailure = true }).DefinitivelyFailed.Should().BeFalse();
  }
  [Fact]
  public void Pieces_audit_leg_money_lineage_beneficiaries_and_receipts_round_trip()
  {
    var principal = Example();
    var row = ToData(principal);
    row.ToPrincipal().Should().BeEquivalentTo(principal with { PayoutReceipt = null });
    row.PayoutReceipt.Should().BeNull("pieces receipts belong to individual legs");
    row.ToPrincipal().Legs.Single().Card.Should().NotBeNull("an unknown card snapshot still exists");
  }

  [Fact]
  public void Refund_evidence_round_trips_on_its_linked_card_leg()
  {
    var p = Example();
    var leg = p.Legs.Single();
    var refund = new WithdrawalRefundFragment
    {
      Id = Guid.NewGuid(), WithdrawalId = p.Id, PaymentId = leg.Slices.Single().PaymentId!.Value,
      PaymentIntentId = "intent-offline", RequestId = leg.GetRequestId(), Amount = leg.Net,
      AirwallexRefundId = "refund-id", AcquirerReferenceNumber = "arn", Status = RefundFragmentStatus.Settled,
      CreatedAt = p.CreatedAt, SettledAt = p.CreatedAt, LastError = null,
      GatewayStatus = "SETTLED", GatewayCheckedAt = p.CreatedAt,
    };
    p = p with { Legs = [leg with { RefundFragmentId = refund.Id, Refund = refund }] };
    var row = ToData(p);
    row.Legs.Single().Refund = refund.ToData();
    row.ToPrincipal().Legs.Single().Should().BeEquivalentTo(p.Legs.Single());
  }

  [Fact]
  public void Legacy_defaults_and_parent_receipt_remain_unchanged()
  {
    var row = new WithdrawalData { PayoutReceipt = "legacy-pdf" };
    var p = row.ToPrincipal();
    p.Flow.Should().Be(WithdrawalFlow.Legacy);
    p.Legs.Should().BeEmpty();
    p.SyncDiff.Should().BeEmpty();
    p.PayoutReceipt.Should().Be("legacy-pdf");
    p.Record.PayNowNumber.Should().BeNull();
    p.ClientRequestId.Should().BeNull();
    p.ClientRequestHash.Should().BeNull();
  }

  [Fact]
  public async Task Money_locks_and_writes_require_an_enclosing_transaction()
  {
    using var db = Context();
    var repo = Repository(db);
    var p = Example();
    (await repo.LockWallet("offline-user")).FailureOrDefault().Should().BeOfType<InvalidOperationException>();
    (await repo.Lock(p.Id)).FailureOrDefault().Should().BeOfType<InvalidOperationException>();
    (await repo.FindByClientRequestId(Guid.NewGuid(), Guid.NewGuid())).FailureOrDefault().Should().BeOfType<InvalidOperationException>();
    (await repo.Create(Guid.NewGuid(), p)).FailureOrDefault().Should().BeOfType<InvalidOperationException>();
    (await repo.Save(p)).FailureOrDefault().Should().BeOfType<InvalidOperationException>();
    db.Database.GetDbConnection().State.Should().Be(global::System.Data.ConnectionState.Closed);
  }

  [Fact]
  public async Task Exact_wallet_call_without_a_transaction_leaves_tracking_and_connection_untouched()
  {
    using var db = Context();
    var wallet = new WalletData { Id = Guid.NewGuid(), UserId = "offline-wallet", Usable = 10 };
    db.Attach(wallet);
    var repo = new WalletRepository(db, NullLogger<WalletRepository>.Instance,
      Options.Create(new AppOption { WalletPiecesEnabled = true }));
    var record = new WithdrawalRecord { Amount = 5, Method = WithdrawalMethod.Pieces, PayNowNumber = null };
    var ledger = new TransactionGenerator().CreateWithdrawalRequest(record) with { WithdrawalId = Guid.NewGuid() };
    var call = () => repo.PrepareWithdraw(wallet.Id, 5, new WalletMutation(ledger) { Picks = [new(Guid.NewGuid(), 5)] });
    await call.Should().ThrowAsync<Domain.Exceptions.WithdrawalPiecesException>().Where(e => e.Code == "pieces_unavailable");
    wallet.Usable.Should().Be(10); wallet.WithdrawReserve.Should().Be(0); wallet.PiecesBroken.Should().BeFalse();
    db.ChangeTracker.Entries().Should().ContainSingle().Which.State.Should().Be(EntityState.Unchanged);
    db.Database.GetDbConnection().State.Should().Be(global::System.Data.ConnectionState.Closed);
  }

  [Fact]
  public void Client_request_identity_and_hash_are_an_optional_valid_pair()
  {
    var p = Example();
    Valid(p).Should().BeTrue();
    Valid(p with { ClientRequestId = null, ClientRequestHash = null }).Should().BeTrue();
    Valid(p with { ClientRequestId = null }).Should().BeFalse();
    Valid(p with { ClientRequestHash = null }).Should().BeFalse();
    Valid(p with { ClientRequestId = Guid.Empty }).Should().BeFalse();
    Valid(p with { ClientRequestHash = "  " }).Should().BeFalse();
    Valid(p with { ClientRequestHash = new string('a', 257) }).Should().BeFalse();
    Valid(p with { ClientRequestHash = new string('a', 256) }).Should().BeTrue();
  }

  [Fact]
  public void Writes_reject_legacy_duplicate_identity_and_inconsistent_money()
  {
    var p = Example();
    var leg = p.Legs.Single();
    var slice = leg.Slices.Single();
    Valid(p).Should().BeTrue("card legs also retain payout attempt bookkeeping");
    Valid(p with { Flow = WithdrawalFlow.Legacy }).Should().BeFalse();
    Valid(p with { Legs = [leg, leg] }).Should().BeFalse();
    Valid(p with { Legs = [leg, leg with { Id = Guid.NewGuid() }] }).Should().BeFalse("leg numbers are unique");
    Valid(p with { Legs = [leg with { WithdrawalId = Guid.NewGuid() }] }).Should().BeFalse();
    Valid(p with { Legs = [leg with { Net = 8 }] }).Should().BeFalse();
    Valid(p with { Legs = [leg with { AbsorbedByFee = true }] }).Should().BeFalse("net money may never be skipped as fee");
    Valid(p with { Legs = [leg with { Status = WithdrawalLegStatus.Skipped }] }).Should().BeFalse();
    Valid(p with { Legs = [leg with { Slices = [slice with { Fee = 0 }] }] }).Should().BeFalse();
    Valid(p with { Legs = [leg with { Slices = [slice with { Amount = 9 }] }] }).Should().BeFalse();
    Valid(p with { Legs = [leg with { Slices = [slice, slice] }] }).Should().BeFalse();
    Valid(p with { Legs = [leg with { Payout = leg.Payout! with { Fee = 2 } }] }).Should().BeFalse();
    Valid(p with { Legs = [leg with { Gross = 10.000000001m, Net = 9.000000001m }] }).Should().BeFalse();
    Valid(p with { Legs = [leg with { Gross = -10, Fee = -1, Net = -9 }] }).Should().BeFalse();
    Valid(p with { Legs = [leg with { RefundFragmentId = Guid.NewGuid(), Rail = WithdrawalLegRail.PayNow }] }).Should().BeFalse();
  }

  [Fact]
  public void Switching_retains_quoted_audit_money_but_only_fee_slices()
  {
    var p = Example();
    var leg = p.Legs.Single();
    var slice = leg.Slices.Single();
    var switched = leg with { Status = WithdrawalLegStatus.SwitchedToPayNow, Slices = [slice with { Amount = slice.Fee }] };
    Valid(p with { Legs = [switched] }).Should().BeFalse("the net must have a replacement leg");
    Valid(p with { Legs = [switched with { Fee = 0, Net = 10, Payout = null, Slices = [] }] }).Should().BeFalse();
    Valid(p with { Legs = [switched with { Slices = [slice] }] }).Should().BeFalse();
    Valid(p with { Legs = [switched with { Rail = WithdrawalLegRail.PayNow }] }).Should().BeFalse();
    var netLeg = leg with { Id = Guid.NewGuid(), LegNo = 2, Rail = WithdrawalLegRail.PayNow,
      Gross = 9, Fee = 0, Net = 9, Payout = null, Slices = [slice with { Amount = 9, Fee = 0 }] };
    Valid(p with { Legs = [switched, netLeg] }).Should().BeTrue("service accounting owns aggregate totals after switching");
  }

  [Fact]
  public void Pending_leg_has_no_gateway_request_key_until_an_attempt_is_allocated()
  {
    var leg = Example().Legs.Single() with { Attempt = 0 };
    leg.RequestId.Should().BeNull();
    var text = () => leg.ToString();
    text.Should().NotThrow();
    var key = () => leg.GetRequestId();
    key.Should().Throw<ArgumentOutOfRangeException>();
  }

  [Fact]
  public void Schema_enforces_money_unique_links_and_relational_lineage()
  {
    using var db = Context();
    var model = db.GetService<IDesignTimeModel>().Model;
    var legs = model.FindEntityType(typeof(WithdrawalLegData))!;
    var slices = model.FindEntityType(typeof(WithdrawalLegSliceData))!;
    var withdrawals = model.FindEntityType(typeof(WithdrawalData))!;
    legs.GetTableName().Should().Be("WithdrawalLegs");
    slices.GetTableName().Should().Be("WithdrawalLegSlices");
    slices.FindPrimaryKey()!.Properties.Select(x => x.Name).Should().Equal("LegId", "LotId");
    legs.GetIndexes().Should().Contain(x => x.IsUnique
      && x.Properties.Select(p => p.Name).SequenceEqual(new[] { "WithdrawalId", "LegNo" }));
    legs.GetIndexes().Should().Contain(x => x.IsUnique && x.Properties.Count == 1 && x.Properties[0].Name == "RefundFragmentId");
    legs.FindProperty("RefundFragmentId")!.IsNullable.Should().BeTrue();
    legs.GetForeignKeys().Should().ContainSingle(x => x.PrincipalEntityType.ClrType == typeof(WithdrawalData));
    legs.GetForeignKeys().Should().ContainSingle(x => x.PrincipalEntityType.ClrType == typeof(WithdrawalRefundData)
      && x.DeleteBehavior == DeleteBehavior.Restrict);
    slices.GetForeignKeys().Should().HaveCount(2);
    slices.GetForeignKeys().Should().ContainSingle(x => x.Properties.Single().Name == "LotId"
      && x.DeleteBehavior == DeleteBehavior.Restrict);
    legs.GetCheckConstraints().Should().Contain(x => x.Name == "CK_WithdrawalLegs_Money");
    slices.GetCheckConstraints().Should().Contain(x => x.Name == "CK_WithdrawalLegSlices_Money");
    withdrawals.FindProperty("Flow")!.GetDefaultValue().Should().Be((byte)WithdrawalFlow.Legacy);
    withdrawals.FindProperty("SyncDiff")!.GetColumnType().Should().Be("jsonb");
    withdrawals.FindProperty("SyncDiff")!.GetDefaultValueSql().Should().Be("'[]'::jsonb");
    withdrawals.FindProperty("ClientRequestId")!.IsNullable.Should().BeTrue();
    withdrawals.FindProperty("ClientRequestHash")!.IsNullable.Should().BeTrue();
    withdrawals.FindProperty("ClientRequestHash")!.GetMaxLength().Should().Be(256);
    withdrawals.GetIndexes().Should().ContainSingle(x => x.IsUnique
      && x.Properties.Select(p => p.Name).SequenceEqual(new[] { "WalletId", "ClientRequestId" })
      && x.GetFilter() == "\"ClientRequestId\" IS NOT NULL");
    withdrawals.GetIndexes().Should().ContainSingle(x => x.Properties.Count == 1
      && x.Properties[0].Name == "WalletId" && x.GetFilter() == null);
    var sql = db.Withdrawals.AsNoTracking().Include(x => x.Legs).ThenInclude(x => x.Slices)
      .Include(x => x.Legs).ThenInclude(x => x.Refund).ToQueryString();
    sql.Should().Contain("WithdrawalLegSlices").And.Contain("WithdrawalRefunds");
    db.Database.GetDbConnection().State.Should().Be(global::System.Data.ConnectionState.Closed);
  }

  [Fact]
  public void Fresh_rows_replace_stale_tracked_scalars_without_attaching_the_old_graph()
  {
    using var db = Context();
    var repo = Repository(db);
    var p = Example();
    var stale = new WithdrawalData { Id = p.Id, Flow = 1, Amount = 1 };
    db.Entry(stale).State = EntityState.Unchanged;
    var fresh = ToData(p);
    var row = TrackFresh(repo, fresh);
    row.Should().BeSameAs(stale);
    row.Amount.Should().Be(10);
    row.Verified.Should().BeTrue();
    var child = TrackFresh(repo, fresh.Legs.Single());
    child.Withdrawal.Should().BeSameAs(stale);
    db.Entry(fresh).State.Should().Be(EntityState.Detached);
    db.ChangeTracker.Entries<WithdrawalLegData>().Should().ContainSingle();
    db.ChangeTracker.Entries<WithdrawalLegSliceData>().Should().BeEmpty();
  }

  [Theory]
  [InlineData(1, 1)]
  [InlineData(12, 3)]
  [InlineData(int.MaxValue, int.MaxValue)]
  public void Request_ids_are_canonical_round_trip_and_fit_gateway_limit(int legNo, int attempt)
  {
    var id = Guid.Parse("abcdef12-3456-4789-abcd-0123456789ab");
    var request = WithdrawalLegRequestId.Format(id, legNo, attempt);
    request.Length.Should().BeLessThanOrEqualTo(64);
    WithdrawalLegRequestId.TryParse(request, out var parsedId, out var parsedLeg, out var parsedAttempt).Should().BeTrue();
    parsedId.Should().Be(id); parsedLeg.Should().Be(legNo); parsedAttempt.Should().Be(attempt);
    request.Should().Be($"{id:D}-L{legNo}-{attempt}");
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("abcdef12-3456-4789-abcd-0123456789ab-L01-1")]
  [InlineData("abcdef12-3456-4789-abcd-0123456789ab-L1-01")]
  [InlineData("abcdef12-3456-4789-abcd-0123456789ab-L0-1")]
  [InlineData("abcdef12-3456-4789-abcd-0123456789ab-L1-0")]
  [InlineData("abcdef12-3456-4789-abcd-0123456789ab-L1--1")]
  [InlineData("abcdef12-3456-4789-abcd-0123456789ab-L1-1-extra")]
  [InlineData("ABCDEF12-3456-4789-ABCD-0123456789AB-L1-1")]
  [InlineData("abcdef12-3456-4789-abcd-0123456789ab-L1-1 ")]
  [InlineData("abcdef12-3456-4789-abcd-0123456789ab-L2147483648-1")]
  public void Request_id_parser_rejects_noncanonical_and_invalid_keys(string? key) =>
    WithdrawalLegRequestId.TryParse(key, out _, out _, out _).Should().BeFalse();

  private static WithdrawalPrincipal Example()
  {
    var id = Guid.NewGuid(); var lot = Guid.NewGuid();
    var now = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
    var payout = new WithdrawalPayout { Fee = 1, Attempt = 2, ConfirmationNumber = "refund-offline",
      GatewayStatus = "FAILED", GatewayCheckedAt = now, ReconcileAttempts = 3, LastError = "refused",
      RequestedAt = now, Reference = "ref", Remarks = "notes", PostSettlementFailure = true };
    var leg = new WithdrawalLeg { Id = Guid.NewGuid(), WithdrawalId = id, LegNo = 1,
      Rail = WithdrawalLegRail.Card, Gross = 10, Fee = 1, Net = 9,
      Slices = [new(lot, 10, 1, LotSource.Card, now, Guid.NewGuid(), "intent-offline")],
      Card = new PieceCard(null, null), RailChanged = true, RailChangedReason = "window", Payout = payout,
      Status = WithdrawalLegStatus.Failed, PayNowFullName = "Name Snapshot", PayNowPhone = "+65-81234567",
      Receipt = "manual", PayoutReceipt = "pdf", CompletedAt = now, PostSettlementFailure = true, Verified = true, Attempt = 2 };
    return new() { Id = id, CreatedAt = now, Flow = WithdrawalFlow.Pieces,
      ClientRequestId = Guid.NewGuid(), ClientRequestHash = "original-create-request-hash",
      Record = new() { Amount = 10, Method = WithdrawalMethod.Pieces, PayeeName = "Name", PayNowNumber = null },
      Status = new() { Status = WithdrawStatus.Pending }, Complete = null, Payout = payout, Legs = [leg],
      QuoteHash = "hash", SyncedAt = now, SyncDiff = [new(lot, "Usable", 10, 9)], ManualReason = "check",
      ReserveCollectedAt = now, Verified = true, PayoutReceipt = "must-not-leak" };
  }

  private static WithdrawalData ToData(WithdrawalPrincipal p)
  {
    var row = new WithdrawalData { Id = p.Id }.Update(p);
    row.Legs = p.Legs.Select(l => {
      var data = new WithdrawalLegData { Id = l.Id }.Update(l);
      data.Slices = l.Slices.Select(s => new WithdrawalLegSliceData { LegId = l.Id, LotId = s.LotId }.Update(s)).ToList();
      return data;
    }).ToList();
    return row;
  }

  private static bool Valid(WithdrawalPrincipal p)
  {
    try
    {
      typeof(WithdrawalLegRepository).GetMethod("Validate", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [p]);
      return true;
    }
    catch (TargetInvocationException e) when (e.InnerException is InvalidOperationException) { return false; }
  }

  private static T TrackFresh<T>(WithdrawalLegRepository repo, T row) where T : class =>
    (T)typeof(WithdrawalLegRepository).GetMethod("TrackFresh", BindingFlags.NonPublic | BindingFlags.Instance)!
      .MakeGenericMethod(typeof(T)).Invoke(repo, [row])!;

  private static MainDbContext Context() => new(new OfflineOptions(), NullLoggerFactory.Instance);
  private static WithdrawalLegRepository Repository(MainDbContext db) => new(db, NullLogger<WithdrawalLegRepository>.Instance);
  private sealed class OfflineOptions : IOptionsMonitor<Dictionary<string, DatabaseOption>>
  {
    public Dictionary<string, DatabaseOption> CurrentValue => new() {
      [MainDbContext.Key] = new() { Host = "127.0.0.1", Port = 1, User = "offline", Password = "", Database = "offline", AutoMigrate = false },
    };
    public Dictionary<string, DatabaseOption> Get(string? name) => CurrentValue;
    public IDisposable? OnChange(Action<Dictionary<string, DatabaseOption>, string?> listener) => null;
  }
}
