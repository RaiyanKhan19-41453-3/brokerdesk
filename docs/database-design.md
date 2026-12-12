# BrokerDesk — Database Design

PostgreSQL (production/dev Docker), EF Core 10, code-first migrations (`InitialCreate`). Money is `decimal` mapped to `numeric(18,2)`; no floating point anywhere. Timestamps are UTC (`DateTime` UTC values).

## Tenancy

Every business table has `TenantId` (FK to `Tenants`, delete-restrict). `AppDbContext` applies global query filters (`IsPlatformAdmin || TenantId == current tenant`) — isolation is a data-layer boundary (ADR-002). All FKs use `DeleteBehavior.Restrict`: historical/financial rows are never cascade-deleted.

## Entity map (grouped)

```mermaid
erDiagram
    Tenant ||--o{ Customer : owns
    Tenant ||--o{ InsuranceCarrier : owns
    Tenant ||--o{ InsuranceProduct : owns
    InsuranceCarrier ||--o{ InsuranceProduct : offers
    InsuranceCarrier ||--o{ CommissionAgreement : terms
    Customer ||--o{ Quotation : requests
    Quotation ||--o{ QuotationOption : has
    QuotationOption }o--|| InsuranceCarrier : from
    Quotation ||--o| Proposal : becomes
    Proposal ||--o{ ProposalHistory : tracks
    Proposal ||--o| Policy : issued_from
    Policy ||--o{ PolicyEndorsement : amended_by
    Policy ||--o{ PolicyHistory : tracks
    Policy ||--o{ PolicyRenewal : renews_via
    Policy ||--o{ Payment : paid_by
    Customer ||--o{ Payment : pays
    Payment ||--o{ FinancialLedgerEntry : posts
    Payment ||--o{ CommissionEntry : earns
    CommissionEntry }o--|| InsuranceCarrier : owed_by
    Tenant ||--o{ CommissionPayment : receives
    Policy ||--o{ Claim : may_have
    Claim ||--o{ ClaimHistory : tracks
    StoredDocument }o--|| Customer : linked_to
    Notification }o--|| Customer : to_customer
    AuditLog }o--|| Tenant : scoped_to
```

Core entities: `Tenant`, `Customer` (+`CustomerNote`, `CustomerActivity`), `InsuranceCarrier`, `InsuranceProduct`, `CommissionAgreement`, `Quotation` (+`QuotationOption`), `Proposal` (+`ProposalHistory`), `Policy` (+`PolicyEndorsement`, `PolicyHistory`), `PolicyRenewal`, `Payment`, `FinancialLedgerEntry`, `CommissionEntry`, `CommissionPayment`, `Claim` (+`ClaimHistory`), `StoredDocument`, `Notification`, `AuditLog`, plus ASP.NET Identity tables with `ApplicationUser.TenantId/CustomerId/FullName/IsActive`.

## Integrity rules

- **Uniqueness:** per-tenant document numbers — `(TenantId, Number)` on Quotation/Proposal/Policy/Claim, `(TenantId, ReceiptNumber)` on Payment; `(TenantId, Email)` on Customer; `(TenantId, Code)` on Carrier; `Tenants.Slug` global; `(TenantId, CycleKey)` on PolicyRenewal; `Notification.IdempotencyKey` global; `CommissionEntry.IdempotencyKey` global; `(TenantId, IdempotencyKey)` on Payment (nullable keys may repeat as NULL in PostgreSQL).
- **Indexes:** `(TenantId, Status, EndDateUtc)` on Policy (renewal scans/dashboards), `(TenantId, Status, ExpiresAtUtc)` on Quotation, `(TenantId, Status)` on Claim, ledger `(TenantId, ReferenceType, ReferenceId)`, documents `(TenantId, EntityType, EntityId)`, audit `(TenantId, CreatedAtUtc)`, product `(TenantId, CarrierId, IsActive)`.
- **Concurrency:** `RowVersion` concurrency tokens on `Policy`, `Payment`, `CommissionEntry`.
- **Auditability:** append-only `FinancialLedgerEntry` (corrections are reversal rows), `AuditLog`, and per-entity history tables (Proposal/Policy/Claim). No hard deletes in application flows.
- **Currency safety:** every money row stores `CurrencyCode` (3 letters, validated). Services reject cross-currency payment/policy mixes and never aggregate currencies (reports group by currency).

## Migrations & seeding

- Create: `docker compose exec web dotnet ef migrations add <Name> --project src/BrokerDesk.Infrastructure --startup-project src/BrokerDesk.Web` (design-time factory in `AppDbContextFactory`).
- Apply: automatic at startup (`Database.MigrateAsync` with retry) in both dev and prod; SQLite (tests only) uses `EnsureCreated`.
- Seed: `SeedData.SeedAsync` runs only when `Seed:DemoData=true` (dev compose default), is idempotent (skips when the demo tenant slug exists), and never runs in production composition.
