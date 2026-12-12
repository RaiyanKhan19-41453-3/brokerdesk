# Portfolio Demonstration Script (10 minutes)

*For interviewers/clients. Assumes `docker compose up --build -d` is running and the demo seed has loaded (app at http://localhost:8085, Mailpit at http://localhost:8025). Tell the story as business value first, tech second.*

**0:00 — The problem (1 min).** "Independent agencies run on spreadsheets and email while juggling customers, quotes from several insurers, premiums, commissions, renewals and claims. BrokerDesk connects that whole lifecycle in one system — for agencies, not insurers: we record carrier decisions, we don't fabricate them."

**1:00 — Dashboard (1 min).** Sign in as `owner@demo.local`. Point at live KPIs: customers, active policies, policies expiring soon, quote conversion, premium/receipts/outstanding/commission — "every number is a database query, grouped by currency, nothing hard-coded." Note the renewals and recent-activity panels.

**2:00 — Customer 360 (1.5 min).** Open Tanvir Rahman. "One record: contact, policies, quotations, claims, payments, notes and full activity history — plus documents."

**3:30 — Quotation & comparison (2.5 min).** Open a presented quotation (or create one for Shakil Khan). Add a calculated demo offer and explain the transparent breakdown: flat + rate per 1,000 + fee, tax excluded from commissionable premium. Switch to **Compare**: side-by-side premium/deductible/limit/exclusions; lowest total highlighted. Accept an offer; stress: "acceptance is not cover — now it becomes a proposal."

**6:00 — Proposal → policy (1.5 min).** Open the proposal; walk Submitted → carrier Approved (recorded decision with carrier reference), then **Issue policy** and show the issued policy with carrier number. "The state machines make skipping underwriting impossible — enforced in tests."

**7:30 — Money (1.5 min).** Finance view: record a partial premium receipt against a policy → watch outstanding drop. Explain ledger append-only + void-with-reversal. Commissions: recognised on receipt (pro-rated, idempotent), then record a carrier payment and see FIFO allocation to Paid. Open Learning Center → Money & commissions for the 30-second explanation.

**9:00 — Renewal + claims + portal (1 min).** Renewals queue: "background scan created these; re-running creates no duplicates." Claims: FNOL → insurer statuses, separate estimated/approved/paid. Sign in as `customer@demo.local`: portal shows only Tanvir's policies, can accept a quote, report a claim, upload evidence. Try changing a policy ID in the URL — 404. "Tenant and customer isolation are enforced in the data layer and tested."

**10:00 — Engineering close (30 s).** ".NET 10 MVC modular monolith, EF Core with tenant query filters, Identity policies, 35 automated tests including five end-to-end business scenarios — everything runs from one Docker command, no host installs. Docs in the repo: architecture, ADRs, security, domain guides."

**If asked "what's not built?"** Be direct: real carrier/bank integrations (recorded manual decisions instead), object storage (interface is ready for MinIO/S3), browser-automated Playwright (current E2E drives the real HTTP pipeline), PDF generation (printable views). All listed in `docs/known-limitations.md` with the reasoning.
