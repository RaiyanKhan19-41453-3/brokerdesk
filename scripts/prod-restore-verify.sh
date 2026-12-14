#!/usr/bin/env bash
# BrokerDesk complete restore verification (Round 21): restores a backup set into DISPOSABLE
# destinations only — a throwaway PostgreSQL database, and temp directories for the document and
# DataProtection archives. The live database and live volumes are never modified.
#
#   ./scripts/prod-restore-verify.sh <brokerdesk-*.dump> <documents-*.tgz> <dataprotection-*.tgz>
#
# Checks: artifact presence/non-empty, tar integrity (tar tzf), pg_restore --list, restored
# migration history + schema readability, extracted document files readable, DataProtection key
# files present/readable and key-shaped. Archive integrity does NOT by itself prove a successful
# application-level recovery (sign-in, document download); see docs/production-runbook.md §10.
# Exit codes: 2 = missing arguments/artifacts, 1 = verification failure.
set -euo pipefail

COMPOSE_FILE="${COMPOSE_FILE:-docker-compose.prod.yml}"
DUMP="${1:-}"; DOCS_TGZ="${2:-}"; DP_TGZ="${3:-}"
[ -n "$DUMP" ] && [ -n "$DOCS_TGZ" ] && [ -n "$DP_TGZ" ] \
  || { echo "usage: prod-restore-verify.sh <dump> <documents.tgz> <dataprotection.tgz>" >&2; exit 2; }
for f in "$DUMP" "$DOCS_TGZ" "$DP_TGZ"; do
  [ -s "$f" ] || { echo "FAIL: artifact missing or empty: $f" >&2; exit 2; }
done

# shellcheck disable=SC1091
[ -f .env ] && set -a && . ./.env && set +a || true
DBUSER="${POSTGRES_USER:?set POSTGRES_USER}"
TMPDB="brokerdesk_restore_check_$$"
TMPROOT="$(mktemp -d)"
DOCDIR="$TMPROOT/documents"; DPDPDIR="$TMPROOT/dataprotection"
mkdir -p "$DOCDIR" "$DPDPDIR"

cleanup() {
  docker compose -f "$COMPOSE_FILE" exec -T postgres \
    psql -U "$DBUSER" -d postgres -c "DROP DATABASE IF EXISTS \"$TMPDB\";" >/dev/null 2>&1 || true
  case "$TMPROOT" in
    /tmp/*|"${TMPDIR:-/tmp}"/*) rm -rf "$TMPROOT" ;;
    *) echo "refusing to delete unexpected path: $TMPROOT" >&2 ;;
  esac
}
trap cleanup EXIT
trap 'cleanup; exit 130' INT TERM

fail() { echo "FAIL: $*" >&2; exit 1; }

echo "==> Archive integrity"
tar tzf "$DOCS_TGZ" >/dev/null || fail "documents archive failed tar tzf integrity check: $DOCS_TGZ"
tar tzf "$DP_TGZ" >/dev/null || fail "dataprotection archive failed tar tzf integrity check: $DP_TGZ"
for f in "$DUMP" "$DOCS_TGZ" "$DP_TGZ"; do
  printf "sha256 %s  %s bytes  %s\n" "$(sha256sum "$f" | awk '{print $1}')" "$(stat -c%s "$f")" "$f"
done

echo "==> Restoring documents -> disposable directory"
tar xzf "$DOCS_TGZ" -C "$DOCDIR" || fail "extracting documents archive failed"
DOC_COUNT=$(find "$DOCDIR" -type f | wc -l)
DOC_BYTES=$(du -sb "$DOCDIR" | awk '{print $1}')
if [ "$DOC_COUNT" -gt 0 ]; then
  UNREADABLE=$(find "$DOCDIR" -type f ! -readable | wc -l)
  [ "$UNREADABLE" -eq 0 ] || fail "$UNREADABLE restored document file(s) are not readable"
fi
echo "Documents restored: $DOC_COUNT file(s), $DOC_BYTES bytes (all readable)"

echo "==> Restoring DataProtection keys -> disposable directory"
tar xzf "$DP_TGZ" -C "$DPDPDIR" || fail "extracting dataprotection archive failed"
DP_COUNT=$(find "$DPDPDIR" -type f -name '*.xml' | wc -l)
[ "$DP_COUNT" -ge 1 ] || fail "no DataProtection key (*.xml) files in archive"
while IFS= read -r keyfile; do
  [ -r "$keyfile" ] || fail "key file not readable: $keyfile"
  grep -q '<key' "$keyfile" || fail "key file does not look like a DataProtection key: $keyfile"
done < <(find "$DPDPDIR" -type f -name '*.xml')
echo "DataProtection keys restored: $DP_COUNT key file(s) (readable, key-shaped)"

echo "==> Restoring PostgreSQL dump -> throwaway database $TMPDB"
docker compose -f "$COMPOSE_FILE" exec -T postgres \
  pg_restore --list < "$DUMP" >/dev/null || fail "dump failed pg_restore --list integrity check"
docker compose -f "$COMPOSE_FILE" exec -T postgres \
  psql -U "$DBUSER" -d postgres -c "CREATE DATABASE \"$TMPDB\";" >/dev/null
docker compose -f "$COMPOSE_FILE" exec -T -i postgres \
  pg_restore -U "$DBUSER" -d "$TMPDB" --no-owner < "$DUMP" || fail "pg_restore into throwaway database failed"

HISTORY=$(docker compose -f "$COMPOSE_FILE" exec -T postgres \
  psql -U "$DBUSER" -d "$TMPDB" -t -A -c "SELECT COUNT(*) FROM \"__EFMigrationsHistory\";")
TABLES=$(docker compose -f "$COMPOSE_FILE" exec -T postgres \
  psql -U "$DBUSER" -d "$TMPDB" -t -A -c "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema='public';")
TENANTS=$(docker compose -f "$COMPOSE_FILE" exec -T postgres \
  psql -U "$DBUSER" -d "$TMPDB" -t -A -c "SELECT COUNT(*) FROM \"Tenants\";" || echo "ERR")
echo "Restored migrations history rows: $HISTORY; public tables: $TABLES; Tenants rows: $TENANTS"
[ "${HISTORY:-0}" -gt 0 ] 2>/dev/null || fail "no migration history in restored database"
[ "${TABLES:-0}" -gt 10 ] 2>/dev/null || fail "restored schema has too few tables ($TABLES)"
[ "$TENANTS" != "ERR" ] || fail "Tenants table unreadable after restore"

echo "RESTORE VERIFIED: PostgreSQL + documents + DataProtection archives restored into disposable"
echo "destinations only (throwaway DB and temp dirs dropped/deleted on exit; live data untouched)."
echo "Note: archive-level verification only - application-level recovery (sign-in/downloads)"
echo "must still be smoke-tested after a real restore (see runbook §10)."
