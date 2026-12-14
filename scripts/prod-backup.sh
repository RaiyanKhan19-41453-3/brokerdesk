#!/usr/bin/env bash
# BrokerDesk production backup (Round 22 redesign).
#
# Publication protocol: all artifacts are generated and validated inside a hidden staging
# directory (<OUT>/.staging-brokerdesk-<TS>-<pid>), the manifest is generated from the validated
# staged artifacts, and the COMPLETE set is published with a single renameat2(RENAME_NOREPLACE)
# of the staging directory to brokerdesk-<TS>/. A directory rename is atomic on one filesystem: observers either
# see no brokerdesk-<TS> directory or the complete set — never a partial set under a final name.
# (Per-file renames are atomic per file only; they cannot publish a multi-file set atomically,
# and a failure mid-publication would leave a partial set behind — that was the Round-21 defect.)
# On any failure the staging directory is removed (trap, incl. INT/TERM) and no final set appears.
# An existing brokerdesk-<TS> directory is never overwritten: the timestamp suffix increments.
#
# Usage: ./scripts/prod-backup.sh    (env: POSTGRES_DB, POSTGRES_USER required; see runbook)
# Backups contain sensitive customer/business data and encryption keys: protect them accordingly.
set -euo pipefail

COMPOSE_FILE="${COMPOSE_FILE:-docker-compose.prod.yml}"
OUT_DIR="${BACKUP_DIR:-./backups}"
mkdir -p "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd)"

# --- Configuration loading -------------------------------------------------------------
# Precedence: variables already present in the process environment WIN over .env file values.
# If .env exists but cannot be sourced, fail clearly (never continue with partial config).
_saved_db="${POSTGRES_DB:-}"; _saved_user="${POSTGRES_USER:-}"; _saved_pw="${POSTGRES_PASSWORD:-}"
if [ -f .env ]; then
  set -a
  # shellcheck disable=SC1091
  . ./.env || { echo "BACKUP FAILED [config]: could not load .env" >&2; exit 2; }
  set +a
fi
[ -n "$_saved_db" ] && POSTGRES_DB="$_saved_db"
[ -n "$_saved_user" ] && POSTGRES_USER="$_saved_user"
[ -n "$_saved_pw" ] && POSTGRES_PASSWORD="$_saved_pw"
DB="${POSTGRES_DB:-}"; DBUSER="${POSTGRES_USER:-}"
[ -n "$DB" ] || { echo "BACKUP FAILED [config]: POSTGRES_DB is required (environment or .env)" >&2; exit 2; }
[ -n "$DBUSER" ] || { echo "BACKUP FAILED [config]: POSTGRES_USER is required (environment or .env)" >&2; exit 2; }
PROJECT="${COMPOSE_PROJECT_NAME:-brokerdesk-prod}"

STAGE="setup"
fail() { echo "BACKUP FAILED [$STAGE]: $*" >&2; exit 1; }

# --- Staging directory + final name (collision-guarded, never overwrite) ----------------
TS="$(date -u +%Y%m%dT%H%M%SZ)"
FINAL_TS="$TS"; n=1
while [ -e "$OUT_DIR/brokerdesk-$FINAL_TS" ]; do n=$((n+1)); FINAL_TS="$TS-$n"; done
STAGING="$OUT_DIR/.staging-brokerdesk-$FINAL_TS-$$"
FINAL_DIR="$OUT_DIR/brokerdesk-$FINAL_TS"
cleanup_staging() {
  case "$STAGING" in
    "$OUT_DIR"/.staging-*) [ -d "$STAGING" ] && rm -rf "$STAGING" ;;
  esac
}
trap cleanup_staging EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
mkdir -m 700 "$STAGING"

# --- Pre-flight checks -------------------------------------------------------------------
STAGE="volume-check"
for vol in documents dataprotection; do
  docker volume inspect "${PROJECT}_${vol}" >/dev/null 2>&1 \
    || fail "volume ${PROJECT}_${vol} not found (check COMPOSE_PROJECT_NAME=$PROJECT)"
done

STAGE="disk-space"
AVAIL_KB="$(df -Pk "$OUT_DIR" | awk 'NR==2 {print $4}')"
[ -n "$AVAIL_KB" ] && [ "$AVAIL_KB" -ge 102400 ] 2>/dev/null || fail "only ${AVAIL_KB:-unknown} KiB free in $OUT_DIR (need >= 102400 KiB)"

# --- PostgreSQL dump (staged + validated) -------------------------------------------------
STAGE="pg_dump"
docker compose -f "$COMPOSE_FILE" exec -T postgres \
  pg_dump -U "$DBUSER" -d "$DB" -Fc > "$STAGING/brokerdesk-$FINAL_TS.dump" || fail "pg_dump failed"
