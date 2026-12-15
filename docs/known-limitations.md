# BrokerDesk — Known Limitations & Honest Gaps

Last reviewed: 2026-12-16 (final release-candidate closure). Nothing below is hidden; several items are deliberate v1 boundaries documented in ADRs.

## Integrations (none fabricated)

- **Carriers:** no live insurer APIs/portals. Quotations and underwriting/claim decisions are *recorded* (manually received offers; carrier outcomes entered with references). A commercial deployment needs per-carrier integration work.
- **Payments:** no bank/payment-gateway processing or statement import. BrokerDesk records and reconciles receipts manually with references.
- **Email:** SMTP only (Mailpit locally). No provider-specific templates, bounce handling or deliverability tooling; `Sent` means SMTP-accepted, nothing more.

## Documents & files

- Storage is a local Docker volume (`LocalDocumentStorage`). The `IDocumentStorage` seam allows MinIO/S3 later (ADR-003), but multi-replica deployments need that swap — a single container's volume is the v1 assumption.
- Malware scanning is operator-supplied and **disabled unless configured**: uploads always validate size (while streaming, 10 MB cap) and content signatures against extensions (signature checks are not malware scanning). An operator may enable `DocumentScanner:*` with their own scanner executable (startup-validated; stdin-bytes contract, fail-closed verdicts — runbook §6.1); leaving it disabled is an explicit no-scanning operator choice. No image processing or PDF generation libraries either: quotations/receipts/statements are printable HTML (browser print → PDF).
- Notification dispatch is at-least-once (durable claim/lease/retry/dead-letter protocol; a crash between SMTP acceptance and the completion update can re-send — documented, regression-tested). Exactly-once email is not claimed.

## Background processing

- In-process `BackgroundService` polling every 2 minutes (ADR-004 as amended). Notification dispatch now uses atomic DB claiming with leases/tokens/backoff/dead-letter, so multiple workers cannot double-process a row *in the claim*; end-to-end duplicate sends remain possible only in the SMTP-accept→DB-completion crash window (at-least-once, documented). Safe for the intended single-instance v1; scale-out should still move to Hangfire/Queues keeping the same idempotent services.

## Business-rule simplifications

- **Commission recognition** is pro-rated on total eligible premium received (capped at full entitlement; order-independent and idempotent). Carrier agreements that pay on *invoiced* rather than *received* premium are not modelled. Carrier payments allocate partially across entries via persistent allocation rows (unapplied balances derived); voiding a payment after settlement reverses allocations and posts clawback adjustment entries — but automatically recovering cash already received from the carrier is an operational process (tracked as clawback-recoverable), not an automated repayment.
- **Premium calculation** uses configurable demo rating (flat + per-1,000). Real filed rates, risk-based rating factors, discounts/loadings and territory rules are configuration/integration work, not present.
- **Tax** is a single tenant-default rate applied uniformly; per-product/jurisdiction tax rules are not modelled (demo default 0%).
- **Renewal** creates work items/reminders; issuing the renewed policy remains a manual proposal/issuance flow (no one-click renewal policy generation).
- **Claims** record insurer decisions; there is no coverage verification against policy wording/exclusions engine.

## Platform/ops

- Timestamps stored UTC; UI displays UTC-labelled times (tenant timezone is stored on the tenant but display conversion is partial — listed as backlog in `IMPLEMENTATION_STATUS.md`).
- Production profile expects a TLS terminator in front with `ForwardedHeaders` enabled for the trusted proxy (round 20; HTTPS redirection logs a warning when no HTTPS port is bound in the container). Full topology, prerequisites and procedures: `docs/production-runbook.md`.
- Auth rate limit is per-instance fixed-window; behind multiple replicas use gateway limiting.
- Health check covers the database and document-storage root (names/statuses only, no exception text; not SMTP), appropriate for liveness/readiness of the web tier. The endpoint is unauthenticated by design — restrict it at the proxy (runbook §8).

## Testing limits

- E2E tests drive the real MVC/HTTP pipeline through `WebApplicationFactory` (TestServer) — they do **not** automate a real browser (no Playwright). Browser-only behaviours (JS enhancements) are progressive-only and manually verifiable.
- Most integration/E2E tests run on SQLite (provider swapped), but PostgreSQL-specific behaviours (`numeric` semantics, row-lock interleavings, tenant-lock contention) are additionally proven by dedicated real-PostgreSQL suites (smoke, concurrency, hardening) that run in CI against a real database and fail loudly if their connection-string env var is unset. SQLite evidence is never presented as PostgreSQL lock proof. The native ARM64 CI job runs the filesystem/ops subset on a real aarch64 runner; the full suite runs on x86-64.
- Token bucket: auth rate-limit default (10/min) is raised in tests via `RateLimiting:AuthPermitLimit`.

## Dependencies

- Microsoft packages pinned to **10.0.16** (latest .NET 10 patch line checked at build time) after 10.0.1 advisories. SQLite is referenced only by the test projects (the web app registers PostgreSQL unconditionally; tests swap the provider), so test-only transitive warnings (SQLitePCLRaw) do not ship in the production image. Re-check with `dotnet list package --vulnerable` in CI and bump as patches land.
- Npgsql EF provider pinned to 10.0.0 (net10.0-compatible line; 11.x targets net11.0).

## Compliance

No jurisdiction-specific tax, disclosure, data-residency or retention rules are implemented or claimed. Demo defaults (BDT, Asia/Dhaka, 0% default tax) are placeholders to configure and legally verify before selling/deploying with real customer data. See `docs/security-overview.md`.
