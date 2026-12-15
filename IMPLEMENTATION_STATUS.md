# BrokerDesk — Implementation Status

Last updated: 2026-12-12 (security-remediation session; see `SECURITY_REMEDIATION_REPORT.md`)

> **Remediation note:** a hostile-audit pass landed after the initial build — server-side role matrix (P0 privilege-escalation fix), tenant-scoped identity/audit queries + write-side tenant validation, immediate session invalidation (security stamps), chronological/idempotent commission recognition with clawback adjustments and persistent partial allocations, durable lease-based notification dispatch, production provisioning CLI, signature-validated documents, concurrency-safe numbering, deliberate decimal precision, and Docker/CI permission fixes. Test suite grew 35 → **271 tests** (including real-PostgreSQL smoke/concurrency/hardening suites). Details, severities and evidence: `SECURITY_REMEDIATION_REPORT.md`.

## Summary

BrokerDesk is implemented as a .NET 10 ASP.NET Core MVC modular monolith (Domain / Application / Infrastructure / Web), PostgreSQL via EF Core 10, ASP.NET Core Identity, Razor views, Docker-only development (SDK + PostgreSQL + Mailpit containers). The full insurance brokerage lifecycle is implemented as working vertical slices, not placeholder screens.

## Completed modules

| Module | Status | Notes |
|---|---|---|
| Multi-tenant agencies | ✅ | Shared DB + `TenantId` on every business entity; EF global query filters enforce isolation at the data layer; platform admin bypass; cross-tenant tests. |
| Identity & RBAC | ✅ | Roles: PlatformAdministrator, AgencyOwner, AgencyAdministrator, Agent, OperationsOfficer, FinanceOfficer, ClaimsOfficer, Customer. Policies + server-side enforcement. Login lockout, password reset via queued email, user admin (create/roles/activate/deactivate), customer self-registration. |
| CRM | ✅ | Individual/business customers, search/filter/pagination, CSV export, 360° profile (policies, quotes, claims, payments, notes, activities, documents), notes/follow-ups. |
| Carriers & products | ✅ | Carrier directory + configurable product catalog (motor, travel, property, SME, health), coverage/exclusions/limits/deductibles, demo rating fields, commission agreements. |
| Quotations | ✅ | Full workflow, illustrative premium calculator with stored breakdown, manual carrier offers with recomputed tax/totals, side-by-side comparison page, accept/reject, expiry, printable summary. |
| Proposals & underwriting | ✅ | Create from accepted quote only; explicit status transitions with history; carrier decisions recorded; policy issuance only after carrier approval (idempotent). |
| Policies | ✅ | Lifecycle (Pending/Active/Expired/Lapsed/Cancelled/Renewed), endorsements adjusting premium with history, status transitions. |
| Renewals | ✅ | Idempotent background scan per tenant (CycleKey unique), configurable reminder offsets (30/15/7/0 default), queue UI, manual scan trigger, reminder notifications. |
| Payments & ledger | ✅ | Receipt recording (idempotency keys), append-only ledger, void-with-reversal, per-currency outstanding receivables, printable receipts. |
| Commissions | ✅ | Agreement resolution (product > carrier > product default), percentage/fixed, recognition on premium receipt (pro-rated, idempotent per payment), carrier payments allocated FIFO, per-currency summaries, statements. |
| Claims | ✅ | FNOL (staff + customer portal), insurer-driven status machine, separate estimated/approved/paid amounts, timeline, evidence documents, customer email updates on decision changes. |
| Documents | ✅ | Upload (type/size validation, SHA-256), storage outside web root on Docker volume, authorized downloads with audit entries, customer ownership checks. |
| Notifications | ✅ | DB-backed queue, SMTP via Mailpit in dev, Sent only after SMTP acceptance, failure reasons retained, dispatch job + manual dispatch. |
| Dashboard & reporting | ✅ | Role-scoped dashboard from live data (KPIs, per-currency money, business-line/month bars, renewals, recent audit activity); premium production, conversion, receivables, agent performance, claims breakdown, commission reports; CSV export. |
| Customer portal | ✅ | Own policies/quotes (accept offers)/payments/claims (FNOL + evidence upload + tracking)/documents/notifications; ownership enforced in queries + tests. |
| Learning Center | ✅ | In-app lessons (brokerage lifecycle, glossary, quotes/premiums, money & commissions, policies/renewals, claims) plus contextual help boxes. |
| Audit trail | ✅ | Append-only audit log written by services for significant actions; agency-owner viewer. |
| Docker dev + prod | ✅ | `docker-compose.yml` (SDK watch + postgres + mailpit), multi-stage production `Dockerfile`, `docker-compose.prod.yml` verified on a fresh database. |
| Seed data | ✅ | Deterministic fictional demo agency (BDT, Asia/Dhaka), 4 fictional carriers, 8 products, 8 customers, policies incl. expiring/expired/lapsed, payments, commissions, claims in several states, second tenant for isolation demos. Dev-only, gated by `Seed:DemoData`. |

