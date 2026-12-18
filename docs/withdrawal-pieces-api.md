# Withdrawal by pieces — API contract (Z5 / Z6 / Z7 / A1)

Status: **contract v2.0** — the source of truth for the zinc implementation
(Z5 quote, Z6 mixed-leg withdrawals, Z7 emails) and the argon screens (A1).
Change it only by PR, and bump the version line.

All money is SGD, decimals with at most 2 places in requests and responses.
Pieces keep up to 8 places internally; every PIECE amount in a response
(`available`, `cardAmount`, `payNowAmount`, `blockedAmount`, totals) is FLOORED
to cents, so any displayed amount is always pickable. Sub-cent dust stays in
the piece. Quote/leg amounts are computed from the 2dp picks.
All timestamps are UTC ISO-8601. JSON is camelCase, as elsewhere in zinc.

## v2.0: single-source withdrawals (owner decision, 2026-12-18): READ THIS FIRST

The customer no longer picks pieces and a withdrawal never mixes destinations.
The withdraw screen lists **sources**; the user withdraws from **one source per
withdrawal**. Everything below this section still describes the engine (pieces,
rails, sync, legs, approve, receipts, emails), with these overrides:

- **Source** = where the money goes back to:
  - one **card source** per card: key `card:<fingerprint>`; if the payment has
    no fingerprint, `card:<brand>-<last4>`; if no card details at all,
    `intent:<payment intent id>` (one row per payment). Contains the card-rail
    part of every Card piece paid with that card.
  - one **PayNow source** (`paynow`): every PayNow-rail part (PayNow deposits,
    admin credit, unknown source, card money `too_old` / `no_refund_room` /
    `card_refund_failed` / `card_refund_disabled`).
  - Promo stays not withdrawable and is not listed.
- **Allocation is server-side**: inside the chosen source, pieces are taken
  **oldest first** (piece `createdAt`, then `lotId`); for a card source that can
  produce several card legs (one per payment intent of that card), all card.
  A PayNow withdrawal has exactly one PayNow leg.
- **Fee**: per withdrawal, `FeeCalculator.Compute(FeeType.Withdrawal, amount)`.
  Card source: fee comes off the card legs, newest leg first (a leg whose net
  is 0 is `absorbedByFee`). PayNow: off its one leg.
- **No cross-rail failover.** When a card leg definitively fails (refund
  rejected / failed), that leg's gross goes **back to the wallet** on the same
  pieces (Usable), the pieces are marked `card_refund_failed` (so they now show
  under the PayNow source), the leg ends `ReturnedToWallet`, and the user gets
  the "card refund failed, withdraw by PayNow" email (Z7 template variant).
  The automatic "new PayNow leg" failover and the admin `switch-to-paynow`
  action are **removed** for new withdrawals (admin `mark-paid` stays).
- PayNow details (full legal name + PayNow mobile) are collected on the
  customer form for every PayNow withdrawal and shown prefilled (read-only
  except via the existing details edit while Pending) in admin Approve.

### `GET /api/v1/Withdrawal/sources?userId=`

```jsonc
{
  "syncedAt": "…",
  "verified": true,
  "feeSpec": { "percentage": 2.5, "flatAmount": 0, "cap": null },
  "sources": [
    {
      "key": "card:fp_9a…",
      "kind": "card",
      "card": { "brand": "visa", "last4": "4242" },
      "available": 30.0,
      "verified": true,
      "availableUntil": "2027-03-27T09:30:00Z",
    }, // earliest date part of it turns PayNow (too_old); null if n/a
    {
      "key": "paynow",
      "kind": "paynow",
      "available": 26.0,
      "verified": true,
      "reasons": ["paynow_deposit", "too_old"],
    }, // which kinds of money are in it
  ],
}
```

Card sources ordered by their oldest piece; the PayNow row is always present
(`available` may be 0). Sources with `available = 0` other than PayNow are
omitted.

### `POST /api/v1/Withdrawal/quote` (v2 body)

`{ "userId": null, "source": "card:fp_9a…", "amount": 20.0 }` →
the same quote response as before (`cardLegs` all from that card, or
`payNowLeg` only), plus `"source"` echoed. Errors: `400 source_not_found`,
`400 amount_exceeds_available` (`data.available`), `400 amount_below_fee`.

