# Withdrawal / deposit input limits and abuse bounds

Findings #10, #12, #16 of the BunnyBooker withdrawal abuse review (2026-12-18).

## Minimum withdrawal (#10) — `Withdrawal:MinWithdrawalAmount`, default `1.00` (SGD)

Applies to **every** withdrawal create path, as the withdrawal's total gross:

- legacy PayNow and CardRefund (`POST /Withdrawal/{userId}`, `POST /Withdrawal` without a source)
- single-source (`POST /Withdrawal/quote` and `POST /Withdrawal` with `source` + `amount`)
- picks (the total of the picks, not each pick, so one withdrawal cannot be sliced under it)

Below it: `400`, problem code `amount_below_minimum` (message `The minimum withdrawal is S$1.00.`). The check runs
before anything is reserved and before the quote hash is looked at. The minimum gates **new** requests only:
a pending row that was already reserved below it can still be approved / rejected.

**Exception: the whole remaining balance.** So nobody's money is stranded under the minimum, an amount equal to the
WHOLE remaining balance of what the withdrawal draws on is allowed even below the minimum (a partial amount below it is
still refused, so splitting stays impossible: 12.00 can never become 100 x 0.12, but once withdrawn down to a 0.12
leftover, that last 0.12 goes out once). "Whole" per path:

- single-source: the amount equals the source's full withdrawable amount (what the quote offers for that source)
- picks: the total equals everything withdrawable in the wallet (every card + PayNow amount)
- legacy PayNow / CardRefund: the amount equals the wallet's whole usable balance (CardRefund must still fit the refundable pool)

Range `0.01`–`1000`; change it in the `Withdrawal` settings section.

## Strict amounts (#16)

One guard, `WithdrawalSources.CheckAmount(amount, minimum, available)`, shared by pieces and legacy:
`amount_invalid` for `<= 0` or more than 2 decimals, `amount_exceeds_available` above `WithdrawalQuoter.MaxPick`
(99,999,999.99), `amount_below_minimum` below the minimum unless the amount is exactly `available` (the whole remaining balance). Legacy **approve** and **manual complete** re-check the
*stored* amount (whole positive cents, not oversized) and refuse a historic odd row with `amount_invalid` instead of
sending it to the gateway; the admin rejects such a row, which releases the exact reserve. The minimum is not re-applied there.

## Deposit intents bound to the caller (#12)

`POST /Payment/{walletId}?userId=` now requires `userId` == the JWT subject (`403` otherwise, a missing `userId` can
no longer skip the owner filter) and the wallet must belong to that user. There is **no admin delegation**: the UI
only tops up the caller's own wallet. If staff ever need to open an intent for a customer, add an explicit admin
route rather than relaxing this one.

## Abuse bounds (#12) — `CustomerLimits`

| Setting | Default | Meaning |
|---|---|---|
| `CreateRequestsPerMinute` | 10 | per account: payment intent create, withdrawal create (legacy + pieces) |
| `ReadRequestsPerMinute` | 60 | per account: `quote`, `pieces`, `sources`, `refundable` (each may sync the gateway) |
| `MaxOutstandingPaymentIntents` | 10 | unpaid intents a wallet may hold inside the window; checked before the gateway is called |
| `OutstandingPaymentIntentWindowHours` | 1 | older unpaid intents stop counting (paid / cancelled never count). Kept short on purpose: the deposit page creates a NEW intent on every submit and an abandoned or declined intent stays unpaid forever, so a long window would lock honest customers out |

Requests over the rate limit get `429` + `Retry-After` and `{ "code": "rate_limited" }`. Too many unpaid intents get
`429` with problem `too_many_outstanding_payments`. The request limiter is ASP.NET's fixed-window limiter keyed on the
JWT subject and is **per pod** (in memory): with N replicas an account can send up to N times the figure, still bounded.
The outstanding-intent cap is a soft DB check (concurrent creates can overshoot it, bounded by the create rate limit).
Admin/tin endpoints (approve, reconcile, sync, mark-paid, …) are not rate limited. The ingress / WAF stays the outer wall.
