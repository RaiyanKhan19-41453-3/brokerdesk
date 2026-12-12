# ADR-002: Shared-database multi-tenancy with EF query filters

**Status:** Accepted (2026-12-12)

**Context.** Multiple independent agencies use one deployment. Tenant isolation must be a security boundary, not UI filtering, and must be testable.

**Decision.** Every business entity carries `TenantId`. `AppDbContext` applies a global query filter per entity: `IsPlatformAdmin || e.TenantId == TenantContext.TenantId`. The scoped `TenantContext` is populated by `TenantContextMiddleware` from the authenticated user's record (tenant, customer link, roles). Platform administrators (no tenant) bypass filters for platform administration only. Customer-portal queries add an explicit `CustomerId` predicate as defence in depth (IDOR protection), returning 404 for foreign records.

Unique indexes are tenant-scoped (e.g. `(TenantId, Number)`, `(TenantId, Email)`); cross-cutting idempotency keys are globally unique where the key itself embeds a GUID.

**Consequences.** Every query — including joins/includes — is tenant-filtered by construction. Direct service/repository misuse cannot leak rows across tenants as long as the tenant context is set; background jobs set it per tenant inside a scope. Integration/E2E tests assert cross-tenant denials at HTTP and DbContext level. Schema-per-tenant or database-per-tenant remain possible future migrations (the `TenantId` discipline makes them tractable) but are unnecessary operational complexity today.
