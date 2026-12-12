# ADR-004: In-process idempotent background jobs (no external broker)

**Status:** Accepted (2026-12-12)

**Context.** Renewal scans and notification dispatch must run periodically and be safe to re-run. The product is a modular monolith; introducing RabbitMQ/Kafka/Redis solely for two periodic jobs would be over-engineering.

**Decision.** A `BackgroundService` (`BrokerDeskBackgroundService`) runs every 2 minutes: for renewal scans it creates a DI scope per tenant, sets the tenant context, and calls `RenewalService.RunScanAsync`; then it dispatches queued notifications across tenants. Idempotency is enforced by database uniqueness, not by job-framework guarantees:

- Renewals: unique `(TenantId, CycleKey)` where `CycleKey = policyId + end-date`.
- Notifications: globally unique `IdempotencyKey` (renewal reminders keyed per policy+cycle+stage; claim updates per claim+status+minute).

`BackgroundJobs:Enabled=false` disables the hosted service (used by tests). A manual "Run scan" UI action runs the same code path on demand.

**Consequences.** Exactly-once effects under retries/restarts for these workflows. If job volume or multi-instance deployment grows, Hangfire/Queues can replace the host loop while keeping the same idempotent services (the services, not the runner, own correctness).
