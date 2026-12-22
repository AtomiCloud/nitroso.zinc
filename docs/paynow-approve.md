# Admin PayNow payouts

Approve submits the existing Airwallex transfer rail immediately. No approval
worker or automatic approval was added. The withdrawal fee is snapshotted per
attempt; funds stay reserved until settlement. This PR is independent of lots.

## API

Both existing /api/v1/Withdrawal and /api/v1/withdrawals routes are accepted.
Approve accepts an optional JSON body { "payeeName": "Jane Tan" }. PayNow needs a
stored or provided legal name (2–140 characters); missing names return a 400
payee_name_required problem, invalid names payee_name_invalid. Card refunds
ignore the name. In FallbackOnly mode a classic (legacy) PayNow withdrawal is re-checked when it is first approved: it must still
fit the money the cards cannot take (see below), or Approve answers 400 `invalid_withdrawal_operation` and nothing is sent. The
money stays reserved and the withdrawal stays Pending (reject it to release the reserve). A re-drive is not re-checked.

## FallbackOnly rule (classic PayNow)

A classic PayNow withdrawal may take only money the cards cannot take:

```text
cardCapacity = max(0, card pool - card money that left but the pool still counts) + unknown-method money still held and young
room         = max(0, usable money that is not promotional credit - cardCapacity)      amount <= room
```

- card pool: card / Google Pay / Apple Pay top-ups inside the refund window, minus refunds (`insufficient_refundable_pool` rules). The payments are listed again after the snapshot: a card top-up credited during the gateway reads counts in full.
- card money that left but the pool still counts: for Pending, Processing and RequireManualIntervention card refunds with NO fragment yet,
  the GROSS amount (net + fee); with fragments on record, the net still to be planned (gross - fee - planned fragments, those are out of the pool)
  in full plus the fee pro rata to its fragments, only the part on card payments inside the refund window; plus the fee of Completed card
  refunds inside the refund window, on the same terms. Payments inside the window count even when the refund emptied them (a refund with no fragment on record counts nothing). The fee is paid with card money too, so it is no card capacity either; without this a customer who empties a mixed
  wallet (card 100 + PayNow 20, then a card refund of 100) would see the PayNow 20 refused at approve.
- unknown-method money: top-ups with no or an unrecognised method may be card money, like the pieces engine
  (`WithdrawalQuoter`). Only what is **still held** in lots younger than the card rail (180 - 3 days) counts: spent unknown
  money does not block real PayNow money. Held = usable + withdrawal reserve + what the replay shows paid out through a withdrawal
  (the same way promo is counted), because a classic withdrawal takes the OLDEST pieces first: a PayNow payout of real PayNow
  money is booked against an older unknown piece, and counting only the usable part would let that piece look gone and open the
  room again, one split request at a time. Unknown money that was legitimately paid out earlier keeps blocking until day 177 or
  until the methods backfill names it (the safe direction). It comes from the ledger replay; when the replay cannot be
  trusted the captured amount of those payments is used instead (conservative). Run the methods backfill to classify such a payment.
- money a card already refused stays PayNow-able: Create and Approve both pass when the withdrawal's stamped refusal allowance
  covers it, whatever the room.
- the funding, the open card refunds and the held unknown money are read in ONE RepeatableRead snapshot (after the slow gateway
  reads), so a card refund created while an approval is being checked cannot leave the old, higher usable figure next to it.
- Enabled and Disabled are unchanged.

`GET Withdrawal/refundable/{userId}` returns `payNowRoom` (pool and room from ONE computation: one gateway read per card top-up): the exact room Create checks (FallbackOnly: the formula above;
Enabled: the usable money that is not promotional credit; Disabled: 0). A form may allow `max(payNowRoom, refundRejectedByCard)`.
Known, accepted: a request that fits can stop fitting when the customer spends money before an admin approves it (Approve
refuses, the money stays reserved, reject releases it); and with card refunds switched off while PayNow is FallbackOnly a wallet has
no way out, so do not switch card refunds off without setting PayNow to Enabled.

Principal responses add payeeName and payoutReceipt { key, url }. The signed PDF
URL lasts one hour. The payout adds attempt, transferId, gatewayStatus,
gatewayCheckedAt, lastError, reference and remarks; existing confirmationNumber,
fee and reconcileAttempts stay compatible. Generated payoutReceipt is separate
from the receipt uploaded by an admin.

POST /{id}/payout-receipt (admin) regenerates a missing settled PayNow receipt
and returns the updated principal. Existing PDFs are reused. The same delivery
path runs after a settled webhook, reconcile, immediate settled create response,
or force completion. Receipt/email failure is logged after money has committed.

## Transfer fields and safety

- API: POST /api/v1/transfers/create. LOCAL / SGD / SG / FAST, PERSONAL,
  bank_details.account_name = legal name, phone_number with +65-XXXXXXXX.
  https://www.airwallex.com/docs/payouts/payout-network/bank-accounts/singapore
