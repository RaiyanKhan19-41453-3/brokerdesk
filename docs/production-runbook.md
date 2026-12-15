# BrokerDesk — Production Runbook

Last reviewed: 2026-12-14 (Round 20). No real secrets appear in this document; supply them via
your orchestrator's secret store / a host `.env` that is never committed.

## 1. Supported deployment topology

**Supported (A): single application instance** + PostgreSQL 16 + two persistent volumes
(documents, DataProtection keys), reached through a TLS-terminating reverse proxy in one of two
verified patterns:

- **Host reverse proxy (default):** the proxy runs on the Docker host (nginx/Caddy/systemd) and
  the app port is published on **loopback only** (`127.0.0.1:${APP_PORT:-8080}:8080` in
  `docker-compose.prod.yml`). The plain-HTTP port is never bound to external interfaces.
- **Docker reverse proxy:** the proxy runs as a container on a shared Docker network with the web
  service, and the web service publishes **no host port at all**. Override sketch (verified to
  render via `docker compose config`; run it with your real proxy image to exercise it):

  ```yaml
  # docker-compose.proxy.yml (local override, not shipped behaviour)
  services:
    web:
      ports: !override []
      networks: [backend, proxy]
  networks:
    proxy:
      external: true
      name: your-proxy-network
  ```

This is the only topology family the current implementation supports:

- Document storage is a local filesystem volume (`LocalDocumentStorage`). Two replicas would not
  share uploaded files.
- DataProtection keys are files on a volume; multiple replicas with separate volumes would each
  mint their own keys and break cookies/antiforgery across replicas.
- Background jobs are in-process (`BackgroundService`, 2-minute cycle). Notification dispatch is
  at-least-once with DB claiming/leases (a crash between SMTP acceptance and DB completion can
  re-send; exactly-once email is **not** claimed). Renewal scans are idempotent by unique keys,
  but job coordination across replicas is not implemented.
- Auth rate limiting is a per-instance fixed window.

**Not supported (B): multiple application instances.** Do not scale out until shared object
storage (S3/MinIO behind `IDocumentStorage`), a shared/central DataProtection key ring, external
job coordination, and gateway rate limiting are implemented and tested. Horizontal scale-out
behind a load balancer with the current image will cause lost documents, invalid cookies, and
duplicate/erratic job behaviour.

## 2. Mandatory prerequisites (deployment is not defensible without these)

| # | Prerequisite | Why |
|---|---|---|
| 1 | **TLS termination in front of the app** (reverse proxy or cloud LB), app port reachable only from it | The container serves plain HTTP. Cookies are `Secure` in Production; direct HTTP exposure defeats that. |
| 2 | **Forwarded headers enabled** (`ForwardedHeaders__Enabled=true`, `ForwardedHeaders__KnownProxies__0=<proxy IP>`) | Without them the app sees `http`, antiforgery cookies lose their Secure attribute and redirects/host generation are wrong. Trusted proxies only — never enable on an internet-facing port. |
| 3 | **Malware scanning of uploads ENABLED with a real scanner command** (§6.1) | Uploads are size-capped (10 MB) and signature-checked against extensions — that alone is **not** malware protection. The app now has a fail-closed scanning hook (Round 34): with `DocumentScanner__Enabled=true` and a working command, infected uploads are rejected before storage and scanner outages reject fail-closed. With scanning disabled (the default), uploads proceed unscanned — an explicit operator risk decision, never a protection claim. |
| 4 | **Backups + restore verification** scheduled (see §9–10) | Volumes/DB on one host are a single point of loss. |
| 5 | **`ALLOWED_HOSTS`** set to your public hostname(s) | Host-header filtering; the prod compose file refuses to start without it. |
| 6 | **Strong unique secrets** for the DB password and the provisioned platform-admin password | No defaults are shipped any more; startup fails fast without a connection string. |
| 7 | **`Seed__DemoData` stays `false`** | Startup in Production refuses to run with demo seeding enabled. |
| 8 | SMTP relay reachable from the app container | Notifications are fire-and-forget from the user's perspective; a dead relay surfaces only in logs + notification statuses. |

## 3. Required environment variables (production compose)

Set in `.env` (never committed) or your orchestrator's secret store:

