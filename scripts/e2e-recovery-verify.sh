#!/usr/bin/env bash
# BrokerDesk END-TO-END disaster-recovery verification (Round 24).
#
# Disposable-environment drill, run on a Docker host (not inside the app container):
#   fresh prod stack A -> provision admin -> create agency/customer through the real UI ->
#   upload a document through the app -> prod-backup.sh -> prod-restore-verify.sh ->
#   DESTROY stack A (containers + volumes) -> fresh stack B -> prove the pre-disaster auth
#   cookie is REJECTED by the empty stack, restore DB + documents + DataProtection volumes from
#   the backup set -> prove the SAME cookie is ACCEPTED (DataProtection keys really transplant),
#   fresh login works, and the uploaded document downloads byte-identical through the app.
#
# Secure-cookie note: in Production the auth cookie is Secure, so curl's jar will not replay it
# over loopback http. This harness replays cookies with an explicit Cookie header built from the
# jar (the server-side cryptographic validation being tested is identical); a real deployment
# terminates TLS at its proxy. Everything here is disposable: unique project names/volumes,
# trap-cleaned on exit. Never run against a real production stack (names are e2e-* by construction).
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

SUFFIX="$$"
P1="e2e-a-$SUFFIX"; P2="e2e-b-$SUFFIX"
PORT1=$((20000 + (SUFFIX % 20000))); PORT2=$((PORT1 + 1))
TMPWORK="$(mktemp -d)"
ADMIN_EMAIL="admin@e2e.local"; ADMIN_PASS="E2eAdmin123!"
OWNER_EMAIL="owner@e2e.local"; OWNER_PASS="E2eOwner123!"
PROBE_CONTENT="brokerdesk-dr-probe-document"

