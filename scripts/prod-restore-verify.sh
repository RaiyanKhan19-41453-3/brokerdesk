#!/usr/bin/env bash
# BrokerDesk complete restore verification (Round 22): verifies ONE backup-set directory
# produced by scripts/prod-backup.sh, then restores every artifact into DISPOSABLE destinations
# only — a throwaway PostgreSQL database and temp directories. Live data is never modified.
#
#   ./scripts/prod-restore-verify.sh <backup-set-directory>
#
# Gates, in order: exactly one manifest; manifest well-formed (3 artifact lines); every manifest
# artifact present with matching SHA-256 and size; no unexpected files in the set directory;
# tar integrity; document/key extraction + readability; PostgreSQL restore into throwaway DB with
# migration-history and schema assertions. Any failure exits non-zero and cleans up.
# Archive-level verification does NOT prove application-level recovery (sign-in/downloads);
# see docs/production-runbook.md. Exit codes: 2 = usage/missing/malformed set, 1 = verification failure.
set -euo pipefail

COMPOSE_FILE="${COMPOSE_FILE:-docker-compose.prod.yml}"
SETDIR="${1:-}"
[ -n "$SETDIR" ] || { echo "usage: prod-restore-verify.sh <backup-set-directory>" >&2; exit 2; }
[ -d "$SETDIR" ] || { echo "FAIL: backup set directory not found: $SETDIR" >&2; exit 2; }
SETDIR="$(cd "$SETDIR" && pwd)"

# --- Configuration loading (same precedence as prod-backup.sh: process env wins over .env) ----
_saved_user="${POSTGRES_USER:-}"
if [ -f .env ]; then
  set -a
  # shellcheck disable=SC1091
  . ./.env || { echo "FAIL: could not load .env" >&2; exit 2; }
  set +a
fi
[ -n "$_saved_user" ] && POSTGRES_USER="$_saved_user"
DBUSER="${POSTGRES_USER:-}"
[ -n "$DBUSER" ] || { echo "FAIL: POSTGRES_USER is required (environment or .env)" >&2; exit 2; }

fail() { echo "FAIL: $*" >&2; exit 1; }
badset() { echo "FAIL: invalid backup set: $*" >&2; exit 2; }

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

# --- Manifest validation (before restoring anything) ---------------------------------------
MANIFESTS=()
while IFS= read -r m; do MANIFESTS+=("$m"); done < <(find "$SETDIR" -maxdepth 1 -type f -name '*.manifest.txt')
[ "${#MANIFESTS[@]}" -eq 1 ] || badset "expected exactly 1 manifest file, found ${#MANIFESTS[@]}"
MANIFEST="${MANIFESTS[0]}"
[ -s "$MANIFEST" ] || badset "manifest is empty"

EXPECTED_DUMP="$(basename "$MANIFEST" .manifest.txt).dump"
EXPECTED_DOCS="documents-$(basename "$MANIFEST" .manifest.txt | sed 's/^brokerdesk-//').tgz"
EXPECTED_DP="dataprotection-$(basename "$MANIFEST" .manifest.txt | sed 's/^brokerdesk-//').tgz"

declare -A SEEN=()
while IFS= read -r line; do
  case "$line" in
    "brokerdesk backup "*|"created_utc: "*|"database: "*|"SENSITIVE: "*) continue ;;
    *)
      if [[ "$line" =~ ^([0-9a-f]{64})[[:space:]]+([^[:space:]]+)[[:space:]]+([0-9]+)$ ]]; then
        sum="${BASH_REMATCH[1]}"; name="${BASH_REMATCH[2]}"; size="${BASH_REMATCH[3]}"
        case "$name" in
          "$EXPECTED_DUMP"|"$EXPECTED_DOCS"|"$EXPECTED_DP") ;;
          *) badset "manifest references unexpected artifact: $name" ;;
        esac
        [ -z "${SEEN[$name]:-}" ] || badset "duplicate manifest entry: $name"
        SEEN["$name"]=1
        [ -f "$SETDIR/$name" ] || badset "artifact listed in manifest is missing: $name"
        actual_sum="$(sha256sum "$SETDIR/$name" | awk '{print $1}')"
        [ "$actual_sum" = "$sum" ] || fail "checksum mismatch for $name (manifest $sum, actual $actual_sum)"
        actual_size="$(stat -c%s "$SETDIR/$name")"
        [ "$actual_size" = "$size" ] || fail "size mismatch for $name (manifest $size, actual $actual_size)"
        echo "manifest OK: $name ($size bytes, sha256 verified)"
      else
        badset "malformed manifest line: $line"
      fi
      ;;
  esac
done < "$MANIFEST"
[ "${#SEEN[@]}" -eq 3 ] || badset "manifest must list exactly 3 artifacts, found ${#SEEN[@]}"

# No unexpected files in the set directory.
while IFS= read -r f; do
  base="$(basename "$f")"
  case "$base" in
    "$EXPECTED_DUMP"|"$EXPECTED_DOCS"|"$EXPECTED_DP"|"$(basename "$MANIFEST")") ;;
    *) badset "unexpected file in backup set directory: $base" ;;
  esac
done < <(find "$SETDIR" -maxdepth 1 -type f)

DUMP="$SETDIR/$EXPECTED_DUMP"; DOCS_TGZ="$SETDIR/$EXPECTED_DOCS"; DP_TGZ="$SETDIR/$EXPECTED_DP"

# --- Archive integrity ---------------------------------------------------------------------
tar tzf "$DOCS_TGZ" >/dev/null || fail "documents archive failed tar tzf integrity check"
tar tzf "$DP_TGZ" >/dev/null || fail "dataprotection archive failed tar tzf integrity check"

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

echo "RESTORE VERIFIED: manifest, PostgreSQL, documents and DataProtection archives restored into"
echo "disposable destinations only (throwaway DB and temp dirs cleaned up; live data untouched)."
echo "Note: archive-level verification only - application-level recovery (sign-in/downloads)"
echo "must still be smoke-tested after a real restore (see runbook)."
