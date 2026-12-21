#!/usr/bin/env bash
set -euo pipefail

# Require the CI shell's pinned PostgreSQL 17; never silently skip the live tests.
postgres_ctl="$(command -v pg_ctl)"
export ZINC_TEST_POSTGRES_BIN="${postgres_ctl%/pg_ctl}"
test -x "$ZINC_TEST_POSTGRES_BIN/initdb"

# The fixture creates and cleans up its own Unix-socket-only database.
dotnet test UnitTest --filter FullyQualifiedName~TransactionSourcesLiveTests --logger 'console;verbosity=normal'
