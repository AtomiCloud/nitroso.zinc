# Admin withdrawals list (one call)

`GET api/v1/admin/withdrawals/list` (policy `OnlyAdmin`, rate limit `Read`). The admin list page reads this ONCE per page
instead of one withdrawal read per row.

Query: the filters of `GET Withdrawal` (`id`, `userId`, `completerId`, `min`, `max`, `status`, `before`, `after`,
`limit` <= 100 (default 20), `skip`) plus `inProgress=true` (Pending + Processing + RequireManualIntervention, replaces
`status`) and `q` (free text, case-insensitive: withdrawal id, PayNow number, payout confirmation, amount, the customer's
username; at most 100 characters, `%` and `_` are literal). A part of an id needs 4+ hex characters, and 6+ when the text is only digits (so an amount or a year like `1234` does not pull in ids by accident).

Order: Pending first and oldest first (the queue to work through), then everything else newest first.

Answer: `{ total, limit, skip, rows[] }`. A row:

| field                  |                                                                                                                                                                                                                                                                                                                                                                         |
| ---------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `principal`            | the shape `GET Withdrawal` returns per row (payout diagnostics included), but the list does not run the image enricher: `complete.receipt` is the raw storage key and `payoutReceipt.url` is null                                                                                                                                                                       |
| `user`                 | `{ id, username }`, never the email                                                                                                                                                                                                                                                                                                                                     |
| `walletId`             |                                                                                                                                                                                                                                                                                                                                                                         |
| `amount`, `fee`, `net` | new style: the sum of the legs; old style: the payout fee once approved, else `null`                                                                                                                                                                                                                                                                                    |
| `legs[]`               | new style: every leg, same shape as `GET Withdrawal/{id}` (card brand/last4, top-up dates on the slices, PayNow payee name + phone)                                                                                                                                                                                                                                     |
| `refunds[]`            | old style: the card refunds already made                                                                                                                                                                                                                                                                                                                                |
| `plannedCards[]`       | old-style back-to-card, Pending: the card payments the refund would go to, **estimated from the database only** (captured, inside `RefundWindowDays`, card payments, minus refunds zinc planned). The exact plan needs the gateway: `GET admin/withdrawals/{id}/card-refund-preview`                                                                                    |
| `deadline`             | `{ at, daysLeft, urgent, closed, windowDays, basis }` or null. `pieces`: oldest top-up of the Pending card legs + `CardRefundMaxAgeDays - CardRefundSafetyDays` (177); a leg with `railChanged` is closed. `legacy`: oldest planned card payment + `RefundWindowDays` (180). `urgent` = closed or under 7 days (judged on the unrounded time); `daysLeft` is rounded up |
| `flags[]`              | `card_window_urgent`, `card_window_closed`                                                                                                                                                                                                                                                                                                                              |

Cost: a fixed 5 SQL commands (count, page + wallet + user, refunds, legs, slices + lots) whatever the page size, plus 2
only when the page holds a Pending old-style card refund (all such wallets together). No gateway call, no per-row log.
50 rows with 2 legs each: about 100 ms to read, map and serialise on a local PostgreSQL 17 (132 KB of JSON).

NOT in this answer: the classic PayNow-card warning ("part of this PayNow payout could be refunded to a card"). It needs
the gateway's refund list (`GET Withdrawal/refundable/{userId}` computes it), so the page reads it on demand for one row.
