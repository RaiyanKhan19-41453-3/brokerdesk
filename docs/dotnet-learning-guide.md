# .NET Learning Guide — how BrokerDesk uses the platform

*Map of concepts to the actual files in this repo. Start at `src/BrokerDesk.Web/Program.cs` and read outward.*

## 1. MVC request lifecycle

`Program.cs` builds the pipeline: exception handler/HSTS (non-dev) → static files → routing → rate limiter → authentication → `TenantContextMiddleware` → authorization → endpoints (controllers + `/health`). A URL like `/Quotations/Details/{id}` routes conventionally (`{controller=Home}/{action=Index}/{id?}`) to `QuotationsController.Details`, which binds `id`, calls `QuotationService.GetAsync`, and returns a strongly-typed Razor view. POSTs are Post/Redirect/Get with antiforgery tokens (`AutoValidateAntiforgeryToken` globally + `@Html.AntiForgeryToken()` in forms); business errors surface via `TempData` alerts or `ModelState`.

## 2. Controllers, Views, ViewModels

Controllers are thin orchestrators (e.g. `PaymentsController.Create` records a payment then asks `CommissionService` to recognise commission — the money rules themselves live in services/domain). Form inputs use dedicated ViewModels in `src/BrokerDesk.Web/Models/ViewModels.cs` with DataAnnotations; list pages use `PagedResult<T>` + `_Pager` partial. Views are server-rendered Razor with tag helpers (`asp-for`, `asp-action`, enum select lists, `asp-items`). No SPA/JS framework is required to use the app; `wwwroot/js/site.js` only enhances navigation/filters/confirmations.

## 3. Dependency injection

- `AddInfrastructure` registers `ITenantContext→TenantContext` (scoped), `IApplicationDbContext→AppDbContext`, `IEmailSender→SmtpEmailSender`, `IDocumentStorage→LocalDocumentStorage`, options (`SmtpOptions`, `DocumentStorageOptions`), and the hosted background service (unless `BackgroundJobs:Enabled=false`).
- `AddApplicationServices` registers the eleven application services as scoped.
- Primary-constructor injection throughout (`CustomerService(IApplicationDbContext db, ITenantContext tenant)`), so dependencies are visible in signatures and unit-testable with fakes (`FakeEmailSender` in tests).

## 4. Middleware & tenant context

`TenantContextMiddleware` (`src/BrokerDesk.Web/Middleware`) runs after authentication: it loads the user row, rejects deactivated accounts, and populates the scoped `ITenantContext` (tenant id, customer link, platform-admin flag). Security headers are emitted by an inline middleware in `Program.cs`. The background service sets the same context manually per tenant inside fresh scopes.

## 5. EF Core & tenant query filters

`AppDbContext.OnModelCreating` configures money precision (`numeric(18,2)`), tenant-scoped unique indexes, restrict deletes, row-version concurrency tokens, and — the key pattern — **global query filters** per tenant entity: `e => tenantContext.IsPlatformAdmin || e.TenantId == tenantContext.TenantId`. Because the filter is part of the model, even `Include` joins cannot leak cross-tenant rows. `SaveChangesAsync` stamps `UpdatedAtUtc` and backfills `TenantId` for newly added tenant entities when context is set.

## 6. Migrations

Code-first: `20261212111415_InitialCreate` in `src/BrokerDesk.Infrastructure/Migrations`. Design-time factory (`AppDbContextFactory`) lets EF tools build a context outside the web host. In Docker: `docker compose exec web dotnet ef migrations list` / `dotnet ef migrations add …`. Startup applies `MigrateAsync` with retry (PostgreSQL may still be warming); tests use SQLite + `EnsureCreated` by swapping the provider registration in `WebApplicationFactory`.

## 7. Identity, claims & authorization policies

`ApplicationUser : IdentityUser<Guid>` adds `TenantId`, `CustomerId`, `FullName`, `IsActive`. Password/lockout policy is configured in `Program.cs`; roles are seeded (`RoleNames`). Authorization uses **policies** (`StaffOnly`, `FinanceAccess`, `ClaimsAccess`, `CustomerOnly`, …) composed from roles — change role membership without touching controllers. Resource-level checks (portal ownership, document downloads) are explicit predicates returning 404, tested for IDOR.

## 8. Transactions, idempotency & concurrency

Multi-write operations (payment + ledger, commission + ledger, endorsement + premium adjustment) run in explicit EF transactions (`BeginTransaction`). Idempotency uses unique keys: payment `IdempotencyKey`, commission `COMM-PAY-{paymentId}`, renewal `(TenantId, CycleKey)`, notification keys. `RowVersion` tokens guard Policy/Payment/CommissionEntry optimistic concurrency. Idempotent policy issuance returns the existing policy on retry.

## 9. Background jobs

`BrokerDeskBackgroundService : BackgroundService` — delay, loop every 2 minutes, one scope per cycle, per-tenant renewal scan, then notification dispatch. See ADR-004 for why there's no external broker and how DB uniqueness (not the runner) provides safety.

## 10. Configuration & logging

Layered configuration: `appsettings.json` → environment (`Seed__DemoData`, `ConnectionStrings__DefaultConnection`, `Smtp__Host`, …) → test in-memory overrides. Options pattern (`IOptions<SmtpOptions>`). Structured console logging via the built-in providers (`ILogger` in services/seed/background job); audit events go to the database `AuditLog` table. Data Protection keys persist to a volume (`DataProtection:KeysPath`).

## 11. Testing patterns used

- **Unit:** pure domain calculators/state machines (xUnit, no mocks needed — functions are pure).
- **Integration:** `WebApplicationFactory<Program>` (the `Program.Marker.cs` partial makes the entry point visible), SQLite in-memory shared connection, DbContext/Npgsql descriptors removed and replaced, fake `IEmailSender`, real cookie/antiforgery HTTP flows.
- **E2E:** same host, driving complete user scenarios over HTTP and asserting both responses and persisted state.

## 12. Docker networking

Compose creates a bridge network: `web` reaches PostgreSQL as host `postgres:5432` and Mailpit as `mailpit:1025`; the browser reaches the app at `localhost:${APP_PORT:-8085}` and Mailpit UI at `localhost:8025`. `depends_on: service_healthy` gates web startup on `pg_isready`. Volumes persist PostgreSQL data, documents and Data Protection keys; the source bind-mount + `dotnet watch` gives hot reload in development.
