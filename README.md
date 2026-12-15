# BrokerDesk

**Insurance Brokerage & Agency Management SaaS** — a production-grade, multi-tenant ASP.NET Core MVC (.NET 10) application for independent insurance agencies and brokerage firms: CRM, carriers & products, quotations with transparent premium calculation and side-by-side comparison, proposals/underwriting tracking, policy administration, renewals, payments & ledger, commissions, claims, documents, notifications, reporting, a customer portal, and an in-app Learning Center.

> BrokerDesk serves agencies/brokers working **with** insurers. It records carrier quotations and carrier underwriting/claim decisions — it does not underwrite risk or approve claims, and it contains no fabricated carrier or banking integrations. Demo carriers, customers and premium rates are fictional and labelled as such.

**Everything runs in Docker.** You need only Docker + Docker Compose on your machine — no .NET SDK, Node, or database installs.

## Quick start (development)

```bash
cp .env.example .env

docker compose up --build -d

docker compose ps
docker compose logs -f web
```

Then open:

- **App:** http://localhost:8085 (change `APP_PORT` in `.env` if 8085 is taken)
- **Mailpit (local email):** http://localhost:8025
- **PostgreSQL:** `localhost:5433` (user `brokerdesk`, see `.env`)

The app migrates the database automatically and seeds a fictional demo agency (BDT, Asia/Dhaka) so the dashboard is populated immediately. Hot reload is on (`dotnet watch` in the dev container).

Stop / reset:

```bash
docker compose down            # keep data
docker compose down -v         # delete database, documents and keys (fresh reseed next start)
```

## Demo logins (development only)

| Role | Email | Password |
|---|---|---|
| Platform administrator | `admin@brokerdesk.local` | `Admin123!` |
| Agency owner | `owner@demo.local` | `Owner123!` |
| Agent | `agent@demo.local` | `Agent123!` |
| Finance officer | `finance@demo.local` | `Finance123!` |
| Claims officer | `claims@demo.local` | `Claims123!` |
| Operations officer | `ops@demo.local` | `Ops123!!` |
| Customer (Tanvir Rahman) | `customer@demo.local` | `Customer123!` |

A second demo agency (`owner@second.local` / `Owner123!`) exists to demonstrate tenant isolation. Passwords are configurable via `SEED_PASSWORD_*` in `.env` and are **never** seeded when `SEED_DEMO_DATA=false` (the production compose file sets this).

## Day-to-day Docker commands

All .NET/EF/test commands run **inside** the web container:

```bash
# Logs / status / shell
docker compose logs -f web
docker compose exec web bash

# EF Core migrations
docker compose exec web dotnet ef migrations list --project src/BrokerDesk.Infrastructure --startup-project src/BrokerDesk.Web
docker compose exec web dotnet ef migrations add AddThing --project src/BrokerDesk.Infrastructure --startup-project src/BrokerDesk.Web
docker compose exec web dotnet ef database update --project src/BrokerDesk.Infrastructure --startup-project src/BrokerDesk.Web

# Tests (unit + integration + end-to-end workflow tests)
docker compose exec web dotnet test BrokerDesk.slnx
docker compose exec web dotnet test tests/BrokerDesk.UnitTests/BrokerDesk.UnitTests.csproj
docker compose exec web dotnet test tests/BrokerDesk.IntegrationTests/BrokerDesk.IntegrationTests.csproj
docker compose exec web dotnet test tests/BrokerDesk.E2ETests/BrokerDesk.E2ETests.csproj

# Database shell (via the postgres container)
docker compose exec postgres psql -U brokerdesk -d brokerdesk_dev

# Convenience scripts
./scripts/run-tests.sh         # full suite in container, clear pass/fail summary
./scripts/reset-dev.sh         # stop + wipe dev volumes for a clean reseed
```

## Production

```bash
# .env must define real POSTGRES_DB / POSTGRES_USER / POSTGRES_PASSWORD (and SMTP_*)
docker compose -f docker-compose.prod.yml up --build -d
```

Multi-stage build: .NET SDK publish → minimal ASP.NET runtime image (non-root, no SDK). Migrations apply on startup; demo seeding is off. Put TLS in front of the app (the container serves HTTP on 8080).