[ -s "$STAGING/brokerdesk-$FINAL_TS.dump" ] || fail "pg_dump produced an empty file"

STAGE="pg_dump_validate"
docker compose -f "$COMPOSE_FILE" exec -T postgres pg_restore --list < "$STAGING/brokerdesk-$FINAL_TS.dump" >/dev/null \
  || fail "dump failed pg_restore --list integrity check"

# --- Volume archives (staged + validated) --------------------------------------------------
for vol in documents dataprotection; do
  STAGE="${vol}_archive"
  docker run --rm -v "${PROJECT}_${vol}:/data/$vol:ro" -v "$STAGING:/staging" alpine \
    tar czf "/staging/$vol-$FINAL_TS.tgz" -C "/data/$vol" . || fail "tar of $vol failed"
  [ -s "$STAGING/$vol-$FINAL_TS.tgz" ] || fail "tar of $vol produced an empty file"
  STAGE="${vol}_validate"
  docker run --rm -v "$STAGING:/staging:ro" alpine tar tzf "/staging/$vol-$FINAL_TS.tgz" >/dev/null \
    || fail "tar of $vol failed integrity check (tar tzf)"
done

# --- Manifest (from validated staged artifacts) --------------------------------------------
STAGE="manifest"
# NOTE: sha256sum/stat run in command substitutions - their failures do not trip `set -e`
# implicitly, so every call is checked explicitly (injected-failure tests prove this path).
MANIFEST_LINES=""
for f in "$STAGING/brokerdesk-$FINAL_TS.dump" "$STAGING/documents-$FINAL_TS.tgz" "$STAGING/dataprotection-$FINAL_TS.tgz"; do
  sum="$(sha256sum "$f" | awk '{print $1}')" || fail "sha256sum failed for $f"
  [ -n "$sum" ] || fail "sha256sum produced no output for $f"
  size="$(stat -c%s "$f")" || fail "stat failed for $f"
  MANIFEST_LINES="${MANIFEST_LINES}$sum  $(basename "$f")  $size
"
done
{
  echo "brokerdesk backup $FINAL_TS"
  echo "created_utc: $(date -u +%Y-%m-%dT%H:%M:%SZ)"
  echo "database: $DB (user $DBUSER)"
  echo "SENSITIVE: contains customer/business data and DataProtection keys - protect accordingly."
  printf "%s" "$MANIFEST_LINES"
} > "$STAGING/brokerdesk-$FINAL_TS.manifest.txt" || fail "manifest generation failed"
[ -s "$STAGING/brokerdesk-$FINAL_TS.manifest.txt" ] || fail "manifest is empty"

# --- Publish: atomic no-replace directory rename (renameat2 RENAME_NOREPLACE) ----------------
# A check-then-`mv` sequence is racy: if another process creates $FINAL_DIR between the check and
# the rename, GNU mv would move $STAGING *inside* it. renameat2(RENAME_NOREPLACE) makes
# create-or-fail part of the rename itself. Platform assumptions (fail closed if unmet): Linux on
# x86_64 (syscall 316) or aarch64 (276), perl available for the syscall, staging and final on the
# same filesystem (both under $OUT_DIR by construction).
STAGE="publish"
publish_noreplace() {
  local machine nr
  machine="$(uname -m)"
  case "$machine" in
    x86_64|amd64) nr=316 ;;
    aarch64|arm64) nr=276 ;;
    *) echo "renameat2 unsupported on architecture $machine" >&2; return 1 ;;
  esac
  command -v perl >/dev/null 2>&1 || { echo "perl is required for atomic no-replace publication" >&2; return 1; }
  NR="$nr" perl -e '$r = syscall($ENV{NR} + 0, -100, $ARGV[0], -100, $ARGV[1], 1); if ($r != 0) { print STDERR "renameat2 failed: $!\n"; exit 1; }' "$STAGING" "$FINAL_DIR"
}
# Friendly early check only — the renameat2 call below is the actual guarantee.
[ ! -e "$FINAL_DIR" ] || fail "final backup set already exists: $FINAL_DIR (refusing to overwrite)"
publish_noreplace || fail "atomic publication failed (destination may have appeared concurrently)"
for f in "$FINAL_DIR/brokerdesk-$FINAL_TS.dump" "$FINAL_DIR/documents-$FINAL_TS.tgz" "$FINAL_DIR/dataprotection-$FINAL_TS.tgz" "$FINAL_DIR/brokerdesk-$FINAL_TS.manifest.txt"; do
  [ -s "$f" ] || fail "published backup set is incomplete: missing $f"
done

trap - EXIT INT TERM
echo "Backup complete: $FINAL_DIR"
ls -lh "$FINAL_DIR"
echo "Verify with: ./scripts/prod-restore-verify.sh \"$FINAL_DIR\""