### `POST /api/v1/Withdrawal` (v2 body)

```jsonc
{
  "source": "paynow",
  "amount": 26.0,
  "quoteHash": "…",
  "clientRequestId": "uuid",
  "payNowFullName": "TAN AH KOW",
  "payNowPhone": "+65 9123 4567",
}


// name+phone required iff source = paynow
```

Same rules as before (re-sync, re-quote, `409 quote_changed` with the fresh
quote, idempotency by `clientRequestId` with fingerprint = source + amount +
normalised name/phone, `wallet_busy`, flag check first). A body with `picks`
is no longer accepted for new withdrawals (`400 use_sources`).
`WithdrawalRes.principal` gains `source` (`key`, `kind`, `card?`).

### Unchanged

Pieces endpoint (kept for admin/debug), sync + `verified`, the 60 s cache,
quote hash, approve (`expectedLegs`, per-leg beneficiary, executable-only
verification, admin only), webhooks-as-poke, per-leg receipts, cancel, details
freeze rule, problem JSON, all invariants.

---

## Concepts

- **Piece** (`WalletLot`): one deposit's money, tagged by source:
  `Card`, `PayNow`, `AdminCredit`, `Promo`, `Unknown`. Spending is FIFO; booking
  refunds restore the same pieces. See Domain/Wallet/Lots.
- **Rail**: where a piece's money goes on withdrawal.
  - `Card` — refunded to the card that paid it (Airwallex refund on that
    payment intent). Statement shows "AIRWALLEX".
  - `PayNow` — paid by Airwallex transfer to the user's PayNow mobile number.
  - `None` — not withdrawable.
- A piece's **available** money (its `Usable` container) splits into
  `cardAmount` (card rail) + `payNowAmount` (PayNow rail) + `blockedAmount`
  (not withdrawable). Exactly one of the reasons below explains each non-card part.

### Rail rules (server-side, per piece)

