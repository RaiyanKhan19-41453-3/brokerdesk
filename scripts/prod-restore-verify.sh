#!/usr/bin/env bash
# BrokerDesk restore verification: restores a pg_dump backup into a THROWAWAY database,
# checks the migration history is present, then drops the throwaway database.
# The live production database is never read for writing or dropped.
# Usage: ./scripts/prod-restore-verify.sh ./backups/brokerdesk-<ts>.dump
set -euo pipefail

DUMP="${1:?usage: prod-restore-verify.sh <dump-file>}"
[ -f "$DUMP" ] || { echo "dump not found: $DUMP" >&2; exit 2; }
COMPOSE_FILE="${COMPOSE_FILE:-docker-compose.prod.yml}"
[ -f .env ] && set -a && . ./.env && set +a || true
DBUSER="${POSTGRES_USER:?set POSTGRES_USER in .env}"
TMPDB="brokerdesk_restore_check_$$"

cleanup() {
  docker compose -f "$COMPOSE_FILE" exec -T postgres \
    psql -U "$DBUSER" -d postgres -c "DROP DATABASE IF EXISTS \"$TMPDB\";" >/dev/null 2>&1 || true
}
trap cleanup EXIT

echo "==> Creating throwaway database $TMPDB"
docker compose -f "$COMPOSE_FILE" exec -T postgres \
  psql -U "$DBUSER" -d postgres -c "CREATE DATABASE \"$TMPDB\";"

echo "==> Restoring $DUMP into $TMPDB"
docker compose -f "$COMPOSE_FILE" exec -T -i postgres \
  pg_restore -U "$DBUSER" -d "$TMPDB" --no-owner < "$DUMP"

HISTORY=$(docker compose -f "$COMPOSE_FILE" exec -T postgres \
  psql -U "$DBUSER" -d "$TMPDB" -t -A -c "SELECT COUNT(*) FROM \"__EFMigrationsHistory\";")
TENANTS=$(docker compose -f "$COMPOSE_FILE" exec -T postgres \
  psql -U "$DBUSER" -d "$TMPDB" -t -A -c "SELECT COUNT(*) FROM \"Tenants\";" || echo "ERR")
echo "Restored migrations history rows: $HISTORY"
echo "Restored Tenants rows: $TENANTS"
[ "$HISTORY" -gt 0 ] || { echo "FAIL: no migration history in restored database" >&2; exit 1; }
[ "$TENANTS" != "ERR" ] || { echo "FAIL: Tenants table unreadable after restore" >&2; exit 1; }
echo "RESTORE VERIFIED (throwaway database dropped on exit; live DB untouched)"
