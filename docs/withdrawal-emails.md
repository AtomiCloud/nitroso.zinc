# Withdrawal money emails: once, and not lost

Covers `WithdrawalEmailService`, `WithdrawalEmailClaimRepository`, `WithdrawalEmailRetryWorker` and the table
`WithdrawalEmailDeliveries`. Which customers get which email is `WithdrawalEmailPolicy`:

| Email                                             | Follows the customer's opt-out | Retried by the job |
| ------------------------------------------------- | ------------------------------ | ------------------ |
| Completed (new-style, legacy PayNow, legacy card) | yes                            | yes                |
| PayNow details required                           | yes                            | yes                |
| Card refund returned to the wallet (per leg)      | yes (owner, !A340)             | yes                |
| Card refund refused (legacy `CardRefundRejected`) | yes (owner, !A340)             | yes                |
| Cut-over cancellation (`CancelledUpgrade`)        | no (always sent)               | **never**          |
| Remade notice (`Remade`)                          | no (always sent)               | **never**          |

An opted-out customer is skipped before the claim: no email, no claim column set, no delivery row. The return itself is
still in the app (withdrawal status, wallet balance).

## Why exactly-once over SMTP is impossible

SMTP has no idempotency token. When the client has sent the message data and the connection drops (or times out) before the
server's final answer, nobody can tell whether the message was accepted. Resending risks a duplicate money email;
not resending risks a lost one. Both cannot be avoided, so zinc chooses by what it can prove:

- **Definite failure** (the server answered with a refusal status, we never connected, or the failure is local): nothing was
  delivered. The claim is released and the email is retried: no duplicate is possible.
- **Uncertain outcome** (timeout, cancellation, I/O error or reset, the generic "failure sending mail" without proof it
  happened before the connection, or a pod that died after the claim): the claim is **kept**, nothing is resent, and a human
  is told. Prefer no duplicate to a second money email. The classification is `SmtpSendFailure.Classify`.

### Every send is time-bounded

`System.Net.Mail.SmtpClient.Timeout` only bounds the SYNCHRONOUS `Send`; `SendMailAsync` ignores it, can hang for ever, and
reports success when the connection drops after DATA. `NativeSmtpClient` therefore runs `Send` off-thread
(`Task.Run`): a hang raises `SmtpException` "timed out" and a connection closed after the final dot raises
`SmtpException` <- `IOException`, both **Uncertain**. As a second line of defence `WithdrawalEmailSend.SendClaimed` cuts any
client off after 90 s (`SendDeadline`, a `TimeoutException`, Uncertain), so a hung send never holds the retry job's lock.
The SMTP timeout is 30 000 ms on every landscape: raichu had 5 000 ms, which was dead config for the async call but would
have turned every send slower than 5 s (PDF attachments) into a never-retried Uncertain once `Send` honoured it.
Tests: `NativeSmtpClientTests` (real client, loopback server: hang after DATA, close, reset, 451, accepted).

## How it works

Every email still goes: opt-out check, render, **claim** (a nullable timestamp column on `Withdrawals` / `WithdrawalLegs`,
unchanged: old pods know only that), **send**. New: claim and a `Sending` row in `WithdrawalEmailDeliveries` are one
transaction, and the send's outcome is written back to that row:

| State       | Meaning                                                                                   |
| ----------- | ----------------------------------------------------------------------------------------- |
| `Sending`   | claimed, the send is running. Older than 15 minutes = the pod died: flagged `Uncertain`   |
| `Retry`     | definite failure, claim released, `NextAttemptAt` says when the job sends again           |
| `Sent`      | delivered                                                                                 |
| `Uncertain` | outcome unknown: claim kept, audit `withdrawal.email_uncertain` + error log, never resent |
| `GaveUp`    | the last try failed: audit `withdrawal.email_gave_up` + error log, claim free             |
| `Dropped`   | no longer owed (the withdrawal left the state the email describes); reason logged         |

The release is `UPDATE ... SET claim = NULL WHERE claim = <our claim value>`: a claim someone else holds is never undone.
Every write to the delivery row carries its ownership in the statement itself (the `Sending` row that still holds our claim;
the `Retry` row exactly as read, matched on `UpdatedAt`); a stale write matches nothing and changes, flags and logs nothing.

Retry schedule (`WithdrawalEmailRetryPolicy`): 1 min, 5 min, 30 min, 2 h, 6 h, then every 12 h until 3 days after the first
failure; the last try lands on the deadline, and if it fails too the row is `GaveUp`. The window is also checked AT SEND
TIME: a `Retry` row more than 1 h past its deadline (the job was off, or we rolled back and forward) is given up with
reason `expired` (audit `withdrawal.email_gave_up`), never sent.

At retry time, before anything is sent: a withdrawal that left the state the email describes (or has a post-settlement
failure) is `Dropped`; a customer who opted out (or has no address) is `Dropped` as `opted_out` / `no_address` with no alert
(an opt-out is not a failure); a `Retry` row whose claim is already set (an OLD pod claimed it and failed, or delivered it:
we cannot know) is `Uncertain` + audit `withdrawal.email_uncertain`: flagged, never resent, never called `Sent`.

The job (`WithdrawalEmailRetryWorker`, a `SingleRunnerJob` under an advisory lock, every 60 s, `App:EmailRetry`) reads due
rows from the database (nothing in memory: pods restart). For each it checks the email is still owed
(`WithdrawalEmailOwed`), then calls the same re-delivery path the first send used, restricted to THAT ONE email
(`only`): it re-reads and re-renders from the current state behind the same claim. A job run and an admin retry racing
each other send one email, because the claim lets exactly one through.

