# App API

Microservice written in .NET 8

## Pre-requisite

- [Nix](https://nixos.org/)
- [direnv](https://direnv.net/)
- [Docker](https://www.docker.com/)

## Setup

Initialize the repository

```bash
pls setup
pls setup:dotnet
```

## Development

Start the development environment

```bash
pls start
```

## Wallet pieces

`App:WalletPiecesEnabled` defaults to `false` (environment override:
`Atomi_App__WalletPiecesEnabled=true`). Enable it before an optional bulk backfill.
Each money operation locks its wallet and lazily replays legacy history before
writing its own ledger row. No maintenance window is required. A healthy wallet
then keeps exact funding slices through bookings, priority fees and withdrawals.
Promotional credit funds bookings but cannot fund new withdrawals.

Piece failures or balance mismatches mark `Wallets.PiecesBroken`, log an error and
let the existing money operation continue. Subsequent operations skip pieces for
that wallet. Turning the switch off also stops all live piece writes; turning it
back on detects any resulting drift. A broken wallet needs investigation and
repair before its flag is cleared; the backfill does not rebuild existing pieces.
Concurrent writers may receive PostgreSQL serialization failure `40001` under the
existing RepeatableRead transaction policy and should retry the whole request.

Admin-only diagnostics:

- `GET /api/v1/admin/wallets/{walletId}/pieces?skip=0&limit=100` returns pieces and a
  movement page (`NextMovementSkip`), including the broken flag.
- `POST /api/v1/admin/wallet-pieces/verify` with `{ "skip": 0, "limit": 100 }`
  scans a wallet page and returns mismatches, broken wallets and missing ledger
  movements. Follow `NextSkip` through all pages, including empty result pages.
- The existing `/api/v1/admin/wallet-pieces/backfill` remains dry-run by default.
  Bulk and lazy migration lock and update the same wallet row so they cannot
  create a second set of pieces.

Local provider-backed tests use a disposable PostgreSQL listening only on a Unix
socket. Set `ZINC_TEST_POSTGRES_BIN` to a local PostgreSQL `bin` directory, then run
`dotnet test UnitTest/UnitTest.csproj`. Without that variable, the provider tests
are skipped. These tests do not use application database or gateway credentials.
