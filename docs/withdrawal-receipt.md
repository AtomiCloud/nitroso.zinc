# Withdrawal receipt (PDF)

One PDF per **final** withdrawal, covering **all** of its legs. Old-style (classic) and new-style (pieces)
withdrawals alike. The older per-transfer PayNow payout receipt (stored PDF, signed URL, attached to the
"Withdrawal completed" email) is unchanged.

## Endpoint

`GET /api/v1/Withdrawal/{id}/receipt` (also under `/api/v1/withdrawals/{id}/receipt`) answers
`application/pdf`, `Content-Disposition: attachment; filename="withdrawal-receipt-{id}.pdf"`, `Cache-Control: no-store`.

| Caller | Result |
| --- | --- |
| the withdrawal's owner | 200 |
| staff (`admin` or `owner` role) | 200 for any withdrawal |
| any other customer, the tin machine token, a token with no user id | **404** (never 403: the id must not leak) |
| unknown id | 404 |
| withdrawal still open (Pending / Processing / RequireManualIntervention, or a leg still in flight) | 409 `receipt_not_final` |
| nothing to receipt: rejected/cancelled with no money back from a refused card, a payout that failed after settlement | 409 `receipt_not_available` |

The 409 body is the usual `withdrawal_pieces` problem (`code`, `message`).

## Rendered on demand

Nothing is stored. Every download renders from the current rows, so an ARN the card network publishes after the
refund settled appears on the next download (a settled refund without an ARN reads `Bank reference (ARN): pending`). The receipt
number is stable: `WR-{completion day, SGT}-{first 12 hex of the withdrawal id}`.

## What it shows

* Header: issuer, receipt number, completed / returned date, requested date, withdrawal id.
* One block per leg:
  * **card refund**: `Visa •••• 4242` (a Google Pay payment reads `Mastercard via Google Pay` and never shows the
    device token's last 4, same rule as the customer page and the emails). KNOWN GAP: Apple Pay is stored as Method
    `card` (PaymentMethods.Normalise), so zinc cannot tell it from a plain card and an Apple Pay payment prints the
    device token's last 4 like a card does, here and everywhere else in the app. Amount, refund settled date,
    **`Bank reference (ARN)`**, Airwallex refund id;
  * **PayNow payout**: masked payee (`Jane A. T.`), mobile `•••• 4567`, amount, paid date, Airwallex transfer id, request id, bank reference;
    a payout made by hand says "Sent by our team" and invents no transfer id;
  * **returned to wallet**: a card refund the card refused (classic: Rejected / Cancelled withdrawal with every refund failed;
    pieces: leg `ReturnedToWallet`), amount back in the wallet, the date, and any part kept as fee.
* Money lines are the ledger's: fee = the stored final fee (or the classic payout fee; a classic row with no recorded fee says "not recorded"), paid = the paid legs, returned = requested - fee - paid. A fee that was no longer due after a leg was refused is its own line ("Withdrawal fee returned"); a rejected / cancelled withdrawal shows every unsent leg as "Not sent". A receipt whose parts cannot add up to the request is refused (409 receipt_not_available).
* A payment an admin made by hand reads "Refund processed by our team" / "Paid by hand": never a card refund, and a failed transfer id on the row is never printed as the payment. Card refunds the refund reconciliation attached (`-recon-`) read as card refunds with their ARN.
* Summary: amount withdrawn, fee, returned to the wallet, total paid out. Status pill `COMPLETED`, `PARTLY RETURNED` or `RETURNED TO WALLET`.
* Notes (card statement text, PayNow, returned money).

Customer data stays inside the PDF the customer owns. Nothing about the card, payee or phone goes to a log or an audit row
(the service logs the withdrawal id only).

## Follow-up (not in this PR): attach it to the "Withdrawal completed" email

Another builder changes `WithdrawalEmailService` / `WithdrawalCompletedEmail` / the claim repositories, so this PR leaves them alone.
After that PR merges, attaching the receipt takes:

1. Inject `IWithdrawalReceiptPdf` (singleton) and `IReceiptCardReader` (scoped) where the completed email is sent, or call
   `IWithdrawalReceiptService.Get(id, null)` and use `WithdrawalReceiptFile.Pdf` / `.FileName` (it re-reads the withdrawal, so call it AFTER the completion is committed).
2. Add one `SmtpAttachment(file.FileName, "application/pdf", file.Pdf)` to the message, next to the existing per-PayNow-leg PDFs
   (or instead of them: this one lists every PayNow leg already). Keep the attachment optional: a failed render must not fail the
   send (log the withdrawal id, send without it), and the once-only email claim must not depend on it.
3. A classic card refund completes with the ARN usually still empty (published later). The email PDF will say "Bank reference (ARN): pending";
   the customer page link gives the fresh one. Say so in the email copy ("Your receipt is attached; the ARN is added to it once your bank's network publishes it").
4. Same opt-out rule as the email itself; this PR sends nothing and contacts nobody.
5. Tests: the attached bytes are a PDF whose extracted text holds the leg lines (see `WithdrawalReceiptPdfTests` for the `PdfPig` helper).
