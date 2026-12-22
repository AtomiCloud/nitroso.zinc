# Where a withdrawal's money goes (admin view)

Three read-only additions for the admin page. None of them changes what Approve pays.

## 1. Approve audit: `details.legDetail`

`withdrawal.approve` of a pieces withdrawal (`GET admin/audit`, see `admin-audit-trail.md`) has two parallel strings
in `details`, one entry per leg selected for this approval (redrive legs included), in leg order, joined by `;`. They are written before the
gateway is called and do not record the gateway outcome (a leg can still be skipped or refused):

- `legs` (unchanged): `legId:legNo:rail:gross:net:attempt`
- `legDetail`: `legNo|rail|cardBrand|paymentId|topUpAt|gross|fee|net`

```text
1|Card|visa|abcdef01-2345-6789-abcd-ef0123456789|2026-12-19T03:00:00Z|20.00|0.50|19.50;2|PayNow|||2026-12-20T03:00:00Z|20.00|0.50|19.50
```

- Always eight fields; an unknown field is empty. `;` and `|` never occur inside a field.
- `paymentId` is the payment a card leg refunds. `cardBrand` and `paymentId` are always empty on a PayNow leg.
- `topUpAt` is the leg's oldest top-up, ISO 8601 UTC, whole seconds. Money is formatted as in `legs`.
- The card's last4 and the PayNow name / phone are **not** in the trail. Read last4 from the withdrawal's own legs.
- Rows written before this release have no `legDetail`, and neither does a legacy (whole-withdrawal) approve.

## 2. Leg slices: `topUpAmount`

On `GET withdrawals/{id}`, each `legs[].slices[]` has `topUpAmount`: the whole top-up the slice was cut from. It is
null when no payment is behind the slice.

## 3. Card refund preview (old-style back-to-card withdrawals)

`GET /api/v1/admin/withdrawals/{id}/card-refund-preview` (admin only)

Which payments approving a **Pending, legacy, `CardRefund`** withdrawal would refund, before anything is sent. A pieces
withdrawal already lists its legs and has no preview.

```json
{
  "withdrawalId": "uuid",
  "gross": 60.0,
  "fee": 1.5,
  "net": 58.5,
  "fragments": [
    {
      "paymentId": "abcdef01-2345-6789-abcd-ef0123456789",
      "paymentRef": "ABCDEF01",
      "topUpAt": "2026-12-19T03:00:00Z",
      "amount": 58.5,
      "card": { "brand": "visa", "last4": "4242" },
      "via": null
    }
  ]
}
```

- `gross - fee = net`, and the fragments add up to `net`, oldest payment first.
- **Card payments only.** The plan, the pool size and Approve use only card top-ups (card / Google Pay / Apple Pay). A PayNow
  top-up (Airwallex refunds it only within 90 days, to the payer's bank account) and a top-up with no recorded method are
  never planned, so `source` is always `card` in a fresh plan. When the card payments no longer cover the net, the
  answer is the same 409 `insufficient_refundable_pool` below, and the user is steered to PayNow.
- `card` is null when zinc has no card stored for that payment. `via` is `googlepay` / `applepay` for a phone wallet
  payment (the last4 is then the device token's, not the card's).
- **Same code as Approve.** The fee (`ApprovalFee`) and the plan (`PlanCardRefund`) are the methods Approve itself calls.
- **No side effects.** Nothing is written, locked, audited or sent. Like Approve, it asks Airwallex which refunds
  already exist on each of the wallet's payments (read-only GETs, same client), because refunds made by hand on the
  dashboard are only there. So call it **on demand for one withdrawal**, never for every row of a list.
- It is the plan **right now**. Approve plans again, so anything that changes in between (a refund, a dispute, a new
  fee, a payment leaving the refund window) changes the result.

| Status | Problem id                                  | When                                                                                     |
| ------ | ------------------------------------------- | ---------------------------------------------------------------------------------------- |
| 400    | `invalid_withdrawal_operation`              | not Pending, not `CardRefund`, a pieces withdrawal, promotional credit, fee >= amount    |
| 400    | withdrawal pieces problem, `amount_invalid` | the stored amount is not whole positive cents (an odd historic row)                      |
| 404    | `entity_not_found`                          | unknown withdrawal                                                                       |
| 409    | `insufficient_refundable_pool`              | the payments no longer cover the net (`required` / `available`), as Approve would answer |
| 409    | withdrawal pieces problem, `funding_frozen` | an unresolved refund / dispute on the wallet's funding                                   |
| 503    | `refund_gateway_unavailable`                | Airwallex could not list the existing refunds                                            |
