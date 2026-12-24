# Admin money audit trail

Owner decision !A162: every admin (and tin) action that moves or relabels money leaves one
immutable row in `AdminAuditEvents`. Read access is owner-only (!A174).

## Guarantees

- **Same transaction.** `IAdminAuditLog.Record` writes inside the database transaction of the
  action itself. The row commits with the action or not at all. A failed write fails (and rolls
  back) the action. Recording outside a transaction is refused, so a missing transaction is a bug,
  not a silent gap.
- **Append-only.** Migration `AddAdminAuditEvents` installs `admin_audit_events_append_only()`:
  `BEFORE UPDATE OR DELETE` (per row) and `BEFORE TRUNCATE` triggers raise. There is no update or
  delete API, and no foreign key can cascade into the table. This stops the application and any
  ordinary SQL. It does not stop the table owner on purpose (`ALTER TABLE ... DISABLE TRIGGER`,
  `session_replication_role = replica`, or a later migration); a separate owning role with
  REVOKEd UPDATE/DELETE/TRUNCATE for the runtime role would close that.
- **No PII.** Rows hold ids, amounts and enum words. A PayNow beneficiary is stored only as
  `BeneficiaryHash`: HMAC-SHA256 (keyed with the service encryption secret) of the normalised
  name and phone digits. It shows "same / changed beneficiary" without the phone being
  recoverable. Card last4 / fingerprint are never stored. The admin's own reason / note is kept
  as typed (it is the point of the trail): it is immutable, so admins must not put personal data
  in it. Rotating the encryption secret changes every later hash, so "same beneficiary"
  comparisons only hold within one secret.
- **Actor.** `ActorId` is the JWT subject. `ActorKind` is `tin` whenever the token carries the tin
  role (even alongside admin), else `admin`, else `user`, else `system`.

## Audited actions

