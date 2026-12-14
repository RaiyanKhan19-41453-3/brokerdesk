#!/usr/bin/env bash
# BrokerDesk production backup: PostgreSQL dump (custom format) + document volume +
# DataProtection keys, as timestamped artifacts in ./backups/.
# Usage (from repo root, production .env present):  ./scripts/prod-backup.sh
# Restore verification is separate: scripts/prod-restore-verify.sh (never touches the live DB).
set -euo pipefail

COMPOSE_FILE="${COMPOSE_FILE:-docker-compose.prod.yml}"
TS="$(date -u +%Y%m%dT%H%M%SZ)"
OUT_DIR="${BACKUP_DIR:-./backups}"
mkdir -p "$OUT_DIR"

# shellcheck disable=SC1091
[ -f .env ] && set -a && . ./.env && set +a || true
DB="${POSTGRES_DB:?set POSTGRES_DB in .env}"
DBUSER="${POSTGRES_USER:?set POSTGRES_USER in .env}"
PROJECT="${COMPOSE_PROJECT_NAME:-brokerdesk-prod}"

echo "==> PostgreSQL dump ($DB) -> $OUT_DIR/brokerdesk-$TS.dump"
docker compose -f "$COMPOSE_FILE" exec -T postgres \
  pg_dump -U "$DBUSER" -d "$DB" -Fc > "$OUT_DIR/brokerdesk-$TS.dump"

for vol in documents dataprotection; do
  echo "==> Volume $PROJECT-$vol -> $OUT_DIR/$vol-$TS.tgz"
  docker run --rm -v "$PROJECT-$vol:/data/$vol:ro" -v "$OUT_DIR:/backups" alpine \
    tar czf "/backups/$vol-$TS.tgz" -C "/data/$vol" .
done

echo "Backup complete:"
ls -lh "$OUT_DIR"/*"$TS"*
echo "Next: verify recoverability with ./scripts/prod-restore-verify.sh $OUT_DIR/brokerdesk-$TS.dump"
