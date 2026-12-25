using System.ComponentModel.DataAnnotations;

namespace App.StartUp.Options;

public class AppOption
{
  public const string Key = "App";

  public bool WalletPiecesEnabled { get; set; } = false;

  // the automatic reconcile of in-flight payouts (ReconcileWorker); on unless switched off
  public AutoReconcileOption AutoReconcile { get; set; } = new();

  // pay a part of a new withdrawal BY HAND (hold + receipt). OFF until every zinc pod is new and argon is live: an old
  // pod ignores a hold, so an old Approve would send a part an admin is paying by hand
  public PayByHandOption PayByHand { get; set; } = new();

  // the durable retry of the withdrawal money emails (WithdrawalEmailRetryWorker); on unless switched off
  public EmailRetryOption EmailRetry { get; set; } = new();

  // the automatic refund of bookings whose train KTMB does not run (NotRunningRefundWorker); OFF unless switched on
  public NotRunningOption NotRunning { get; set; } = new();

  // not selling trains KTMB does not run on that weekday, on dates it has not opened yet
  public WeekdaySalesOption WeekdaySales { get; set; } = new();

  // who gets the "KTMB wallet is empty" email: ONE account, by user id (no address in git; the address is read from the
  // user at send time). Empty = nobody is emailed and an ERROR is logged.
  public KtmbWalletAlertOption KtmbWalletAlert { get; set; } = new();

  [Required, MinLength(2)]
  public string Landscape { get; set; } = string.Empty;

  [Required, MinLength(2)]
  public string Platform { get; set; } = string.Empty;

  [Required, MinLength(2)]
  public string Service { get; set; } = string.Empty;

  [Required, MinLength(2)]
  public string Module { get; set; } = string.Empty;

  [Required, RegularExpression(@"\d+\.\d+\.\d+")]
  public string Version { get; set; } = string.Empty;

  [Required]
  public bool GenerateConfig { get; set; } = true;

  [Required]
  public bool EnableSwagger { get; set; } = true;

  [Required, MinLength(1)]
  public string DefaultCors { get; set; } = string.Empty;

  [Required, AllowedValues("Server", "Migration")]
  public string Mode { get; set; } = string.Empty;
}

// App:PayByHand:Enabled (default FALSE): ONLY Start of a hand payment answers pay_by_hand_disabled while off. A part already held can still be submitted, released and resolved (round 4 rule, LegHandPay.cs StartHandPay).
// Turn it off BEFORE a rollback, and release or finish every hold first (see docs/admin-audit-trail.md).
public class PayByHandOption
{
  public bool Enabled { get; set; } = false;
}

// App:NotRunning: the NotRunningRefundWorker. BOTH AutoCancel and Email must be on for a refund. To stop refunds turn off
// AutoCancel ONLY: with Email still on, mails owed for earlier refunds go out (3 days at most). EmailOptedOut (default
// FALSE) also mails users who turned booking emails off; while false they are refunded and see it on their booking only.
// One pod runs a pass every IntervalSeconds (fleet-wide) and refunds at most MaxPerRun bookings; when more than
// MaxDue are due at once it refunds nobody (that looks like a fault; a person should look). Out-of-range values are clamped.
public class NotRunningOption
{
  public bool AutoCancel { get; set; } = false;

  public bool Email { get; set; } = false;

  public bool EmailOptedOut { get; set; } = false;

  [Range(600, 86400)]
  public int IntervalSeconds { get; set; } = 3600;

  [Range(1, 100)]
  public int MaxPerRun { get; set; } = 20;

  [Range(1, 1000)]
  public int MaxDue { get; set; } = 60;
}

// App:WeekdaySales: Stop = a date KTMB has not opened is not sold at the times KTMB left out on at least half of the
// last 8 opened dates with the same weekday (WeekdaySales). Opened dates always follow KTMB's own list.
public class WeekdaySalesOption
{
  public bool Stop { get; set; } = false;
}

// App:EmailRetry: the WithdrawalEmailRetryWorker. One pod runs a pass every IntervalSeconds (fleet-wide) and sends at
// most MaxPerRun due emails. The retry schedule itself is fixed (WithdrawalEmailRetryPolicy). Out-of-range values are clamped.
public class EmailRetryOption
{
  public bool Enabled { get; set; } = true;

  [Range(10, 3600)]
  public int IntervalSeconds { get; set; } = 60;

  [Range(1, 500)]
  public int MaxPerRun { get; set; } = 50;
}

// App:AutoReconcile — the ReconcileWorker: a gentle SAFETY NET under the Airwallex webhooks, not a poller.
// One pod runs a cycle every IntervalSeconds (fleet-wide). It looks only at items still open MinAgeSeconds
// after they started (deposits first: never credited, created at most DepositMaxAgeHours ago; then payouts),
// at most MaxPerRun per cycle, ItemSpacingMs apart, and spends at most MaxGatewayCallsPerMinute Airwallex calls
// a minute across ALL pods (a shared token bucket, paused on 429 + Retry-After up to MaxPauseSeconds). An item
// that does not move is looked at again after 5 min, 15 min, 1 h, then every 6 h, and given up (flagged for a
// human: audit reconcile.gave_up) GiveUpAfterHours after its first miss (an abandoned unpaid checkout: dropped
// quietly after UnpaidGiveUpAfterHours). When webhooks work it makes ~0 calls.
// Out-of-range values are clamped by the worker (nested options are not annotation-validated).
public class AutoReconcileOption
{
  public bool Enabled { get; set; } = true;

  [Range(10, 3600)]
  public int IntervalSeconds { get; set; } = 60;

  [Range(0, 86400)]
  public int MinAgeSeconds { get; set; } = 300;

  [Range(1, 500)]
  public int MaxPerRun { get; set; } = 20;

  [Range(1, 600)]
  public int MaxGatewayCallsPerMinute { get; set; } = 20;

  [Range(0, 10000)]
  public int ItemSpacingMs { get; set; } = 250;

  [Range(1, 720)]
  public int GiveUpAfterHours { get; set; } = 72;

  // a deposit whose intent only ever answers REQUIRES_PAYMENT_METHOD (an abandoned checkout) is dropped quietly
  // this long after its first look (no audit row)
  [Range(1, 720)]
  public int UnpaidGiveUpAfterHours { get; set; } = 24;

  // deposits: payment intents created longer ago than this are never picked up (Airwallex intents expire)
  [Range(1, 720)]
  public int DepositMaxAgeHours { get; set; } = 72;

  // the longest a 429 Retry-After pauses the worker for
  [Range(1, 86400)]
  public int MaxPauseSeconds { get; set; } = 900;
}

// App:KtmbWalletAlert — the owner email when KTMB refuses payment for an empty KTM wallet (POST Ops/ktmb-wallet-low).
public class KtmbWalletAlertOption
{
  // the one user (JWT sub / Users.Id) who receives it; empty = nobody
  public string OwnerUserId { get; set; } = string.Empty;
}