| Endpoint                                                                                                       | Event type                                                                                 |
| -------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------ |
| `POST Admin/inflow/{userId}`                                                                                   | `wallet.admin_inflow` (credit, ledger id)                                                  |
| `POST Admin/outflow/{userId}`                                                                                  | `wallet.admin_outflow` (debit, ledger id)                                                  |
| `POST Admin/promo/{userId}`                                                                                    | `wallet.promo` (credit, ledger id)                                                         |
| `POST withdrawals/{userId}` (legacy; an admin creating for another user)                                       | `withdrawal.create_for_user`                                                               |
| `POST withdrawals/{id}/approve` (legacy and pieces; admin or tin)                                              | `withdrawal.approve` (`approved` / `redrive`)                                              |
| `POST withdrawals/{id}/reject`                                                                                 | `withdrawal.reject`                                                                        |
| `POST withdrawals/{userId}/{id}/cancel`, `POST withdrawals/{id}/cancel` (admin caller)                         | `withdrawal.cancel`                                                                        |
| `POST admin/withdrawals/cancel-for-upgrade` (each cancelled withdrawal)                                        | `withdrawal.cancel`                                                                        |
| `POST admin/withdrawals/remake-as-pieces` (each cancelled legacy withdrawal)                                   | `withdrawal.cancel`                                                                        |
| `POST admin/withdrawals/remake-as-pieces` (the new card withdrawal)                                            | `withdrawal.create_for_user` (legs `n gross fee net`)                                      |
| `POST withdrawals/{id}/complete` (manual, receipt)                                                             | `withdrawal.manual_complete` (debit)                                                       |
| `POST withdrawals/{id}/complete-payout` (legacy)                                                               | `withdrawal.force_complete_payout` (debit)                                                 |
| `POST withdrawals/{id}/requeue`                                                                                | `withdrawal.requeue`                                                                       |
| `PUT withdrawals/{id}/paynow-details` (admin caller)                                                           | `withdrawal.paynow_details` (new beneficiary hash)                                         |
| `POST withdrawals/{id}/legs/{legId}/switch-to-paynow`                                                          | `withdrawal.leg.switch_to_paynow`                                                          |
| `POST withdrawals/{id}/legs/{legId}/mark-paid`                                                                 | `withdrawal.leg.mark_paid` (debit)                                                         |
| `POST withdrawals/{id}/legs/{legId}/pay-by-hand` (a held part paid outside Airwallex)                          | `withdrawal.leg.paid_by_hand` (debit; paidVia, refund id, owner cash-out acknowledgement)  |
| `POST withdrawals/{id}/legs/{legId}/pay-by-hand/start`, `.../pay-by-hand/release`                              | `withdrawal.leg.hand_pay_started`, `withdrawal.leg.hand_pay_released`                      |
| `POST withdrawals/{id}/legs/{legId}/claim-manual`                                                              | `withdrawal.leg.claim_manual`                                                              |
| `POST withdrawals/{id}/legs/{legId}/release-manual`                                                            | `withdrawal.leg.release_manual`                                                            |
| `POST withdrawals/{id}/legs/{legId}/resolve-late-settlement`                                                   | `withdrawal.leg.resolve_late_settlement`                                                   |
| `POST withdrawals/{id}/legs/{legId}/resolve-paid-after-failure`                                                | `withdrawal.leg.resolve_paid_after_failure`                                                |
| system: reconcile / the 6-hourly watch / a PAID event, for a PayNow part paid BY HAND                          | `withdrawal.leg.paid_after_hand_payment`                                                   |
| `POST withdrawals/reconcile-refunds` (apply; each attached fragment)                                           | `withdrawal.refund_reconcile_attach`                                                       |
| System: a withdrawal money email whose send outcome is unknown (never resent)                                  | `withdrawal.email_uncertain` (`details`: kind, attempts, first_failed_at, last_error type) |
| System: a withdrawal money email that failed every retry in 3 days, or a migration-tool email that failed once | `withdrawal.email_gave_up` (same details)                                                  |
| Legacy card refund refused: auto-return (webhook = system, reconcile = admin / tin)                            | `withdrawal.refund_rejected_by_card` (credit)                                              |
| Each proven card refusal (auto-return, or `POST admin/card-refund-refusals`)                                   | `withdrawal.card_refund_refusal`                                                           |
| `POST withdrawals` classic body, pieces ON, pieces not buildable (any actor)                                   | `withdrawal.pieces_fallback`                                                               |
| `POST Fee/{type}`                                                                                              | `fee.add`                                                                                  |
| `DELETE Fee/{id}`                                                                                              | `fee.cancel`                                                                               |
| `POST withdrawals/settings`                                                                                    | `withdrawal_settings.create`                                                               |
| `POST admin/funding-losses/{id}/resolve`                                                                       | `funding_loss.resolve`                                                                     |
| `POST Admin/payments/resync` (apply; each restored payment)                                                    | `payment.resync_restore`                                                                   |
| `POST Admin/payments/methods/backfill` (apply; each written payment)                                           | `payment.method_backfill`                                                                  |
| `POST admin/wallet-pieces/backfill` (apply; each activated wallet)                                             | `wallet.pieces_backfill`                                                                   |
| `POST Booking/refund/{id}` (admin or tin)                                                                      | `booking.refund` (credit, ledger id)                                                       |
| `POST Booking/complete/{id}` (admin or tin: collects the reserve)                                              | `booking.complete` (debit, ledger id)                                                      |
| `POST Booking/complete-no-collect/{id}`                                                                        | `booking.complete_no_collect` (no money, reserve held)                                     |
| `POST Booking/revert/{id}` (admin or tin, `force` in details)                                                  | `booking.revert` (status only, no money)                                                   |
| `POST Booking/duplicate/{id}` (admin or tin: full refund)                                                      | `booking.duplicate` (credit, ledger id)                                                    |
| `POST Booking/recovery-expire` (each booking it ends)                                                          | `booking.recovery_expire` (credit, ledger id)                                              |
| `POST Booking/cancel/{id}` (admin for another user)                                                            | `booking.cancel` (credit, ledger id)                                                       |
| `POST Booking/cancel-override/{id}` (admin refund without a KTMB answer)                                       | `booking.cancel_override` (credit, ledger id, reason required)                             |
| `POST Booking/ktmb-check/{checkId}/result` (KTMB has a ticket for a refunded booking)                          | `booking.ticket_after_refund` (no money: give the ticket back)                             |
| `POST Booking/terminate/{id}` (admin for another user)                                                         | `booking.terminate` (credit refund + fee, ledger id)                                       |
| `POST Booking/{userId}/purchase` (admin for another user)                                                      | `booking.purchase` (debit: reserve, ledger id)                                             |
| `POST Booking/{id}/prioritize` (admin for another user)                                                        | `booking.prioritize` (debit fee, or `granted_free`)                                        |
| `POST Cost`                                                                                                    | `pricing.cost.create` (amount = new base cost)                                             |
| `POST Cost/policies`, `PUT Cost/policies/{id}`, `DELETE Cost/policies/{id}`                                    | `pricing.cost_policy.create / update / delete`                                             |
| `POST Discount`, `PUT Discount/{id}`, `DELETE Discount/{id}`                                                   | `pricing.discount.create / update / delete`                                                |
| `POST Booking/priority/settings`                                                                               | `pricing.priority_settings.set`                                                            |
| `POST Booking/priority/access/{userId}`, `DELETE Booking/priority/access/{userId}`                             | `pricing.priority_access.add / remove`                                                     |
| `POST Booking/ktmb-cost`                                                                                       | `pricing.ktmb_cost.set`                                                                    |
| `POST Booking/ktmb-fx`                                                                                         | `pricing.ktmb_fx.set`                                                                      |
| `POST User/{id}/roles/{role}`, `DELETE User/{id}/roles/{role}` (admin-granted roles)                           | `pricing.extra_role.grant / remove`                                                        |

Booking rows carry `walletId`, `userId`, `subjectKind = Booking` + `subjectId` (the booking), the booking amount, and
`ledgerTransactionId` of the ledger row the action wrote. `details` has the booking slot (direction, date, time), the
status it was in, and the priority fee that was returned with it (if any). The passenger is never recorded. The
owner cancelling / terminating / buying / prioritizing their own booking is self-service and not recorded; an admin
doing it for someone else, and every refund / complete / revert / duplicate / recovery-expire by an admin or tin, is.
Tin completes and reverts bookings automatically, so those rows are written with `actorKind = tin`.

