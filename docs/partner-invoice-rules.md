# Partner invoice: terminated tickets

A terminated ticket was bought and delivered, then given up by the rider. Two sets of rules exist, by the
invoice's month (Singapore time).

|                                      | Until November 2026      | From December 2026                                   |
| ------------------------------------ | ------------------------ | ---------------------------------------------------- |
| Kept from the rider                  | half of the price        | price minus what the wallet ledger says was refunded |
| Lost to KTMB                         | half of the month's fare | recorded fare minus recorded KTMB refund             |
| Boost fees kept                      | typed by hand            | added up from the terminated bookings                |
| Ticket already in an earlier invoice | counted again            | that month's profit is taken back                    |

Settled months keep the old rules on purpose: they must recompute to what was sent.

## Which tickets a month counts (December 2026 on)

A month counts a ticket by how it stood **when the month ended**. A ticket completed in December and
terminated in January is a delivered ticket in December's invoice. January's invoice takes December's profit
back, at December's fare, exchange rate and card fee, and books what the termination left.

November 2026 was made under the old rules, so its line is the moment its figures were taken (4 Dec 2026,
08:00 SGT). See `InvoiceCutOver`.

## When something was never recorded

It is estimated, counted, and marked on the document. Never treated as zero.

- No KTMB refund: half of the fare.
- No fare: the month's own fare.
- No refund row in the ledger: half of the price.
- No completion row (an admin completed it without collecting): counted, but not taken back, because the
  month it was delivered in is unknown.

## Against the P&L page

Every line both of them show is the same number (`InvoiceFromRecordsLiveTests`). The bottom lines differ by:

- the taken-back line: the P&L lowers the earlier month itself instead;
- the card fee on money kept from terminated tickets: the P&L charges it, the invoice does not;
- the exchange rate: the invoice uses what the month's KTMB top-ups cost, the P&L the rate entered by an admin.

## Where

- `Domain/Invoice/InvoiceActuals.cs`: the rules.
- `App/Modules/Invoices/Data/InvoiceInputRepository.cs`: the records.
- `InvoiceController.WithActuals`: puts them on every invoice. Figures a client sends for these lines are ignored.
