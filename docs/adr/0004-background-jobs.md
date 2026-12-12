# ADR-004: In-process idempotent background jobs (no external broker)

**Status:** Accepted (2026-12-12)

**Context.** Renewal scans and notification dispatch must run periodically and be safe to re-run. The product is a modular monolith; introducing RabbitMQ/Kafka/Redis solely for two periodic jobs would be over-engineering.

**Decision.** A `BackgroundService` (`BrokerDeskBackgroundService`) runs every 2 minutes: for renewal scans it creates a DI scope per tenant, sets the tenant context, and calls `RenewalService.RunScanAsync`; then it dispatches queued notifications across tenants. Idempotency is enforced by database uniqueness, not by job-framework guarantees:

- Renewals: unique `(TenantId, CycleKey)` where `CycleKey = policyId + end-date`.
- Notifications: globally unique `IdempotencyKey` (renewal reminders keyed per policy+cycle+stage; claim updates per claim+status+minute).

`BackgroundJobs:Enabled=false` disables the hosted service (used by tests). A manual "Run scan" UI action runs the same code path on demand.

**Consequences.** Exactly-once effects under retries/restarts for these workflows. If job volume or multi-instance deployment grows, Hangfire/Queues can replace the host loop while keeping the same idempotent services (the services, not the runner, own correctness).

**Amendment (2026-12-12, security remediation).** Notification dispatch was hardened from "load → send → save marks" to a durable claim/lease protocol: candidates (due Queued/Failed, or Processing with expired lease) are atomically claimed via `ExecuteUpdate` with a `ClaimToken` + `LeaseExpiresAtUtc`; completion updates are fenced by that token; transient failures retry with exponential backoff (`NextAttemptAtUtc`, max 5 attempts); invalid recipients and exhausted attempts are `DeadLettered`. Delivery remains **at-least-once**: a crash between SMTP acceptance and the completion update re-sends after lease expiry (regression-tested) — exactly-once email is not claimed. Business-side idempotency keys are unchanged.