Pricing rows carry the record the admin saved (`details`) and, for update / delete / priority settings, the values it
replaced (`before.*`), so a change reads without the row before it. `subjectKind` is `Cost`, `CostPolicy`, `Discount`,
`PrioritySettings`, `PriorityAccess`, `KtmbCost`, `KtmbFxRate` or `UserExtraRole` (admin-granted roles feed discount and priority targeting). Policy and discount names are admin labels; discount
targets are user ids and role names. A request that changed nothing because its target does not exist (unknown id, user already allowlisted / already has the role, nothing to remove) writes no row. Saving an existing policy or discount with identical values is still an admin action and is recorded.

Not audited, on purpose:

- The owner cancelling their own withdrawal or editing their own PayNow details (self-service).
- Gateway-driven settlement: webhooks, `reconcile`, `sync`, tin's poke sweeps. They follow the
  gateway's truth; they are not an admin decision. `complete-payout` on a pieces withdrawal routes to
  reconcile and is not audited for the same reason.
- `DELETE Transaction/{id}` and `DELETE withdrawals/{id}` always refuse (financial evidence).
  `DELETE Payment/...` only deletes rows that never held money.
- Dry runs and reads.

Notes:

- Approve is recorded as the decision, in the claim transaction BEFORE the gateway call. If the
  gateway then definitively rejects a first send and the withdrawal returns to Pending, the trail
  still shows the approval; the withdrawal row shows what happened next.
- Wallet-pieces backfill commits per wallet: if the audit write fails on one wallet, the wallets
  before it are already applied (and audited); a re-run reports them as `already-has-lots`.

Booking routes that are NOT audited, because no wallet money moves and nothing is relabelled: `buying`,
`recovering`, `recover-revert`, `manual-intervention` (status moves of a booking that keeps its reserve),
`ticket` (artefact repair), per-booking `ktmb-cost` / `ktmb-refund` (analysis facts about what KTMB charged, not
configuration) and the reads. Not covered: invoice settings (partner terms, not customer pricing).

## Read API

`GET /api/v1/admin/audit?walletId=&withdrawalId=&actorId=&types=&from=&to=&cursor=&limit=`

- Owner only: `OnlyAdmin` policy plus the `owner` role (case-insensitive). A plain admin gets 403.
- `types` is an optional comma-separated list of EXACT event types (e.g. `wallet.admin_inflow,wallet.promo`;
  no prefix or case-insensitive match). Entries are trimmed, empty ones ignored and duplicates dropped; at most 100
  entries, each up to 64 chars (else 400). Omitted or empty = every type. It combines with the other filters by AND
  and applies before `limit`, so paging with `cursor` / `nextCursor` returns full pages of matches only.
- Newest first. `limit` 1..200 (default 50). Pass `nextCursor` back as `cursor` for the next page.
- `from` is inclusive, `to` exclusive (UTC).

Response (`AdminAuditPageRes`):

```json
{
  "items": [
    {
      "id": "uuid",
      "seq": 42,
      "occurredAt": "2026-12-19T01:23:45Z",
      "actorId": "admin sub",
      "actorKind": "admin | tin | user | system",
      "type": "withdrawal.approve",
      "outcome": "approved",
      "walletId": "uuid?",
      "userId": "string?",
      "withdrawalId": "uuid?",
      "legId": "uuid?",
      "ledgerTransactionId": "uuid?",
      "subjectId": "uuid?",
      "subjectKind": "Fee | WithdrawalSettings | FundingLoss | Payment | WithdrawalRefund | Booking | Cost | CostPolicy | Discount | PrioritySettings | PriorityAccess | KtmbCost | KtmbFxRate | UserExtraRole | null",
      "amount": 40.0,
      "fee": 1.0,
      "direction": "credit | debit | none",
      "reason": "admin note?",
      "beneficiaryHash": "hex?",
      "details": { "legs": "…", "method": "PayNow" }
    }
  ],
  "nextCursor": 41
}
```

## Related withdrawal and API follow-ups

- **Approve detail.** `withdrawal.approve` rows carry `legDetail` (brand, payment id, top-up time, amounts per leg; never the card last4 or the payee): see [withdrawal-refund-visibility.md](withdrawal-refund-visibility.md).

