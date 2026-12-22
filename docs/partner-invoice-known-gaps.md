# Partner invoices: known gaps

The figures zinc gathers for a partner invoice come from one query,
`InvoiceInputRepository.Gather` (`GET api/v1/Invoice/inputs?Month=MM-yyyy`, one
Singapore calendar month). argon's `/partners/invoices` page shows them as
"Gathered automatically" and feeds them to the invoice engine. This file lists
the months where a gathered figure is known to be wrong, why, and what was
decided, so nobody has to rediscover it from the numbers.

## Gross deposits are low for Jun–Dec 2026 and two earlier months (137 card top-ups)

**Decision: leave it.** Owner ruling `!A344`, 22 Dec 2026. The rows are not
repaired and the query is not changed. This section is the record of that.

### What happened

137 card top-ups were paid at Airwallex and credited to wallets, so the money is
in the ledger. Afterwards an out-of-order webhook wrote each payment's stored
state backwards: `Status` to `REQUIRES_PAYMENT_METHOD` or
`REQUIRES_CUSTOMER_ACTION`, and `CapturedAmount` to `0`. zinc #83 (merged
17 Dec 2026) stops a captured payment from regressing; the newest of the 137 is
dated before that.

### Why the invoice query misses them

The first arm of the query sums `Payments."CapturedAmount"` into `Deposits`,
reported as `GrossDeposits`. It counts only `Status = 'SUCCEEDED'`, so the 137
are left out. Removing that filter would change nothing, because their
`CapturedAmount` is `0`. The amount that really reached each wallet is its
`TransactionType.Deposit` ledger row.

### How much, per month

Months are by `Payments."CreatedAt"` in Singapore time, the same bucketing the
query uses.

| SGT month | Top-ups | Missing (S$) | Gathered gross deposits (S$) | Fee rate high by |
| --------- | ------: | -----------: | ---------------------------: | ---------------: |
| 2026-06   |       2 |        80.00 |                    52,342.00 |            0.15% |
| 2026-07   |      11 |       215.00 |                    79,504.00 |            0.27% |
| 2026-08   |       8 |       130.00 |                    67,271.50 |            0.19% |
| 2026-09   |       8 |       148.00 |                    66,574.66 |            0.22% |
| 2026-10   |      27 |       738.00 |                    67,678.33 |            1.09% |
| 2026-11   |      49 |     1,116.00 |                    73,952.30 |            1.51% |
| 2026-12   |      30 |       762.00 |                    78,409.10 |            0.97% |
| 2024-06   |       1 |        24.00 |                 not measured |     not measured |
| 2025-11   |       1 |        10.00 |                 not measured |     not measured |
| **Total** | **137** | **3,223.00** |                              |                  |

The gathered figures were read on 22 Dec 2026. 2026-12 was still open then, so
its two right-hand cells move until the month closes.

### What it affects

- **Low:** `GrossDeposits`, the invoice's money-in figure.
- **Slightly high:** the processing-fee rate. `InvoiceCalculator.Compute`
  divides the month's payment fees by `GrossDeposits`, so the same fees over a
  smaller base give a rate that is high by missing ÷ gathered, the last column.
  Each route's processing fee and the priority-fee cost come out high by that
  share, and net profit low by the same amount. This applies to any invoice for
  one of these months that is built from gathered inputs. A stored invoice is
  frozen at what it computed when it was issued.
- **Not affected:** KTMB top-ups (`TopupMyr` / `TopupSgd`, and with them the
  RM/SGD funded totals and the FX rate), payment fees, gateway fees, routes and
  withdrawals. They are read from other tables.

The gross deposits figure itself is low by a little less than the last column
(missing ÷ (gathered + missing)): 1.08% for 2026-10 and 1.49% for 2026-11.

### How to list them

**Count.** `GET api/v1/Admin/payments/resync/credited/count` (admin; reads the
database only, nothing at Airwallex). It is
`PaymentRepository.CountCreditedCandidates`: payments that are not `SUCCEEDED`
and have a Deposit ledger row.

**Per month.** Read-only SQL on the zinc database, same result without calling
the API. It sums the Deposit ledger rows, because `CapturedAmount` is `0`:

```sql
-- Paid, credited top-ups whose stored status went backwards, per SGT month.
-- Sums the Deposit ledger rows (TransactionType 5): CapturedAmount is 0 on them.
SELECT to_char(date_trunc('month', p."CreatedAt" AT TIME ZONE 'UTC' + INTERVAL '8 hours'), 'YYYY-MM') AS sgt_month,
       count(DISTINCT p."Id") AS topups,
       sum(t."Amount") AS missing_sgd
FROM "Payments" p
JOIN "Transactions" t ON t."PaymentId" = p."Id" AND t."TransactionType" = 5
WHERE upper(p."Status") <> 'SUCCEEDED'
GROUP BY 1
ORDER BY 1;
```

**One by one.** The admin resync in report-only mode: `POST
api/v1/Admin/payments/resync` with `{"scope":"credited","dryRun":true}`. It
reads each payment at Airwallex. Keep `dryRun` true. `false` plus the confirm
token is the repair the owner declined.

### If the decision changes

Applying that resync (`scope: "credited"`, `dryRun: false` plus the confirm
token) is the repair. It sets a row back to `SUCCEEDED` with its captured
amount (`PaymentRepository.RestoreSucceeded`), but only when Airwallex shows
exactly one paid attempt with that amount (`PaymentSync.RestoreEvidence`). A
row that fails that check, or that Airwallex no longer knows, is not written.
It stays in the report with `needsHumanLook` and a reason, so an apply can end
with rows still wrong.

Do not remove a note because the repair was run. Remove it per month, only
when that month has no rows left:

1. Run the resync again in report-only mode and check that no row is listed.
2. Check that `GET api/v1/Admin/payments/resync/credited/count` returns `0`.
   Anything else means at least one row is still unresolved.
3. Run the SQL above. If a month still has rows, keep its note and record how
   they will be followed up.

Then re-gather the month, delete this section, and delete the months from the
table in argon (`src/routes/partners/invoices/known-gaps.ts`), which shows a
note for each month listed here.

## Other caveats

- The same 137 rows lower `Deposits` in two other reports that keep the same
  filter and the same sum: `BookingAnalysisRepository` (the P&L) and
  `PartnerEconomicsRepository`.
- The June, July and August 2026 invoices were built from hand-downloaded
  Airwallex exports that were short. See "FEES vs THE ISSUED INVOICES" in the
  header of `App/Modules/Invoices/Data/InvoiceInputRepository.cs`.
- Booking status changes in place, so a month gathered later will not match an
  invoice issued at the time. See the snapshot warning at the top of
  `Domain/Invoice/InvoiceInput.cs`.
