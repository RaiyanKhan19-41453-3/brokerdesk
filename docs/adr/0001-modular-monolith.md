# ADR-001: Modular monolith with four projects

**Status:** Accepted (2026-12-12)

**Context.** BrokerDesk needs controllers → business services → EF Core persistence, testable domain rules, and Docker portability. Microservices would add network/ops complexity with no business requirement at this scale.

**Decision.** Four projects in one deployable (BrokerDesk.Web):

- `BrokerDesk.Domain` — entities, enums, pure calculators (`PremiumCalculator`, `CommissionCalculator`), explicit state machines (`WorkflowRules`). No framework references.
- `BrokerDesk.Application` — services (`CustomerService`, `QuotationService`, `PaymentService`, `CommissionService`, `ClaimService`, `RenewalService`, …), `IApplicationDbContext`, `ITenantContext`, `IEmailSender`, `IDocumentStorage` abstractions.
- `BrokerDesk.Infrastructure` — `AppDbContext` (Identity + global tenant query filters), migrations, SMTP sender, filesystem document storage, demo seed, background service.
- `BrokerDesk.Web` — ASP.NET Core MVC controllers (thin), Razor views, ViewModels, tenant-context/auth middleware, policies.

**Consequences.** Business rules are unit-testable without HTTP. Controllers orchestrate (e.g., payment → commission recognition) but do not contain calculations. Swapping storage/email implementations does not touch services. The Application project references EF Core abstractions (`DbSet<>`) — a pragmatic exception to purist layering, documented here rather than hidden.
