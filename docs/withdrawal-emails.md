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

Retry schedule (`WithdrawalEmailRetryPolicy`): 1 min, 5 min, 30 min, 2 h, 6 h, then every 12 h until 3 days after the first
failure; the last try lands on the deadline, and if it fails too the row is `GaveUp`.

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
  `withdrawal.email_gave_up` at once; the job never retries them. `remake-as-pieces` sends no email unless the request has
  `notifyCustomers: true`.

## Rollout and rollback

- Migration `AddWithdrawalEmailDeliveries`: one new table, nothing else (no column added to a hot table, no foreign key, no
  lock on `Withdrawals`). Old pods never read or write it.
- Rolling deploy: old and new pods agree on the claim columns, which are unchanged in meaning. A claim made by an old pod
  has no delivery row and is never touched by the job.
- Rollback to 1.107.x is safe: old pods ignore the table. Rows left in `Retry` have a free claim: an old pod's normal
  delivery trigger (a webhook, the admin `payout-receipt` retry) sends them once, as before. Rows in `Sending`/`Uncertain`
  have a set claim, so an old pod never resends them. Rolling forward again, the job finds a `Retry` row whose claim is
  now set and closes it as `Sent` (`claimed_elsewhere`) without sending.
- `Down` drops the table. To stop the job without a deploy: `App:EmailRetry:Enabled: false`.