| Variable | Required | Notes |
|---|---|---|
| `POSTGRES_DB`, `POSTGRES_USER`, `POSTGRES_PASSWORD` | yes | Compose refuses to start unset. Use a long random password. |
| `ALLOWED_HOSTS` | yes | Comma-separated public hostnames, e.g. `brokerdesk.example.com`. Must match the `Host` the proxy forwards. |
| `APP_PORT` | no (default 8080) | Loopback host port the container HTTP is published on (`127.0.0.1` only). Behind a Docker-internal proxy this port is not published at all (see §1). |
| `FORWARDED_HEADERS_ENABLED` | **yes (startup-validated)** | Production refuses to start without `true` plus ≥1 valid `FORWARDED_PROXY` (§6). |
| `FORWARDED_PROXY` | yes when forwarded headers on | IP of your reverse proxy as seen from the container (usually the Docker bridge gateway). |
| `SMTP_HOST`, `SMTP_PORT`, `SMTP_FROM` | yes in practice | No SMTP credentials in this deployment model; use a relay that permits the container's source or add authenticated SMTP support before exposing credentials. |
| `ConnectionStrings__DefaultConnection` | via compose | Built from the `POSTGRES_*` vars by compose; app fails fast in Production if absent. |

Application-level optional switches: `Cookies:RequireSecure=true` (force Secure cookies even
outside forwarded-header setups — only safe when every request arrives as https; antiforgery
throws on plain-http requests by design when forced), `BackgroundJobs:Enabled=false` (only for
dedicated-worker topologies we do not currently support).

### 3.1 Clean deployment — exact procedure (exercised end-to-end in Round 26)

From a fresh checkout on the Docker host (no `.env`, no volumes, no admin yet):

```bash
cp .env.example .env
# Edit .env: set a long random POSTGRES_PASSWORD (never the example value),
# ALLOWED_HOSTS=<your public hostname>, APP_PORT=<loopback port, default 8080>,
# and FORWARDED_HEADERS_ENABLED/FORWARDED_PROXY when behind a TLS proxy (see §6).
# Note: docker-compose.prod.yml pins ASPNETCORE_ENVIRONMENT=Production and
# Seed__DemoData=false itself — those .env.example development values do not
# carry into the production services, but keep them sane anyway.
# Two-phase start (Production requires a trusted proxy IP before web will boot — see §6):
docker compose -f docker-compose.prod.yml up -d postgres
GW=$(docker network inspect brokerdesk-prod_backend --format '{{(index .IPAM.Config 0).Gateway}}')
printf 'FORWARDED_HEADERS_ENABLED=true\nFORWARDED_PROXY=%s\n' "$GW" >> .env
docker compose -f docker-compose.prod.yml up -d --build
curl -fs http://127.0.0.1:${APP_PORT:-8080}/health    # expect: Healthy (DB + document storage)
```

Then provision the first platform administrator (§5), sign in over HTTPS through your proxy, and
verify the auth cookie carries the `Secure` attribute (§6). If anything above fails, the failing
step's logs are the diagnosis (`docker compose logs web`); do not add undocumented env vars to
work around a failure without recording why.

## 4. Database provisioning & migration procedure

1. Start PostgreSQL (compose `postgres` service, healthy check gates the web service).
2. The web app applies EF Core migrations at startup (retry loop, 10 × 3s, then fails startup —
   it never serves traffic on an unmigrated database). **Single instance only:** never run two
   app replicas against one database during migration; stop the old instance first.
3. Existing-database upgrades use the same path: back up first (§9), deploy the new image, start
   once, watch logs for migration entries, then health-check `/health`.
4. Migrations shipped so far are additive/constraints (see `src/BrokerDesk.Infrastructure/Migrations`);
   there is **no automated downgrade**. Rollback = restore the pre-upgrade backup (§10) and redeploy
   the previous image. Test upgrades on a restored copy first when possible.

## 5. First administrator provisioning

See `docs/production-provisioning.md` (one-time CLI inside the production image, refuses to run
twice, never prints the password, no default credentials). Rotate the provisioned password after
first sign-in. **The provisioning connection string's database must be your `POSTGRES_DB`** —
provisioning into a differently named database succeeds silently (EF creates it) and the admin
then cannot sign in to the real application database; this exact operator error was reproduced
in Round 26. If an ENVIRONMENT-aliased `POSTGRES_PASSWORD` was changed after first boot, align
the provisioning string with the credentials the running stack actually uses.

## 6. Reverse proxy & HTTPS configuration (example: Caddy / nginx concepts)