## Owner rule: no email from history, a migration or a repair

- The job retries only an email whose definite failure was recorded by this code (a row in `WithdrawalEmailDeliveries`).
  Rows as old code left them (claim set or NULL, no delivery row) are never retried, never flagged-then-sent: a test seeds
  such rows and runs the job for days with zero sends.
- A retry sends only its own email, never the other emails the same withdrawal might owe (a historical, never delivered
  one stays unsent).
- `Remade` and `CancelledUpgrade` come from admin migration tools: a definite failure frees their claim and writes
  `withdrawal.email_gave_up` at once; the job never retries them. `remake-as-pieces` AND `cancel-for-upgrade` send no
  email unless the request has `notifyCustomers: true` (default `false`; a re-run never emails either).
- A wallet-only re-make (no card withdrawal created) that was not announced leaves no notice claim, so it writes a durable
  "finished" marker: a `Dropped` `Remade` row (`not_notified`) in `WithdrawalEmailDeliveries`. A later run reads it as
  already re-made and never re-makes it or creates a card withdrawal. The retry job reads only `Retry` rows, so the marker is
  never touched by it. (With `notifyCustomers: true` the notice claim stays the marker, as before.)

## Rollout and rollback

- Migration `AddWithdrawalEmailDeliveries`: one new table, nothing else (no column added to a hot table, no foreign key, no
  lock on `Withdrawals`). Old pods never read or write it.
- Rolling deploy: old and new pods agree on the claim columns, which are unchanged in meaning. A claim made by an old pod
  has no delivery row and is never touched by the job.
- Rollback to 1.107.x is safe: old pods ignore the table. Rows left in `Retry` have a free claim: an old pod's normal
  delivery trigger (a webhook, the admin `payout-receipt` retry) sends them once, as before. Rows in `Sending`/`Uncertain`
  have a set claim, so an old pod never resends them. Rolling forward again, the job finds a `Retry` row whose claim is
  now set and flags it `Uncertain` (`claimed_elsewhere`, with an audit row) without sending: an old pod keeps its claim when its
  send fails, so there is no proof the customer got it.
- Do not call `remake-as-pieces` / `cancel-for-upgrade` until every pod is new: 1.107.1 ignores the unknown
  `notifyCustomers` field and sends the notice.
- `Down` drops the table. To stop the job without a deploy: `App:EmailRetry:Enabled: false`.

## The ARN on the Completed email (owner !A343)

Each card refund line of the Completed email shows `Bank reference (ARN): <arn>` (old-style legacy card refunds and
new-style card legs; the templates are English only, there is no locale variant in zinc). The network publishes the ARN a
while AFTER the refund settles (the hourly `RefundArnBackfillWorker` fills it in), so:

- if every settled card refund already has its ARN, the email goes out at once;
- if one has none, the email is **held** (`WithdrawalEmailArnHold`): nothing is claimed, the delivery row goes to `Held`
  (`HoldUntil` = last settle + 24 h, `NextAttemptAt` = look again in 5 minutes), no timer lives in memory. The retry job
  re-reads the withdrawal each time; as soon as every settled card refund has an ARN the email is sent with them;
- at the latest 24 h after the LAST settle it is sent without the missing ARN;
- an amount an admin paid by hand has no card refund behind it and needs no ARN, old style (`ManualRemainder`) and new
  style (a leg with a hand receipt, `PaidByHand`) alike; it is never waited for, and a FAILED refund's ARN is never printed
  (only a refund that settled and was not paid by hand shows one); a completion older than 24 h is never held (history is
  sent as before, no row); an opted-out customer is never held (the opt-out check comes first) and a hold whose
  customer opted out meanwhile is dropped (`opted_out`);
- a held row **expires**: past `HoldUntil` + the 3-day window + 1 h grace (the job was off, or we rolled back) it is given up
  (`GaveUp`, `expired`, audit `withdrawal.email_gave_up`) and never sent, like any other retry row. This is decided BEFORE the withdrawal is read and whatever the row's state (a
  Held row a failed read turned into Retry keeps its `HoldUntil`), so a failing first read after days off cannot revive it; if its
  claim is already taken (an old pod sent it) it is flagged `Uncertain` instead;
- the email is not held when somebody already sent it (the claim is taken, e.g. by an old pod): no row, no false alert.

Once the claim is taken it is the normal once-only send (definite failure: retry; uncertain: flagged, never resent).
Migration `AddWithdrawalEmailHold`: one nullable column `HoldUntil` on the new table; old pods ignore the table.

### The switch

`App:EmailRetry:Enabled` stops the retry job, and the job is what releases a held email. So **while it is off nothing is held**:
the email is sent at once, with the ARN if known, without it otherwise (as before this change). Rows already `Held` when the
switch is turned off wait; they are sent when it is turned on again, or given up as expired after `HoldUntil` + 3 days.

### After a rollback

Held emails stay **unsent** after a rollback to a version without this change: old pods do not read the table, and after the
completion there is usually no further trigger (old-style withdrawals email once, at completion; new-style ones only when a
refund webhook is delivered again). Find them with:

```sql
SELECT "WithdrawalId", "HoldUntil" FROM "WithdrawalEmailDeliveries" WHERE "State" = 'Held';
```

and either wait for the roll-forward (the job sends them while they are within `HoldUntil` + 3 days, then gives up) or call
`payout-receipt` for the withdrawal by hand (the normal once-only claim applies).