- Reason: business_expenses.
  https://www.airwallex.com/docs/payouts/transfers/create-a-transfer
- Reference and remarks both contain the owner's complete withdrawal text and
  full withdrawal UUID when it fits 140 characters (sandbox-verified by the
  integration owner). Remarks is internal; reference is beneficiary-facing.
  https://www.airwallex.com/docs/api/payouts/transfers/create
- Duplicate request_id errors recover the existing transfer id, without releasing
  the claim. https://www.airwallex.com/docs/payouts/errors/transfer-error-codes
- Re-drive preserves attempt, beneficiary, amount, reference and remarks. It is
  refused after six days because the gateway deduplicates for only seven days.
- Both transfer._ and payout.transfer._ events route to withdrawals. IN_APPROVAL,
  SCHEDULED, PROCESSING and SENT are in flight. IN_APPROVAL requires an approver
  in the Airwallex portal; Approve cannot bypass that account policy.
- PAID/SETTLED settle the reserve once; FAILED/CANCELLED/REJECTED/RETURNED park
  for manual review, preserving transfer evidence and the reason. Requeue and
  manual completion check the gateway first and refuse live/settled transfers.

## Receipt and email

PDFsharp/MigraDoc (MIT) generates a transfer-keyed PDF using embedded OFL fonts.
It includes gross, fee, net, SGT payment time, payee name, last four phone digits,
reference, remarks, withdrawal UUID, transfer id and PAID status. The sender
brand defaults to BunnyBooker, matching InvoiceHtml and email lib/footer; set
Withdrawal:SenderBusinessName to the sender's required business/legal name.

A database advisory lock serializes delivery across replicas. A durable SMTP
claim is committed before sending so webhook replays do not duplicate email.
SMTP cannot guarantee exactly-once delivery across a crash or an ambiguous
network failure: such a claimed email is logged and is not automatically resent.
The receipt remains available. A missing receipt can be retried through the
admin endpoint. Users with EmailNotifications disabled receive no email.

## Verification

Build the email templates with task email:build, then run dotnet build and
dotnet test UnitTest/UnitTest.csproj. Tests use fakes and render PDFs locally.
Migration AddWithdrawalPayeeName was scaffolded offline; no database migration,
production access, live transfer, deployment or merge was performed.

## Late failures and uncertain creates

Airwallex can deliver PAID then FAILED, or deliver those events out of order.
A definitive failure dominates an older PAID event. A failure after zinc has
collected the reserve sets payout.postSettlementFailure, preserves the original
ledger and receipt evidence, and blocks payout/rejection actions pending manual
finance reconciliation. New signed receipts and emails are suppressed. An admin
uploaded receipt identifies a payment completed by hand; historical transfer
failures cannot undo that manual completion.

NotFound never retires a submitted attempt: a delayed create can still land.
Requeue, manual completion and rejection require authoritative gateway failure.
The administrator can reconcile a parked/completed PayNow withdrawal; force
completion requires the exact gateway transfer to be settled.

Receipt generation and failure recording share an advisory lock. Saving the
receipt and claiming email also atomically require that the exact transfer
remains Completed, PAID/SETTLED, without a late-failure flag or a manual receipt.
HTML rendering happens before the durable SMTP claim, so template failures can
be retried without losing the notification.

### Font coverage limitation

Embedded fonts cover Latin, Greek, Cyrillic, CJK, Devanagari and Tamil glyphs,
including mixed-script names. They do not cover every Unicode script or provide
universal complex-script shaping. An unsupported legal-name glyph (for example
Arabic) fails receipt generation explicitly and is logged after settlement,
rather than issuing a PDF with missing letters. Additional font/shaping support
is needed before regenerating such a receipt. Payout settlement is unaffected.

## Customer diagnostics and safe-retry UI contract

Domain-to-response mapping hides payout.lastError by default. Controller actions
explicitly include diagnostics only for admin/owner audiences, including Cancel
and Create responses as well as Get/Search.

The payout.definitivelyFailed boolean is always present, defaulting false. It is
true exactly when the observed gatewayStatus (case-insensitive) is FAILED,
CANCELLED, REJECTED or RETURNED and postSettlementFailure is false.

For PayNow, show retry/mark-paid controls only with RequireManualIntervention
and definitivelyFailed === true. Neither RequireManualIntervention nor lastError
is failure proof: eight inconclusive lookups can park an unknown or live transfer.
Unknown/missing/in-flight gateway status means do not pay again; reconcile first.
A parked, unconfirmed PayNow attempt may resume via Approve using its SAME
request ID, within the server-enforced six-day idempotency cutoff. This is not a
fresh retry. The server still revalidates authoritative Failed status before
requeue or manual completion and refuses NotFound. postSettlementFailure always
requires manual finance reconciliation. Keep card-refund controls separate.
