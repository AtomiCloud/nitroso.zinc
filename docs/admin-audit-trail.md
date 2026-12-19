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

| Endpoint                                                                               | Event type                                         |
| -------------------------------------------------------------------------------------- | -------------------------------------------------- |
| `POST Admin/inflow/{userId}`                                                           | `wallet.admin_inflow` (credit, ledger id)          |
| `POST Admin/outflow/{userId}`                                                          | `wallet.admin_outflow` (debit, ledger id)          |
| `POST Admin/promo/{userId}`                                                            | `wallet.promo` (credit, ledger id)                 |
| `POST withdrawals/{userId}` (legacy; an admin creating for another user)               | `withdrawal.create_for_user`                       |
| `POST withdrawals/{id}/approve` (legacy and pieces; admin or tin)                      | `withdrawal.approve` (`approved` / `redrive`)      |
| `POST withdrawals/{id}/reject`                                                         | `withdrawal.reject`                                |
| `POST withdrawals/{userId}/{id}/cancel`, `POST withdrawals/{id}/cancel` (admin caller) | `withdrawal.cancel`                                |
| `POST admin/withdrawals/cancel-for-upgrade` (each cancelled withdrawal)                | `withdrawal.cancel`                                |
| `POST withdrawals/{id}/complete` (manual, receipt)                                     | `withdrawal.manual_complete` (debit)               |
| `POST withdrawals/{id}/complete-payout` (legacy)                                       | `withdrawal.force_complete_payout` (debit)         |
| `POST withdrawals/{id}/requeue`                                                        | `withdrawal.requeue`                               |
| `PUT withdrawals/{id}/paynow-details` (admin caller)                                   | `withdrawal.paynow_details` (new beneficiary hash) |
| `POST withdrawals/{id}/legs/{legId}/switch-to-paynow`                                  | `withdrawal.leg.switch_to_paynow`                  |
| `POST withdrawals/{id}/legs/{legId}/mark-paid`                                         | `withdrawal.leg.mark_paid` (debit)                 |
| `POST withdrawals/{id}/legs/{legId}/claim-manual`                                      | `withdrawal.leg.claim_manual`                      |
| `POST withdrawals/{id}/legs/{legId}/release-manual`                                    | `withdrawal.leg.release_manual`                    |
| `POST withdrawals/{id}/legs/{legId}/resolve-late-settlement`                           | `withdrawal.leg.resolve_late_settlement`           |
| `POST withdrawals/reconcile-refunds` (apply; each attached fragment)                   | `withdrawal.refund_reconcile_attach`               |
| `POST Fee/{type}`                                                                      | `fee.add`                                          |
| `DELETE Fee/{id}`                                                                      | `fee.cancel`                                       |
| `POST withdrawals/settings`                                                            | `withdrawal_settings.create`                       |
| `POST admin/funding-losses/{id}/resolve`                                               | `funding_loss.resolve`                             |
| `POST Admin/payments/resync` (apply; each restored payment)                            | `payment.resync_restore`                           |
| `POST Admin/payments/methods/backfill` (apply; each written payment)                   | `payment.method_backfill`                          |
| `POST admin/wallet-pieces/backfill` (apply; each activated wallet)                     | `wallet.pieces_backfill`                           |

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

Not covered yet (lead / owner decision):

- Booking endpoints that move wallet money when called by an admin or tin: `Booking/refund`,
  `complete`, `complete-no-collect`, `revert`, `recovery-expire`, and admin-for-user
  `cancel`, `terminate`, `purchase`, `prioritize`.
- Pricing configuration: costs and cost policies, discounts, priority settings, KTMB cost / FX.

## Read API

`GET /api/v1/admin/audit?walletId=&withdrawalId=&actorId=&from=&to=&cursor=&limit=`

- Owner only: `OnlyAdmin` policy plus the `owner` role (case-insensitive). A plain admin gets 403.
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
      "subjectKind": "Fee | WithdrawalSettings | FundingLoss | Payment | WithdrawalRefund | null",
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