**First administrator (one-time):** production ships with no accounts. Provision the first platform administrator with the bundled CLI (refuses to run twice), then sign in and rotate the password:

```bash
docker run --rm --network brokerdesk-prod_backend --entrypoint dotnet \
  -e "ConnectionStrings__DefaultConnection=Host=postgres;Port=5432;Database=<db>;Username=<user>;Password=<secret>" \
  -e "PROVISION_ADMIN_EMAIL=admin@your-agency.example" \
  -e "PROVISION_ADMIN_PASSWORD=<strong-secret>" \
  brokerdesk-prod-web /app/provisioning/BrokerDesk.Provisioning.dll
```

Full procedure: `docs/production-provisioning.md`. Security/financial hardening and its evidence: `SECURITY_REMEDIATION_REPORT.md`.

## Architecture at a glance

```
src/
  BrokerDesk.Domain/          entities, premium/commission calculators, explicit workflow state machines
  BrokerDesk.Application/     business services (CRM, quotations, proposals/policies, payments, commissions,
                              claims, renewals, notifications, documents, dashboard) + ports/interfaces
  BrokerDesk.Infrastructure/  EF Core AppDbContext (tenant query filters), Identity, migrations, seed,
                              SMTP + filesystem storage adapters, background renewal/email job
  BrokerDesk.Web/             ASP.NET Core MVC controllers + Razor views, auth policies, tenant middleware
tests/
  BrokerDesk.UnitTests/       domain calculators, money rules, state machines (19 tests)
  BrokerDesk.IntegrationTests/ auth, authorization, tenant isolation, IDOR, payments→commission, documents,
                              security/financial/notification/document regression suites + real-PostgreSQL smoke/concurrency/hardening suites (247; CI also runs the ops subset natively on ARM64)
  BrokerDesk.E2ETests/        5 end-to-end business scenarios over the real HTTP pipeline (5)
docs/                         domain guides, glossary, workflows, financial model, architecture,
                              database design, security, .NET learning guide, ADRs, demo script, limitations
```

Key design points: modular monolith (ADR-001); shared-database tenancy enforced by EF global query filters (ADR-002); documents on a private volume behind `IDocumentStorage` (ADR-003); idempotent in-process background jobs (ADR-004). Money is always `decimal` with an explicit currency; financial records are append-only with reversal-based corrections.

## Documentation map

- `docs/product-overview.md` — product scope and modules
- `docs/architecture.md` — system design + diagrams
- `docs/database-design.md` — schema, integrity rules, ER diagram
- `docs/security-overview.md` — auth, policies, tenancy, audit
- `docs/insurance-domain-guide.md`, `insurance-glossary.md`, `insurance-business-workflows.md`, `insurance-financial-model.md` — the insurance domain, taught properly
- `docs/dotnet-learning-guide.md` — how this codebase uses MVC/EF/Identity/jobs/Docker, file by file
- `docs/portfolio-demo-script.md` — 10-minute guided demo
- `docs/known-limitations.md` — honest gaps (integrations, storage, simplifications)
- `IMPLEMENTATION_STATUS.md` — delivered modules, test results, backlog

## Configuration reference

Environment variables (see `.env.example`): `POSTGRES_DB/USER/PASSWORD/PORT`, `APP_PORT`, `MAILPIT_UI_PORT/SMTP_PORT`, `SEED_DEMO_DATA` + `SEED_PASSWORD_*`, plus app-level `ConnectionStrings__DefaultConnection`, `Smtp__*`, `DocumentStorage__RootPath`, `DataProtection__KeysPath`, `BackgroundJobs__Enabled`, `RateLimiting__AuthPermitLimit`.

## Troubleshooting

- **Port already allocated:** change `APP_PORT` (or `POSTGRES_PORT`/`MAILPIT_*`) in `.env`, then `docker compose up -d`.
- **Permission errors after root-run builds:** artifacts created by ad-hoc `docker run` SDK containers are root-owned. Clean them from a root container once: `docker run --rm -v "$PWD:/work" -w /work mcr.microsoft.com/dotnet/sdk:10.0 bash -c 'find /work -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} +'` — or run `./scripts/...` workflows through Compose (uid 1000) as documented.
- **App slow on first start:** restore + build inside the container takes a minute or two; watch `docker compose logs -f web` until "Now listening".
