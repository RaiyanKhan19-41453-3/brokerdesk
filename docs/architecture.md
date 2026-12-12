# BrokerDesk — Architecture

Modular monolith, ASP.NET Core MVC, .NET 10, EF Core 10/PostgreSQL. See `docs/adr/` for decision records.

```mermaid
flowchart LR
    subgraph Docker["Docker Compose (development)"]
        Browser["Browser"] --> Web["web: .NET 10 SDK + dotnet watch<br/>BrokerDesk.Web (MVC)"]
        Web --> PG[("postgres:16<br/>PostgreSQL")]
        Web --> Mailpit["mailpit<br/>SMTP capture"]
        Web --> Vol["volumes: documents,<br/>Data Protection keys"]
    end
    subgraph App["Modular monolith"]
        Web --> Svc["Application services<br/>Customer / Quotation / Payment /<br/>Commission / Claim / Renewal …"]
        Svc --> Dom["Domain<br/>calculators + state machines"]
        Svc --> Ctx["IApplicationDbContext"]
        Cfg["BrokerDeskBackgroundService<br/>renewal scan + dispatch"] --> Svc
    end
    Ctx -.implemented by.-> Infra["Infrastructure<br/>AppDbContext (tenant filters)<br/>SMTP sender · LocalDocumentStorage · Seed"]
    Infra --> PG
    Infra --> Mailpit
    Infra --> Vol
```

## Projects

| Project | Responsibility | Key types |
|---|---|---|
| `BrokerDesk.Domain` | Entities/enums; pure, testable rules | `PremiumCalculator`, `CommissionCalculator`, `WorkflowRules`, `MoneyRules` |
| `BrokerDesk.Application` | Business services + ports (interfaces) | `QuotationService`, `ProposalPolicyService`, `PaymentService`, `CommissionService`, `ClaimService`, `RenewalService`, `NotificationService`, `DocumentService`, `DashboardService`, `IApplicationDbContext`, `ITenantContext`, `IEmailSender`, `IDocumentStorage` |
| `BrokerDesk.Infrastructure` | EF Core, Identity user, migrations, seed, SMTP/filesystem adapters, background service | `AppDbContext`, `SeedData`, `SmtpEmailSender`, `LocalDocumentStorage`, `BrokerDeskBackgroundService` |
| `BrokerDesk.Web` | MVC controllers (thin), Razor views, ViewModels, middleware | `TenantContextMiddleware`, controllers per module, `LearningContent` |

## Request flow

```mermaid
sequenceDiagram
    participant B as Browser
    participant M as Middleware (auth → TenantContext → authorize)
    participant C as MVC Controller
    participant S as Application service
    participant D as AppDbContext (tenant query filter)
    participant DB as PostgreSQL
    B->>M: GET /Quotations/Details/{id}
    M->>D: load user (tenant, customer, active?)
    M->>C: TenantContext populated
    C->>S: GetAsync(id)
    S->>D: query (filter: TenantId = current tenant)
    D->>DB: SELECT … WHERE TenantId = @tenant
    DB-->>B: Razor view or redirect
```

Controllers stay thin: they bind/validate ViewModels, call one service, map `BusinessException`/`InvalidOperationException` to user messages, and redirect (Post/Redirect/Get). All calculations, transitions and money rules live in Domain/Application and are unit-tested.

## Background processing

`BrokerDeskBackgroundService` polls every 2 minutes: renewal scan per tenant (context set per scope) + notification dispatch. Correctness (no duplicates) is guaranteed by database unique keys (`PolicyRenewal.CycleKey`, `Notification.IdempotencyKey`), not by the runner — see ADR-004.

## Deployment

Development: `docker-compose.yml` — SDK container with bind-mounted source + `dotnet watch`, PostgreSQL 16 with healthcheck-gated startup, Mailpit. Production: multi-stage `Dockerfile` (SDK publish → ASP.NET runtime, non-root uid 1000, no SDK in image) + `docker-compose.prod.yml` (no demo seed, env-driven secrets). Migrations apply automatically at startup with retry; Data Protection keys persist on a volume.

## Testing architecture

Unit (Domain/Application logic) · Integration (`WebApplicationFactory` + SQLite, swapped DbContext provider, fake email) · E2E (`WebApplicationFactory` HTTP workflows for the five required scenarios). All run inside the SDK container; no host .NET needed.