- **Withdrawal money emails (see [withdrawal-emails.md](withdrawal-emails.md)).** `withdrawal.email_uncertain` and
  `withdrawal.email_gave_up` are always written with actor `system` (the repository builds its own audit log with a fixed
  system actor, so a failure inside an admin's request, e.g. `payout-receipt`, is never attributed to that admin), in the
  same transaction as the flag. They hold the
  withdrawal id, the leg id (per-leg email), the email kind, the attempt count, the first-failure time and the TYPE of the
  last error: never an address, a name, a message or a card detail.
- **`remake-as-pieces` sends no email by default.** The request flag `notifyCustomers` (default `false`) must be `true` for
  the "your withdrawal was upgraded" notice to go out (owner rule 2026-12-22: no customer email from a migration unless the
  owner approved the email and its wording). With `false` nothing is emailed and no claim is burned, so for a re-make that
  created a card withdrawal a later approved run (`notifyCustomers: true`) can still send it. A WALLET-ONLY re-make that was
  not announced is marked finished (below) and can never be announced later: set the flag on the first run if it should be.
  Do not run either migration tool while an old pod (1.107.1 or earlier) is up or after a rollback: it ignores
  `notifyCustomers` and sends, and it cannot see the finished marker. The entry's `email` and `emailError` stay empty. The notice is never retried by a background job.
  A wallet-only re-make that is not announced writes a durable `Dropped` `Remade` delivery row as its "finished" marker.
- **`cancel-for-upgrade` has the same flag.** `notifyCustomers` (default `false`): without it the cancellation is applied and
  nobody is emailed, on the first run and on any re-run.

- **Manual complete emails the customer (legacy card refund).** `POST withdrawals/{id}/complete` on a legacy
  `CardRefund` withdrawal (parked or pending) stamps `CardRefundEmailDueAt` in the completing transaction, exactly like
  the automatic completion. After the commit the once-only claim runs and the email goes out; a failed email is
  logged and never touches the money. The receipt lists one line per settled refund fragment (with its card), plus
  ONE line, "Refund processed by our team" (no card, no Airwallex statement note), for whatever the admin paid by hand (the net minus the settled fragments). The lines always add up
  to the net, to the cent; if they cannot, nothing is sent. A card withdrawal completed before this release has no
  marker and is never emailed by any path.
- **Pay by hand, round 7 (residual gaps inside B1-B3).** B1': an UNBOUND original card refund found SETTLED by the exact request listing is bound and parked like the bound case (late settlement open, wallet frozen, hold kept). B1'': the listing evidence must carry a real id and be on this payment intent for exactly the fragment amount, whatever its outcome (`ReadLegGateway` and `ProveFailure`); a mismatch is `leg_unverified` and never authorises a receipt. B2': hand refunds are watched by REFUND IDENTITY: a Failed one is only final for a flag when it is the very refund that raised it, so a DIFFERENT hand refund settling with no webhook is found by the watch and reconcile (stored, audited once, re-opens). B3': `unknownRefundRequestKey` is also exposed for a Failed retained refund with no gateway id and none listed, so the owner override can reach it.
- **Pay by hand, round 6 (the 4 blockers of re-review 5).** B1: a Submit on an ATTEMPTED part (a PayNow transfer or a card refund was asked for) needs a FRESH, definitive read of Airwallex that the ORIGINAL attempt is dead (failed, or never sent), and the same attempt under the lock (`leg_changed`). In flight = `airwallex_in_flight`, unknown or unreadable = `leg_unverified` (502), both keep the hold and say "Do not pay again"; an authoritative SETTLED is parked for finance (late settlement) and answers `airwallex_already_paid`, the hold stays. B2: a retained refund's NEW authoritative outcome is recorded by REFUND IDENTITY after the incident was resolved or the part Completed: a later SETTLED re-opens the incident once (audited `both_refunds_settled`, `incidentReopened`), a later FAILED writes one `refund_found_after_override` row; a DIFFERENT hand refund of the part that settles later is a second payment (stored, audited once, re-opens). A Failed retained refund stays watched for 14 days after the flag. B3: a Failed retained refund with no gateway id gets the same exact-request, read-only recovery as a Created one at Resolve and in reconcile / the watch; genuinely unknown still needs the owner override. No migration, no new column, no email.
- **Pay by hand, round 5: the facts are bound to the decision, and a refusal after the hold says what to do.** (1a) The fresh money read at Start (card backing, the wallet's returned refunds, the part's own attempt) is re-checked UNDER the lock: the refund fragments of the checked card payments are taken again and compared with what the read proved; a cash-out whose facts moved (or that was reclassified under the lock without a read) answers `hand_pay_evidence_changed` (409) and holds nothing, writes nothing. The submit does the same. (1b) A submit refused for an EVIDENCE reason (`card_funding_not_backed`, `card_funding_unverified`, `hand_pay_evidence_changed`, `withdrawals_frozen`, `funding_frozen`, `airwallex_already_paid`, `airwallex_in_flight`, `leg_unverified`, `late_check_unavailable`, `refund_failed`, `refund_outcome_changed`) keeps the code and the hold (never auto-released, nothing else written) and its text ends: "Do not pay again. Keep the receipt. Finance must resolve this first; then record the receipt here." Once the cause is resolved the SAME holder (or an owner) records the receipt with the normal submit, once. A late settlement that opens on a held part says in its evidence (`Payout.LastError`) who holds it, since when and how they declared to pay. (2) The watch worker's tests drive `LateSettlementWatchWorker` itself and assert the wallet freeze predicate directly. (3) The watch stamps `LateWatchCheckedAt` only for withdrawals it actually read at the gateway, right after the read: one deferred by the tick's gateway budget (429) keeps its old stamp and is first next tick. The "falling behind" WARNING (oldest look over 24 h) also counts never-looked-at work from when it became eligible. (4) The admin leg response carries `handHoldPaidVia` (string or null, admin callers only): the method declared when the hold was taken; null = no hold, or a hold made before it was stored.
- **Pay by hand, follow-ups after switch ON.** The Start evidence fingerprint now also binds the part's own refund
  fragment, the lot ownership of the checked card payments and the return candidates probed at Start (a candidate that
  appears later answers `hand_pay_evidence_changed`, nothing held); the submit compares the whole attempt state. The evidence refusals
  `leg_not_payable`, `card_money_unverified`, `refund_unverified` and `refund_not_found` keep the hold and say "Do not pay
  again". An owner may record the receipt of a hold another admin took (the row carries `recordedForHolder`, `actorRole: owner`).
  Only the late-settlement WATCH meters its reconcile reads (spacing, 429 retries, giving up when Airwallex keeps answering 429): a
  request, a webhook and the automatic reconcile read exactly as before, and a read the watch gave up on is deferred work, never a
  strike or a state change. The watch stamps only work that was really done (per hand-refund fragment, including its authoritative
  observation, and per withdrawal only when the reconcile called the gateway). The verified return attempts of the wallet (status,
  own refund, late flags) are bound to the locked Start decision on every Start path. Telemetry: the age warning counts parked-only
  candidates from when their incident was parked (this never changes who is picked), a group larger than its cap is reported before
  the cut, a hand refund still open after 7 days is reported, and the hand-fragment read cap logs a warning.
  The admin leg response carries `handHoldCardMoney` (only while held, never to customers; null for a legacy hold).
- **Pay by hand, round 4: Start decides, from fresh facts, before anything is paid.** `POST .../pay-by-hand/start` takes a JSON body
  `{ "paidVia": "paynow" | "bank" | "card_manual_refund", "acknowledgeCardCashOut": bool, "note": string }` (the older query `?paidVia=` is read only when the
  body names none). `paidVia` is REQUIRED (`400 paid_via_required`; `400 paid_via_invalid` for another word or a card refund on a PayNow part). A cash-out of
  card money (a card part paid as paynow / bank, or a PayNow part funded by card money) needs, IN THE START REQUEST, an owner (`403 card_cash_out_owner_only`), the
  acknowledgement (`409 card_cash_out_ack_required`) and a reason of 10-500 characters after trimming (`409 card_cash_out_note_required`, `400 hand_pay_note_too_long`).
  The method is kept in the hold (`handHoldPaidVia`, never shown): the submit must use the same CLASS (a card refund, or cash: paynow and bank are one class),
  else `409 hand_hold_paid_via_differs`. Asking again for a part you already hold runs the same gates, so no path skips them. `hand_pay_started` records
  `paidVia`, `cardCashOut` and, for a cash-out, `cardCashOutAcknowledged` and `cardCashOutNote`.
  Before the hold Start reads the wallet's recently returned card refunds like Approve (a settled one freezes the wallet: `409 withdrawals_frozen`; an
  unreadable history: `409 late_check_unavailable`). A cash-out of card money then needs FRESH backing: Airwallex is read with a forced sync and the card payment
  must still back the money (`409 card_funding_not_backed` when reversed or short, `409 card_funding_unverified` when Airwallex cannot be read: it fails closed);
  the same check runs again at the submit, before the receipt is accepted. A card rail that is open again is not a refusal for an owner. The part's own open
  refund (the attempt this cash replaces) is left out of the claims: if Airwallex still lists it as live money it counts as money gone (`funding_reversed`).
  A refund that turns up FAILED after an owner override writes its own audit row `withdrawal.leg.refund_found_after_override` (details `liveRefundId`,
  `liveRefundOutcome`, `requestKey`, `afterOwnerOverride`, `partId`), once, in the transaction that records it. The watch keeps every retained live refund of
  a late-flagged part that is not final (asked for with no id, or bound and still in flight), resolved or not, until it is Settled or Failed; its group is ordered
  by last look in SQL, and a group at its cap or a watch more than a day behind logs a warning.
