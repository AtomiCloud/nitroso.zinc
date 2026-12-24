# Partner invoice: the rules from December 2026

Two sets of rules exist, by the invoice's month (Singapore time). A terminated ticket was bought and
delivered, then given up by the rider.

|                                      | Until November 2026                | From December 2026                                   |
| ------------------------------------ | ---------------------------------- | ---------------------------------------------------- |
| Fares of delivered tickets           | tickets x the month's average fare | each ticket's recorded fare, added up                |
| Kept from the rider                  | half of the price                  | price minus what the wallet ledger says was refunded |
| Lost to KTMB                         | half of the month's fare           | recorded fare minus recorded KTMB refund             |
| Boost fees kept                      | typed by hand                      | added up from the terminated bookings                |
| Card fee on money kept               | not charged                        | charged, on its own line                             |
| Ticket already in an earlier invoice | counted again                      | that month's profit is taken back                    |
| Ringgit rate on the profit pages     | typed by an admin                  | the month's KTMB top-ups, as on the invoice          |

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
- No completion row linked to the booking (older rows carry no booking id): an unlinked row of the same
  wallet and price in the day after the ticket was bought. One row serves one ticket, and a ticket still held
  keeps its own (`InvoiceCompletionMatch`).
- Still none (an admin completed it without collecting, which writes no row), or rows in two different months
  and nothing to say which is right: counted as terminated, but not taken back, because the month it was
  delivered in is unknown. The document prints how many. If such a ticket ends after December, remaking
  December's invoice does not count it.

The month's own fare is the owner's override (`KtmbCosts`), else the average recorded one. From December it
prices only tickets with no recorded fare.

A month with no top-up of its own has no rate, so its invoice is refused with a 400. The gathered figures still
show. Top-ups sent with a request are ignored.

A take-back reads today's records too. A fare recorded only after the earlier invoice was made is taken back as
recorded, not as that invoice estimated it.

An earlier month that has a ticket to take back but no top-up, or no usable fare, is refused with a 400 that
names what is missing.

## The ringgit rate (December 2026 on)

One rate for the invoice and every profit page: SGD paid / RM received over the month's KTMB top-ups
(`KtmbMonthRates`). Until a month's first top-up lands, the profit pages use the latest earlier month that has
one; `ktmbRate.measuredIn` in the P&L answer names that month. The typed rates (`KtmbFxRates`) still price
tickets completed before December.

## Against the P&L page

From December both add up the same records, at the same rate, and round each total once, so every line both
show is the same number to the cent (`InvoiceFromRecordsLiveTests`, also with odd fares, missing fares and fares
in SGD). What is left between the bottom lines, all intended:

- Taken back: the invoice takes an earlier month's profit back in the month the ticket ended; the P&L lowers the
  earlier month itself. So once a December ticket ends in January, the P&L's December counts one ticket less
  and the invoice's December does not.
- Payout fees (what the gateway charges us per transfer or refund): the P&L takes them off, the invoice does not.
- Typed lines: promotional credits and hand-made transfers between the operating account and wallets are on the
  invoice only.
- Infrastructure: the P&L charges by the day, so a running month shows a part of it. Equal once the month is
  over, unless the setting changed inside the month: the invoice takes one amount for the whole month.
- A fare that was never recorded is priced at the month's average, and that average can move on the P&L once a
  December ticket ends in January.
- Cents: the invoice adds up lines already rounded to the cent, the P&L rounds once at the end.

## Where

- `Domain/Invoice/InvoiceActuals.cs`: the rules.
- `App/Modules/Invoices/Data/InvoiceInputRepository.cs`: the records.
- `Domain/Booking/KtmbMonthRate.cs`, `App/Modules/Bookings/Data/KtmbMonthRateReader.cs`: the shared rate and fares.
- `InvoiceController.WithActuals`: puts them on every invoice. Figures a client sends for these lines are ignored.