**Production startup now REQUIRES trusted forwarded headers fail-fast** (Round 27): the app
refuses to start in Production unless `ForwardedHeaders__Enabled=true` and at least one valid
`ForwardedHeaders__KnownProxies__0=<proxy IP>` is configured; invalid IPs are rejected by name.
There is no supported plain-HTTP production mode, and no silent downgrade path: after the
forwarded-headers middleware, any non-https request in Production is rejected (400,
"HTTPS required…") before routing or antiforgery can issue a cookie — `/health` is exempt
(internal probes only; restrict it at the proxy regardless).

1. Terminate TLS at the proxy; forward `Host`, `X-Forwarded-For`, `X-Forwarded-Proto: https`.
2. Determine the proxy IP **as seen from the web container** and set it before starting web:
   start only PostgreSQL first so the backend network exists, read its gateway, then start web:

   ```bash
   docker compose -f docker-compose.prod.yml up -d postgres
   GW=$(docker network inspect brokerdesk-prod_backend --format '{{(index .IPAM.Config 0).Gateway}}')
   # put in .env: FORWARDED_HEADERS_ENABLED=true  FORWARDED_PROXY=$GW
   docker compose -f docker-compose.prod.yml up -d web
   ```

   For a host proxy the peer is normally that gateway; for a Docker-internal proxy it is the
   proxy container's IP on the shared network. Never set `*`/all-interface trust.
3. Verify (safe, no credentials needed):

   ```bash
   curl -sI -H "X-Forwarded-Proto: https" -H "X-Forwarded-Host: YOUR_HOST" https://YOUR_HOST/Account/Login | grep -i set-cookie
   # antiforgery cookie line must end with: secure; samesite=strict; httponly
   curl -s -o /dev/null -w '%{http_code}\n' http://127.0.0.1:${APP_PORT:-8080}/Account/Login
   # direct plain-http to the app port must be 400 "HTTPS required" (not a login form)
   ```

**Distinguishing states (Round-27/28 behaviour — read carefully):** correct setup → forms
render, both cookies `Secure`, generated links (e.g. password-reset emails) use
`https://YOUR_HOST`. Missing forwarding → app refuses to start with a `ForwardedHeaders`
startup error. **Wrong trusted-proxy IP → forwarded headers are ignored, so the effective
scheme stays `http` and Production https enforcement rejects the request with
`400 "HTTPS required…"` — forms do not render at all** (Round 26's "links stay internal http"
symptom predates enforcement; generated links are never produced over http in Production).
Diagnose by checking, in order: the immediate peer IP the app sees (container network
gateway / proxy container IP), that `FORWARDED_PROXY` equals it, and that the proxy actually
sends `X-Forwarded-Proto: https`. Untrusted direct clients cannot spoof scheme/host — headers
apply only from the configured peer, and the forwarded host is re-validated against
`ALLOWED_HOSTS` after forwarding (the proxy must also set the original `Host` to the public
hostname). Startup logs print only counts: `Forwarded headers: enabled=True, trustedProxies=1`.

- The app itself also emits HSTS in non-Development environments and security headers
  (`Content-Security-Policy`, `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`,
  `Referrer-Policy`). Do not add a second, conflicting CSP at the proxy.

### 6.1 Document malware scanning (Round 34)

Configuration (environment): `DocumentScanner__Enabled=true`,
`DocumentScanner__Command=<executable>`, `DocumentScanner__TimeoutSeconds=30` (default).

Contract: the command is executed directly (no shell) with the uploaded bytes on **stdin**;
exit `0` = clean, `1` = infected, anything else / missing executable / timeout = unavailable.
The application kills the process tree on timeout. Behaviour:

- **Infected** → upload rejected before storage (nothing persisted, nothing downloadable).
- **Unavailable while enabled** → upload rejected fail-closed ("Document scanning is
  unavailable; upload rejected"). This includes a missing/broken scanner binary — a broken
  scanner setup therefore blocks uploads rather than silently passing files through.
- **Disabled** → uploads proceed after size/signature validation only. Treat any deployment
  running disabled as **unscanned** in your risk register.

Example with ClamAV's streaming client (the binary must exist *inside the web container* — mount
it or bake a derived image; the shipped image contains no scanner):