- **Pay by hand, in two steps.** An admin pays ONE part of a pieces withdrawal outside Airwallex.
  1. `POST withdrawals/{id}/legs/{legId}/pay-by-hand/start` (BEFORE paying anything; `withdrawal.leg.hand_pay_started`).
     For a Failed or Processing part zinc first reads Airwallex ONCE (paid: `airwallex_already_paid`; still moving:
     `airwallex_in_flight`; FAILED / CANCELLED: allowed) and a Processing part is only offered a day after it was sent
     (`409 hand_pay_too_early`; the time is `handPayableFrom` on the leg). Then it takes a DURABLE hold on the leg
     (`handHeld`, who + when) under the same wallet + withdrawal lock Approve claims under. While held, these refuse the
     part: Approve (it is not executable; a review that listed it answers `legs_changed`), a customer cancel and a reject
     (`withdrawal_in_flight`), the automatic return of a failed single-source card part, a PayNow-details change, switch to
     PayNow (it never adds money to a held part: a new part is made), mark-paid / claim (by anyone, the holder too: it is paid through this flow), and every other admin's start or
     submit (`409 hand_hold_held`). An untouched Pending part (no attempt, nothing sent) is guarded by its OWN row, whatever its
     siblings did and whether the withdrawal is Pending or Processing (`409 approve_started` only when the part itself was
     touched): Approve claims every non-held Pending part in one transaction. A Processing part the gateway proves FAILED /
     CANCELLED is written Failed (its open refund fragment closed) BEFORE the hold (a PayNow part that was never sent stays Processing: nothing can ever settle it), so a late settle of the
     original raises the late-settlement incident like any held Failed part. A wallet with an unresolved funding loss
     refuses a PayNow part and a cash-out of card money at Start (`409 funding_frozen`, before anything is paid; the optional
     `?paidVia=` tells Start how the admin means to pay; a verified card refund made on the dashboard is exempt).
     Asking again as the holder is a no-op.
  2. `POST withdrawals/{id}/legs/{legId}/pay-by-hand` uploads the receipt (`409 hand_hold_required` without step 1; only
     the holder submits). Multipart (`file`, `paidVia`, `note`, `acknowledgeCardCashOut`, `refundId`), admin only. It
     settles the part exactly like a paid leg (the last part ends the withdrawal, collects the reserve and sends the
     normal "Withdrawal completed" email), clears the hold and makes no Airwallex write. Approve then pays only the
     remaining parts. Reject / cancel are refused once any part is paid (`withdrawal_in_flight`). A repeat answers
     `409 leg_not_pending`.
  3. `POST withdrawals/{id}/legs/{legId}/pay-by-hand/release`: the holder, or an owner, gives the part back
     (`withdrawal.leg.hand_pay_released`, with who released whose hold).
  - `paidVia` `paynow` or `bank` (PayNow part, any admin): the admin paid the customer's PayNow / bank.
  - `paidVia` `card_manual_refund` (card part, any admin): the admin refunded the SAME card by hand in the Airwallex
    dashboard and sends the refund id (`refund_id_required`). One Airwallex GET proves it exists, is on the leg's
    payment intent for exactly the leg's net, was made after the withdrawal and is not FAILED / CANCELLED
    (`refund_not_found`, `refund_mismatch`, `refund_too_old`, `refund_failed`); an id already on a leg, or a refund zinc
    itself created for any withdrawal, answers `refund_already_linked`. The refund becomes a fragment of the withdrawal
    (`hand-<legId>`; on a part with a failed attempt the leg keeps that attempt's own fragment, so the late-settlement
    watch still reads it), so a webhook for it is zinc's, and a funding-loss row the webhook already wrote for that
    refund id is resolved in the same transaction (audited as `funding_loss.resolve`). A verified hand refund moves no new
    money, so another part's dashboard refund does not block it. A refund id whose loss row finance already resolved
    (`refund_already_accounted`) or whose loss row says FAILED (`refund_failed`, also under the lock) is refused. If
    that refund later FAILS while the withdrawal is still open, the part is payable again (untouched: Pending; with its own
    failed attempt: Failed) and the dead refund id stays linked; once the withdrawal has ended it is parked as a
    post-settlement failure (finance reconciles). It never stays "paid" for good. Reconcile (and the 6-hourly watch) read
    the still-open hand refunds (GET only, at most 5 per run) so a missed FAILED webhook is found; SETTLED is never
    required at submit (a card refund takes days). A hand refund that already FAILED and then SETTLES (its part was paid
    another way meanwhile) raises the late-settlement incident like #14: the withdrawal parks and the wallet is frozen until an
    admin resolves it. A repeated FAILED of a hand refund that is already Failed is ignored. A held PayNow part whose FAILED
    transfer Airwallex then PAYS is parked for finance (`post_settlement_failure`, the submit is refused) and logged. Both late
    events are only believed after ONE fresh Airwallex read (a reordered or redelivered old event must not freeze a wallet or park
    a withdrawal while Airwallex still says FAILED; a gateway that cannot answer makes the event retry). A reopened part that was not
    paid again yet (still Pending) is treated as Failed for the incident, so the wallet freezes and resolving it completes the
    part. The parked paid-after-failure part (a HELD PayNow part with a post-settlement failure) is closed by an OWNER:
    `POST withdrawals/{id}/legs/{legId}/resolve-paid-after-failure` (body `{note}`, 10 to 500 characters;
    `403 owner_only`, `400 resolve_note_required`). ONE fresh Airwallex read (outside every lock) decides:
    - the exact transfer is PAID: the part completes as paid by Airwallex (the reserve is consumed once by the normal rollup,
      the hold is cleared). The locked commit re-checks that no FAILED word was stored on the part after that read
      (`409 transfer_failed_after_proof`): a FAILED event after a PAID that parked a held part is stored, never dropped;
    - the exact transfer is FAILED (it was paid, then FAILED again): the parking is lifted and the held part is payable by hand
      again (`resolve_paid_after_failure`, outcome `returned_to_payable`);
    - neither (`409 paid_not_confirmed`), or the gateway cannot answer (`502 leg_unverified`): nothing changes.
      It audits `withdrawal.leg.resolve_paid_after_failure` with the reason, the transfer id, the gateway word and who held it.
      A normal post-settlement failure (no hold) is not this and stays finance's (`409 not_paid_after_failure`). Whatever the admin
      paid by hand on top is outside zinc's books: the reason says how it was recovered.
      **Both late events are RE-FOUND automatically** (reconcile and the 6-hourly watch), not only by a person pressing Reconcile:
    - a settled hand refund whose event was dropped because the fresh read said "still moving": hand refunds that FAILED are read
      for 60 days after they were made (a card refund can fail weeks later), the least recently read first (a stamp on each fragment)
      (GET only, at most 5 per run), also after the withdrawal was cancelled or rejected; a part Approve re-claimed meanwhile
      (Processing) counts as Failed for the incident (the database allows no late settlement on it). A part with a hand refund
      on record is never switched to PayNow (`409 hand_refund_on_record`);
    - the watch is FAIR: its groups (held PayNow parts, withdrawals parked by an open late settlement, open or recently failed hand
      refunds, PayNow parts paid by hand) are interleaved, every group with something to look at gets a place, and the places the
      recent list leaves free go to them (a withdrawal is listed once, newest first);
    - a part Approve re-claimed that is flagged late (its failed hand refund settled first) keeps being observed: the LIVE refund's
      outcome is stored on the part. If it also settled, both refunds settled: the double payment is audited once
      (`withdrawal.leg.both_refunds_settled`); a settled event for it is believed only after a fresh read;
    - the live refund of a late-flagged part is matched by its OWN fragment, so a reconcile stores its Settled / Failed exactly like the
      event path (the late hand refund keeps its id on the part; the live refund keeps its own; the text and the audit row name both).
      A FAILED live refund that Airwallex later reports SETTLED (fresh read) is both-settled too, audited once; a settled event is
      believed only after the fresh read, re-checked under the lock;
    - an owner's RESOLVE of a late settlement on a card part waits until EVERY refund tied to the part is final (`refund_outcome_pending`):
      one fresh Airwallex read of each open one first, recorded if final; its audit row holds the late refund id and the live refund id
      with its outcome. Legacy Mark paid and manual Claim refuse an open late settlement (`late_settlement_open`), in the pre-check and
      under the lock;
    - round 2: the resolve reads EVERY retained refund of the part fresh (the live refund and every hand refund, Created AND locally
      Failed). A locally FAILED one that Airwallex now says SETTLED is recorded and audited once as both_refunds_settled, the incident stays
      OPEN and the resolve is refused (`refund_outcome_changed`, no money moves). The resolve audit row lists each read (`refundReads`:
      id and fresh outcome). A hand refund is written only if its row still holds the status that was read (a stale FAILED never overwrites a
      SETTLED);
    - round 3 (lead decisions A-D):
      - **A. Absence is never a result.** A live refund with NO gateway id on a late-flagged part (asked for, id never recorded) is looked up
        READ-ONLY by its exact request key in the COMPLETE list of the payment intent, on EVERY reconcile, every watch tick and every
        resolve, resolved or not. A unique match is bound and its final outcome stored; if it SETTLED while the customer was also paid
        it is audited once as `both_refunds_settled` (`afterOwnerOverride` when the part was already resolved). A refund that turns up SETTLED after an owner override RE-OPENS the incident (`incidentReopened`, the wallet's withdrawals freeze again until it is resolved); one that turns up failed is only recorded and audited. No money moves. **None
        listed stays UNKNOWN** (`refund_outcome_unknown`), never Failed, however old. Several matches, a mismatch or an unreadable
        list stay `refund_outcome_pending` (never overridable). A refund is never created there;
      - **B. The owner's override.** Only an OWNER can resolve past an unknown refund: the request has `overrideRequestKey` (the exact key,
        typed), a reason of at least 10 characters, and the lookup must have read the complete list and found no such refund
        (`owner_only` 403, `override_key_mismatch`, `override_reason_required`; an override for a refund that is no longer unknown is
        `refund_outcome_changed`). The resolve audit row records `ownerOverride`, `overrideRequestKey`, `overrideLookup`, `overridePartId`,
        `overrideBy`, `overrideReason`, every read (`refundReads`) and the evidence (`refundEvidence`). No money moves; a refund that turns
        up later is still found by the watch and audited (A). The wallet is not frozen again by that later audit row: finance reads it;
      - **C. Locked evidence.** `refundEvidence` lists id, request key, gateway id, status and settle time of EVERY refund tied to the part, as
        read after the fresh reads. Under the lock the same list is read again; any difference refuses (`refund_outcome_changed`) and
        nothing is written;
      - **D. Persistent fairness.** The watch no longer rotates in memory. Every eligible withdrawal of every group (recently returned,
        parked by an open late settlement, open or recently failed hand refunds, held PayNow parts, PayNow parts paid by hand, unknown
        retained refunds) is one candidate; a run takes the LEAST RECENTLY LOOKED-AT first (never = first, then the oldest stamp, ties
        newest-first, then id) and stamps them (`Withdrawals.LateWatchCheckedAt`) before the gateway work. With N eligible and a cap
        of C, every one is reached within ceil(N / C) runs however the membership changes. The same rule orders a withdrawal's hand
        refunds (`WithdrawalRefunds.LateWatchCheckedAt`, at most 5 reads per reconcile). Ids are read up to 5000 per group
        (the oldest wait beyond that); hand-refund fragments are read up to 50000 before they are grouped.
        Migration `AddLateWatchCheckedAt`: two nullable columns and two indexes, additive, old pods ignore them.
    - reconcile STORES a FAILED on a parked held PayNow part (it was PAID, then FAILED), so the owner's locked resolve sees it even
      when no event reached zinc in the gap (parked parts are listed by the watch);
    - a held failed PayNow part is listed by the watch (14 days from the hold) and a submit reads the transfer first: PAID answers
      `409 airwallex_already_paid` and parks the part, an unreadable gateway `502 leg_unverified`.
      **A PayNow part completed BY HAND (hand-pay submit, or the old mark-paid) that had an Airwallex transfer id is watched for 14
      days after it was completed.** If Airwallex then PAYS that transfer, the late-settlement incident is raised once (the withdrawal
      parks, the wallet is frozen until an admin resolves it) and audited as `withdrawal.leg.paid_after_hand_payment`; a PAID
      event is read once instead of being called stale. The database rule `CK_WithdrawalLegs_LateSettlement` now allows a late
      settlement on any rail (migration `RelaxLateSettlementRail`; rolling it back needs no PayNow late settlement on record). A part whose first hand refund failed has its own fragment request id
      (`hand-<legId>`, then `hand-<legId>-1`).
  - `paidVia` `paynow` / `bank` on a CARD part (card money paid out as cash, the stolen-card cash-out): **owner
    only** (`403 card_cash_out_owner_only`), with `acknowledgeCardCashOut: true` (`409 card_cash_out_ack_required`) and a
    note of at least 10 characters (`409 card_cash_out_note_required`). The row carries `cardCashOutAcknowledged`,
    `actorRole` and the note as its reason.
    The rule is STRICT: **every path that pays card money out as cash needs the owner, the acknowledgement and a reason, and is
    audited** (`cardCashOutAcknowledged`, `actorRole`, the note as the reason). The endpoints that are owner only, and why:
    - `pay-by-hand` with `paynow` / `bank` on a CARD part, and the old `mark-paid` of a CARD part (multipart `paidVia`
      paynow | bank, `acknowledgeCardCashOut`, `note`; the part is recorded with `HandPaidVia` so it shows "Paid by hand");
    - a PayNow part funded by card money, on `pay-by-hand/start` (decided there from fresh facts and kept in the hold,
      `handHoldCardMoney`; a pieces read that fails REFUSES Start with `409 card_money_unverified`, never "not card money") (refused BEFORE the admin pays: `403 card_cash_out_owner_only`)
      and on submit and `mark-paid` (ack + reason). "Card money" = any slice from a card lot, as quoted or as the lot is
      classified now, read fresh at Start and again at submit, never from the stored `railChanged` flag. This includes a part a
      card part was switched onto. (A stricter reading than Approve's own `PayNowFunding`, on purpose.) **This applies to the HAND paths only** (hand-pay, mark-paid, claim, switch, the old complete). The automatic **Approve → Airwallex PayNow payout is unchanged**: it has no owner gate and still judges a card-funded PayNow part by `PayNowFunding` exactly as before (the only change on that path is that a part held for a hand payment is skipped). Plain PayNow parts
      funded by PayNow money stay any admin;
    - `switch-to-paynow` (body `{note}`, 10+ characters): it turns card money into a PayNow payout. Audited with the note;
    - a hand HOLD is never taken over, not even by an owner: an owner's Start on another admin's hold answers
      `409 hand_hold_held`; the owner releases it first (audited with who held it). Only a CLAIM can be taken over;
    - `claim-manual`: it only exists to pay a failed card part as cash. An OWNER may also take over, finish
      (`mark-paid` / `pay-by-hand`) or release another admin's claim; no plain admin may;
    - the old-style `POST withdrawals/{id}/complete` of a back-to-card withdrawal (multipart `note`,
      `acknowledgeCardCashOut`): it holds card money.
      The rows are `withdrawal.leg.paid_by_hand` (debit): `paidVia`, when the part was held, the refund id (a gateway id)
      and the loss row it resolved; never a card last4 / fingerprint.
- **Pay by hand is OFF on the server until switched on, and has a rollback rule.** `App:PayByHand:Enabled` is `false` in
  every settings file (also raichu). ONLY `start` obeys it (`409 pay_by_hand_disabled`): a part already held can always be
  submitted and released, switch on or off, so switching off never traps a hold. `GET Withdrawal/settings/current`
  carries `payByHandEnabled` so argon shows the button disabled with the reason (a holder keeps the upload form and Release).
  Switch it on in a separate change once every zinc pod is new (Terminating ones too: an old pod ignores a hold, so an old
  Approve would send a held part) and argon is live. **Rollback order:** 1. turn the switch off (no new holds can start); 2. finish or release every hold (submit and release still work); 3. check
  `SELECT "Id" FROM "WithdrawalLegs" WHERE "HandHoldBy" IS NOT NULL AND "Status" <> 2;` returns nothing (an open hold on an
  old pod is a double-payment risk); 4. roll back. All three migrations are additive and nullable (`HandPaidVia`, `HandHoldBy` + `HandHoldAt`, `HandHoldCardMoney`).
  **Rollout:** the owner-only rules on `mark-paid` and `switch-to-paynow` are NOT behind the switch: they change for every admin
  at deploy, and an owner needs argon (#468) to send the acknowledgement and the reason. So: zinc, then argon in the same hour, and
  **nobody claims or pays card money by hand between the two deploys** (an owner who claims a card part cannot record it until
  argon is live, and releasing sends the money back to the wallet on top of the cash).
  Before the zinc deploy `SELECT "Id","WithdrawalId","ManualClaimedBy" FROM "WithdrawalLegs" WHERE "ManualClaimedBy" IS NOT NULL AND "Status" = 3;`
  must return nothing, or those claims must be finished first (a plain admin's open claim can only be finished by an owner now).
- **`mark-paid` belongs to the claim holder, or an owner.** A leg claimed with `claim-manual` (owner only) can only be marked
  paid or released by the owner who claimed it, or by any other owner. A plain admin gets `409 manual_claim_held`.
- **`Retry-After` is exposed by CORS** on every policy, so the browser can read it on a `429`.
- **The minimum withdrawal is in the API.** `GET Withdrawal/settings/current` (and the `POST Withdrawal/settings`
  response) and `GET Withdrawal/sources` carry `minWithdrawalAmount` (SGD, from `Withdrawal:MinWithdrawalAmount`).
  It is a new field: clients that do not read it are unaffected.