cleanup() {
  docker compose -p "$P1" -f docker-compose.prod.yml down -v >/dev/null 2>&1 || true
  docker compose -p "$P2" -f docker-compose.prod.yml down -v >/dev/null 2>&1 || true
  case "$TMPWORK" in /tmp/*|"${TMPDIR:-/tmp}"/*) rm -rf "$TMPWORK" ;; esac
}
trap cleanup EXIT
trap 'exit 130' INT; trap 'exit 143' TERM

fail() { echo "E2E RECOVERY FAILED: $*" >&2; exit 1; }
step() { echo "== E2E STEP: $*"; }

export POSTGRES_DB="brokerdesk_e2e" POSTGRES_USER="brokerdesk" POSTGRES_PASSWORD="E2eTestPass123!"
export ALLOWED_HOSTS="localhost"
export SMTP_HOST="localhost"

wait_health() { # $1 port
  for _ in $(seq 1 90); do curl -fs -m 3 "http://localhost:$1/health" >/dev/null 2>&1 && return 0; sleep 2; done
  return 1
}
token_from() { grep -oE '<input[^>]*__RequestVerificationToken[^>]*>' "$1" | grep -oE 'value="[^"]+"' | head -1 | sed -E 's/value="([^"]+)"/\1/'; }
cookie_header() { sed 's/^#HttpOnly_//' "$1" | awk -F '\t' '!/^#/ && NF>=7 {printf "%s%s=%s", sep, $6, $7; sep="; "}'; }
# Authenticated request replaying jar cookies explicitly (Secure cookies over loopback http: header comment above).
acurl() { local jar="$1"; shift; curl -s -m 30 -b "$jar" -c "$jar" -H "Cookie: $(cookie_header "$jar")" "$@"; }
# Production requires trusted forwarded headers (Round 27): every request from this harness
# presents as proxied https, exactly as a TLS-terminating proxy in front of the app would.
curl() { command curl -H "X-Forwarded-Proto: https" -H "X-Forwarded-Host: localhost" -H "X-Forwarded-For: ${FORWARDED_PROXY:-127.0.0.1}" "$@"; }

login() { # $1 base $2 jar $3 email $4 pass
  rm -f "$2"; touch "$2"
  curl -s -m 15 -c "$2" -b "$2" "$1/Account/Login" -o "$TMPWORK/login.html" || fail "GET login page failed"
  local tok; tok="$(token_from "$TMPWORK/login.html" || true)"; [ -n "$tok" ] || fail "no antiforgery token on login page"
  local code
  # POST via acurl: the antiforgery cookie is now Secure (Production), so curl's jar will not
  # replay it over loopback http; acurl sends the jar's cookies via an explicit header instead.
  code=$(acurl "$2" -o /dev/null -w '%{http_code}' \
    --data-urlencode "Email=$3" --data-urlencode "Password=$4" --data-urlencode "RememberMe=false" \
    --data-urlencode "__RequestVerificationToken=$tok" "$1/Account/Login") || fail "POST login failed"
  [ "$code" = "302" ] || fail "login for $3 returned HTTP $code (expected 302)"
}
post_form() { # $1 base $2 jar $3 path $4 outfile $5=fields...
  local base="$1" jar="$2" path="$3" out="$4"; shift 4
  acurl "$jar" "$base$path" -o "$out" || fail "GET $path failed"
  local tok; tok="$(token_from "$out" || true)"; [ -n "$tok" ] || fail "no antiforgery token at $path"
  local args=()
  for kv in "$@"; do args+=(--data-urlencode "$kv"); done
  acurl "$jar" -o /dev/null -D "$TMPWORK/headers.txt" -w '%{http_code}' "${args[@]}" \
    --data-urlencode "__RequestVerificationToken=$tok" "$base$path" > "$TMPWORK/code.txt" || fail "POST $path failed"
}

# ---------- Stack A: fresh production-like environment ----------
step "starting original stack A"
export APP_PORT="$PORT1"
docker compose -p "$P1" -f docker-compose.prod.yml up -d postgres >"$TMPWORK/stackA-up.log" 2>&1 \
  || { cat "$TMPWORK/stackA-up.log" >&2; fail "stack A postgres did not start"; }
export FORWARDED_HEADERS_ENABLED="true"
export FORWARDED_PROXY="$(docker network inspect "${P1}_backend" --format '{{(index .IPAM.Config 0).Gateway}}')"
docker compose -p "$P1" -f docker-compose.prod.yml up -d --build web >>"$TMPWORK/stackA-up.log" 2>&1 \
  || { cat "$TMPWORK/stackA-up.log" >&2; fail "stack A did not start"; }
wait_health "$PORT1" || { docker compose -p "$P1" -f docker-compose.prod.yml logs --tail=30 web >&2 || true; fail "stack A never became healthy"; }
BASE1="http://localhost:$PORT1"

step "provisioning platform administrator"
docker compose -p "$P1" -f docker-compose.prod.yml run --rm -T --no-deps \
  -e "PROVISION_ADMIN_EMAIL=$ADMIN_EMAIL" -e "PROVISION_ADMIN_PASSWORD=$ADMIN_PASS" -e "PROVISION_ADMIN_NAME=E2E Admin" \
  --entrypoint dotnet web /app/provisioning/BrokerDesk.Provisioning.dll >"$TMPWORK/provision.log" 2>&1 \
  || { cat "$TMPWORK/provision.log" >&2; fail "platform admin provisioning failed"; }
login "$BASE1" "$TMPWORK/admin.jar" "$ADMIN_EMAIL" "$ADMIN_PASS"

step "creating agency + owner through the UI"
post_form "$BASE1" "$TMPWORK/admin.jar" "/Tenants/Create" "$TMPWORK/tenant.html" \
  "Name=E2E Agency" "Slug=e2e-agency" "CurrencyCode=BDT" "TimeZoneId=Asia/Dhaka" \
  "DefaultTaxRatePercent=0" "RenewalReminderDays=30,15,7,0" "ContactEmail=hi@e2e.local" \
  "ownerName=E2E Owner" "ownerEmail=$OWNER_EMAIL" "ownerPassword=$OWNER_PASS"
[ "$(cat "$TMPWORK/code.txt")" = "302" ] || fail "tenant create failed (HTTP $(cat "$TMPWORK/code.txt"))"
login "$BASE1" "$TMPWORK/owner.jar" "$OWNER_EMAIL" "$OWNER_PASS"

step "creating customer through the UI"
post_form "$BASE1" "$TMPWORK/owner.jar" "/Customers/Create" "$TMPWORK/customer.html" \
  "Type=Individual" "FirstName=Recovery" "LastName=Probe" "Email=probe@e2e.local" "Status=Lead"
[ "$(cat "$TMPWORK/code.txt")" = "302" ] || fail "customer create failed (HTTP $(cat "$TMPWORK/code.txt"))"
LOCATION=$(grep -i '^location:' "$TMPWORK/headers.txt" | tr -d '\r' | awk '{print $2}')
CUSTOMER_ID=$(echo "$LOCATION" | sed -E 's#.*/Customers/Details/([0-9a-f-]{36}).*#\1#')
[ -n "$CUSTOMER_ID" ] && [ "$CUSTOMER_ID" != "$LOCATION" ] || fail "could not parse customer id from Location: $LOCATION"
echo "customer: $CUSTOMER_ID"

step "uploading probe document through the app"
printf '%s\n' "$PROBE_CONTENT" > "$TMPWORK/probe.txt"
acurl "$TMPWORK/owner.jar" "$BASE1/Documents/Upload?entityType=Customer&entityId=$CUSTOMER_ID" -o "$TMPWORK/upload.html"
TOK=$(token_from "$TMPWORK/upload.html" || true); [ -n "$TOK" ] || fail "no antiforgery token on upload page"
CODE=$(acurl "$TMPWORK/owner.jar" -o /dev/null -w '%{http_code}' -F "entityType=Customer" -F "entityId=$CUSTOMER_ID" \
  -F "category=Other" -F "file=@$TMPWORK/probe.txt;type=text/plain" -F "__RequestVerificationToken=$TOK" \
  "$BASE1/Documents/Upload")
[ "$CODE" = "302" ] || fail "document upload failed (HTTP $CODE)"
acurl "$TMPWORK/owner.jar" "$BASE1/Customers/Details/$CUSTOMER_ID" -o "$TMPWORK/details-before.html"
DOC_ID=$(grep -oE '/Documents/Download/[0-9a-f-]{36}' "$TMPWORK/details-before.html" | head -1 | sed -E 's#.*/##')
[ -n "$DOC_ID" ] || fail "uploaded document link not found on customer page"
echo "document: $DOC_ID"
# Download through the app on the ORIGINAL stack (baseline behaviour).
acurl "$TMPWORK/owner.jar" "$BASE1/Documents/Download/$DOC_ID" -o "$TMPWORK/download-before.txt"
diff "$TMPWORK/probe.txt" "$TMPWORK/download-before.txt" >/dev/null || fail "pre-backup download content mismatch"

# ---------- Backup + archive-level verification ----------
step "running production backup"
BACKUP_DIR="$TMPWORK/backups" COMPOSE_PROJECT_NAME="$P1" bash scripts/prod-backup.sh >"$TMPWORK/backup.log" 2>&1 \
  || { cat "$TMPWORK/backup.log" >&2; fail "backup script failed"; }
SETDIR=$(ls -d "$TMPWORK"/backups/brokerdesk-* | head -1)
[ -d "$SETDIR" ] || fail "backup set directory not found"
step "running restore verification against backup set"
COMPOSE_PROJECT_NAME="$P1" bash scripts/prod-restore-verify.sh "$SETDIR" >"$TMPWORK/verify.log" 2>&1 \
  || { cat "$TMPWORK/verify.log" >&2; fail "restore verification failed"; }
grep -q "RESTORE VERIFIED" "$TMPWORK/verify.log" || fail "restore verification did not report success"

# ---------- Destroy A completely (containers + volumes) ----------
step "destroying original stack A (containers and volumes)"
docker compose -p "$P1" -f docker-compose.prod.yml down -v >/dev/null 2>&1 || fail "destroying stack A failed"

# ---------- Stack B: fresh empty environment ----------
step "starting fresh empty stack B"
export APP_PORT="$PORT2"
docker compose -p "$P2" -f docker-compose.prod.yml up -d postgres >"$TMPWORK/stackB-up.log" 2>&1 \
  || { cat "$TMPWORK/stackB-up.log" >&2; fail "stack B postgres did not start"; }
export FORWARDED_PROXY="$(docker network inspect "${P2}_backend" --format '{{(index .IPAM.Config 0).Gateway}}')"
docker compose -p "$P2" -f docker-compose.prod.yml up -d --build web >>"$TMPWORK/stackB-up.log" 2>&1 \
  || { cat "$TMPWORK/stackB-up.log" >&2; fail "stack B did not start"; }
wait_health "$PORT2" || fail "stack B never became healthy"
BASE2="http://localhost:$PORT2"

step "control: pre-disaster cookie must be REJECTED by the empty stack"
CODE=$(acurl "$TMPWORK/owner.jar" -o /dev/null -w '%{http_code}' "$BASE2/")
[ "$CODE" = "302" ] || fail "control failed: old cookie returned HTTP $CODE on empty stack (expected redirect to login)"

# ---------- Restore into B ----------
step "restoring database and volumes into stack B"
docker compose -p "$P2" -f docker-compose.prod.yml stop web >/dev/null 2>&1 || true
docker compose -p "$P2" -f docker-compose.prod.yml exec -T postgres \
  psql -U brokerdesk -d postgres -c "DROP DATABASE IF EXISTS \"$POSTGRES_DB\" WITH (FORCE);" -c "CREATE DATABASE \"$POSTGRES_DB\";" >/dev/null \
  || fail "recreating disposable database failed"
docker compose -p "$P2" -f docker-compose.prod.yml exec -T -i postgres \
  pg_restore -U brokerdesk -d "$POSTGRES_DB" --no-owner < "$(ls "$SETDIR"/*.dump | head -1)" \
  || fail "pg_restore into fresh database failed"
docker run --rm -v "${P2}_documents:/dst" -v "$SETDIR:/src:ro" alpine sh -c \
  'rm -rf /dst/*; for f in /src/documents-*.tgz; do tar xzf "$f" -C /dst; done' || fail "restoring documents volume failed"
docker run --rm -v "${P2}_dataprotection:/dst" -v "$SETDIR:/src:ro" alpine sh -c \
  'rm -rf /dst/*; for f in /src/dataprotection-*.tgz; do tar xzf "$f" -C /dst; done' || fail "restoring dataprotection volume failed"
docker compose -p "$P2" -f docker-compose.prod.yml up -d web >"$TMPWORK/stackB-web.log" 2>&1 \
  || { cat "$TMPWORK/stackB-web.log" >&2; fail "restarting web on stack B failed"; }
wait_health "$PORT2" || fail "stack B never became healthy after restore"

# ---------- Application-level recovery assertions ----------
step "pre-disaster cookie must be ACCEPTED after restore (DataProtection keys transplant)"
CODE=$(acurl "$TMPWORK/owner.jar" -o /dev/null -w '%{http_code}' "$BASE2/")
[ "$CODE" = "200" ] || fail "old auth cookie returned HTTP $CODE after restore (expected 200)"

step "fresh login + document retrieval through the restored application"
login "$BASE2" "$TMPWORK/owner2.jar" "$OWNER_EMAIL" "$OWNER_PASS"
acurl "$TMPWORK/owner2.jar" "$BASE2/Customers/Details/$CUSTOMER_ID" -o "$TMPWORK/details-after.html"
grep -q "probe.txt" "$TMPWORK/details-after.html" || fail "customer page after restore does not list the probe document"
acurl "$TMPWORK/owner2.jar" "$BASE2/Documents/Download/$DOC_ID" -o "$TMPWORK/download-after.txt"
diff "$TMPWORK/probe.txt" "$TMPWORK/download-after.txt" >/dev/null || fail "downloaded document content differs after restore"
TENANT_ROWS=$(docker compose -p "$P2" -f docker-compose.prod.yml exec -T postgres \
  psql -U brokerdesk -d "$POSTGRES_DB" -t -A -c "SELECT COUNT(*) FROM \"Tenants\";")
DOC_ROWS=$(docker compose -p "$P2" -f docker-compose.prod.yml exec -T postgres \
  psql -U brokerdesk -d "$POSTGRES_DB" -t -A -c "SELECT COUNT(*) FROM \"Documents\";")
echo "restored DB: Tenants=$TENANT_ROWS Documents=$DOC_ROWS"
[ "${TENANT_ROWS:-0}" -ge 1 ] && [ "${DOC_ROWS:-0}" -ge 1 ] || fail "restored database missing expected rows"

echo "E2E RECOVERY VERIFIED: fresh stack + restored DB/documents/DataProtection -> old cookie accepted,"
echo "fresh login works, uploaded document downloads byte-identical. (Disposable env only.)"
