using App.Modules.Schedules;
using App.Modules.Bookings;
using App.Modules.Bookings.API.V1;
using App.Modules.Bookings.Data;
using App.Modules.Common;
using App.Modules.Costs.Data;
using App.Modules.Discounts.Data;
using App.Modules.Invoices.Data;
using App.Modules.Milestones.Data;
using App.Modules.Passengers.Data;
using App.Modules.Payments;
using App.Modules.Payments.Airwallex;
using App.Modules.Payments.Data;
using App.Modules.Roles.Data;
using App.Modules.Schedules.Data;
using App.Modules.System;
using App.Modules.Timings.Data;
using App.Modules.Transactions.Data;
using App.Modules.Users.Data;
using App.Modules.Wallets.Data;
using App.Modules.Wallets.Data.Lots;
using App.Modules.Withdrawals;
using App.Modules.Withdrawals.API.V1;
using App.Modules.Withdrawals.Data;
using App.StartUp.Options;
using App.StartUp.Services;
using Domain;
using Domain.Admin;
using Domain.Booking;
using Domain.Cost;
using Domain.Discount;
using Domain.Invoice;
using Domain.Milestone;
using Domain.Passenger;
using Domain.Payment;
using Domain.Roles;
using Domain.Schedule;
using Domain.Timings;
using Domain.Transaction;
using Domain.User;
using Domain.Wallet;
using Domain.Withdrawal;
using Domain.Withdrawal.Pieces;
using Microsoft.Extensions.Options;

namespace App.Modules;

