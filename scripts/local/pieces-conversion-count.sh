#!/usr/bin/env bash
# READ-ONLY wallet-pieces conversion count, before vs after a replay change.
# Counts and money totals only (no ids, names or ledger text). Every read is in a READ ONLY
# transaction that is rolled back, on a session opened with default_transaction_read_only=on.
# Point it at a COPY (a Neon branch), never at prod.
#
# Usage (from the repo root):
#   ZINC_PIECES_COUNT_PG='Host=<host>;Port=5432;Database=<db>;Username=<user>;Password=<pw>' \
#     scripts/local/pieces-conversion-count.sh [out.json]
# or with libpq variables already exported (PGHOST, PGPORT, PGDATABASE, PGUSER, PGPASSWORD):
#   scripts/local/pieces-conversion-count.sh [out.json]
# ZINC_PIECES_COUNT_ALL=1 also replays the wallets that already have pieces (compare both replays over every wallet).
# "before" = the previous release's replay (no proof pass), "after" = this one.
set -euo pipefail
if [ -z "${ZINC_PIECES_COUNT_PG:-}" ]; then
  : "${PGHOST:?set ZINC_PIECES_COUNT_PG, or PGHOST/PGDATABASE/PGUSER/PGPASSWORD}" "${PGDATABASE:?}" "${PGUSER:?}" "${PGPASSWORD:?}"
  # the command builds the connection string from the PG* variables itself (any password characters)
  export ZINC_PIECES_COUNT_PG=pgenv
fi
out="${1:-pieces-conversion-count.json}"
ZINC_PIECES_COUNT_OUT="$(realpath -m "$out")"
export ZINC_PIECES_COUNT_OUT
# never report a stale file from an earlier run (e.g. if the filter matched no test)
rm -f "$ZINC_PIECES_COUNT_OUT"
dotnet test UnitTest/UnitTest.csproj \
  --filter "FullyQualifiedName=UnitTest.Wallets.PiecesConversionCountCommand.Count" \
  --logger "console;verbosity=normal"
test -s "$ZINC_PIECES_COUNT_OUT" || {
  echo "no report written (was the command skipped?)" >&2
  exit 1
}
jq '{wallets: .report.wallets, alreadyHasLots: .report.alreadyHasLots,
  before: {convertible: .report.before.convertible, refused: .report.before.refused},
  after: {convertible: .report.after.convertible, refused: .report.after.refused},
  newlyConvertible: .report.newlyConvertible, newlyRefused: .report.newlyRefused, acceptedDiffers: .report.acceptedDiffers,
  convertibleViaIdentical: .report.convertibleViaIdentical, twinChoiceDiffers: .report.twinChoiceDiffers,
  convertibleViaProofs: .report.convertibleViaProofs, provenBy: .report.provenBy,
  newlyConvertibleBroken: .report.newlyConvertibleBroken, newlyConvertibleOpenWithdrawal: .report.newlyConvertibleOpenWithdrawal,
  afterRefusedByReason: .report.after.refusedByReason, refusedShapes: .report.refusedShapes,
  shapesBefore: .report.shapesBefore, seconds}' "$ZINC_PIECES_COUNT_OUT"