```bash
# .env / secret store
DocumentScanner__Enabled=true
DocumentScanner__Command=/usr/local/bin/scan-upload
DocumentScanner__TimeoutSeconds=60
# /usr/local/bin/scan-upload (mounted read-only, executable), e.g.:
#   #!/bin/sh
#   exec clamdscan --stream --config-file=/etc/clamav/clamd.conf
# clamdscan exit codes map directly: 0 clean, 1 infected, 2 error -> unavailable.
```

Startup validation: with scanning enabled the app refuses to start if the command is unset, is a directory, lacks execute permission, is not an ELF/`#!` executable, or fails a bounded empty-stdin launch probe (no document content is used); the binary must exist inside the web container.
the executable does not exist, or the timeout is outside 1–300s (fix the config; runtime also
fails closed per-upload). The command is an executable **path only** — invoked directly with no
shell and no arguments; document bytes arrive on stdin. Scanner stdout/stderr are drained with a
bounded diagnostic prefix (contents are never logged). Caller cancellation propagates as
cancellation (no file is stored); scanner timeouts kill the process tree and reject fail-closed.

Verify after enabling: upload a known-clean PDF (accepted) and a file containing the EICAR test
string if your scanner detects it, or a stub script that always exits 1 (rejected, and confirm
no file appears under the documents volume). Scanner outages are logged as warnings
(`Document scanner unavailable`) — alert on upload-rejection spikes.

## 7. Persistent storage checks

Volumes: `documents` → `/data/documents`, `dataprotection` → `/data/dataprotection`, `pgdata` →
PostgreSQL data. Before first sign-in traffic:

```bash
docker volume ls | grep brokerdesk-prod
docker run --rm -v brokerdesk-prod_documents:/data/documents alpine sh -c 'touch /data/documents/.write-test && rm /data/documents/.write-test && echo documents-writable'
docker run --rm -v brokerdesk-prod_dataprotection:/data/dataprotection alpine sh -c 'ls *.xml 2>/dev/null | head'  # keys appear after first run
```

`/health` returns JSON with a per-component breakdown (Round 29), e.g.
`{"status":"Unhealthy","checks":[{"name":"database","status":"Unhealthy"},{"name":"documents","status":"Healthy"}]}`
— exception text is never included (diagnostics are in the logs). The database probe is
single-flight with a ~3s budget (Rounds 30–32): concurrent health requests share one genuinely
in-flight underlying probe — proven by gated tests where all callers attach before the probe is
released — (results memoised for ~1s), so repeated probes during an outage cannot pile up
background operations or exhaust the connection pool — at most one probe connection is held
while it settles. Publication is race-safe (the in-flight holder is published before the probe
starts and cleared identity-checked on completion), and every created scope is disposed
exactly once by the probe that owns it, including when scope creation or DbContext resolution
itself fails — a failed probe can never poison later checks. A hung/paused PostgreSQL therefore
surfaces as 503 within ~3s per request instead of hanging the probe, and the documents check
still reports independently. Caller timeout is not the same as cancellation: if Npgsql ignores
the probe token during a stall, callers still stop waiting at the budget while the single
shared probe settles in the background (bounded to one operation; stated plainly in §40).
Probe cancellation is host-shutdown-aware. Startup also probes the DataProtection keys path for writability and fails immediately
with an actionable message if the volume is missing/unwritable or wrongly owned (app UID 1000).

Special filesystem entries (FIFOs, sockets, devices, directories with file-like names) are classified by
`fstat` mode and **preserved, never deleted and never opened blocking** (all storage opens are
non-blocking; Round 41). If reconciliation logs `suspiciousSkipped>0`, inspect those names manually —
they are in the tenant directory but are not regular documents.

Document storage containment is kernel-enforced (Round 36): opens use
`openat2(RESOLVE_BENEATH | RESOLVE_NO_SYMLINKS | RESOLVE_NO_MAGICLINKS)` relative to the
storage root — any symlink below the root (file or directory, planted or raced) is rejected
rather than followed, and reads/writes/deletes cannot escape the root. Linux x86_64/aarch64
with kernel ≥ 5.11 is required; other platforms fail closed. The root path itself may be a
symlink (your mount choice); links *below* it are never legitimate in this layout.

`/health` checks database **and** document-storage writability (a missing/unwritable documents
root returns 503). It does not check SMTP or key-ring contents — verify those per §8/§11.

**Container replacement:** recreating the web container against the same volumes preserves
documents, keys, and DB. Recreating without the volumes loses documents and keys (users are
logged out; pre-restart antiforgery/session data is unrecoverable). Treat volume deletion as
data loss.