| Piece source  | Rail                                                                                                                                                                                                                                                                    |
| ------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Card`        | Card for `min(available, refundRoom)`; the rest PayNow (`no_refund_room`). Whole piece PayNow if `age >= CardRefundMaxAgeDays - CardRefundSafetyDays` (`too_old`, defaults 180 − 3) or a card leg on this intent has definitively failed before (`card_refund_failed`). |
| `PayNow`      | PayNow (`paynow_deposit`)                                                                                                                                                                                                                                               |
| `AdminCredit` | PayNow (`admin_credit`)                                                                                                                                                                                                                                                 |
| `Unknown`     | PayNow (`unknown_source`)                                                                                                                                                                                                                                               |
| `Promo`       | None (`promo`) — never withdrawable                                                                                                                                                                                                                                     |

`refundRoom` = intent captured amount − refunds already on that intent
(Airwallex's own refund list + active zinc fragments), as today's
`RefundPool`, but per intent, never pooled.

If withdrawal settings `PayNowMode = Disabled`, every PayNow-rail part becomes
blocked with reason `paynow_disabled`. `FallbackOnly` has no meaning in this
flow and behaves as `Enabled`. `CardRefundEnabled = false` moves card parts to
PayNow with reason `card_refund_disabled`.

### Fee

`fee = FeeCalculator.Compute(FeeType.Withdrawal, totalGross)` (unchanged:
flat + %, half-even to cents, capped). It is allocated:

1. off the PayNow leg first;
2. the remainder off card legs, **newest piece first** (by piece `createdAt`
   desc, then `lotId`);
3. a leg whose net becomes 0 gets `absorbedByFee: true` and is never executed.

### Sync and `verified`

Pieces, quote, create and approve run the **per-user Airwallex sync**
(the Z2 `AirwallexPaymentSyncSource`, GET only) to refresh payment status and
refund room. Result cached 60 s per user. If Airwallex fails or times out
(`SyncTimeoutSeconds`, default 5), the last-known data is used and
`verified = false`. Unverified quotes may be created; **Approve refuses** until
a fresh sync verifies every leg (admin can press Re-sync).

---

## Customer endpoints

All require the signed-in user; admins may pass `userId` to act for a user.

### `GET /api/v1/Withdrawal/pieces?userId=`

```jsonc
{
  "syncedAt": "2026-12-18T03:12:44Z",
  "verified": true,
  "feeSpec": { "percentage": 2.5, "flatAmount": 0, "cap": null },
  "totals": { "available": 61.0, "card": 30.0, "payNow": 26.0, "blocked": 5.0 },
  "pieces": [
    {
      "id": "8c0a…", // lotId
      "source": "Card", // Card | PayNow | AdminCredit | Promo | Unknown
      "createdAt": "2026-10-01T09:30:00Z",
      "original": 50.0, // deposited amount
      "available": 30.0, // Usable now
      "cardAmount": 30.0,
      "payNowAmount": 0,
      "blockedAmount": 0,
      "payNowReason": null, // see reasons below; set when payNowAmount > 0
      "blockedReason": null, // promo | paynow_disabled ; set when blockedAmount > 0
      "card": { "brand": "visa", "last4": "4242" }, // null unless source Card
      "cardRailUntil": "2027-03-27T09:30:00Z", // after this the card part turns PayNow; null if n/a
      "verified": true,
    },
  ],
}
```

`payNowReason`: `paynow_deposit | admin_credit | unknown_source | too_old |
no_refund_room | card_refund_failed | card_refund_disabled`.

Pieces with `available = 0` are omitted. Order: `createdAt` ascending.

### `POST /api/v1/Withdrawal/quote`

Request:

```jsonc
{
  "userId": null,
  "picks": [
    { "lotId": "8c0a…", "amount": 20.0 },
    { "lotId": "1f3e…", "amount": 26.0 },
  ],
}
```

Within one pick the card part is used first, then the PayNow part.

Response `200`:

```jsonc
{
  "quoteHash": "b64url-sha256…",
  "expiresAt": "2026-12-18T03:22:44Z", // 10 minutes
  "syncedAt": "2026-12-18T03:12:44Z",
  "verified": true,
  "feeSpec": { "percentage": 2.5, "flatAmount": 0, "cap": null },
  "cardLegs": [
    {
      "lotId": "8c0a…",
      "card": { "brand": "visa", "last4": "4242" },
      "pieceCreatedAt": "2026-10-01T09:30:00Z",
      "gross": 20.0,
      "fee": 0,
      "net": 20.0,
      "absorbedByFee": false,
      "verified": true,
    },
  ],
  "payNowLeg": {
    // null when no PayNow part
    "gross": 26.0,
    "fee": 1.15,
    "net": 24.85,
    "absorbedByFee": false,
    "parts": [{ "lotId": "1f3e…", "amount": 26.0, "reason": "paynow_deposit" }],
  },
  "totalGross": 46.0,
  "totalFee": 1.15,
  "totalNet": 44.85,
  "needsPayNowDetails": true, // true iff payNowLeg exists and is not absorbedByFee
}
```

### `POST /api/v1/Withdrawal` (new shape)

```jsonc
{ "picks": [ … same as quote … ], "quoteHash": "…", "payNowFullName": "TAN AH KOW", "payNowPhone": "+65 9123 4567" }
```

- Re-syncs and re-quotes the original picks. If they can no longer be quoted
  (amount above available, piece blocked or gone) → the documented 400
  (`amount_exceeds_available` / `piece_not_withdrawable` / `piece_not_found`);
  picks are never shrunk silently and nothing is reserved; the client reloads
  pieces. If they still quote but the hash differs or expired → `409 quote_changed` with the
  fresh quote in `quote`.
- `payNowFullName` (2–140 chars after trim, the legal name registered on
  PayNow) and `payNowPhone` are **required iff** `needsPayNowDetails`.
  Phone accepts `+6591234567`, `91234567`, `+65 9123 4567`, `+65-91234567`;
  must be an SG mobile (`[89]\d{7}`); stored as `+65-91234567` (the only form
  Airwallex accepts).
- Moves exactly the picked slices to WithdrawReserve in one DB transaction.
- `201` → `WithdrawalRes` (below).

The legacy body `{ amount, payNowNumber, method }` keeps working while
`WalletPiecesEnabled = false`; when it is `true` the legacy body returns
`400 withdrawal_flow_upgraded`.

### Create idempotency

`POST /api/v1/Withdrawal` accepts `clientRequestId` (client-generated UUID,
required from argon). Unique per wallet. Same key + same picks → `200` with the
original withdrawal (no second reserve); same key + different body →
`409 idempotency_conflict` with the original id in `data.withdrawalId`.
"Same body" = canonical picks + normalised PayNow name/phone (quoteHash is NOT
part of it, so a retry with a refreshed quote replays). The flag is checked
first: while `WalletPiecesEnabled = false` every create (replays included)
returns `pieces_not_enabled`. `principal.clientRequestId` echoes the key.

### `PUT /api/v1/Withdrawal/{id}/paynow-details`

`{ "payNowFullName": "…", "payNowPhone": "…" }` — allowed while the withdrawal
is `Pending`, or `RequireManualIntervention` with reason
`paynow_details_required` (a card leg switched to PayNow and no details exist).
Returns `WithdrawalRes`.

### Cancel

Unchanged (`POST /api/v1/Withdrawal/{id}/cancel`, Pending only); returns `WithdrawalRes`. The reserved
slices return to the **same pieces**.

---

## Admin endpoints

### `POST /api/v1/Withdrawal/{id}/approve`

Admin only for `flow: Pieces` (the tin machine token is refused, 403); legacy
keeps admin-or-tin. Sync for approve covers only the intents behind executable
card legs, 4 at a time, each with its own timeout; a per-intent fact fetched
within the last 60 s counts as verified, and refreshing one intent never
invalidates another. `sync_unverified` lists the legs still unverified.

Body `{ "payeeName": null }` (optional override of `payNowFullName`, as today).
Executes legs that are still `Pending` (new attempt), and re-drives legs that
are `Processing` with no gateway confirmation (no transfer/refund id) using the
SAME attempt, request id and payload, only within 6 days of that attempt
(Airwallex dedups request ids for 7 days); every other unknown is left to
reconcile/manual. Allowed when the withdrawal is
`Pending`, or `Processing`/`RequireManualIntervention` with at least one
Pending non-absorbed leg (e.g. the new PayNow leg after failover; nothing pays
automatically). Runs a fresh sync, then:

- refuses `409 sync_unverified` if any EXECUTABLE leg is unverified;
- refuses `409 leg_rail_changed` if a Pending card leg no longer qualifies for
  the card rail (age, refund room, card rail disabled); the leg shows
  `railChanged: true` + reason and the admin may switch it to PayNow;
- each card leg → exactly one refund fragment on that leg's payment intent
  (request id `{withdrawalId}-L{legNo}-{attempt}`; `legNo` 1..n is assigned at
  create, failover legs take the next number; legacy rows keep their old
  format; Airwallex request ids are max 64 chars);
- the PayNow leg → the existing PayNow transfer rail from #87 (request id
  `{withdrawalId}-L{legNo}-{attempt}`, reason `business_expenses`, the reference format already used by #87,
  with the PayNow leg amounts), receipt PDF on PAID. The existing
  withdrawal-completed email from #87 is extended by Z7.

Idempotent: a re-click while anything is in flight changes nothing.

Body: `{ expectedLegs: [{ legId, status, gross, net, payNow?: { fullName, phone } }] }`
= exactly the legs with `executable: true` that argon displayed, each PayNow
leg with the beneficiary argon showed for THAT leg (`leg.payNow`, phone
`+65-XXXXXXXX`). Absorbed/Completed/Switched siblings are not sent and not
compared. `expectedLegs` is REQUIRED for `flow: Pieces` (missing or
null → `409 legs_changed`); legacy approve is unchanged. Any mismatch with the server's executable set → `409 legs_changed`;
a PayNow beneficiary mismatch → `409 beneficiary_changed`. Checked atomically
with the claim; nothing executes on mismatch. For `flow: Pieces` there is NO
`payeeName` override on approve (400 if sent): the admin corrects names via
`PUT paynow-details` first, which is fenced by the freeze rule.

### `POST /api/v1/Withdrawal/{id}/sync`

Re-syncs now (bypasses the 60 s cache). Returns `WithdrawalRes`.

### `POST /api/v1/Withdrawal/{id}/legs/{legId}/switch-to-paynow`

Only for a card leg whose refund **definitively** failed, or a Pending card
leg with `railChanged: true`. If the PayNow leg
is still `Pending` (no transfer created yet), the slices merge into it
(no new fee). Otherwise (no PayNow leg, or it is Processing/Completed/Failed)
a **new** PayNow leg is created for exactly those slices, fee 0. A submitted
transfer is never changed. A withdrawal has at most one PayNow leg at create;
failover can add more. Every PayNow leg uses request id
`{withdrawalId}-L{legNo}-{attempt}` and gets its own receipt. If the withdrawal has no PayNow
details → withdrawal goes `RequireManualIntervention` with reason
`paynow_details_required` and the customer is emailed to add them.

### `POST /api/v1/Withdrawal/{id}/legs/{legId}/mark-paid`

Multipart with a receipt file (as today's manual complete). Only for a leg that
definitively failed (card) or a PayNow leg whose transfer definitively failed;
the admin paid by hand.

### Existing admin tools (unchanged routes)

- `GET /api/v1/admin/wallets/{walletId}/pieces` — per-user piece ledger with
  movements.
- `POST /api/v1/admin/wallet-pieces/backfill`, `/verify`.

---

## `WithdrawalRes` additions

```jsonc
{
  "principal": { …existing…,
    "flow": "Pieces",                    // Legacy | Pieces
    "quoteHash": "…",
    "syncedAt": "…", "verified": true,
    "syncDiff": [ { "lotId": "…", "field": "refundRoom", "before": 30.0, "after": 25.0 } ],   // admin only, else null
    "payNowFullName": "TAN AH KOW",
    "payNowPhone": "+65-91234567",       // own withdrawal: full; in emails: masked +65-****4567
    "manualReason": null                 // paynow_details_required | payout_unknown | … when RequireManualIntervention
  },
  "legs": [
    {
      "id": "…",
      "rail": "Card",                    // Card | PayNow
      "status": "Pending",               // Pending | Processing | Completed | Failed | SwitchedToPayNow | Cancelled | Skipped
      "absorbedByFee": false,
      "gross": 20.00, "fee": 0, "net": 20.00,
      "verified": true,
      "card": { "brand": "visa", "last4": "4242" },   // card legs only
      "slices": [ { "lotId": "…", "amount": 20.00, "source": "Card", "pieceCreatedAt": "…" } ],
      "refund": { …WithdrawalRefundRes… },             // CARD legs only, once created, else null
      "payout": { …WithdrawalPayoutRes… },             // PAYNOW legs only, once created, else null (lastError admin-only)
      "receipt": null,                  // PayNow legs: {key, url} once PAID; principal.payoutReceipt is null for Pieces
      "payNow": null,                // PayNow legs: { fullName, phone } effective beneficiary (frozen at transfer creation; else current stored details)
      "executable": true,            // approve would execute this leg now (Pending non-absorbed, or Processing + unconfirmed + inside redrive window)
      "redrivableUntil": null,       // Processing+unconfirmed legs: end of the 6-day same-attempt re-drive window; past it reconcile/manual only, and it does not block other legs
      "postSettlementFailure": false, // both rails
      "definitivelyFailed": false,     // THE failure signal for both rails (server-computed); false once the leg is Completed (incl. mark-paid)
      "railChanged": false, "railChangedReason": null,   // too_old | no_refund_room | card_refund_disabled | card_refund_failed
      "completedAt": null
    }
  ],
  …existing fields (user, wallet, refunds)…
}
```

Legacy withdrawals keep `flow: "Legacy"` and `legs: []`. For `flow: "Pieces"`
the existing `record` is filled as: `amount` = totalGross, `method` =
`"Pieces"`, `payNowNumber` = `payNowPhone` or null.

Create is customer-only (no `userId`).

## Problem codes (HTTP 4xx `code`)

Errors use zinc's EXISTING problem JSON unchanged: the code is the last path
segment of the problem `type` URL (clients match the `type` suffix, as argon
does for `payee_name_required`), and domain fields sit under `data`.
`quote_changed` carries the fresh quote at `data.quote`. No top-level
special cases.

| code                       | status | when                                                                                                                          |
| -------------------------- | ------ | ----------------------------------------------------------------------------------------------------------------------------- |
| `piece_not_found`          | 404    | a pick's lotId is not this user's piece                                                                                       |
| `piece_not_withdrawable`   | 400    | the pick hits a blocked part (promo, paynow_disabled)                                                                         |
| `amount_invalid`           | 400    | ≤ 0, more than 2 dp, or duplicate lotId in picks                                                                              |
| `amount_exceeds_available` | 400    | pick > piece available (detail names the lotId)                                                                               |
| `amount_below_fee`         | 400    | quote/create where the fee would consume everything (totalNet ≤ 0); such a withdrawal is never created                        |
| `legs_changed`             | 409    | approve with `expectedLegs` that no longer match                                                                              |
| `beneficiary_changed`      | 409    | approve where a PayNow entry of `expectedLegs` (`payNow`) no longer matches that leg's beneficiary                            |
| `idempotency_conflict`     | 409    | create with a reused `clientRequestId` and a different body                                                                   |
| `wallet_busy`              | 409    | the wallet kept changing through 3 rolled-back serialization retries; nothing changed, reload and retry (not a pieces fault)  |
| `quote_changed`            | 409    | create: hash mismatch or expired; body has `quote`                                                                            |
| `paynow_details_required`  | 400    | PayNow part present but name/phone missing                                                                                    |
| `paynow_phone_invalid`     | 400    | phone not an SG mobile                                                                                                        |
| `payee_name_invalid`       | 400    | name length/characters                                                                                                        |
| `withdrawal_flow_upgraded` | 400    | legacy create body while pieces are on                                                                                        |
| `sync_unverified`          | 409    | approve while a leg is unverified                                                                                             |
| `pieces_not_enabled`       | 400    | pieces/quote/new create while `WalletPiecesEnabled = false` (argon then shows the legacy form; also on 404)                   |
| `leg_not_failed`           | 409    | switch/mark-paid on a leg not definitively failed                                                                             |
| `leg_rail_changed`         | 409    | approve while a Pending card leg no longer qualifies for the card rail (switch-to-paynow is allowed for it)                   |
| `pieces_unavailable`       | 409    | the wallet's pieces are broken or do not match the wallet; withdrawals by pieces are blocked for it until an admin repairs it |

## Emails (Z7)

- **withdrawal-completed**: one line per completed card leg
  ("Visa •••• 4242 — SGD 20.00 — shows on your statement as AIRWALLEX; if this
  card was cancelled, the bank still credits the account it belonged to"), the
  PayNow line ("PayNow to TAN AH KOW, +65-\*\*\*\*4567 — SGD 24.85"), fee, total;
  PayNow receipt PDF attached. Sent once when every non-absorbed leg is final.
- **withdrawal-paynow-details-required**: a card refund could not go through;
  add PayNow details in the app.
- **withdrawal-cancelled-upgrade** (one-off, cut-over): "we've upgraded
  withdrawals; your request was cancelled and the money is back in your
  wallet; please request again — you can now choose where each part goes".
- Respect the user's email opt-out like the existing templates, EXCEPT
  `withdrawal-cancelled-upgrade`: a transactional notice about a cancellation
  of the user's own money that they did not request, sent regardless.

## Invariants clients may rely on

- Leg completeness: `Σ gross(legs not SwitchedToPayNow) + Σ fee(SwitchedToPayNow legs) == record.amount` (= totalGross). A replacement PayNow leg has gross = the switched leg's net, fee 0.
- `definitivelyFailed` is false whenever a leg is `Completed`.
- Card-leg mark-paid is allowed when `definitivelyFailed` is true (a refund id may be absent if the refund create was definitively refused); the server re-validates.
- PayNow details can no longer be changed once any PayNow leg of the withdrawal has a payout attempt (attempt > 0 / payout record) or is Processing/Completed/Failed;
  unattempted Skipped (fee-absorbed) and Cancelled legs do not freeze them.
