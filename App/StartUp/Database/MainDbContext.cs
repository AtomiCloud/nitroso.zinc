using App.Modules.Bookings.Data;
using App.Modules.Common;
using App.Modules.Costs.Data;
using App.Modules.Discounts.Data;
using App.Modules.Invoices.Data;
using App.Modules.Milestones.Data;
using App.Modules.Passengers.Data;
using App.Modules.Payments.Data;
using App.Modules.Roles.Data;
using App.Modules.Schedules.Data;
using App.Modules.Timings.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Wallets.Data.Lots;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using App.StartUp.Services;
using App.Utility;
using Domain.Invoice;
using Domain.Timings;
using EntityFramework.Exceptions.PostgreSQL;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace App.StartUp.Database;

public class MainDbContext(
  IOptionsMonitor<Dictionary<string, DatabaseOption>> options,
  ILoggerFactory factory
) : DbContext
{
  public const string Key = "MAIN";

  public DbSet<PaymentData> Payments { get; set; }

  // immutable credited-payment markers (never deleted; see PaymentCreditData)
  public DbSet<PaymentCreditData> PaymentCredits { get; set; }

  // processed webhook event ids (replay fence; see WebhookEventData)
  public DbSet<WebhookEventData> WebhookEvents { get; set; }

  // last-run timestamps of the background jobs (one row per job key)
  public DbSet<BackgroundJobRunData> BackgroundJobRuns { get; set; }

  // per-email delivery bookkeeping of the withdrawal money emails (retry after a definite failure, flag the uncertain)
  public DbSet<App.Modules.Withdrawals.Data.WithdrawalEmailDeliveryData> WithdrawalEmailDeliveries { get; set; }

  // the automatic reconcile worker's per-withdrawal backoff (see ReconcileWorker)
  public DbSet<App.Modules.Withdrawals.Data.AutoReconcileBackoffData> AutoReconcileBackoffs { get; set; }

  // the automatic reconcile worker's shared Airwallex call budget (token bucket + 429 pause)
  public DbSet<App.Modules.Withdrawals.Data.AutoReconcileBudgetData> AutoReconcileBudgets { get; set; }

  // Airwallex's own per-movement fees (financial transactions), captured
  // after the fact by the gateway-fee sync
  public DbSet<GatewayFeeData> GatewayFees { get; set; }

  public DbSet<KtmbTopupData> KtmbTopups { get; set; }

  // the partner invoice's agreed terms, effective-dated and insert-only
  public DbSet<InvoiceSettingsData> InvoiceSettings { get; set; }

  public DbSet<InvoicePartnerData> InvoicePartners { get; set; }

  // issued partner invoices, frozen at issue
  public DbSet<InvoiceDocumentData> InvoiceDocuments { get; set; }

  public DbSet<DiscountData> Discounts { get; set; }
  public DbSet<CostData> Costs { get; set; }

  public DbSet<CostPolicyData> CostPolicies { get; set; }

  public DbSet<WalletData> Wallets { get; set; }
  public DbSet<WalletLotData> WalletLots { get; set; }
  public DbSet<LotMovementData> LotMovements { get; set; }

  public DbSet<WithdrawalData> Withdrawals { get; set; }
  public DbSet<WithdrawalLegData> WithdrawalLegs { get; set; }
  public DbSet<WithdrawalLegSliceData> WithdrawalLegSlices { get; set; }

  public DbSet<WithdrawalRefundData> WithdrawalRefunds { get; set; }

  // legacy card refunds the card refused (proven by a fresh gateway GET)
  public DbSet<CardRefundRefusalData> CardRefundRefusals { get; set; }

  // refunds / disputes on deposits that zinc did not make (review #3): freeze withdrawals until resolved
  public DbSet<FundingLossData> FundingLosses { get; set; }

  // append-only trail of admin money actions (!A162): a trigger refuses UPDATE / DELETE / TRUNCATE
  public DbSet<App.Modules.Admin.Data.AdminAuditEventData> AdminAuditEvents { get; set; }

  public DbSet<WithdrawalSettingsData> WithdrawalSettings { get; set; }

  public DbSet<FeeData> Fees { get; set; }

  public DbSet<TransactionData> Transactions { get; set; }

  public DbSet<UserData> Users { get; set; }

  public DbSet<PassengerData> Passengers { get; set; }

  public DbSet<BookingData> Bookings { get; set; }

  // admin "check our KTMB account" requests + tin's answers
  public DbSet<BookingKtmbCheckData> BookingKtmbChecks { get; set; }

  // effective-dated per-direction KTMB ticket cost queue (analysis costing)
  public DbSet<KtmbCostData> KtmbCosts { get; set; }

  // effective-dated MYR -> SGD rate queue for actual-KTMB-cost conversion
  public DbSet<KtmbFxRateData> KtmbFxRates { get; set; }

  // keyless read-only projection of the booking_stats materialized view
  public DbSet<BookingStatData> BookingStats { get; set; }

  public DbSet<MilestoneData> Milestones { get; set; }

  public DbSet<PrioritySettingsData> PrioritySettings { get; set; }

  public DbSet<PriorityAccessData> PriorityAccesses { get; set; }

  public DbSet<ScheduleData> Schedules { get; set; }

  // timetable trains KTMB's list does not show, with since when and how often read
  public DbSet<MissingTrainData> MissingTrains { get; set; }

  public DbSet<TrainListData> TrainLists { get; set; }

  // the one mail each automatic refund of a train that does not run owes
  public DbSet<NotRunningEmailData> NotRunningEmails { get; set; }

  public DbSet<TimingData> Timings { get; set; }

  // zinc-managed staff role grants (admin / owner) and the staff roles seen on validated JWTs (!A174)
  public DbSet<UserRoleGrantData> UserRoleGrants { get; set; }

  public DbSet<RoleSightingData> RoleSightings { get; set; }

  // wallets the owner leaves out of the cash float page
  public DbSet<App.Modules.CashFloat.Data.CashFloatExclusionData> CashFloatExclusions { get; set; }

  private static readonly string[] J2WTiming =
  [
    "05:00:00",
    "05:30:00",
    "06:00:00",
    "06:30:00",
    "07:00:00",
    "07:30:00",
    "08:45:00",
    "10:00:00",
    "11:30:00",
    "12:45:00",
    "14:00:00",
    "15:15:00",
    "16:30:00",
    "17:45:00",
    "19:00:00",
    "20:15:00",
    "21:30:00",
    "22:45:00",
  ];

  private static readonly string[] W2JTiming =
  [
    "08:30:00",
    "09:45:00",
    "11:00:00",
    "12:30:00",
    "13:45:00",
    "15:00:00",
    "16:15:00",
    "17:30:00",
    "18:45:00",
    "20:00:00",
    "21:15:00",
    "22:30:00",
    "23:45:00",
  ];

  protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
  {
    optionsBuilder
      .UseLoggerFactory(factory)
      .AddPostgres(options.CurrentValue, Key)
      .UseExceptionProcessor();
  }

  protected override void OnModelCreating(ModelBuilder modelBuilder)
  {
    // rows already watched when the give-up clock was added start it at the migration, never at year 1
    modelBuilder.Entity<App.Modules.Withdrawals.Data.AutoReconcileBackoffData>().Property(x => x.FirstMissAt).HasDefaultValueSql("now()");
    // the retry worker scans due rows by state and time
    modelBuilder.Entity<App.Modules.Withdrawals.Data.WithdrawalEmailDeliveryData>().HasIndex(x => new { x.State, x.NextAttemptAt });
    var audit = modelBuilder.Entity<App.Modules.Admin.Data.AdminAuditEventData>();
    audit.HasIndex(x => x.Seq).IsUnique();
    audit.HasIndex(x => new { x.WalletId, x.Seq });
    audit.HasIndex(x => new { x.WithdrawalId, x.Seq });
    audit.HasIndex(x => new { x.ActorId, x.Seq });
    audit.HasIndex(x => x.OccurredAt);

    var roleGrant = modelBuilder.Entity<UserRoleGrantData>();
    roleGrant.HasIndex(x => x.UserId);
    // at most one ACTIVE grant per (user, role); revoked rows stay as history
    roleGrant.HasIndex(x => new { x.UserId, x.Role }).IsUnique().HasFilter("\"RevokedAt\" IS NULL")
      .HasDatabaseName("IX_UserRoleGrants_Active");
    roleGrant.ToTable(t => t.HasCheckConstraint("CK_UserRoleGrants_Role", "\"Role\" IN ('admin', 'owner')"));
    var sighting = modelBuilder.Entity<RoleSightingData>();
    sighting.HasIndex(x => new { x.UserId, x.Role }).IsUnique();
    sighting.ToTable(t => t.HasCheckConstraint("CK_RoleSightings_Role", "\"Role\" IN ('admin', 'owner')"));

    modelBuilder.Entity<App.Modules.CashFloat.Data.CashFloatExclusionData>().HasKey(x => x.UserId);

    var fundingLoss = modelBuilder.Entity<FundingLossData>();
    fundingLoss.HasIndex(x => new { x.Kind, x.GatewayObjectId }).IsUnique();
    fundingLoss.HasIndex(x => x.WalletId);

    var lot = modelBuilder.Entity<WalletLotData>();
    lot.HasIndex(x => x.WalletId);
    lot.HasOne(x => x.Wallet).WithMany().HasForeignKey(x => x.WalletId).OnDelete(DeleteBehavior.Cascade);
    lot.HasOne(x => x.Payment).WithMany().HasForeignKey(x => x.PaymentId).OnDelete(DeleteBehavior.SetNull);
    lot.ToTable(t => t.HasCheckConstraint("CK_WalletLots_NonNegative", "\"Original\" >= 0 AND \"Usable\" >= 0 AND \"BookingReserve\" >= 0 AND \"WithdrawReserve\" >= 0"));
    var movement = modelBuilder.Entity<LotMovementData>();
    movement.HasIndex(x => x.LotId);
    movement.HasIndex(x => x.TransactionId);
    movement.HasOne(x => x.Lot).WithMany().HasForeignKey(x => x.LotId).OnDelete(DeleteBehavior.Cascade);
    movement.HasOne(x => x.Transaction).WithMany().HasForeignKey(x => x.TransactionId).OnDelete(DeleteBehavior.Cascade);
    movement.ToTable(t => t.HasCheckConstraint("CK_LotMovements_Positive", "\"Amount\" > 0"));
    var transaction = modelBuilder.Entity<TransactionData>();
    transaction.HasIndex(x => x.WithdrawalId);
    transaction.HasOne(x => x.Booking).WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.SetNull);
    transaction.HasOne(x => x.ReversesTransaction).WithMany().HasForeignKey(x => x.ReversesTransactionId).OnDelete(DeleteBehavior.SetNull);

    var user = modelBuilder.Entity<UserData>();
    user.HasIndex(x => x.Username).IsUnique();
    // pre-existing rows get an empty array, never NULL — ExtraRoles must
    // always be safe to union with the JWT roles
    user.Property(x => x.ExtraRoles).HasDefaultValueSql("'{}'::text[]");
    // existing users keep receiving booking emails
    user.Property(x => x.EmailNotifications).HasDefaultValue(true);

    var passenger = modelBuilder.Entity<PassengerData>();
    passenger.HasIndex(x => new { x.UserId, x.PassportNumber }).IsUnique();

    var booking = modelBuilder.Entity<BookingData>();
    booking.Property(x => x.CreatedAt).HasDefaultValueSql("NOW()");
    booking.Property(x => x.CompletedAt).HasDefaultValue(null);
    booking.Property(x => x.Status).HasDefaultValue(0);
    // pre-existing rows have never been recovery-recycled — default 0 keeps
    // the retry cap meaningful for them without a backfill
    booking
      .Property(x => x.RecoveryRetries)
      .HasDefaultValue(0)
      .HasComment(
        "Times this booking was recycled from Recovering back to Pending (RecoverRevert); capped by Recovery:MaxRetries"
      );
    var ktmbCheck = modelBuilder.Entity<BookingKtmbCheckData>();
    ktmbCheck
      .HasOne(x => x.Booking)
      .WithMany()
      .HasForeignKey(x => x.BookingId)
      .OnDelete(DeleteBehavior.Cascade);
    ktmbCheck.HasIndex(x => new { x.BookingId, x.RequestedAt });

    booking
      .Property(x => x.FirstRecoveringAt)
      .HasComment(
        "When the booking first entered Recovering (first duplicate-passport rejection); start of the Recovery:MaxWindowMinutes retry window"
      );

    booking
      .Property(x => x.PaymentStartedAt)
      .HasComment(
        "When tin was about to pay KTMB for the current purchase attempt; while set KTMB may hold a paid ticket, so the reverter must not put the booking back on sale"
      );

    // materialized view (created via raw SQL in a migration, refreshed on
    // read by BookingRepository) — ToView keeps it out of EF migrations
    var bookingStats = modelBuilder.Entity<BookingStatData>();
    bookingStats.HasNoKey();
    bookingStats.ToView(BookingStatsView.Name);

    var milestone = modelBuilder.Entity<MilestoneData>();
    milestone.HasIndex(x => x.Date);

    var timings = modelBuilder.Entity<TimingData>();
    timings.HasData(
      new TimingData
      {
        Direction = TrainDirection.JToW.ToData(),
        Timings = J2WTiming.Select(x => x.ToTime()).ToArray(),
      },
      new TimingData
      {
        Direction = TrainDirection.WToJ.ToData(),
        Timings = W2JTiming.Select(x => x.ToTime()).ToArray(),
      }
    );

    var cost = modelBuilder.Entity<CostData>();
    cost.HasIndex(x => x.CreatedAt).IsUnique();
    // FIXED id + FIXED early timestamp: dynamic Guid.NewGuid()/UtcNow here
    // made every migration delete and re-insert this seed row with a fresh
    // CreatedAt — and since pricing is newest-CreatedAt-wins, each deploy
    // could silently revert an admin-set cost back to the seed value
    cost.HasData(
      new CostData
      {
        Id = new Guid("6dfd5a2b-37a0-4c65-9d05-1c8dbd5237a2"),
        CreatedAt = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        Cost = 14,
      }
    );

    var discount = modelBuilder.Entity<DiscountData>();
    discount.HasIndex(x => x.Name);
    discount.OwnsOne(
      x => x.Target,
      d =>
      {
        d.ToJson();
        d.OwnsMany(dt => dt.Matches);
      }
    );

    // priority-boost targeting: two owned JSON blobs, same shape and storage
    // convention as DiscountData.Target; null column = target not configured
    var prioritySettings = modelBuilder.Entity<PrioritySettingsData>();
    prioritySettings.OwnsOne(
      x => x.FreeTarget,
      d =>
      {
        d.ToJson();
        d.OwnsMany(dt => dt.Matches);
      }
    );
    prioritySettings.OwnsOne(
      x => x.AccessTarget,
      d =>
      {
        d.ToJson();
        d.OwnsMany(dt => dt.Matches);
      }
    );
    // the ordered policy chain: one JSON array column, each rule optionally
    // carrying its own target blob (same shape as the two targets above)
    prioritySettings.OwnsMany(
      x => x.Policies,
      p =>
      {
        p.ToJson();
        p.OwnsOne(x => x.Target, t => t.OwnsMany(dt => dt.Matches));
      }
    );

    var withdrawal = modelBuilder.Entity<WithdrawalData>();
    // Existing withdrawals always retain the legacy lifecycle and have no legs.
    withdrawal.Property(x => x.Flow).HasDefaultValue((byte)0);
    // Keep the legacy wallet lookup index: the partial replay index does not
    // include historic withdrawals whose client request key is NULL.
    withdrawal.HasIndex(x => x.WalletId);
    withdrawal.HasIndex(x => x.LateWatchCheckedAt);
    withdrawal.HasIndex(x => new { x.WalletId, x.ClientRequestId }).IsUnique()
      .HasFilter("\"ClientRequestId\" IS NOT NULL");
    withdrawal.Property(x => x.SyncDiff).HasColumnType("jsonb").HasDefaultValueSql("'[]'::jsonb");
    var leg = modelBuilder.Entity<WithdrawalLegData>();
    leg.Property(x => x.CreateRefused).HasDefaultValue(false);
    leg.HasOne(x => x.Withdrawal).WithMany(x => x.Legs).HasForeignKey(x => x.WithdrawalId).OnDelete(DeleteBehavior.Cascade);
    leg.HasIndex(x => new { x.WithdrawalId, x.LegNo }).IsUnique();
    leg.HasOne(x => x.Refund).WithOne().HasForeignKey<WithdrawalLegData>(x => x.RefundFragmentId).OnDelete(DeleteBehavior.Restrict);
    leg.HasIndex(x => x.RefundFragmentId).IsUnique();
    leg.ToTable(t =>
    {
      t.HasCheckConstraint("CK_WithdrawalLegs_Money", "\"Gross\" > 0 AND \"Fee\" >= 0 AND \"Net\" >= 0 AND \"Gross\" = \"Fee\" + \"Net\"");
      t.HasCheckConstraint("CK_WithdrawalLegs_Identity", "\"LegNo\" > 0 AND \"Attempt\" >= 0");
      t.HasCheckConstraint("CK_WithdrawalLegs_RefundRail", "\"RefundFragmentId\" IS NULL OR \"Rail\" = 0");
      t.HasCheckConstraint("CK_WithdrawalLegs_PayoutFee", "\"PayoutFee\" IS NULL OR (\"PayoutFee\" >= 0 AND \"PayoutFee\" = \"Fee\")");
      // ReturnedToWallet (7) is a card-rail terminal state that always records when it happened
      t.HasCheckConstraint("CK_WithdrawalLegs_Returned", "\"Status\" <> 7 OR (\"Rail\" = 0 AND \"ReturnedAt\" IS NOT NULL)");
      // fair-share fee: only a returned leg may hold part of its gross back, never more than the gross
      t.HasCheckConstraint("CK_WithdrawalLegs_FeeRetained", "\"FeeRetained\" >= 0 AND \"FeeRetained\" <= \"Gross\" AND (\"FeeRetained\" = 0 OR \"Status\" = 7)");
      // #13 a manual-resolution claim is all-or-nothing and only ever on a card leg
      t.HasCheckConstraint("CK_WithdrawalLegs_ManualClaim", "(\"ManualClaimedBy\" IS NULL) = (\"ManualClaimedAt\" IS NULL) AND (\"ManualClaimedBy\" IS NULL OR \"Rail\" = 0)");
      // #14 a late settlement only exists on a card leg whose money already reached the customer another way (returned 7 / cancelled 5 / paid by hand 2 / claimed failed 3)
      t.HasCheckConstraint("CK_WithdrawalLegs_LateSettlement", "(\"LateSettledAt\" IS NULL OR \"Status\" IN (2, 3, 5, 7)) AND (\"LateResolvedAt\" IS NULL OR \"LateSettledAt\" IS NOT NULL)");
    });
    leg.HasIndex(x => x.LateSettledAt).HasFilter("\"LateSettledAt\" IS NOT NULL AND \"LateResolvedAt\" IS NULL");
    var slice = modelBuilder.Entity<WithdrawalLegSliceData>();
    slice.HasKey(x => new { x.LegId, x.LotId });
    slice.HasOne(x => x.Leg).WithMany(x => x.Slices).HasForeignKey(x => x.LegId).OnDelete(DeleteBehavior.Cascade);
    slice.HasOne(x => x.Lot).WithMany().HasForeignKey(x => x.LotId).OnDelete(DeleteBehavior.Restrict);
    slice.ToTable(t => t.HasCheckConstraint("CK_WithdrawalLegSlices_Money", "\"Amount\" > 0 AND \"Fee\" >= 0 AND \"Fee\" <= \"Amount\""));
    // existing rows predate the method column and are all PayNow transfers
    withdrawal
      .Property(x => x.Method)
      .HasDefaultValue((byte)0)
      .HasComment("Payout rail: 0 = PayNow transfer, 1 = card refunds (Airwallex)");
    withdrawal.HasIndex(x => new { x.CreatedAt, x.Id });

    var withdrawalRefund = modelBuilder.Entity<WithdrawalRefundData>();
    withdrawalRefund.HasIndex(x => x.WithdrawalId);
    withdrawalRefund.HasIndex(x => x.PaymentId);
    // the gateway idempotency key is unique by construction; the index makes
    // webhook routing by request id an O(1) lookup and enforces the invariant
    withdrawalRefund.HasIndex(x => x.RequestId).IsUnique();
    // review #3: the funding-loss freeze check correlates hand-made refunds to fragments by refund id
    withdrawalRefund.HasIndex(x => x.AirwallexRefundId);
    withdrawalRefund.HasIndex(x => x.LateWatchCheckedAt);

    var refusal = modelBuilder.Entity<CardRefundRefusalData>();
    refusal.HasIndex(x => new { x.PaymentIntentId, x.GatewayRefundId }).IsUnique();
    refusal.HasIndex(x => x.WalletId);
    refusal.HasIndex(x => x.WithdrawalId);
    refusal.ToTable(t => t.HasCheckConstraint("CK_CardRefundRefusals_Amount", "\"Amount\" > 0 AND \"ReturnedAmount\" >= 0"));

    // price breakdown captured at purchase: owned JSON, same convention as
    // PaymentData.Statuses; NULL column = booking predates persistence
    booking.OwnsOne(
      x => x.PriceBreakdown,
      d =>
      {
        d.ToJson();
        d.OwnsMany(b => b.Lines);
      }
    );

    // the gateway's fee ledger: FinancialTransactionId is the idempotent
    // upsert key (unique); SourceId is the sync's pending-lookup pivot
    var gatewayFee = modelBuilder.Entity<GatewayFeeData>();
    gatewayFee.HasIndex(x => x.SourceId);
    gatewayFee.HasIndex(x => x.FinancialTransactionId).IsUnique();
    gatewayFee.HasIndex(x => x.TransactedAt);

    // the KTMB card top-up ledger: IssuingTransactionId is the idempotent
    // upsert key (unique); PostedAt carries both the sweep watermark and the
    // invoice's month bucketing
    var ktmbTopup = modelBuilder.Entity<KtmbTopupData>();
    ktmbTopup.HasIndex(x => x.IssuingTransactionId).IsUnique();
    ktmbTopup.HasIndex(x => x.PostedAt);

    // effective-dated invoice terms queues, same shape as the KTMB cost
    // queue. Partner Suffix is deliberately NOT unique — one partner has many
    // rows over time and the effective row is resolved per suffix.
    modelBuilder.Entity<InvoiceSettingsData>().HasIndex(x => x.EffectiveAt);
    var invoicePartner = modelBuilder.Entity<InvoicePartnerData>();
    invoicePartner.HasIndex(x => new { x.Suffix, x.EffectiveAt });

    // Issued invoices. The unique index is PARTIAL — one issued invoice per
    // month, with any number of drafts and voids alongside it. A plain unique
    // index on PeriodMonth would make a voided month unreissuable, and a
    // voided invoice is precisely the case where a replacement is needed.
    // This is the database's own guarantee rather than the repository's,
    // because two concurrent issues both pass an application-level check.
    var invoiceDoc = modelBuilder.Entity<InvoiceDocumentData>();
    invoiceDoc
      .HasIndex(x => x.PeriodMonth)
      .IsUnique()
      .HasFilter($"\"Status\" = {(byte)InvoiceStatus.Issued}");
    invoiceDoc.HasIndex(x => x.CreatedAt);

    // effective-dated per-direction KTMB cost queue: reads scan the newest
    // effective row per direction, exactly like the withdrawal fee queue
    var ktmbCost = modelBuilder.Entity<KtmbCostData>();
    ktmbCost.HasIndex(x => new { x.Direction, x.EffectiveAt });

    // effective-dated MYR -> SGD rate queue: reads scan the newest effective
    // row (per booking CompletedAt in the analysis LATERAL)
    var ktmbFxRate = modelBuilder.Entity<KtmbFxRateData>();
    ktmbFxRate.HasIndex(x => x.EffectiveAt);

    modelBuilder.Entity<PaymentCreditData>().HasKey(x => x.PaymentId);

    var webhookEvents = modelBuilder.Entity<WebhookEventData>();
    webhookEvents.HasKey(x => x.EventId);
    webhookEvents.HasIndex(x => x.ReceivedAt);

    var payments = modelBuilder.Entity<PaymentData>();
    payments.HasIndex(x => x.ExternalReference);
    payments.OwnsOne(
      x => x.Statuses,
      d =>
      {
        d.ToJson();
        d.OwnsMany(x => x.Statuses);
      }
    );
  }
}