## 8. Logging & monitoring signals

Logs go to stdout (`docker compose logs` / orchestrator log collection). Operators can determine:

- Liveness/readiness: `GET /health` → `Healthy` only when DB query **and** document-storage probe pass.
- Background failures: `Background job cycle failed`, `Renewal scan failed for tenant …`,
  `Notification dispatch: N sent, M failed` (recipient addresses are deliberately not logged).
- Migration/startup failures: `Database migration attempt failed; retrying`, `Database initialization failed`.
- Request failures generally surface as 5xx + framework logs; EF command logging is Warning-level
  in Production (no SQL values at Information).

Restrict `/health` at the proxy to your monitoring source IPs — it is unauthenticated and
reports database/storage readiness to anyone who can reach it. Log lines emitted during a request
carry a scope with `RequestId` (ASP.NET trace id) and `TenantId` (agency GUID, `-` when anonymous);
the exception handler's own log line sits outside that scope but still carries ASP.NET's built-in
RequestId scope. No passwords, tokens, cookies, connection strings or document contents are logged
(EF sensitive-data logging is off; parameters render redacted).

Alert on: `/health` non-200 for >2 minutes, repeated background-cycle failures, notification
failures trending up, container restarts (`docker inspect` restart count), disk usage of the
three volumes. No metrics/tracing platform is bundled; scrape logs + health externally.

## 9. Backup procedure

```bash
./scripts/prod-backup.sh   # publishes ONE backup-set directory: ./backups/brokerdesk-<ts>/
```

**Layout:** each successful run publishes a single directory `brokerdesk-<UTC timestamp>/`
containing `brokerdesk-<ts>.dump`, `documents-<ts>.tgz`, `dataprotection-<ts>.tgz` and
`brokerdesk-<ts>.manifest.txt` (SHA-256 + size per artifact). A complete backup set is exactly
such a directory whose manifest verifies (§10). Loose artifact files not in a `brokerdesk-<ts>/`
directory with a matching manifest are **not** a complete set — e.g. leftovers from an interrupted
run under a hidden `.staging-*` name, which the script deletes on failure/interruption.

**Publication protocol and guarantees:** artifacts are generated and integrity-validated inside a
hidden staging directory (mode `0700`) on the same filesystem, the manifest is generated from the
validated staged artifacts, and the set is published with a **single
`renameat2(RENAME_NOREPLACE)` directory rename** — create-or-fail is part of the rename itself, so
a destination created concurrently after any existence check makes publication fail cleanly
instead of nesting staging inside it (the check-then-`mv` race, closed in Round 23 with
deterministic race tests). Directory rename is atomic on one filesystem: observers see either no
`brokerdesk-<ts>` directory or the complete set. This is not multi-file transactional atomicity
in the database sense — the guarantee is specifically that no *partially published final set* can
appear, and a failed attempt (dump, archive, validation, manifest, disk-space, or publish
failure) exits non-zero with a stage-tagged message, cleans its staging directory, and leaves
older sets untouched. An existing set directory is never overwritten (the timestamp suffix
increments instead). **Platform assumptions:** Linux on x86_64 or aarch64 with `perl` available
for the syscall (the script fails closed at the publish stage otherwise); staging and destination
must be on the same filesystem (guaranteed by construction — both live under the backup dir).

**Configuration:** `POSTGRES_DB`/`POSTGRES_USER` come from the process environment if set,
otherwise from `.env` in the repo root; an unsourceable `.env` or missing required variables fail
immediately with exit code 2 (secrets are never printed). The script also verifies the expected
volume names (`<project>_<volume>`) exist and the destination has ≥100 MiB free.

Schedule it (cron/systemd timer) with retention you choose (e.g. 14 daily + 4 weekly). **Local
`./backups/` is not disaster recovery** — host loss takes the backups with it. Copy each completed
set directory off-host (e.g. `rsync -a backups/brokerdesk-<ts>/ user@backup-host:/srv/brokerdesk-backups/`
or your object-storage sync), encrypt in transit and at rest, and verify on the other side with
`prod-restore-verify.sh` against a reachable PostgreSQL there. Backups contain customer/financial
data and encryption keys — encrypt at rest and restrict access accordingly (set directories are
mode `0700`; keep them that way). Prune old `brokerdesk-*` set directories only after a newer set
has passed `prod-restore-verify.sh`. Off-host copying itself is operator tooling and is not
performed or verified by anything in this repository.