## Test results (all run inside Docker)

| Suite | Result | Command |
|---|---|---|
| Unit tests (domain calculators, state machines, money rules) | **19 passed, 0 failed** | `docker compose exec web dotnet test tests/BrokerDesk.UnitTests` |
| Integration + security/financial/ops regression tests (role-matrix forgery, tenant isolation incl. audit/users/write-side, session invalidation, registration activation, commission chronology/clawback/allocations, currency & overpayment, numbering concurrency, notification leases/retries, document signatures/paths/orphans, real-PostgreSQL lock/concurrency suites, native ABI boundary) | **247 passed, 0 failed** | `docker compose exec web dotnet test tests/BrokerDesk.IntegrationTests` |
| End-to-end workflow tests (5 required scenarios over the real HTTP/MVC pipeline) | **5 passed, 0 failed** | `docker compose exec web dotnet test tests/BrokerDesk.E2ETests` |
| PostgreSQL smoke (dedicated DB: migrations, precision round-trip, financial flow) | **1 passed** | `BROKERDESK_TEST_POSTGRES_BASE=… dotnet test --filter PostgresSmokeTests` |
| Production Docker build + provisioning CLI + fresh-DB startup | ✅ health 200, PA login works, duplicate bootstrap refused (exit 2), 0 tenants seeded | `docker build` + CLI inside production image |

Total: **271 automated tests passing** in the default suite (19 unit + 247 integration + 5 E2E; PostgreSQL suites run in CI with the env set, and Docker-only suites fail loudly without it). E2E tests drive the real HTTP pipeline via `WebApplicationFactory` (TestServer) rather than a browser; see `docs/known-limitations.md`. Full remediation evidence: `SECURITY_REMEDIATION_REPORT.md`.

## Known defects / limitations (honest list)

See `docs/known-limitations.md`. Headlines: no real carrier/banking integrations (by design — recorded manual decisions instead); document storage is a local volume behind `IDocumentStorage` (MinIO/S3 swap-ready); background processing is an in-process hosted service (no Hangfire/Redis — justified for a modular monolith); quotation/receipt "PDF" is a printable HTML view; commission recognition is pro-rated on premium receipt (documented simplification); `AgentPerformance` and a few report views are per-currency text rather than charts. No known failing tests at time of writing.

## Architectural decisions

- ADR-001 modular monolith, four projects (`docs/adr/`).
- ADR-002 shared-database tenancy with EF query filters + per-query customer scoping.
- ADR-003 filesystem document storage behind an interface.
- ADR-004 in-process idempotent background jobs (no external broker).

## Package currency note

Microsoft packages were bumped from 10.0.1 to **10.0.16** after build warnings flagged known advisories (GHSA-47j5-f64q-w7xc, GHSA-fq9x-gv3c-8fxr) in Identity 10.0.1; the full test suite passes on 10.0.16. Remaining restore warnings (SQLitePCLRaw transitive, Pkcs transitive) are test/transitive-only and tracked in known-limitations.

## Remaining (post-v1 backlog)

Browser-driven Playwright E2E; MinIO/S3 storage provider; carrier API integrations; payment gateway reconciliation files; renewal quotation deep-linking; multi-currency dashboard charts; email templates; tenant timezone-aware display formatting (timestamps stored UTC, displayed as UTC-labelled local strings in places).
