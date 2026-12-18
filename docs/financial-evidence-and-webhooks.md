# Financial evidence and Airwallex webhook hardening

## Generic deletes (finding #9)

Financial evidence is append-only through the API:

| Endpoint | Behaviour |
| --- | --- |
| `DELETE /api/v1/Transaction/{id}` | always refused, 409 (ledger rows are never deleted) |
| `DELETE /api/v1/Withdrawal/{id}` | always refused, 409 (every withdrawal carries a reserve / payout / refund history) |
| `DELETE /api/v1/Payment/id/{id}` and `/reference/{ref}` | refused (409) unless the payment holds **no** money evidence: not `SUCCEEDED`, nothing captured, no ledger transaction, credit marker, wallet lot or card-refund fragment. One atomic `DELETE ... WHERE` carries every guard. |

Corrections are new compensating entries, never erased history.

### Credit marker

`PaymentCredits` (one row per payment, primary key `PaymentId`, deliberately **no foreign key**) is inserted in the same
transaction as the Deposit ledger row and never deleted. `PaymentService.CreditOnce` refuses to credit a payment that has
a marker, even if its linked ledger transaction is missing, so a replayed success event can never deposit twice. A marker
with no ledger row is logged at error level for finance to reconcile. The migration backfills a marker for every payment
that already has a linked Deposit transaction.

## Webhook (finding #11)

`POST /api/v1/Payment/webhook` reads the body once as raw bytes and, in order:

1. verifies `HMAC-SHA256(key, x-timestamp + rawBody)` against `x-signature` (constant time) **before parsing** — the
   body is never re-serialized, so key order, whitespace, escapes and number formats cannot change the digest;
2. enforces the freshness window on `x-timestamp` (Unix ms): **7 days** old at most (Airwallex retries a failed delivery
   with exponential back-off for ~3 days and does not document whether a retry re-stamps, so 7 days covers the whole retry
   horizon with margin), and at most 5 minutes in the future (`AirwallexWebhookService.TimestampTolerance` / `FutureSkew`);
3. parses (malformed JSON after a valid signature is a 400 and is not recorded);
4. claims the unique event id in `WebhookEvents` (`INSERT ... ON CONFLICT DO NOTHING`). An id that was already
   *processed* is acknowledged and dropped; an id being handled right now answers 5xx so the gateway retries; a *failed*
   id (or a claim older than 5 minutes) is reclaimable, so a redelivery after our own failure is handled again. An event
   without an id falls back to `sha256(timestamp + "." + body)`;
5. handles the event, then marks the id processed (or failed).

`WebhookEvents` rows are tiny and never read by anything else; rows older than the window can be pruned at any time.

### Refund id first binding

When a `refund.*` event names one of our fragments and the fragment holds no gateway refund id yet, the event must match
the fragment's request id, payment intent, amount and the funding payment's currency. Fields the event lacks are taken
from a `GET` of the refund (which must itself agree with whatever the event carried and with the request id). A mismatch,
or a refund the gateway does not know, is acknowledged, logged at error level and **never bound**; a failing lookup fails
the delivery so the gateway retries. A fragment that already holds a different refund id ignores the event.