## 10. Restore procedure

1. **Verify first (safe, recommended before any real restore):**
   `./scripts/prod-restore-verify.sh ./backups/brokerdesk-<ts>`
   The argument is the backup-set **directory**. Before restoring anything it validates the
   manifest: exactly one manifest, exactly the three expected artifacts, SHA-256 and size per
   artifact verified, malformed/duplicate/unexpected entries rejected. It then restores into
   disposable destinations only — PostgreSQL into a throwaway database (migration history, table
   count and `Tenants` readability asserted), documents into a temp directory (integrity +
   readability + counts), DataProtection keys into a temp directory (≥1 `*.xml` key file,
   readable and key-shaped). Corrupt/missing/tampered artifacts fail non-zero with cleanup
   (throwaway DB dropped, temp dirs removed); live DB and volumes are never touched. Verified
   end-to-end in Rounds 21–22, including failure injection at every backup stage.
   **Not proven by this script:** application-level recovery — that a restored key ring actually
   decrypts pre-restart cookies/antiforgery tokens, and that users can sign in and download
   documents. After any real restore, smoke-test sign-in and one document download (§12).
2. **Interrupted backups:** a killed run may leave a hidden `.staging-brokerdesk-*` directory;
   no final `brokerdesk-*` set is published by an interrupted attempt. Delete stale `.staging-*`
   directories older than your longest plausible backup window.
3. **Real restore:** stop the web service, drop/recreate the production database, restore the
   dump with `pg_restore`, restore the `documents` and `dataprotection` volume contents from the
   same backup set, then start the web service and check `/health` + sign-in. Extract the volume
   archives **as root preserving ownership** (e.g. `docker run --rm -v <vol>:/dst -v <setdir>:/src:ro
   alpine sh -c 'tar xzf /src/documents-*.tgz -C /dst'`): the app runs as UID 1000, and archives
   extracted as an unprivileged user can leave DataProtection key files unreadable by the app
   (600, wrong owner), which breaks sessions/antiforgery after restart.
4. **End-to-end drill (automated):** `scripts/e2e-recovery-verify.sh` performs the whole
   disaster scenario against disposable stacks — fresh stack, provisioned admin, agency/customer
   created through the UI, document uploaded through the app, real backup + archive verification,
   complete destruction (containers + volumes), fresh empty stack (pre-disaster cookie correctly
   rejected), restore, then acceptance of the *same* pre-disaster cookie, fresh login, and a
   byte-identical document download. It runs in CI on every push. This is the application-level
   recovery evidence; archive-level checks alone (step 1) do not prove it.
5. **Consistency:** artifacts in one set are captured minutes apart, not atomically. A document
   uploaded mid-backup may exist as a file without a DB row (orphan, harmless) or a DB row without
   a file (download fails for that document). Prefer restoring all artifacts from the same set;
   reconcile orphans manually if needed. Accidental-deletion recovery depends solely on backup
   age — there is no soft-delete/recycle bin for documents beyond financial-record retention in
   the DB.
6. After restore, rotate nothing by default, but re-check SMTP and proxy settings, then run the
   full test suites against the restored stack if it is staging.

## 11. Upgrade procedure

1. `./scripts/prod-backup.sh` and restore-verify the published backup-set directory.
2. `docker compose -f docker-compose.prod.yml build web` (new image), stop the web service.
3. Start the new image (single instance). Watch for migration log lines; confirm `/health`.
4. Provisioning CLI is not needed again (refuses duplicates); sign in and smoke-check one
   financial flow and one document download.
5. Rollback: redeploy previous image **and** restore the pre-upgrade backup (schema may have
   moved forward; code-only rollback across a migration boundary is unsupported).

## 12. Incident response basics

- **App down:** check `/health`, container logs, DB health (`pg_isready` in compose healthcheck),
  disk space on volumes. Restarting the web container is safe (jobs are lease-claimed and idempotent;
  notification sends are at-least-once).
- **DB down:** app startup retries migrations 10×3s then exits; compose restarts it
  (`restart: unless-stopped`). Fix PostgreSQL first; do not hand-edit rows to "repair" financial
  data — use the application's reversal/void flows so the audit trail stays intact.
- **Suspected credential compromise:** reset the affected user's password (Team administration),
  review `AuditLogs` for the actor, rotate SMTP/DB secrets in the secret store and restart.
  DataProtection key rotation forces all sessions/antiforgery tokens invalid — acceptable in an
  incident; back up current keys first if forensic continuity matters.
