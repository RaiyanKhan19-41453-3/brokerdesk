#!/usr/bin/env bash
# BrokerDesk production backup: PostgreSQL dump (custom format) + document volume +
# DataProtection keys, as timestamped artifacts in ./backups/ with a SHA-256 manifest.
# Usage (from repo root, production .env present):  ./scripts/prod-backup.sh
# Artifacts are written to temp names and atomically renamed only after integrity checks pass;
# a failed run exits non-zero, removes temp files, and produces no manifest and no final artifacts.
# Backups contain sensitive customer/business data and encryption keys: store them encrypted,
# with restricted access, and off-host. This script does not implement off-site replication.
set -euo pipefail

COMPOSE_FILE="${COMPOSE_FILE:-docker-compose.prod.yml}"
TS="$(date -u +%Y%m%dT%H%M%SZ)"
OUT_DIR="${BACKUP_DIR:-./backups}"
mkdir -p "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd)"

# shellcheck disable=SC1091
[ -f .env ] && set -a && . ./.env && set +a || true
DB="${POSTGRES_DB:?set POSTGRES_DB}"
DBUSER="${POSTGRES_USER:?set POSTGRES_USER}"
PROJECT="${COMPOSE_PROJECT_NAME:-brokerdesk-prod}"

fail() { echo "BACKUP FAILED: $*" >&2; exit 1; }

# Timestamp collision guard: never overwrite an existing backup set.
n=1
FINAL_TS="$TS"
while [ -e "$OUT_DIR/brokerdesk-$FINAL_TS.dump" ]; do n=$((n+1)); FINAL_TS="$TS-$n"; done
TS="$FINAL_TS"

# Required volumes must exist (wrong project name is the classic silent-failure mode).
for vol in documents dataprotection; do
  docker volume inspect "${PROJECT}_${vol}" >/dev/null 2>&1 \
    || fail "volume ${PROJECT}_${vol} not found (check COMPOSE_PROJECT_NAME=$PROJECT)"
done

# Minimum free-space sanity (100 MiB) on the backup destination.
AVAIL_KB="$(df -Pk "$OUT_DIR" | awk 'NR==2 {print $4}')"
[ -n "$AVAIL_KB" ] && [ "$AVAIL_KB" -ge 102400 ] || fail "only ${AVAIL_KB:-unknown} KiB free in $OUT_DIR"

TMP_DUMP="$OUT_DIR/.brokerdesk-$TS.dump.tmp"
TMP_MANIFEST="$OUT_DIR/.brokerdesk-$TS.manifest.txt"
cleanup_tmp() { rm -f "$TMP_DUMP" "$TMP_MANIFEST" "$OUT_DIR"/.documents-"$TS".tgz.tmp "$OUT_DIR"/.dataprotection-"$TS".tgz.tmp; }
trap cleanup_tmp EXIT

echo "==> PostgreSQL dump ($DB)"
docker compose -f "$COMPOSE_FILE" exec -T postgres \
  pg_dump -U "$DBUSER" -d "$DB" -Fc > "$TMP_DUMP" || fail "pg_dump failed"
[ -s "$TMP_DUMP" ] || fail "pg_dump produced an empty file"
docker compose -f "$COMPOSE_FILE" exec -T postgres pg_restore --list < "$TMP_DUMP" >/dev/null \
  || fail "dump failed pg_restore --list integrity check"
mv "$TMP_DUMP" "$OUT_DIR/brokerdesk-$TS.dump"

for vol in documents dataprotection; do
  echo "==> Volume ${PROJECT}_${vol}"
  TMP_TGZ="$OUT_DIR/.$vol-$TS.tgz.tmp"
  docker run --rm -v "${PROJECT}_${vol}:/data/$vol:ro" -v "$OUT_DIR:/backups" alpine \
    tar czf "/backups/.${vol}-${TS}.tgz.tmp" -C "/data/$vol" . || fail "tar of $vol failed"
  [ -s "$TMP_TGZ" ] || fail "tar of $vol produced an empty file"
  docker run --rm -v "$OUT_DIR:/backups:ro" alpine tar tzf "/backups/.${vol}-${TS}.tgz.tmp" >/dev/null \
    || fail "tar of $vol failed integrity check (tar tzf)"
  mv "$TMP_TGZ" "$OUT_DIR/$vol-$TS.tgz"
done

ARTIFACTS=("$OUT_DIR/brokerdesk-$TS.dump" "$OUT_DIR/documents-$TS.tgz" "$OUT_DIR/dataprotection-$TS.tgz")
{
  echo "brokerdesk backup $TS"
  echo "created_utc: $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo "database: $DB (user $DBUSER)"
  echo "SENSITIVE: contains customer/business data and DataProtection keys - protect accordingly."
  for f in "${ARTIFACTS[@]}"; do
    printf "%s  %s  %s bytes\n" "$(sha256sum "$f" | awk '{print $1}')" "$(basename "$f")" "$(stat -c%s "$f")"
  done
} > "$TMP_MANIFEST"
mv "$TMP_MANIFEST" "$OUT_DIR/brokerdesk-$TS.manifest.txt"

echo "Backup complete (manifest: $OUT_DIR/brokerdesk-$TS.manifest.txt):"
ls -lh "$OUT_DIR"/*"$TS"*
echo "Next: ./scripts/prod-restore-verify.sh \"$OUT_DIR/brokerdesk-$TS.dump\" \"$OUT_DIR/documents-$TS.tgz\" \"$OUT_DIR/dataprotection-$TS.tgz\""
