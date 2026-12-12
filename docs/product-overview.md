# BrokerDesk — Product Overview

## What it is

BrokerDesk is a multi-tenant insurance **brokerage and agency management system**: one platform for an independent agency to run the complete lifecycle from customer acquisition to policy servicing, renewals, commissions and claims coordination.

It is explicitly **not** an insurer core system. BrokerDesk records carrier quotations, underwriting decisions and claim decisions made by insurers; it never pretends the agency underwrites risk or approves claims.

## Who it serves

Independent agencies, brokerage firms and SME intermediaries placing business with multiple carriers, currently running on spreadsheets, email and paper.

## Core value proposition

One platform to manage the complete insurance brokerage operation — customer acquisition → quotation comparison → proposal → carrier-approved issuance → premium collection → commission reconciliation → renewal → claim coordination.

## Modules (all functional)

- **Tenancy & users** — agencies (tenants), platform admin, agency owner/admin, agent, operations, finance, claims roles, customer portal accounts. Tenant isolation enforced by EF query filters; tested.
- **CRM** — individual/business customers, leads, assignment, notes/activities, 360° profile.
- **Carriers & product catalog** — fictional demo carriers in seed; configurable products (motor, travel, property, SME, health) with coverage, exclusions, limits, deductibles, demo rating, commission defaults and agreements.
- **Quotations** — risk capture, transparent illustrative premium calculation (stored breakdown), manual carrier offers (totals recomputed), side-by-side comparison, accept/reject, expiry, printable summary.
- **Proposals/underwriting** — document checklists, carrier references, explicit status machine with history. Policy issuance is impossible before carrier approval.
- **Policies** — lifecycle, endorsements (premium-adjusted, historied), cancellations/lapse/renewal recording.
- **Renewals** — idempotent background scan at configurable offsets, work queue, reminder notifications via Mailpit/SMTP.
- **Payments & ledger** — append-only receipts and ledger; void-with-reversal corrections; per-currency outstanding receivables.
- **Commissions** — agreements, recognition on premium receipt (pro-rated, idempotent), carrier payment recording with FIFO allocation, per-currency reporting and statements.
- **Claims** — FNOL from staff/customer, document evidence, insurer status tracking with separate estimated/approved/paid amounts, customer notifications.
- **Documents** — private storage outside web root, validation, SHA-256, authorized+audited downloads.
- **Dashboard & reports** — live-data KPIs and charts per role; premium production, conversion, receivables, agent performance, claims breakdown, commissions; CSV exports.
- **Customer portal** — own policies, quotation acceptance, payments, FNOL + evidence, claim tracking, documents, notifications — ownership enforced server-side.
- **Learning Center** — in-app insurance education tied to each module.

## Demo experience

`docker compose up --build -d` seeds a fictional Bangladeshi-context agency (BDT, Asia/Dhaka): 4 fictional carriers, 8 products, 8 customers, policies across states (including expiring soon, expired and lapsed), quotations in several states, payments, recognised/paid commissions, claims from Reported to Settled, renewal queue entries, and queued notifications (visible in Mailpit). Logins are listed in the README. See `docs/portfolio-demo-script.md` for a 10-minute guided tour.

## What it deliberately does not do

Real carrier integrations, payment-gateway processing, claim adjudication, regulatory filings, and premium rating from filed manuals. Demo rates are clearly labelled illustrative. See `docs/known-limitations.md`.