- **Malicious upload suspected:** documents are outside the web root, served only after
  authorization with canonical content types and `nosniff`; still quarantine the file from the
  storage volume and audit `Document.Upload`/`Document.Download` rows for the actor.

## 13. Known limitations (do not rediscover these during an incident)

- Single-instance only (see §1). No multi-replica support.
- No malware scanning of uploads — deployment prerequisite (§2 #3), not a code feature.
- Email is at-least-once; `Sent` means SMTP accepted the message.
- Auth rate limiting is per-instance fixed-window (10/min default); put real abuse limits at the proxy.
- Health covers DB + document storage, not SMTP relay or key-ring sanity.
- Backup/restore across artifacts is near-atomic, not transactional (§10.3).
- No jurisdiction-specific tax/compliance rules are implemented or claimed; demo rating/tax
  defaults must be legally configured before handling real customer data.
- No EF transient-retry is applied to database commands (Round 24): EF's retrying execution
  strategy cannot wrap the explicit transactions the services use, so transient DB failures
  surface as errors/5xx for restart-and-retry at the infrastructure level. Do not re-add
  `EnableRetryOnFailure` without wrapping units of work in an execution strategy.
- Uploads publish via a GUID temp object + atomic rename, with the file flushed before publication
  and the tenant directory flushed after, so a *completed* upload is durable across power loss on
  filesystems honouring `fsync` (Round 38). A process kill mid-write can still orphan a hidden
  `.tmp-*` file, and a kill after publication but before metadata commit can orphan a complete
  GUID file. The background cycle reconciles per tenant in bounded batches (Round 40): an unlocked
  snapshot nominates candidates, then each batch of ≤200 re-acquires the tenant-row lock (the same
  lock uploads hold), re-reads the referenced set, existence-rechecks each candidate, and deletes
  only still-unreferenced eligible objects before committing — uploads proceed between batches and
  can never lose a race to a stale snapshot. `.tmp-*` older than 24h and unreferenced GUID files
  older than 7 days are deleted; referenced files, young files, symlinks and unknown names are never
  auto-deleted; metadata rows with missing files are counted and warned (restore those bytes from
  backup). Sweeps are capped (20 batches/cycle; remainder converges next cycle, reported as
incomplete=true). Every sweep logs one completion line per tenant with duration, enumerated
count, batches, and all counters (deleted temp/orphans, failed deletions, suspicious skips,
inspection failures, missing referenced, unknown kept) — Warning when anything was deleted,
failed, suspicious, missing or incomplete, Information for a clean zero-result sweep.
Special entries (FIFOs, sockets, devices, directories, symlinks) are classified by `fstat`
and always retained; a growing suspicious/unknown count means something non-document is being
written into the volume — investigate manually. Do not hand-delete GUID
  finals by age — let reconciliation do it. If reconciliation deletion hits an identity mismatch
  (file swapped mid-operation), the object is restored to its original name or, if that name is
  occupied by then, preserved under a hidden `.del-*` name for manual inspection — never silently
  dropped; treat any `.del-*` survivors as an operator investigation item, not garbage.
- `Seed:DemoData` and the Development config file (`appsettings.Development.json`, incl. demo
  passwords) must never be used in a Production deployment; startup now refuses demo seeding in
  Production, but `ASPNETCORE_ENVIRONMENT=Development` in production would bypass several
  protections (error pages, HTTPS) — treat the environment value as a security setting.

## 14. Deployment checklist

**Mandatory before first real user:**
- [ ] TLS proxy in front; app port bound privately; forwarded headers on with the correct proxy IP
- [ ] `ALLOWED_HOSTS` set; sign-in cookie verified `Secure` over the public URL
- [ ] Secrets unique/random, supplied via secret store; `Seed__DemoData=false`
- [ ] Platform admin provisioned via CLI; password rotated after first sign-in
- [ ] Volumes verified writable (§7); `/health` returns `Healthy`
- [ ] Backup job scheduled; one restore verified with `prod-restore-verify.sh`
- [ ] Malware scanning arrangement for uploads documented and operating
- [ ] Log collection + health alerting wired (§8)
- [ ] SMTP relay sending test notification successfully

**Optional improvements:** external metrics/tracing, WAF/rate limiting at proxy, automated
off-host backup encryption/rotation tooling, object-storage migration for a future
multi-instance topology.