public static class DomainServices
{
  public static IServiceCollection AddDomainServices(this IServiceCollection s)
  {
    // USER
    s.AddScoped<IUserService, UserService>().AutoTrace<IUserService>();

    s.AddScoped<IUserWipeService, UserWipeService>().AutoTrace<IUserWipeService>();

    s.AddScoped<IUserRepository, UserRepository>().AutoTrace<IUserRepository>();

    // zinc-managed staff roles (!A174)
    s.AddScoped<IRoleGrantRepository, RoleGrantRepository>().AutoTrace<IRoleGrantRepository>();

    s.AddScoped<Domain.CashFloat.ICashFloatRepository, App.Modules.CashFloat.Data.CashFloatRepository>();
    s.AddScoped<Domain.CashFloat.IAirwallexBalanceSource, App.Modules.CashFloat.Data.AirwallexBalanceSource>();

    s.AddScoped<IPartnerEconomicsRepository, PartnerEconomicsRepository>()
      .AutoTrace<IPartnerEconomicsRepository>();

    // Passenger
    s.AddScoped<IPassengerService, PassengerService>().AutoTrace<IPassengerService>();

    s.AddScoped<IPassengerRepository, PassengerRepository>().AutoTrace<IPassengerRepository>();

    // Schedules
    s.AddScoped<IScheduleService, ScheduleService>().AutoTrace<IScheduleService>();

    s.AddScoped<IScheduleRepository, ScheduleRepository>().AutoTrace<IScheduleRepository>();

    // Timings
    s.AddScoped<ITimingService, TimingService>().AutoTrace<ITimingService>();

    s.AddScoped<ITimingRepository, TimingRepository>().AutoTrace<ITimingRepository>();

    // Bookings
    s.AddScoped<IBookingService, BookingService>().AutoTrace<IBookingService>();

    s.AddScoped<IBookingRepository, BookingRepository>().AutoTrace<IBookingRepository>();

    s.AddScoped<IBookingCdcRepository, BookingCdcRepository>().AutoTrace<IBookingCdcRepository>();

    s.AddScoped<IBookingStorage, BookingStorage>().AutoTrace<IBookingStorage>();

    s.AddScoped<IBookingImageEnricher, BookingImageEnricher>().AutoTrace<IBookingImageEnricher>();

    s.AddScoped<IBookingTerminatorRepository, BookingTerminatorRepository>()
      .AutoTrace<IBookingTerminatorRepository>();

    // admin "check our KTMB account" (answered by tin's recoverer)
    s.AddScoped<IBookingKtmbCheckService, BookingKtmbCheckService>()
      .AutoTrace<IBookingKtmbCheckService>();

    s.AddScoped<IBookingKtmbCheckRepository, BookingKtmbCheckRepository>()
      .AutoTrace<IBookingKtmbCheckRepository>();

    s.AddScoped<IBookingKtmbCheckQueue, BookingKtmbCheckQueue>()
      .AutoTrace<IBookingKtmbCheckQueue>();

    // trains KTMB does not run on that weekday are not sold
    s.AddScoped<IWeekdaySalesService, WeekdaySalesService>().AutoTrace<IWeekdaySalesService>();
    s.AddScoped<WeekdaySalesGuard>();

    // waiting bookings whose train does not run (admin list)
    s.AddScoped<INotRunningBookingService, NotRunningBookingService>()
      .AutoTrace<INotRunningBookingService>();

    s.AddScoped<IWaitingBookingRepository, WaitingBookingRepository>()
      .AutoTrace<IWaitingBookingRepository>();

    s.AddScoped<ITrainReadingService, TrainReadingService>().AutoTrace<ITrainReadingService>();

    s.AddScoped<IMissingTrainRepository, MissingTrainRepository>()
      .AutoTrace<IMissingTrainRepository>();

    s.AddScoped<INotRunningEmailRepository, NotRunningEmailRepository>()
      .AutoTrace<INotRunningEmailRepository>();

    s.AddScoped<NotRunningEmailSender>();
    s.AddScoped<NotRunningReportSender>();
    s.AddHostedService<NotRunningRefundWorker>();

    // Sales/revenue analysis (admin Analysis page)
    s.AddScoped<IBookingAnalysisRepository, BookingAnalysisRepository>()
      .AutoTrace<IBookingAnalysisRepository>();

    // Partner-invoice input gathering (month x direction, owner-only)
    s.AddScoped<IInvoiceInputRepository, InvoiceInputRepository>()
      .AutoTrace<IInvoiceInputRepository>();

    // the invoice's agreed terms (effective-dated, insert-only)
    s.AddScoped<IInvoiceSettingsRepository, InvoiceSettingsRepository>()
      .AutoTrace<IInvoiceSettingsRepository>();

    // issued invoices, frozen at issue (inputs + outputs, never recomputed)
    s.AddScoped<IInvoiceDocumentRepository, InvoiceDocumentRepository>()
      .AutoTrace<IInvoiceDocumentRepository>();

    // KTMB ticket cost queue (effective-dated per direction, analysis costing)
    s.AddScoped<IKtmbCostRepository, KtmbCostRepository>().AutoTrace<IKtmbCostRepository>();

    // KTMB MYR -> SGD FX rate queue (actual-cost conversion in the analysis)
    s.AddScoped<IKtmbFxRateRepository, KtmbFxRateRepository>()
      .AutoTrace<IKtmbFxRateRepository>();

    // Priority queue
    s.AddScoped<IPrioritySettingsRepository, PrioritySettingsRepository>()
      .AutoTrace<IPrioritySettingsRepository>();

    s.AddScoped<IPriorityAccessRepository, PriorityAccessRepository>()
      .AutoTrace<IPriorityAccessRepository>();

    // admin pricing mutations (priority settings / allowlist, KTMB cost / FX) with their audit rows
    s.AddScoped<IPricingConfigService, PricingConfigService>().AutoTrace<IPricingConfigService>();

    // Milestones (snatching-algo change markers for the stats page)
    s.AddScoped<IMilestoneRepository, MilestoneRepository>().AutoTrace<IMilestoneRepository>();

    // Transaction
    s.AddScoped<ITransactionService, TransactionService>().AutoTrace<ITimingService>();

    s.AddScoped<ITransactionRepository, TransactionRepository>()
      .AutoTrace<ITransactionRepository>();
    s.AddScoped<ITransactionGenerator, TransactionGenerator>().AutoTrace<ITransactionGenerator>();

    // Wallet
    s.AddScoped<WalletPiecesBackfill>();
    s.AddScoped<WalletPiecesReader>();
    s.AddScoped<IWalletService, WalletService>().AutoTrace<IWalletService>();

    s.AddScoped<IWalletRepository, WalletRepository>().AutoTrace<IWalletRepository>();

    // Transaction Manager
    s.AddScoped<ITransactionManager, TransactionManager>().AutoTrace<ITransactionManager>();

    // Admin
    s.AddScoped<IAdminService, AdminService>().AutoTrace<IAdminService>();
    // append-only admin money audit trail (!A162); written inside each audited action's transaction
    s.AddScoped<App.Modules.Admin.Data.IAdminAuditActor, App.Modules.Admin.Data.HttpAdminAuditActor>();
    s.AddScoped<Domain.Audit.IAdminAuditLog, App.Modules.Admin.Data.AdminAuditLog>();

    // Withdrawal
    s.AddScoped<WithdrawalPayoutDeliveryRepository>();
    s.AddScoped<IWithdrawalPayoutDeliveryRepository>(sp => sp.GetRequiredService<WithdrawalPayoutDeliveryRepository>());
    s.AddScoped<IWithdrawalPayoutLock>(sp => sp.GetRequiredService<WithdrawalPayoutDeliveryRepository>());
    s.AddSingleton<IPayNowPayoutReceipt, PayNowPayoutReceipt>();
    s.AddSingleton<IWithdrawalReceiptPdf, WithdrawalReceiptPdf>();
    s.AddScoped<IReceiptCardReader, ReceiptCardReader>();
    s.AddScoped<IWithdrawalReceiptService, WithdrawalReceiptService>();
    s.AddSingleton<IWithdrawalReceiptPdfSource, ScopedWithdrawalReceiptPdfSource>();
    s.AddScoped<WithdrawalCompletedEmail>();
    s.AddScoped(sp => WithdrawalEmailClaimRepository.ForSystem(sp.GetRequiredService<App.StartUp.Database.MainDbContext>(),
      sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<App.StartUp.Options.EncryptionOption>>(),
      sp.GetRequiredService<ILoggerFactory>(), sp.GetService<TimeProvider>()));
    s.AddScoped<IWithdrawalEmailClaimRepository>(sp => sp.GetRequiredService<WithdrawalEmailClaimRepository>());
    s.AddScoped<IWithdrawalEmailDeliveryStore>(sp => sp.GetRequiredService<WithdrawalEmailClaimRepository>());
    s.AddScoped<IWithdrawalEmailRetrier, WithdrawalEmailRetrier>();
    s.AddScoped<IWithdrawalRedelivery, WithdrawalRedelivery>();
    s.AddScoped<IWithdrawalEmailService, WithdrawalEmailService>();
    s.AddSingleton<IUpgradeCancelGate, UpgradeCancelGate>();
    s.AddSingleton<IWithdrawalFlowProbe, WithdrawalPiecesFlowProbe>();
    s.AddSingleton<IUpgradeCancelScope, ServiceScopeUpgradeCancelScope>();
    s.AddScoped<IWithdrawalUpgradeCancelService, WithdrawalUpgradeCancelService>();
    s.AddSingleton<IRemakeScope, ServiceScopeRemakeScope>();
    s.AddScoped<IWithdrawalRemakeService, WithdrawalRemakeService>();
    s.AddScoped<WithdrawalSettlementEffects>();
    s.AddScoped<IWithdrawalSettlementEffects>(sp => sp.GetRequiredService<WithdrawalSettlementEffects>());
    // legacy card refunds the card refused (owner ruling: back to the wallet, PayNow-able)
    s.AddScoped<ICardRefundRefusalRepository, CardRefundRefusalRepository>()
      .AutoTrace<ICardRefundRefusalRepository>();
    s.AddScoped<IWithdrawalCardRefusalNotifier, CardRefusalNotifier>();
    s.AddScoped<IWithdrawalService, WithdrawalService>().AutoTrace<IWithdrawalService>();

    s.AddScoped<WithdrawalRepository>();
    s.AddScoped<IWithdrawalRepository>(sp => sp.GetRequiredService<WithdrawalRepository>())
      .AutoTrace<IWithdrawalRepository>();

    s.AddScoped<IWithdrawalExportRepository>(sp => sp.GetRequiredService<WithdrawalRepository>())
      .AutoTrace<IWithdrawalExportRepository>();

    s.AddScoped<IWithdrawalStorage, WithdrawalStorage>().AutoTrace<IWithdrawalStorage>();

    s.AddScoped<IWithdrawalImageEnricher, WithdrawalImageEnricher>()
      .AutoTrace<IWithdrawalImageEnricher>();

    s.AddScoped<IWithdrawalExporter, WithdrawalExporter>().AutoTrace<IWithdrawalExporter>();

    // the admin withdrawals list (one call, fixed number of SQL commands)
    s.AddScoped<IAdminWithdrawalListReader, AdminWithdrawalListReader>()
      .AutoTrace<IAdminWithdrawalListReader>();

    s.AddScoped<IFeeCalculator, FeeCalculator>().AutoTrace<IFeeCalculator>();

    s.AddScoped<IFeeRepository, FeeRepository>().AutoTrace<IFeeRepository>();

    s.AddScoped<IPayoutGateway, AirwallexPayoutGateway>().AutoTrace<IPayoutGateway>();

    s.AddScoped<IWithdrawalRefundRepository, WithdrawalRefundRepository>()
      .AutoTrace<IWithdrawalRefundRepository>();

    // the PayNow room (classic FallbackOnly rule) reads funding + open card refunds in one RepeatableRead snapshot
    s.AddScoped<IPayNowRoomReader, PayNowRoomReader>();

    s.AddScoped<IRefundGateway, AirwallexRefundGateway>().AutoTrace<IRefundGateway>();

    // ARN backfill for card refunds settled before ARN capture existed
    s.AddScoped<RefundArnBackfillRunner>();

    s.AddHostedService<RefundArnBackfillWorker>();

    // #14: bounded-window reconcile of recently returned card attempts (a late settlement)
    s.AddScoped<ILateSettlementWatch, LateSettlementWatchRepository>();
    s.AddHostedService<LateSettlementWatchWorker>();

    // automatic reconcile of in-flight payouts and open deposits every ~minute (App:AutoReconcile): the
    // webhooks' safety net. Deposits: one intent GET, then the payment_intent webhook's own credit path.
    s.AddScoped<IAutoReconcileStore, AutoReconcileRepository>();
    s.AddScoped<IGatewayCallBudget, PostgresGatewayCallBudget>();
    // meters the worker's / admin sync's Airwallex calls (inert outside a GatewayCallMeter)
    s.AddTransient<App.Modules.Payments.Airwallex.AirwallexCallMeterHandler>();
    s.AddHttpClient(App.StartUp.Registry.HttpClients.Airwallex)
      .AddHttpMessageHandler<App.Modules.Payments.Airwallex.AirwallexCallMeterHandler>();
    s.AddScoped<IPaymentIntentReader, App.Modules.Payments.Airwallex.AirwallexPaymentIntentReader>();
    // Optional customer diagnosis has its OWN global budget; never inject the reconcile budget here.
    s.AddScoped<App.Modules.Payments.IDepositDiagnosisBudget, App.Modules.Payments.PostgresDepositDiagnosisBudget>();
    s.AddScoped<App.Modules.Payments.IPaymentCreditEvidence, App.Modules.Payments.PaymentCreditEvidence>();
    s.AddSingleton<App.Modules.Payments.DepositFailureCache>();
    s.AddScoped<App.Modules.Payments.IDepositFailureDiagnosis, App.Modules.Payments.Airwallex.AirwallexDepositFailureDiagnosis>();
    s.AddScoped<IPaymentReconcileService, PaymentReconcileService>().AutoTrace<IPaymentReconcileService>();
    s.AddHostedService<ReconcileWorker>();
    s.AddHostedService<WithdrawalEmailRetryWorker>();

    // Admin-triggered historic-refund reconciliation. Deliberately NOT a
    // hosted service: the matching is inferential, so a human reads the
    // ambiguous bucket before the apply phase writes anything.
    s.AddScoped<RefundReconciliationRunner>();

    // Withdrawal by pieces: pieces view + quote (read-only, behind WalletPiecesEnabled)
    // refunds / disputes zinc did not make on deposits (review #3): recorded by the webhook, freeze withdrawals
    s.AddScoped<IFundingLossRepository, FundingLossRepository>().AutoTrace<IFundingLossRepository>();
    s.AddScoped<IWithdrawalPiecesRepository, WithdrawalPiecesRepository>();
    s.AddScoped<IWithdrawalPiecesSync, WithdrawalPiecesSync>();
    s.AddScoped<IWithdrawalPiecesConfig, WithdrawalPiecesConfig>();
    // D1: the classic withdrawal stays open for a wallet whose pieces cannot be built exactly
    s.AddScoped<IWalletPiecesFallback, App.Modules.Wallets.Data.Lots.WalletPiecesFallback>();
    // D1 review: settles a wallet's pieces (activate, or mark broken for good) on its own DbContext and
    // transaction, so a refused exact pieces withdrawal cannot roll the broken mark back
    s.AddScoped<IWalletPiecesSettler>(sp => new App.Modules.Wallets.Data.Lots.WalletPiecesSettler(
      () => ActivatorUtilities.CreateInstance<App.StartUp.Database.MainDbContext>(sp),
      sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<App.StartUp.Options.AppOption>>(),
      sp.GetRequiredService<ILogger<App.Modules.Wallets.Data.Lots.WalletPiecesSettler>>()));
    s.AddScoped<IWithdrawalPiecesService, WithdrawalPiecesService>().AutoTrace<IWithdrawalPiecesService>();
    s.AddScoped<IWithdrawalLegRepository, WithdrawalLegRepository>();
    s.AddScoped<IWithdrawalLegService, WithdrawalLegService>().AutoTrace<IWithdrawalLegService>();
    s.AddScoped<WithdrawalLegEffects>();
    s.AddScoped<IWithdrawalLegEffects>(sp => sp.GetRequiredService<WithdrawalLegEffects>());
    s.AddScoped<IWithdrawalLegNotifications, WithdrawalLegNotifications>();

    s.AddScoped<IWithdrawalSettingsRepository, WithdrawalSettingsRepository>()
      .AutoTrace<IWithdrawalSettingsRepository>();

    // Cost
    s.AddScoped<ICostCalculator, CostCalculator>().AutoTrace<ICostCalculator>();

    s.AddScoped<ICostService, CostService>().AutoTrace<ICostService>();

    s.AddScoped<IDiscountService, DiscountService>().AutoTrace<IDiscountService>();

    s.AddScoped<IDiscountMatcher, DiscountMatcher>().AutoTrace<IDiscountMatcher>();

    s.AddScoped<IDiscountCalculator, DiscountCalculator>().AutoTrace<IDiscountCalculator>();

    s.AddScoped<ICostRepository, CostRepository>().AutoTrace<ICostRepository>();

    s.AddScoped<ICostPolicyRepository, CostPolicyRepository>().AutoTrace<ICostPolicyRepository>();

    s.AddScoped<IDiscountRepository, DiscountRepository>().AutoTrace<IDiscountRepository>();

    // payment
    s.AddScoped<IPaymentIntentLimits, App.Modules.Payments.Data.PaymentIntentLimits>();
    s.AddScoped<IPaymentService, PaymentService>().AutoTrace<IPaymentService>();

    s.AddScoped<IPaymentRepository, PaymentRepository>().AutoTrace<IPaymentRepository>();

    // Airwallex payment sync (regressed-payment repair + refund room), GET only
    s.AddScoped<IPaymentSyncRepository, PaymentRepository>();
    s.AddScoped<IPaymentSyncSource, AirwallexPaymentSyncSource>();
    s.AddScoped<IPaymentSyncService, PaymentSyncService>().AutoTrace<IPaymentSyncService>();

    // payment-method capture: webhook fallback lookup + admin backfill
    s.AddScoped<IPaymentMethodLookup, AirwallexPaymentMethodLookup>();
    s.AddScoped<IPaymentMethodBackfillRepository, PaymentRepository>();
    s.AddScoped<IPaymentMethodBackfillService, PaymentMethodBackfillService>()
      .AutoTrace<IPaymentMethodBackfillService>();

    s.AddScoped<IEncryptor, Encryptor>().AutoTrace<IEncryptor>();

    // airwallex
    s.AddScoped<IGatewayAuthenticator, AirwallexAuthenticator>()
      .AutoTrace<IGatewayAuthenticator>();

    s.AddScoped<IPaymentGateway, AirwallexGateway>().AutoTrace<IPaymentGateway>();

    // gateway-fee capture (Airwallex financial transactions -> GatewayFees)
    s.AddScoped<IGatewayFeeRepository, GatewayFeeRepository>().AutoTrace<IGatewayFeeRepository>();

    s.AddScoped<IGatewayFeeSource, AirwallexGatewayFeeSource>().AutoTrace<IGatewayFeeSource>();

    s.AddScoped<IGatewayFeeSyncService, GatewayFeeSyncService>()
      .AutoTrace<IGatewayFeeSyncService>();

    s.AddScoped<GatewayFeeSyncRunner>();

    // account-level FEE sweep (fees billed against no movement we track)
    s.AddScoped<IGatewayAccountFeeSource, AirwallexAccountFeeSource>()
      .AutoTrace<IGatewayAccountFeeSource>();

    s.AddScoped<GatewayAccountFeeSweep>();

    // KTMB card top-up sweep (Airwallex issuing ledger -> KtmbTopups), the
    // invoice's blended FX rate
    s.AddScoped<IKtmbTopupRepository, KtmbTopupRepository>().AutoTrace<IKtmbTopupRepository>();

    s.AddScoped<IKtmbTopupSource, AirwallexKtmbTopupSource>().AutoTrace<IKtmbTopupSource>();

    s.AddScoped<KtmbTopupSweep>();

    // recurring sync so fee data accrues without the manual endpoint
    s.AddHostedService<GatewayFeeSyncWorker>();

    // Airwallex background jobs: one pod per tick (advisory lock + shared
    // last-run time), and one pacer per scope for spacing + 429 backoff. The
    // pacer is taken by the gateway-fee sync service (so BOTH the hourly
    // worker and the admin POST payment/gateway-fees/sync endpoint are paced,
    // per request), the account-fee and KTMB top-up sweeps, and the refund ARN
    // backfill. Deposits, payouts and webhooks call the client directly and
    // are unchanged.
    s.AddScoped<IBackgroundJobLock, PostgresBackgroundJobLock>();
    s.AddScoped(sp => new GatewayCallPacer(
      sp.GetRequiredService<IOptions<BackgroundSyncOption>>().Value.ToPacing()
    ));

    s.AddScoped<AirWallexClient>();
    s.AddScoped<AirwallexEventAdapter>();
    s.AddScoped<AirwallexHmacCalculator>();
    s.AddScoped<IWebhookEventStore, WebhookEventStore>();
    s.AddScoped<AirwallexWebhookService>();

    // Booking Email Notifications
    s.AddScoped<IBookingEmailNotifier, BookingEmailNotifierAdapter>()
      .AutoTrace<IBookingEmailNotifier>();
    s.AddScoped<IBookingNotificationService, BookingNotificationService>()
      .AutoTrace<IBookingNotificationService>();

    // Announcements
    s.AddScoped<Announcements.IAnnouncementService, Announcements.AnnouncementService>()
      .AutoTrace<Announcements.IAnnouncementService>();

    // Ops alerts (KTMB wallet empty -> owners)
    s.AddScoped<Ops.IKtmbWalletAlertService, Ops.KtmbWalletAlertService>()
      .AutoTrace<Ops.IKtmbWalletAlertService>();

    return s;
  }
}
