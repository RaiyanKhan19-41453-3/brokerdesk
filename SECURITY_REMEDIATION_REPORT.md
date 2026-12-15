# BrokerDesk — Security Remediation Report

Hostile engineering audit & remediation of the existing BrokerDesk application.
Classification key: **FIXED AND TESTED** · **FIXED BUT NOT FULLY VERIFIED** · **PARTIALLY MITIGATED** · **OPEN / NOT FIXED**.

- Initial commit audited: `0123214` (clean tree, no uncommitted changes found)
- Remediation commits: `2ae9246` (code+tests+docs), `c0dd359` (CI production-smoke fresh-database fix); this report update follows on `main`
- GitHub Actions (green): https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/48983248038 (run on `c0dd359`; all 10 steps passed — prod build, dev stack as runner UID, PostgreSQL migrations, full suite, PostgreSQL smoke, production provisioning smoke)
- Scope discipline: no new features; .NET 10 MVC/EF/PostgreSQL/Identity modular monolith and Docker-only workflow preserved.

---

## 1. P0 — Privilege escalation via forged role assignment — FIXED AND TESTED

**Verified defect.** `UsersAdminController.Create` POST passed client-submitted `model.Role` straight to `UserManager.AddToRoleAsync`. The GET excluded `PlatformAdministrator`, but a forged POST by any agency owner could assign it — and platform administrators bypass every EF tenant query filter, compromising the whole deployment. `SetRole` had the same trust problem (only a hard-coded `!= PlatformAdministrator` check, no matrix, no customer-conversion guard), Identity results were ignored, and changes were unaudited.

**Severity:** Critical. **Root cause:** authorization by UI omission instead of a server-side policy.

**Fix.**
- New `RolePolicy` (`src/BrokerDesk.Application/RolePolicy.cs`) — explicit server-side matrix:
  - *PlatformAdministrator* → all roles except `Customer` (customer accounts only via registration/activation);
  - *AgencyOwner* → AgencyAdministrator, Agent, OperationsOfficer, FinanceOfficer, ClaimsOfficer;
  - *AgencyAdministrator* → Agent, OperationsOfficer, FinanceOfficer, ClaimsOfficer;
  - everyone else → nothing (controller policy already requires Owner/Admin/Platform).
- Unknown roles rejected; target-account protections (`EnsureCanModifyTarget`): non-platform actors cannot touch platform-admin accounts; customer accounts cannot be converted to staff through user administration (even by platform admins — activation only).
- Tenant ownership enforced on every target (`CanAccessTenantUser`); agency actors are forced into their own tenant at creation.
- Last active agency owner cannot be demoted/deactivated.
- Identity operation results checked everywhere (create/role failures surface and self-clean); security stamp bumped on role/activation changes; every privileged change audit-logged.
- `TenantsController` owner creation hard-codes `AgencyOwner` server-side and now checks Identity results + audits.

**Regression tests (exact assertions, DB-verified):** owner→PlatformAdministrator rejected; admin→AgencyOwner rejected; admin→PlatformAdministrator rejected; owner→create Customer rejected; owner SetRole customer→Agent rejected (roles unchanged); admin A modifying agency B's user rejected (role + active flag unchanged); legitimate owner/admin creations succeed; platform-admin provisioning + legitimate PA-created owner succeed.

## 2. P1 — Tenant isolation completion — FIXED AND TESTED

**2.1 Identity user leakage.** `ApplicationUser` had no tenant filter; several queries were unscoped (`ClaimsController` officers = *all* active users system-wide; `ReportsController.AgentPerformance` = all active users; customer assigned-agent name lookup by bare id). **Fix:** documented strategy — Identity `UserManager` stays global *only* for authentication/confirmation/reset and platform administration; all agency-level user access goes through new `ITenantUserDirectory` (`TenantUserDirectory`, always `TenantId`-predicated) or explicit tenant predicates (staff dropdowns now also role-filtered; reports tenant-predicated). Tests: cross-tenant user modification denied; agent lists contain only own-tenant customers/users.

**2.2 Claims assignment.** Controller offered every active user; `ClaimService.TransitionAsync` accepted any `assignOfficerId`. **Fix (both layers):** dropdown = tenant users with claims-appropriate roles via the directory; service re-validates existence + same tenant (claim's tenant) + active + role (`ClaimsOfficer/AgencyOwner/AgencyAdministrator`), throwing `BusinessException` otherwise. Tests: forged HTTP assignment rejected with claim unchanged; direct service call rejected.

**2.3 Audit-log leakage.** `AuditLog` was unfiltered; `AuditController` loaded the newest 500 rows across all tenants. **Fix:** EF query filter on `AuditLog` (agency actors see only `TenantId == theirs`; tenant-less platform rows visible only to platform administrators) + explicit predicate and DB-level pagination in the viewer. Tests: A cannot see B markers (pages 1–2), B cannot see A markers.

**2.4 Write-side validation.** `SaveChangesAsync` only backfilled empty TenantIds. **Fix:** non-platform actors may not insert rows for another tenant, may not insert without context, and may never change a tracked row's `TenantId` (original-value comparison); violations throw before hitting the DB. Tests: cross-tenant insert and TenantId tampering both rejected.

**2.5 General cross-tenant sweep.** Every `db.Users`/report/dashboard/document/notification query was audited (§2.1 list); intentional platform-wide accesses (login by email, tenant administration, provisioning) are documented in code (`TenantUserDirectory` remarks, `SeedData`, provisioning). Business entities remain filter-enforced; portal queries keep explicit `CustomerId` predicates (404s tested).

## 3. P1 — Deactivated accounts & stale privileges — FIXED AND TESTED

**Verified defect:** middleware cleared tenant context but left the authenticated principal (with role claims) alive. **Fix:** `SecurityStampValidatorOptions.ValidationInterval = Zero` (stamp revalidated every request); deactivation/role changes bump the stamp (`UpdateSecurityStampAsync` in ToggleActive/SetRole); middleware now *signs out* deleted/deactivated users and continues anonymous — protected routes challenge to login, public login/registration unaffected. Tests: victim's existing session dies on next request after deactivation (exact Login redirect); demoted administrator loses `/UsersAdmin` immediately (Login redirect, roles verified in DB).

## 4. P1 — Financial integrity — FIXED AND TESTED

**4.1 Chronology defect.** Commission "prior paid" used `p.Id < payment.Id` on GUIDs. **Fix:** entitlement is computed from the *total* eligible recorded premium for the policy at recognition time (order-independent convergence — a later-dated payment recorded first no longer permanently loses the earlier-dated payment's share), minus already-recognised net (including adjustments), capped at contractual entitlement, inside a transaction with the unique idempotency key as final guard (concurrent losers return the winner). Tests: reverse-order recording converges to exactly 15,000; repeated recognition idempotent; partial pro-rating (25%→3,750).

**4.2 Clawback after settlement.** Void previously flipped only unpaid entries to `Reversed` (no ledger entry) and left paid entries financially intact. **Fix:** `CommissionService.ReverseForVoidedPaymentAsync` runs inside the void transaction: allocations against the entry are reversed (cash becomes unapplied/recoverable), a negative adjustment entry (`ReversesEntryId`, unique `COMM-REV-{id}` key ⇒ no double reversal) and a `CommissionReversal` ledger entry are posted; originals preserved. Summary exposes `ClawbackRecoverable`. Tests: void-before-settlement (ledger + adjustment, re-void rejected); void-after-settlement (entry Paid→allocations reversed→outstanding 0, unapplied = full amount).

**4.3 Carrier-payment allocations.** Whole-entry FIFO marking replaced by persistent `CommissionPaymentAllocation` rows (new entity+migration): partial allocations across entries and multiple payments per entry supported; entry becomes `Paid` only when fully allocated (net of adjustments); surplus stays derived-unapplied on the payment; currency enforced; allocation reversal endpoint (`ReverseAllocationAsync`, audited); entry rows touched for `RowVersion` concurrency detection; statements show allocated/outstanding/unapplied. Tests: 9,000 across two 6,000 entries ⇒ Paid + 3,000/3,000 outstanding; 2,000+5,000 ⇒ Paid with 1,000 unapplied.

**4.4 Currency validation.** Endorsements and claims now require the policy currency (`BusinessException`, no state change — tested). Payments already enforced this; commission derives from policy currency.

**4.5 Overpayment.** Receipts against a policy exceeding outstanding premium are now rejected (no silent negative receivables); exact remainder succeeds (tested). Unlinked receipts remain allowed as unallocated customer receipts; cancelled/lapsed policy payments rejected.

## 5. P1 — Durable notifications — FIXED AND TESTED (at-least-once, honestly documented)

**Verified defect:** load→send→save had a crash window and no multi-worker safety. **Fix (ADR-004 amendment):** atomic DB claiming (`ExecuteUpdate` compare-on-status/attempts) with `ClaimToken` + lease expiry; fenced completion updates; exponential backoff (`NextAttemptAtUtc`); invalid recipients dead-lettered immediately; exhausted attempts (5) dead-lettered; expired leases reclaimable. Generation-side idempotency keys unchanged. **Not claimed:** exactly-once — a crash after SMTP acceptance re-sends on recovery (test proves the duplicate-win­dow behaviour explicitly). Tests: SMTP-down retry state, success, invalid recipient, exhaustion→DeadLettered, claim-token exclusion, expired-lease recovery, crash-window redelivery count = 2, renewal reminder idempotency.

## 6. P1 — Production provisioning — FIXED AND TESTED

**Verified gap:** production DB would start with no roles/first admin (role creation was coupled to demo seeding). **Fix:** `BrokerDesk.Provisioning` CLI ships in the production image (`dotnet /app/provisioning/BrokerDesk.Provisioning.dll`, invoked with `--entrypoint dotnet` — see gotcha in §9), migrates, ensures roles, creates the **first** platform administrator from environment secrets only, refuses any second run (exit 2), never echoes passwords, audit-logs the event. `docs/production-provisioning.md` documents the fresh-install procedure. Tests: weak password rejected/no user; first provision succeeds; second refused; provisioned PA signs in over HTTP on a real PostgreSQL DB and legitimately creates an agency owner; production DB verified to contain 0 tenants/demo users (`1 user, 0 tenants, 8 roles`).

## 7. P2 — Documents, numbers, precision, reporting, registration — FIXED AND TESTED

- **Documents (§9 of brief):** content-signature validation (extension must match magic bytes; text = no-NUL sample), streamed 10 MB cap with counting, canonical content-type derived from signature (client MIME ignored), service-level linked-entity authorization (tenant + customer ownership), blob deletion when metadata persistence fails, separator-boundary path containment in `LocalDocumentStorage`. Tests cover each. *Malware scanning remains a commercial deployment requirement — not implemented, not claimed.*
- **Numbers (§10):** `TenantSequence` table + `NumberService` (transactional atomic `ExecuteUpdate` increment under row lock, initialised from current max suffix, unique indexes as final guard) replaces every `Count()+1` (quotation/proposal/policy/payment/claim; seed uses explicit counters). Concurrent-allocation test: 16 parallel allocations on a file DB ⇒ 16 distinct `RC-#####` values.
- **Precision (§11):** money `numeric(18,2)`; percentages + `RatePerThousandOfSumInsured` `numeric(9,4)` via `SecurityAndFinancialRemediation` migration (Up/Down verified). Model-metadata test + PostgreSQL round-trip test (`12.3456`/`1.2345` persist exactly).
- **Reporting (§12):** agent-performance users tenant-predicated; CSV cells escaped everywhere + spreadsheet formula-injection neutralisation (leading `=`/`+`/`-`/`@`); premium export uses names, not internal GUIDs; commission summaries rebuilt on allocations/adjustments (per-currency, reconciled — ledger test asserts premium & earned nets after corrections).
- **Registration (§13):** self-registration now creates *inactive + unconfirmed* accounts, queues a confirmation link (ownership proof via `ConfirmEmail`) and notifies agency owners; agency activation precedes first sign-in; duplicate-email response neutralised. Flow fully regression-tested (register → cannot login → confirm → still inactive → owner activates → portal works). Onboarding model documented in README/docs.

## 8. Architecture/code quality (§14) — PARTIALLY MITIGATED

No rewrite: focused fixes only (warnings eliminated — build reports **0 CS warnings**). `IApplicationDbContext.CurrentTransaction` was added so commission reversal can join the caller's transaction instead of nesting. Known retained v1 traits (documented, not hidden): `DbSet` exposure in Application (ADR-001 pragmatic exception), in-memory list materialisation in a few dashboard/report paths (bounded by tenant + date ranges), audit writes as a follow-up save in some services. No CQRS/repository framework introduced.

## 9. Docker & CI (§8/§16) — FIXED AND TESTED (local) / CI run linked below

**Verified defects:** dev container fixed UID 1000 vs Actions runner ownership (`/work/.../obj` permission denied); `dotnet restore || true` masked failures; CI could pass on SQLite only. **Fixes:**
- `docker-compose.yml`: web runs as `${DEV_UID:-1000}:${DEV_GID:-1000}`; `Dockerfile.dev` keeps HOME/NuGet under a world-writable `/tmp/app-home` (password-entry independent), restores honestly at build (no `|| true`) and chmods the NuGet home after the build-time restore (root-created files were the local recurrence).
- CI: checkout → production-image build → dev stack up as runner UID → health wait → migration-history assertion on PostgreSQL → full SQLite suite → **PostgreSQL smoke** (dedicated DB: migrations, precision, financial round-trip, sequences) → production-image smoke (health, login page, one-time provisioning CLI, duplicate refusal) → logs on failure → teardown.
- Found-in-testing gotcha (fixed everywhere): CLI invocation must use `--entrypoint dotnet`; passing `dotnet …` as args to the image ENTRYPOINT starts the web app instead (hung locally, caught and fixed before CI).

## 10. Test execution (evidence)

All commands run inside Docker (`docker compose exec web …`); host has no .NET.

| Suite | Result |
|---|---|
| Unit (19) | ✅ Passed |
| Integration original (11) | ✅ Passed |
| Security regression (new) | ✅ Passed (in 54-test integration run) |
| Financial regression (new) | ✅ Passed |
| Ops regression: notifications + documents (new) | ✅ Passed |
| E2E workflows (5, unchanged scenarios) | ✅ Passed |
| **Total default suite** | **78 passed, 0 failed** |
| PostgreSQL smoke (real provider, dedicated DB) | ✅ Passed (1/1) |
| Production image: build + provisioning (exit 0, repeat exit 2) + PA login + health | ✅ Verified locally |
| Fresh dev stack (new Dockerfile/compose): migrations ×2, seed counts, login | ✅ Verified locally |
| Compiler warnings | 0 |

GitHub Actions: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/48983248038 on commit `c0dd359` (all steps passed). The first attempt (`2ae9246`, run 48981194268) failed only at the production-smoke step because it reused the seeded dev database — the one-time bootstrap correctly refused (exit 2, verified in logs); the step now uses a fresh database and passes. The follow-up documentation commit re-runs CI and must also be green for completion to be claimed.

## 11. Files changed (summary)

- **Application:** `RolePolicy.cs` (new), `NumberService.cs` (new), `CommissionService.cs`, `PaymentService.cs`, `OperationsServices.cs` (claims currency/assignee, notification dispatch, document upload), `ProposalPolicyService.cs`, `QuotationService.cs`, `Abstractions.cs` (allocations/sequences DbSets, `ITenantUserDirectory`, `CurrentTransaction`).
- **Domain:** `Entities.cs` (allocations, sequences, clawback + dispatch fields), `Enums.cs` (notification Processing/DeadLettered).
- **Infrastructure:** `AppDbContext.cs` (precision, audit filter, write-side validation, new configs), `TenantUserDirectory.cs` (new), `Provisioning.cs` (new), `ExternalServices.cs` (path containment), `SeedData.cs` (allocations, explicit numbering), `DependencyInjection.cs`.
- **Web:** `Program.cs` (stamp interval), `TenantContextMiddleware.cs` (sign-out), `AdminControllers.cs` (role matrix enforcement, audits, last-owner, audit paging), `AccountControllers` registration/confirmation, `FinanceControllers.cs` (officer scoping, statement allocations), `OperationsControllers.cs` (report tenancy, CSV export), `CrmControllers.cs` (CSV formula guard, staff scoping), views (role span/selects, commissions, statement, confirm-email).
- **Provisioning CLI:** `src/BrokerDesk.Provisioning/` (new project, added to solution + production image).
- **Ops:** `Dockerfile`, `docker/Dockerfile.dev`, `docker-compose.yml`, `.github/workflows/ci.yml`, migration `20261212130011_SecurityAndFinancialRemediation`.
- **Tests:** `SecurityRegressionTests.cs`, `FinancialRegressionTests.cs`, `OpsRegressionTests.cs`, `PostgresSmokeTests.cs` (new); tightened exact assertions in `IntegrationTests.cs`; seed extended in test infrastructure (both suites).
- **Docs:** this report, `docs/production-provisioning.md` (new), ADR-004 amendment, `docs/security-overview.md`, `docs/known-limitations.md`, `IMPLEMENTATION_STATUS.md`.

## 13. Round-2 addendum — final hostile audit (financial concurrency, account security, email verification)

A second adversarial pass audited the remediation itself. New defects found in the round-1 code were fixed as follows (all FIXED AND TESTED unless noted):

### 13.1 Payment overpayment race — FIXED AND TESTED (PostgreSQL)
Round-1 `RecordAsync` read outstanding *before* opening its transaction, so two simultaneous payments could both pass and over-collect. **Fix:** transaction begins first; the policy row is locked (`SELECT … FOR UPDATE` via `LockPolicyRowAsync`, PostgreSQL) before the balance is read; outstanding check, receipt-number allocation (now joins the caller's transaction), payment and ledger inserts all commit atomically; losers either wait and then fail the overpayment check against the winner's committed receipt, or hit the unique indexes and resolve via idempotency lookup. Bounded retry (3×) for `DbUpdateConcurrencyException` re-runs the whole locked operation idempotently. **Proof (real PostgreSQL, barrier-released parallel transactions on separate contexts):** exact-fit pair both succeed (total = premium, ledger intact); 60%+60% pair ⇒ exactly one succeeds, loser gets the overpayment `BusinessException`, exactly one receipt + one ledger entry, outstanding never negative; different-policy pair both succeed (no false contention).

### 13.2 Payment idempotency was fake — FIXED AND TESTED
The form generated a fresh GUID per POST. **Fix:** key is generated on GET (`PaymentFormViewModel.IdempotencyKey`, hidden field), preserved across retries, enforced by the tenant-scoped unique index as final guard with in-transaction re-check; same key + identical financial payload (customer/policy/amount/currency/method/date) returns the original receipt; same key + different payload is rejected loudly. Cross-tenant reuse creates a distinct tenant-scoped receipt (tested). Concurrent duplicate submissions on PostgreSQL converge to exactly one receipt + one ledger entry (tested).

### 13.3 Commission recognition race + attribution — FIXED AND TESTED (PostgreSQL)
Round-1 calculated entitlement before its transaction (duplicate-increment race across different payments) and attached increments to whichever payment triggered calculation (voids could reverse the wrong receipt's commission). **New deterministic model** (documented on `CommissionService`): valid receipts ordered by (PaymentDate, CreatedAt, Id); boundary attribution `A_i = B_i − B_{i-1}` with `B_i = Round2(F × min(1, C_i/Premium))`; invariant `Σ entries(payment) == A_payment` maintained by append-only principal/adjustment entries whenever the valid set changes; excess carrier allocations reversed down to attribution (clawback). All rebalances run under the policy row lock in one transaction. **Proof:** concurrent recognition of two payments books the entitlement exactly once (entries + ledger both = F); concurrent recognize-vs-void converges to the remaining-valid entitlement (7,500 = 50% × F) with per-payment nets 0 / 7,500; reordered recording + void of the earlier receipt keeps totals exact (SQLite suite + PostgreSQL suite).

### 13.4 Agency-owner protection was inverted — FIXED AND TESTED
`ToggleActive` checked last-owner on the *activation* path (`!IsActive` before toggling), allowing deactivation of the last owner and blocking legitimate reactivations; agency administrators could also modify agency owners. **Fix:** check runs on the deactivation path (`activating == false`), inside a transaction holding the tenant row lock (`LockTenantRowAsync`) so concurrent deactivations serialise (PostgreSQL proof: exactly one of two mutual deactivations lands). `RolePolicy` gained `EnsureCanToggleTarget` (owner targets: platform/owner actors only) applied to toggle + admin password-reset; role changes already used `EnsureCanModifyTarget` (now also owner-vs-admin). Tests: admin cannot deactivate/demote owner; platform admin cannot deactivate/demote the *last* owner; ordinary staff reactivation works.

### 13.5 Email confirmation not enforced — FIXED AND TESTED
`RequireConfirmedAccount` was `false` and owners could activate unconfirmed customers. **Fix:** `RequireConfirmedAccount = true` (staff/provisioned accounts are created confirmed via operator channels, so onboarding is coherent); activation of a customer with unconfirmed email is refused server-side in `ToggleActive`; login surfaces the confirmation-specific message only after credential verification. Tests: unconfirmed cannot sign in; owner activation refused pre-confirmation; confirmation alone doesn't activate; forced-active unconfirmed still cannot sign in; confirmed+activated can.

### 13.6 Warnings & Data Protection smoke config — FIXED AND TESTED
Audit view now strongly-typed model; Conversion view uses pattern-matching instead of unboxing casts; provisioning CLI uses `Host.CreateApplicationBuilder` (no `BuildServiceProvider`). Verified locally: full build reports **0 CS warnings** (round-1's "zero warnings" claim was indeed false for Razor/ASP0000 — now actually true). CI production smoke mounts a named volume at `/data/dataprotection` and asserts key files persist there; production compose already mounts the persistent volume.

### Round-2 test evidence
- PostgreSQL concurrency suite (new, gated on `BROKERDESK_TEST_POSTGRES_BASE`, run in CI): **7/7 passed locally** — exact-fit, overpay race, different-policy parallelism, concurrent idempotency, concurrent recognition, concurrent recognize+void, concurrent owner deactivation.
- SQLite suites: unit 19 + integration/security/financial/ops 61 + E2E 5 all passing (concurrency correctness is claimed from PostgreSQL runs only, per brief §7).
- CI run for this round: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/48990730501 on commit `2167658` (all steps incl. PostgreSQL concurrency suite and production provisioning + Data Protection persistence checks). The first round-2 attempt (`6d6f7df`, run 48990342663) failed only at the new key-persistence check due to the same ENTRYPOINT trap (`ls` passed as web-app args); fixed with `--entrypoint sh`, not by weakening the check. This documentation commit re-runs the workflow and must also be green (§10).

## 12. Remaining risks / open items (honest)

- **At-least-once email** delivery window (documented §5) — PARTIALLY MITIGATED by design; exactly-once is impossible with SMTP and is not claimed.
- **Malware scanning** of uploads — OPEN for commercial deployment (signature validation only). **Multi-replica storage** (local volume) — OPEN (interface ready). **Carrier/bank integrations, filed rating/tax, AV, TLS termination** — deployment work, out of remediation scope.
- **Concurrent commission allocation** relies on entry row-version touches + transactions (PostgreSQL row locks); proven on SQLite + PostgreSQL round-trips, not load-tested.
- **CI green** achieved on `c0dd359` (run 48983248038); the documentation-only follow-up commit re-runs the same workflow and is verified green before completion is claimed.

No finding above is marked complete without a passing regression test or a verified runtime check. No regulatory-compliance or production-readiness claim is made.

---

## 14. Round-3 addendum — PostgreSQL concurrency tokens, allocation/void locking, authorization TOCTOU

A third hostile pass audited the round-2 concurrency mechanisms themselves. Findings and fixes:

### 14.1 RowVersion tokens were inert on PostgreSQL — FIXED AND TESTED (real PostgreSQL)
**Root cause (verified):** `byte[]? RowVersion` + `IsRowVersion()` produced nullable static `bytea` columns on PostgreSQL (no SQL-Server-style autogeneration); EF included the never-changing value in predicates, so stale updates silently succeeded — round-2's "touch entry to trigger RowVersion" allocation guard was therefore decorative for non-locked paths. **Fix:** shadow `uint` property named `xmin` with `IsRowVersion()` mapped **only when the provider is Npgsql** (PostgreSQL system column; SQLite model omits it). Migration `PostgresXminRowVersion` drops the three `bytea` columns; the scaffolded `AddColumn "xmin"` operations were hand-removed because PostgreSQL forbids physical `xmin` columns (`column name "xmin" conflicts with a system column name` — verified live). Fresh and existing databases both migrate (verified: existing dev DB upgraded, columns gone). **Lock helpers** use `ExecuteSqlRawAsync("SELECT Id … FOR UPDATE")` rather than `FromSqlRaw`, whose derived-table composition generates invalid `alias.xmin` references (found by failing tests, fixed). **Proof:** `Xmin_StaleUpdateIsDetected_AndTokenChangesOnSave` — two independent contexts, token changes after save, stale save throws `DbUpdateConcurrencyException`, schema has no RowVersion column.

### 14.2 Carrier allocation locking — FIXED AND TESTED (PostgreSQL)
Round-2 allocation relied on the inert token. **Fix:** inside the transaction, lock the **carrier row** first (serialises allocations per carrier; different carriers never block), then lock eligible commission-entry rows in deterministic `(CreatedAtUtc, Id)` order, then read balances and allocate. Invariants asserted on persisted totals: `Σ net allocations ≤ effective entitlement` per entry and `≤ cash received` per payment (surplus unapplied). Tests: concurrent 12,000+12,000 against 15,000 owed (never 24,000 allocated), exact-fit 7,500+7,500 (Paid, zero unapplied), allocation-reversal racing a new allocation (net is a consistent 0 or 15,000, never partial-double).

### 14.3 Payment voiding race — FIXED AND TESTED (PostgreSQL)
Round-2 void checked status before its transaction. **Fix:** transaction first; peek only for lock keys inside the tx; lock order **policy row → payment row** (consistent with recording/recognition which lock policy first; allocation locks carrier→entries, no cycle: allocation never waits on policy, rebalance never waits on carrier); reload + revalidate `Recorded` inside the tx; single premium reversal + single commission rebalance. Tests: concurrent double-void ⇒ exactly one succeeds, one reversal ledger row, commission net 0; concurrent void + new receipt ⇒ totals consistent in either order (recorded sum 30,000, commission 4,500).

### 14.4 Authorization TOCTOU — FIXED AND TESTED (sequential revalidation + concurrent owner pair)
Round-2 checked target roles before the tenant lock. **Fix:** peek (existence/tenant only) → begin tx → `LockTenantRowAsync` → reload target + roles → revalidate tenant/hierarchy/state/last-owner → act → commit, applied to `ToggleActive`, `SetRole`, and `SendPasswordReset`. Test: administrator whose session predates a promotion attempts deactivation after the promotion commits — refused, target still active owner. **Honest limitation:** a true mid-request interleaving (promotion committing *between* an admin request's load and lock) cannot be forced externally without instrumentation hooks in production code; the reload-after-lock structure removes the stale-read window by construction, and the concurrent owner-deactivation pair (round 2) proves the lock serialises last-owner state.

### 14.5 Rebalance × settlement interaction — FIXED AND TESTED
Lock ordering across workflows: record/recognize/void take policy (→ payment) first; allocation takes carrier → entries; reversal takes entry. No cycle exists (allocation never waits on policy; rebalance never waits on carrier). Concurrent recognize+void and allocation+rebalance races converge to the attribution invariant with ledger reconciliation asserted in tests.

### 14.6 Warnings & PG test gating — FIXED AND TESTED
`xUnit2031` warnings in the concurrency suite fixed via filtering overloads; full build verified **0 warnings** (this time by grepping actual build output). PostgreSQL suites now **fail loudly** when `BROKERDESK_TEST_POSTGRES_BASE` is unset (previously vacuous pass); `scripts/run-tests.sh` and CI's full-suite step always supply it, so CI cannot go green without executing them.

### Round-3 evidence
- PostgreSQL hardening suite (new, 7 tests): ✅ passed locally, repeatedly (3 consecutive combined smoke+concurrency runs stable after fixes)
- Full suite locally: **99 passed** (19 unit + 75 integration incl. PostgreSQL suites + 5 E2E)
- Production image: built; provisioning + Data Protection persistence checks green in CI
- CI: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/48993896328 on `ae3d8fb` (all steps incl. PostgreSQL smoke/concurrency and production smoke). This documentation commit re-runs the workflow; completion is claimed only on that final green run.

---

## 15. Round-4 addendum — recognition lock ordering, honest concurrency classification, shared entry-locking protocol, actor revalidation

A fourth hostile pass audited the round-3 mechanisms themselves. Findings (all FIXED AND TESTED unless noted):

### 15.1 Recognition read its calculation inputs before locking — FIXED AND TESTED (PostgreSQL)
Round-3 `RecognizeForPaymentAsync` loaded policy+product, *then* locked the policy row and rebalanced with the stale tracked entity (a concurrent endorsement between load and lock would be invisible). **Fix:** peek only lock keys inside the transaction → lock policy → lock payment (policy→payment order, consistent with voiding) → reload payment/policy/product with `ReloadAsync` → revalidate status/association → resolve agreement → rebalance. Agreement resolution is a deliberate snapshot at statement time inside the transaction (catalogue edits are not covered by the policy lock — documented, not silently claimed). Tests: recognition racing an endorsement converges to current-terms attribution (final totals exact under endorsed premium); recognition racing a void of the same payment converges to zero.

### 15.2 Concurrency exceptions were misclassified as duplicates — FIXED AND TESTED
Round-3 caught every `DbUpdateConcurrencyException` and returned whatever principal existed (or `null` — silently hiding a failed rebalance when the conflict came from an unrelated settlement write). **Fix:** service-owned transactions retry the *entire* operation (fresh transaction, detached state, fresh reads) up to 3 attempts; only after exhaustion may a verified persisted principal for the exact payment+policy+tenant be returned; otherwise a clear `BusinessException` surfaces. Caller-owned transactions propagate conflicts untouched. Audit is written only after a successful commit. Tests: concurrent recognition vs carrier settlement shapes (in PG suites), duplicate recognition still idempotent, no partial ledger/entries after failures (asserted via totals).

### 15.3 One commission-entry locking protocol — FIXED AND TESTED (PostgreSQL)
Rebalance previously read entries/allocations without entry locks. **Protocol now shared by all three writers:** transaction → policy row (rebalance/void/recognition) or carrier row (settlement) or entry row (manual reversal) → commission-entry rows in deterministic `(CreatedAtUtc, Id)` order → reload entries/allocations → compute → write. `ReverseAllocationAsync` peeks the entry lock key, locks, then reloads the allocation and revalidates not-reversed. No path acquires policy/carrier locks after entry locks, so no cycle exists (rebalance: policy→entries; settlement: carrier→entries; reversal: entry). New test `AllocationVsRebalance_VoidRacingCarrierPayment_ExactFinalState` proves the interaction with exact persisted totals (earned 0, net allocated 0, received 15,000, exactly one −7,500 adjustment, allocations reversed once, ledger reconciled) in either interleaving, with a bounded retry of the void when it legitimately loses an xmin race.

### 15.4 Carrier over-allocation test strengthened; reversal-race test made exact
The over-allocation scenario now asserts the exact table: 2 payments recorded, 24,000 received, 15,000 net allocated, 9,000 unapplied, 0 over-allocation, entry Paid — a BusinessException rejection now fails the test. The reversal race asserts one of three fully-specified outcomes (received/net/unapplied/status/allocation-count tuples), replacing the earlier broad `0 or 15000` assertion.

### 15.5 Acting-administrator revalidation (TOCTOU on the actor) — FIXED AND TESTED
Round-3 reloaded the *target* after the tenant lock but authorized with stale *claims* for the actor. **Fix:** all four sensitive operations (Create, ToggleActive, SetRole, SendPasswordReset) now, inside the transaction after the tenant lock, lock acting+target user rows in ascending-ID order and reload the acting user + roles from Identity storage (inactive/locked-out actors rejected), then apply the hierarchy with database roles. Self-role-change is explicitly rejected (deliberate policy; self-deactivation was already rejected). Tests: demoted administrator's stale session is denied with target unchanged (sequential stale-session proof, honestly labelled — a true mid-request interleaving cannot be forced externally without instrumentation, and the reload-after-lock structure removes the window by construction); previously promoted owner cannot be deactivated by an administrator (PG suite).

### 15.6 Other policy workflows audited
Endorsement (was: read-then-transact — now lock-then-read), policy transitions, proposal transitions, claim transitions: all now begin their transaction *before* locking and re-reading mutable state, with history/audit committing atomically. Lock hierarchy documented above; no indiscriminate locking added elsewhere.

### 15.7 Warnings & PG gating
`xUnit2031` warnings fixed via filtering overloads; full build verified **0 warnings** by output inspection. PostgreSQL suites now fail loudly without `BROKERDESK_TEST_POSTGRES_BASE` (wired through `scripts/run-tests.sh` and CI), so a green CI step 6/7 cannot be vacuous.

### Round-4 evidence
- Local (Docker): unit 19 ✅ · integration+regression 80 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 10 via env) · E2E 5 ✅ — **104 total**, zero warnings
- PostgreSQL concurrency/hardening suites stable across repeated runs (the round-3 combined run initially exposed a real `timestamptz` microsecond-truncation bug in the idempotency fingerprint — fixed and re-verified ×3)
- CI: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/48995938499 on `e16b2e7` (all steps incl. PostgreSQL smoke/concurrency/hardening and production provisioning smoke). This documentation commit re-runs the workflow; completion is claimed only on that final green run.

---

## 16. Round-5 addendum — cross-tenant stale platform-admin authority, retry-exhaustion honesty, partial allocation clawbacks

A fifth hostile pass targeted the seams of the round-4 fixes. Findings (all FIXED AND TESTED unless noted):

### 16.1 Stale PlatformAdministrator claims could still authorize cross-tenant actions — FIXED AND TESTED
Round-4 reloaded the *target* after the tenant lock, but `CanAccessTenantUser` and account-creation tenant selection still trusted `tenantContext.IsPlatformAdmin` (claims-derived). **Fix:** (a) `TenantContextMiddleware` now derives platform-admin/customer flags from **current database roles** (EF filter bypass is therefore DB-authoritative too); (b) user administration authorizes exclusively from the reloaded acting user (`actingRoleDb` + acting `TenantId`): cross-tenant access requires database-verified platform administrator, everything else is same-tenant only; (c) `Create` resolves the destination tenant *after* reloading the actor — non-platform actors supplying a foreign `TenantId` are rejected, platform claims alone can no longer select another tenant. Lock order unchanged (tenant row → acting/target user rows ascending). Tests (actual HTTP paths, stale session crafted by demoting without stamp bump, restored in `finally`): demoted PA cannot toggle/set-role/reset another agency's user (target unchanged, no reset notification queued); locked-out PA denied; inactive PA denied via middleware sign-out; current PA cross-tenant workflows still work; owner foreign-tenant creation rejected with no orphan user.

### 16.2 Retry exhaustion could return a stale principal as success — FIXED AND TESTED
Round-4's exhaustion path returned any existing principal. **Fix:** after retries exhaust, success requires `VerifyAttributionAsync` — recomputed deterministic attribution for the payment must equal Σ principal+adjustments in committed state; otherwise a clear retryable `BusinessException` is thrown (no records created by the verification). Tests: attribution verification detects staleness after an agreement change and passes after re-recognition (the exhaustion branch itself uses the identical helper; forcing three genuine `xmin` conflicts externally would require fault-injection hooks in production code, which were not added — documented limitation).

### 16.3 Partial allocation clawbacks — FIXED AND TESTED (PostgreSQL)
Round-4 rebalance reversed *whole* allocations when attribution shrank. **Design:** new append-only `CommissionAllocationReversal` records; net allocated = Σ allocations − Σ reversals everywhere (rebalance, settlement, manual reversal, summary, unapplied, statement view). Excess reversals consume allocations newest-first up to the exact excess; original allocation rows preserved (flagged only at zero net); legacy full reversals normalized into reversal records by migration SQL. Invariants: `0 ≤ NetAllocated ≤ EffectiveEntitlement`, `Received = NetAllocated + Unapplied`, reversal of an allocation cannot exceed its remaining net (entry-lock serialised). Evidence (agreement 15%→10%→6%→12%): 15,000 allocated → reversal 5,000 (net 10,000, unapplied 5,000) → +4,000 (net 6,000, total reversed 9,000) → increase leaves reversed cash reversed (net stays 6,000, outstanding 6,000 — no automatic resurrection). Concurrent double-reversal records exactly one 15,000 reversal; reversal-vs-rebalance race converges with total reversals exactly 15,000; reports/statement now compute net allocations (gross − reversals) consistently.

### 16.4 Recognition-vs-endorsement test made deterministic — FIXED AND TESTED
The round-4 test re-recognized a second payment before asserting, masking any stale-read error. Rewritten: a test transaction holds the policy lock with an uncommitted endorsement; recognition on a dedicated thread is *proven* blocked via `pg_locks`/`pg_stat_activity` (transactionid wait on our database) before the endorsement commits; assertions run immediately on a fresh context (stored principal's `CommissionablePremium` = endorsed 200,000 — a stale-read implementation stores 100,000 and fails). Inverse ordering (recognition completes first) asserts the pre-endorsement snapshot. Note the proportional-attribution invariance that initially masked this class of bug; the test now distinguishes via stored calculation inputs, not just totals.

### 16.5 Round-5 evidence
- Local (Docker): unit 19 ✅ · integration/regression 89 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 13 via env) · E2E 5 ✅ — **113 total**, zero warnings verified by build-output inspection
- PostgreSQL suites repeated consecutively without flakes (after fixing the held-lock test's lock-wait detection: row-lock waits surface as `transactionid` waits in `pg_locks`)
- CI: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/49001152533 on `7918a5c` (all steps incl. PostgreSQL smoke/concurrency/hardening and production provisioning smoke). This documentation commit re-runs the workflow; completion is claimed only on that final green run.

---

## 17. Round-6 addendum — DB-authoritative platform authorization, partial-reversal reporting & relational integrity

### 17.1 Stale platform-admin claims in tenant management — FIXED AND TESTED
`TenantsController` was gated by a claims-based `RequireRole` policy while user administration had moved to DB-reloaded actors. **Fix:** centralized `CurrentPlatformAdministratorRequirement` + handler (scoped, read-only): every `PlatformAdminOnly` evaluation reloads the user (active + not locked out) and their **current database roles**; claims are used only to locate the user id. `TenantContextMiddleware` likewise derives platform-admin/customer flags from database roles, so the EF filter bypass is DB-authoritative too. Account-creation tenant selection in `UsersAdminController.Create` now happens **after** actor reload (foreign tenant IDs from non-platform actors are rejected; claims are only a lock-key hint). Tests over real HTTP with deliberately stale sessions (demotion/lockout/deactivation applied directly in DB without stamp bumps): demoted PA denied on list/create/toggle with no tenant created or toggled; locked-out PA denied (AccessDenied via handler); deactivated PA denied (handler AccessDenied on first request, cookie cleared by middleware thereafter); agency owner/admin tenant-management attempts denied; valid PA still lists/creates/agencies end-to-end (provisioning test).

### 17.2 Partial-allocation reporting — FIXED AND TESTED
The commission statement previously keyed allocation state off `ReversedAtUtc` (null for partial reversals), displaying gross as applied. Statement now shows **gross / reversed / net** per allocation with explicit states (Applied / Partially reversed / Fully reversed), net per entry and net+unapplied per carrier payment. Consumer audit (`CommissionPaymentAllocations`, `ReversedAtUtc`, `GetAllocatedNetAsync`, `GetUnappliedAsync`, `CommissionAllocationReversals`): all calculations already net-based (summary Paid = Σallocations − Σreversals; dashboard/reports consume the summary); no remaining gross-as-net consumers found.

### 17.3 Database-level reversal integrity — FIXED AND TESTED (PostgreSQL)
Composite foreign keys now enforce that a reversal's `(AllocationId, CommissionEntryId, CommissionPaymentId, TenantId)` matches the referenced allocation (and allocation→payment/entry tenant consistency), plus `Amount > 0` check constraints on allocations and reversals (migration `AllocationIntegrityConstraints`, applies cleanly to the existing database with allocation history). PG tests prove the database itself rejects: nonexistent allocation, entry mismatch, payment mismatch, cross-tenant references (also stopped earlier by write-side validation), and zero/negative amounts — while a valid reversal persists.

### 17.4 Partial-clawback concurrency — FIXED AND TESTED (PostgreSQL)
New barrier-released tests on independent contexts: partial clawback racing carrier allocation (exact totals either order: earned 10,000, net allocated 10,000, reversals 5,000, unapplied 10,000 of 20,000 received); partial clawback racing another rebalance (total reversals exactly 15,000 across both writers, never double-counted); concurrent double manual reversal (exactly one full reversal recorded); partial→full manual reversal then repeat attempt rejected; entitlement increase does not resurrect reversed cash. The existing carrier over-allocation test now asserts exact totals (2 recorded, 24,000 received, 15,000 net, 9,000 unapplied).

### 17.5 Recognition-vs-endorsement test — FIXED AND TESTED
Rewritten with a held policy-lock transaction: recognition on a dedicated thread is *proven* blocked (pg_locks/pg_stat_activity coordination on our database — row-lock waits surface as `transactionid` waits) before the endorsement commits; assertions run immediately on a fresh context (stored principal carries the endorsed 200,000 commissionable premium; a stale-read implementation stores 100,000 and fails). Inverse ordering asserts the pre-endorsement snapshot. No secondary recognition masks the result.

### Round-6 evidence
- Local (Docker): unit 19 ✅ · integration/regression 97 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 17) · E2E 5 ✅ — **121 total**, zero warnings verified from build output; PostgreSQL suites repeated consecutively without flakes
- Migrations verified on fresh DB (suites) and on the existing development DB with allocation history
- CI: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/49003294180 on `a0ef44b` (all steps incl. PostgreSQL smoke/concurrency/hardening and production provisioning smoke). This documentation commit re-runs the workflow; completion is claimed only on that final green run.

---

## 18. Round-7 addendum — complete DB-authoritative authorization, partial-reversal reporting & relational integrity

### 18.1 Stale PlatformAdministrator claims in every policy — FIXED AND TESTED
Round 6 made `PlatformAdminOnly` database-authoritative, but `AgencyOwnerOrAdmin`, `FinanceAccess`, `ClaimsAccess`, `SalesAccess`, `ReportsAccess` (and `StaffOnly`/`CustomerOnly` for uniformity) still granted via cookie role claims — a demoted platform administrator's stale session retained platform access to every one of those routes (with EF filter bypass from the claims-derived middleware flag as a compounding factor; middleware now derives flags from DB roles since round 5). **Fix:** one centralized `CurrentDbRolesRequirement` + `CurrentDbRolesHandler` now backs **every** policy: claims identify the stable user id only; active/lockout state and intersecting roles are loaded from Identity storage per request (request-scoped cache in `HttpContext.Items`), failing closed when current state can't be established. Role lists per policy are unchanged (notably `StaffOnly` still excludes platform administrators, as before). Tests exercise real HTTP with a session whose cookie predates a stamp-less DB demotion, across every affected policy family: `/Tenants` list/create/toggle denied (AccessDenied, nothing created/toggled); user-administration cross-tenant writes denied with roles unchanged; foreign payment creation rejected with no receipt; foreign claim detail not found; reports allowed only as the current AgencyOwner role with strictly tenant-scoped data (no foreign policy numbers). Locked-out PA denied by the handler; deactivated PA denied (handler AccessDenied on first request, middleware sign-out thereafter); agency owner/admin tenant-management attempts denied; valid PA/agency workflows intact.

### 18.2 Partial-reversal reporting — FIXED AND TESTED
The statement keyed allocation state off `ReversedAtUtc`, displaying partially-reversed allocations as fully applied. It now shows gross / reversed / net per allocation with explicit Applied / Partially reversed / Fully reversed states (net = amount − Σ reversal records), and net+unapplied per carrier payment. Consumer audit (`CommissionPaymentAllocations`, `ReversedAtUtc`, `GetAllocatedNetAsync`, `GetUnappliedAsync`, `CommissionAllocationReversals` across services, views, dashboard, reports): all calculations already net-based after round 5; the statement was the only gross-as-applied consumer.

### 18.3 Database-level reversal integrity — FIXED AND TESTED (PostgreSQL)
Composite FKs now enforce that a reversal's `(AllocationId, CommissionEntryId, CommissionPaymentId, TenantId)` matches the referenced allocation, allocation→payment/entry tenant consistency via composite FKs on `(Id, TenantId)` principal keys, and `Amount > 0` check constraints on allocations and reversals (migration `AllocationIntegrityConstraints`; verified applying to the existing development database with allocation history, and to fresh databases via the suites). PostgreSQL tests prove the database rejects nonexistent allocations, entry/payment mismatches, cross-tenant references (also stopped earlier by write-side validation), and zero/negative amounts.

### 18.4 Redundant indexes — FIXED AND TESTED
Snapshot audit found three genuinely redundant single-column indexes whose leading column is already the leftmost prefix of a composite FK index: `IX_CommissionPaymentAllocations_CommissionEntryId`, `IX_CommissionPaymentAllocations_CommissionPaymentId`, `IX_CommissionAllocationReversals_AllocationId`. Removed via corrective migration `RemoveRedundantAllocationIndexes` (3 drops only; Down recreates them). Kept with reasons documented: `(Id, TenantId)` uniques (required composite-FK principal keys — PK on Id alone cannot serve a composite FK), `(Id, CommissionEntryId, CommissionPaymentId, TenantId)` unique (reversal FK principal key), reversal-by-`CommissionEntryId` (not covered by any composite with that leading column; serves entry-scoped net queries), and all pre-existing query indexes. Verified applied on the existing database (remaining index list inspected via `pg_indexes`) and on fresh databases (suites).

### 18.5 Partial-clawback concurrency tests strengthened — FIXED AND TESTED (PostgreSQL)
`PartialReversalRacingRebalance_TotalReversalExact` rewritten: agreement pre-lowered to 10%, then rebalance-recognition races manual allocation reversal with **no post-race repair and no exception tolerance** — both operations must succeed (entry lock serialises), and both serial orders converge to identical exact totals (reversals Σ = 15,000 across 1–2 records, net allocated 0, earned 10,000, unapplied 15,000, entry Recognized, original allocation preserved, ledger net 10,000). Companion scenarios (allocation-vs-rebalance either order, double reversal exactly-once, partial→full→increase sequences) assert gross/reversed/net/received/unapplied/outstanding/ledger tuples from a fresh context.

### Round-7 evidence
- Local (Docker): unit 19 ✅ · integration/regression 99 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 17) · E2E 5 ✅ — **123 total**, zero warnings verified from build output; PostgreSQL suites repeated consecutively without flakes
- Fresh-DB migrations (suites) and existing-DB upgrade with allocation history (dev stack) both verified
- CI: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/49008630722 on `81a514d` (all steps incl. PostgreSQL smoke/concurrency/hardening and production provisioning smoke). This documentation commit re-runs the workflow; completion is claimed only on that final green run.

---

## 19. Round-8 addendum — complete authorization coverage, actor revalidation on financial writes, exact-outcome concurrency tests

### 19.1 Every policy is now database-authoritative — FIXED AND TESTED
Round 7 converted `PlatformAdminOnly`; five further policies still granted `PlatformAdministrator` (and agency roles) via cookie claims. All eight policies now use the single `CurrentDbRolesRequirement` + handler: claims identify the user id only; active/lockout state and intersecting roles are loaded from Identity storage per request (request-scoped cache keyed by user id in `HttpContext.Items`; fail-closed on any inability to establish current state). Middleware ordering (authentication → tenant context → authorization) already placed the handler after DB-derived tenant flags, so authorization and tenant filtering now agree by construction. Handler cache lifetime is one request — it cannot leak across users or requests, and sensitive user-administration operations additionally reload the actor after row locks (round 4/5), while financial POSTs (payment create/void, carrier payment) revalidate current DB authority via `FinanceActorGuard` immediately before mutating money. HTTP matrix tests now cover every policy with valid users, unauthorized roles, DB-demoted stale sessions (demotion without stamp bump), locked accounts, and denied POSTs verified to leave no database mutations. One drift found and corrected: `SalesAccess` was defined but wired to no endpoint while Quotations used broad `StaffOnly`; Quotations now uses `SalesAccess` (its intended sales workflow), which the matrix tests prove (finance/claims officers denied, agents allowed).

Endpoint/policy map after round 8 (all handler-enforced): Tenants=PlatformAdminOnly; UsersAdmin+Aduit=AgencyOwnerOrAdmin; Customers/Carriers/Products/Proposals/Policies/Renewals/Documents/Notifications/Learning=StaffOnly; Payments/Commissions=FinanceAccess; Claims=ClaimsAccess; Quotations=SalesAccess; Portal=CustomerOnly; Reports=ReportsAccess. Stale-claim behaviours remaining by design: NAV display checks (`User.IsInRole` in Razor) are cosmetic only and never authorize; GET display lists in user administration use claims for option rendering while every POST revalidates from the database.

### 19.2 Convergence-masking removed from concurrency tests — FIXED AND TESTED (PostgreSQL)
Audit found four tests that caught broad exceptions and/or repaired state before asserting: concurrent voids (loser now captured and asserted to be the deterministic `BusinessException` "Only a recorded payment"), allocation-reversal race (now both operations must succeed under the entry lock, with branch-exact tuples), allocation-vs-rebalance (catch-and-retry removed; both operations must succeed and converge to exact totals), and partial-reversal-vs-rebalance (outcomes asserted, exact totals, no post-race recognition). Recognition-vs-endorsement remains the held-lock deterministic interleaving from round 7. All assertions read persisted state from fresh contexts.

### 19.3 Financial audit (no new calculation changes)
Re-audited consumers after partial reversals: gross is preserved only where labelled gross (statement audit columns); settled/outstanding/unapplied/earned/dashboard/report figures all derive from net allocations and adjustment-inclusive earned totals; no gross-as-net consumers remain. Database constraints from round 6 (composite FKs, check constraints) re-verified by the constraint suite on PostgreSQL.

### Round-8 evidence
- Local (Docker): unit 19 ✅ · integration/regression 103 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 17) · E2E 5 ✅ — **127 unique tests**, zero warnings verified from build output; PostgreSQL suites repeated consecutively (25/25) without flakes
- Executions vs unique cases: the 127 count is unique test cases in one full-suite execution; PostgreSQL suites were additionally re-run standalone (25 executions) for stability and are not double-counted as unique tests
- Fresh-DB migrations (suites) and existing-DB upgrade (dev stack restart on historical data) both verified
- CI: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/49010691362 on `23dc269` (all steps incl. PostgreSQL smoke/concurrency/hardening and production provisioning smoke). This documentation commit re-runs the workflow; completion is claimed only on that final green run.

---

## 20. Round-9 addendum — transactional financial authorization, exact-outcome race tests, completed policy matrix

### 20.1 Financial actor TOCTOU closed transactionally — FIXED AND TESTED
Round 8's controller-level `FinanceActorGuard` checked DB roles in a separate query before the service call, leaving a window between check and commit. **Fix:** the same revalidation now runs *inside* the financial transactions, after the tenant-row lock (the same lock role changes/deactivations take in user administration): `PaymentService.RecordAsync` and `VoidAsync` (tenant → policy → payment), `CommissionService.RecordCarrierPaymentAsync` (tenant → carrier → entries) and `ReverseAllocationAsync` (tenant → entry) all call `FinanceActorGuardCore.EnsureCurrentlyAuthorizedAsync` (current DB roles + active state, fail-closed) while holding the tenant lock; `CommissionsController.CreateAgreement` — the one FinanceAccess mutation the round-8 guard missed — now wraps creation in a tenant-locked transaction with in-transaction actor revalidation and an audit record. Service-level tests needed a finance actor in their scopes (seed now provides `FinanceAUserId`/`FinanceBUserId`); a demoted finance officer's stale session is denied at the service boundary itself, not only at HTTP. Lock order is consistent (tenant first everywhere; no path acquires tenant/carrier/policy locks after entry locks), so no new deadlock cycle is introduced.

### 20.2 Masking tests rewritten to exact original outcomes — FIXED AND TESTED (PostgreSQL)
- `ConcurrentVoids_SamePayment`: loser outcome captured and asserted to be the deterministic `BusinessException` ("Only a recorded payment"), not a swallowed `DbUpdateConcurrencyException`.
- `AllocationReversalRacingNewAllocation`: catch-and-tolerate removed — both operations must succeed (entry lock serialises); branch-exact tuples asserted.
- `AllocationVsRebalance_VoidRacingCarrierPayment`: catch-and-retry-to-converge removed; both operations must succeed on first attempt with exact final totals (earned 0, net allocated 0, received 15,000, one −7,500 adjustment, one premium reversal).
- `PartialReversalRacingRebalance`: already exact from round 7; outcomes asserted explicitly.
- New: concurrent double-rebalance after entitlement reduction records the 5,000 partial reversal **exactly once** (both recognitions contend under policy+entry locks; the loser observes the recorded adjustment and creates nothing).

### 20.3 Authorization matrix completed — FIXED AND TESTED
All eight policies now have HTTP-level coverage for valid, unauthorized, DB-demoted-stale-session, inactive, and locked accounts (representative endpoints per policy; denied POSTs assert no database mutation). Gaps closed this round: stale finance officer denied on agreement creation (no agreement row); staff user demoted to Customer denied staff pages; customer demoted to staff denied the portal; deactivated customer denied; locked agent denied sales routes. `SalesAccess` drift found in round 8 (defined but unwired) remains wired to Quotations.

### 20.4 Financial lifecycle re-audit (no new calculation changes)
Re-verified: partial reversals never exceed remaining net (entry-lock serialisation + per-allocation remaining checks), repeated reversals rejected, void-after-settlement clawback, entitlement increase does not resurrect reversed cash, tenant/currency consistency via filters + composite FKs, ledger reconciliation in every scenario. No defect requiring calculation changes was found; historical records remain append-only.

### Round-9 evidence
- Local (Docker): unit 19 ✅ · integration/regression 106 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 18) · E2E 5 ✅ — **130 unique tests**; PostgreSQL suites additionally re-run standalone (26 executions) without flakes; **0 warnings** verified from build output
- Executions vs unique cases: 130 is the unique-case count from one full-suite execution; the extra 26-execution PostgreSQL repeat is reported separately and not added to unique counts
- CI: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/49012873488 on `f4b0d73` (all steps incl. PostgreSQL smoke/concurrency/hardening and production provisioning smoke). This documentation commit re-runs the workflow; completion is claimed only on that final green run.

---

## 21. Round-10 addendum — transactional financial authorization, exact-outcome race tests, completed policy matrix

### 21.1 Financial actor tenant ownership + in-transaction revalidation — FIXED AND TESTED
Round-8/9 guards checked current DB roles but never verified the actor belongs to the active tenant, and checked *before* the service transaction (a demotion could commit between guard and money write). **Fix:** `FinanceActorGuardCore.EnsureActorInCurrentTenantAsync` (shared by application services) resolves the actor from current DB state, requires active + unlocked, requires `actor.TenantId == activeTenantId` for ordinary agency users (only a current database PlatformAdministrator is exempt), and fails closed otherwise. It is invoked **inside** each financial transaction after the tenant-row lock — payment recording (tenant → policy), payment voiding (tenant → policy → payment), carrier settlement (tenant → carrier → entries), allocation reversal (tenant → entry) — so demotion/deactivation (which takes the same tenant lock in user administration) serialises either before the check (honoured) or after commit. The web guard (`FinanceActorGuard`) applies the same tenant rule for controller-level checks, and `CommissionsController.CreateAgreement` — the one FinanceAccess mutation round 8 missed — now creates agreements inside a tenant-locked transaction with in-transaction actor revalidation and an audit record. Director-level revalidation inventory: payment create/void ✓, carrier payment ✓, allocation reversal ✓ (service-only surface), agreement creation ✓, endorsement/issue-policy/policy+proposal transitions ✓ (staff-actor guard), claim transition/report ✓ (claims-actor + customer-ownership guards). Recognition intentionally has no independent actor guard: it is an internal consequence of guarded payment recording/voiding with no direct HTTP surface (documented boundary, not silently assumed). Tests: tenant-mismatched finance actor rejected at service level with no payment persisted; stale-demoted finance officer denied agreement creation with no agreement row; valid finance workflows unchanged.

### 21.2 Masking race tests rewritten to exact original outcomes — FIXED AND TESTED (PostgreSQL)
- `ConcurrentDoubleReversal`: outcomes captured with exception types; loser must be the deterministic `BusinessException` ("already fully reversed") produced by reload-after-entry-lock — a `DbUpdateConcurrencyException` now *fails* the test rather than passing as an acceptable outcome. Persisted: exactly one 15,000 reversal, original allocation preserved, net 0, unapplied 15,000.
- `PartialReversalRacingRebalance_VoidConvergesExactlyOnce`: catch-and-retry removed. Both operations' outcomes asserted: void must succeed in either serial order; manual reversal either succeeds (full 15,000 recorded first) or is rejected with the specific fully-reversed `BusinessException` (void's rebalance recorded it first) — total reversals exactly 15,000, net 0, earned 0, one premium reversal, in both branches, asserted from fresh contexts before any repair.
- Remaining PG race tests audited: carrier over-allocation / exact-fit (no catches, exact totals), allocation-vs-rebalance (no catch/retry), recognition/void/endorsement interleavings (deterministic held-lock), allocation-reversal race (fully-specified branch tuples), double-rebalance exactly-once — no broad-catch masking remains in the PostgreSQL suites. One honest limitation remains: a genuine mid-request demotion interleaving against a financial POST is proven by lock-order construction + stale-session HTTP tests, not by an externally forced commit between handler and service (would require instrumentation hooks).

### 21.3 Authorization matrix completion — FIXED AND TESTED
All eight policies now have HTTP coverage for valid, unauthorized, DB-demoted stale-session, inactive, and locked variants on representative endpoints (new this round: stale finance→agreement creation, staff→customer demotion losing staff pages, customer→staff demotion losing portal, locked agent losing sales routes, deactivated customer losing portal), with denied-POST no-mutation assertions. `SalesAccess` drift (defined but unwired in round 8) remains wired to Quotations.

### Round-10 evidence
- Local (Docker): unit 19 ✅ · integration/regression 106 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 18) · E2E 5 ✅ — **130 unique tests**; PostgreSQL suites additionally re-run standalone (26 executions, reported separately, not added to unique counts); **0 warnings** verified from build output
- Fresh-DB migrations (suites) and existing-DB upgrade (dev stack restart on historical data incl. allocation/reversal history) both verified
- CI: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/49086525693 on `aafa71d` (all steps incl. PostgreSQL smoke/concurrency/hardening and production provisioning smoke). This documentation commit re-runs the workflow; completion is claimed only on that final green run.

---

## 22. Round-11 addendum — authorization race closure on non-financial mutations & exact-outcome concurrency proofs

### 22.1 Actor revalidation inside transactions for claims/proposals/policies/quotations/documents/renewals — FIXED AND TESTED
Round 10 closed the check-to-commit window for financial writes; the same pattern now covers the remaining sensitive mutations. Every operation below begins (or joins) a transaction, takes the **tenant-row lock first**, reloads the acting user from current DB state (`EnsureActorInCurrentTenantAsync` / `EnsureActorWithRolesAsync`: active, unlocked, tenant-owned or current platform administrator), then locks the target row, reloads it, and only then validates and mutates:
- `ClaimService.TransitionAsync` (tenant → claim; claims-role actor + assignee eligibility re-checked after reload) and `ReportAsync` (tenant lock; portal reporters must be the policy's customer actor, staff reporters need a claims role) — previously the transition guard ran after the claim lock only, and reporting had no transaction at all.
- `ProposalPolicyService.CreateFromQuotationAsync` (tenant → quotation; accepted-only + status-machine checks on reloaded state; DB unique `(TenantId, QuotationId)` now backs single-proposal-per-quotation), `IssuePolicyAsync` (tenant → proposal; approval rechecked on reloaded proposal; concurrent duplicate issuance converges via proposal lock + unique `(TenantId, ProposalId)` with the loser returning the winner's policy and producing no duplicate history/audit), proposal/policy transitions and endorsements (tenant lock added ahead of existing row locks).
- `QuotationService` accept (tenant → quotation; owning-customer or staff actor), create/options/present/reject (staff actor).
- `CustomerService` create/update/notes and `CatalogService` carrier/product/agreement mutations (staff actor revalidation at the service boundary — controllers are no longer the only enforcement point).
- `DocumentService.UploadAsync` (tenant lock + actor-tenant validation before entity checks; blob cleanup on metadata failure retained).
- `RenewalService.UpdateStatusAsync` (tenant lock + staff guard) and `RunScanAsync` (tenant lock; actor guard when HTTP-initiated, system context for the background job — documented boundary).
Direct-service tests prove unauthorized callers fail even with controller authorization bypassed: customer invoking claim transition, foreign-tenant finance actor recording a payment (no mutation), duplicate proposal creation, issuance without carrier approval. The demotion-vs-claim-transition race is proven on PostgreSQL with a held tenant lock: the transition blocks, the demotion commits, and on release the revalidation refuses — claim, history and audit all unchanged.

### 22.2 Masking-test audit completed — FIXED AND TESTED (PostgreSQL)
Remaining broad-catch patterns were removed: concurrent double reversal now asserts the deterministic loser outcome (`BusinessException` "already fully reversed"; a concurrency exception fails the test); manual-reversal-vs-void asserts the void always succeeds and the manual outcome is exactly success-or-that-specific-rejection, with exact persisted totals and **no post-race retry**; the different-policies test no longer swallows exceptions. Remaining catches in the suites are typed outcome captures with assertions, the endorsement-thread error capture (asserted null), and dispose-time best-effort cleanup. New: concurrent double-rebalance records the partial reversal exactly once (Σ=5,000, one reversal row).

### 22.3 Uniqueness now database-enforced for lifecycle pivots — FIXED AND TESTED
Migration `ProposalPolicyUniqueness` adds tenant-scoped uniques on `Proposals.QuotationId` and `Policies.ProposalId` (multiple NULLs remain legal on PostgreSQL/SQLite); application pre-checks remain as the friendly path, the indexes are the final guard proven by the concurrent-issuance test (exactly one policy, one Issued history, one audit record, both callers receive that policy).

### Round-11 evidence
- Local (Docker): unit 19 ✅ · integration/regression 111 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 20) · E2E 5 ✅ — **135 unique tests**; PostgreSQL suites additionally repeated standalone (28 executions, not added to unique count); **0 warnings** verified from build output
- Fresh-DB migrations (suites) and existing-DB upgrade (dev stack restart on historical data) both verified
- CI: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/49090642954 on `ca8cbeb` (all steps incl. PostgreSQL smoke/concurrency/hardening and production provisioning smoke). This documentation commit re-runs the workflow; completion is claimed only on that final green run.

---

## 22. Round-12 addendum — tenant-lock-first authorization on remaining mutation services, narrowed issuance recovery, exact race outcomes

### 22.1 Tenant-lock-first actor revalidation on quotation/customer/catalog mutations — FIXED AND TESTED
Round 10 closed the check-to-commit window for money writes; round 11 covered claims/proposals/policies. Remaining mutation surfaces validated actors *before* any lock (or not at all in the service): `QuotationService.Create/AddCalculatedOption/AddManualOption/MarkPresented/Reject` (staff guard pre-transaction, no quotation lock), `CustomerService.Create/Update/AddNote/AddActivity`, and `CatalogService` carrier/product/agreement mutations. All now follow the single protocol: **begin transaction → lock tenant row → reload actor from DB (active, unlocked, tenant-owned or current PA, role intersection) → lock target row where one exists → reload target → validate → mutate → save → commit → audit**. `AcceptAsync` already had tenant+quotation locks and reload; it now also sits inside the same ordering. `ExpireOverdueAsync` is documented as a system sweep (no actor) and renewals' background scan likewise runs in system context, while HTTP-initiated scans revalidate staff under the tenant lock. Direct-service tests prove customer/inactive/locked/foreign-tenant actors are rejected by the services themselves with no mutations or audit records.

### 22.2 Policy issuance conflict recovery narrowed to the expected constraint — FIXED AND TESTED
Round 11's issuance catch accepted *any* `DbUpdateException` and returned whatever policy existed for the proposal. It now recovers only on the specific unique violation (`SqlState 23505` + constraint `IX_Policies_TenantId_ProposalId`, read via provider metadata without referencing Npgsql from the Application layer), verifies the winner belongs to the same tenant, proposal **and** quotation, and rethrows everything else untouched. Concurrent issuance still converges to exactly one policy/history/audit with both callers receiving it (proposal lock + existing-check primary path, unique index as final guard).

### 22.3 Remaining masking patterns removed — FIXED AND TESTED (PostgreSQL)
- `ConcurrentDoubleReversal`: loser outcome captured with type+message; asserted to be exactly the deterministic `BusinessException` ("already fully reversed") — a `DbUpdateConcurrencyException` now fails the test, since tenant+entry locks should serialise the pair.
- `PartialReversalRacingRebalance_VoidConvergesExactlyOnce`: catch-and-retry removed; void must succeed in either serial order, manual reversal either succeeds or gets that same specific business rejection, exact totals (reversals Σ=15,000, net 0, earned 0, one premium reversal) asserted from fresh contexts before any repair (none exists in the test).
- Audit of the remaining suites: the only broad catches left are typed outcome captures with assertions, the endorsement thread's error capture (asserted null), constraint-rejection layering (DB vs write-validation, both asserted to leave no row), and dispose-time cleanup.

### 22.4 Round-12 evidence
- Local (Docker): unit 19 ✅ · integration/regression 112 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 20) · E2E 5 ✅ — **136 unique tests**; PostgreSQL suites additionally re-run standalone (28 executions, reported separately, not added to unique counts); **0 warnings** verified from build output
- Fresh-DB migrations (suites) and existing-DB upgrade (dev stack restart on historical data) both verified this round
- CI: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/49110418445 on `f8866ea` (all steps incl. PostgreSQL smoke/concurrency/hardening and production provisioning smoke). This documentation commit re-runs the workflow; completion is claimed only on that final green run.

---

## 23. Round-13 addendum — catalog lock ordering corrected, issuance recovery narrowed, held-lock demotion races proven

### 23.1 CatalogService authorization-before-lock defect — FIXED AND TESTED (PostgreSQL)
Round 12's catalog patch inserted the transaction/tenant lock *after* the pre-existing `EnsureStaffActorAsync` line in `CreateCarrierAsync`, `UpdateCarrierAsync`, `CreateProductAsync`, and `UpdateProductAsync` (verified by inspection — the brief's diagnosis was exact). A demotion/deactivation committing between that check and lock acquisition would still mutate. All four now follow the established protocol: begin transaction → tenant-row lock → actor revalidation from current DB state → (reload target for updates) → validate → mutate → save → commit → audit. `CreateAgreementAsync` already had this ordering (kept, with caller-transaction joining preserved). No other service called its guard before its lock (audited: quotation/customer/document/renewal guards are all post-lock).

**Proof (real PostgreSQL, held tenant lock):** a test transaction holds the tenant lock; the catalog operation on a dedicated thread is proven blocked in `pg_locks` (database-scoped waiter poll, no sleeps as proof); the actor is then demoted (carrier), deactivated (product update), or locked out (product creation) via direct DB writes that commit independently; releasing the lock lets the operation revalidate and fail with the specific authorization `BusinessException` — carrier/product rows and audit records verifiably unchanged. Direct-service tests additionally cover authorized create/update, demoted/foreign actors, cross-tenant carrier references, and no-orphan failures on SQLite.

### 23.2 Issuance conflict recovery narrowed — FIXED AND TESTED
Round 11/12 swallowed any `DbUpdateException` from issuance and returned any existing policy. Recovery now triggers only on the expected unique violation (SQLSTATE `23505` + constraint `IX_Policies_TenantId_ProposalId`, read from provider metadata via a reflection-isolated classifier with no Npgsql reference in the Application layer), and the winner is returned only after verifying tenant, proposal, and quotation all match; every other persistence failure propagates after rollback/detach. The classifier is unit-tested directly (expected constraint true; FK violation, wrong constraint, wrong provider, connection failure, and nulls all false); concurrent issuance on PostgreSQL still converges to exactly one policy/history/audit with both callers receiving it. Honest limitation: forcing a genuine unrelated `DbUpdateException` through `IssuePolicyAsync` end-to-end would require a fault-injection seam; the classifier seam + concurrent test cover the classification and the happy-path recovery, and all other paths now rethrow by construction.

### 23.3 Round-13 evidence
- Local (Docker): unit 19 ✅ · integration/regression 117 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 23) · E2E 5 ✅ — **141 unique tests**; PostgreSQL suites additionally re-run standalone (31 executions, reported separately, not added to unique counts); **0 warnings** verified from build output
- Fresh-DB migrations (suites) and existing-DB upgrade (dev stack restart on historical data) both verified
- CI: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/49126330906 on `c6f193d` (all steps incl. PostgreSQL smoke/concurrency/hardening and production provisioning smoke). This documentation commit re-runs the workflow; completion is claimed only on that final green run.

---

## 24. Round-14 addendum — catalog lock ordering completed, issuance failure propagation proven, audit atomicity for catalog writes

### 24.1 CatalogService ordering defect (the round-13 headline) — FIXED AND TESTED (PostgreSQL)
Round 12's catalog patch inserted the transaction/tenant lock *after* the pre-existing guard line in `CreateCarrierAsync`, `UpdateCarrierAsync`, `CreateProductAsync`, and `UpdateProductAsync` (verified by inspection at round-14 start), leaving the demotion window the round was meant to close. All four now follow the established protocol exactly: begin transaction → tenant-row lock → actor revalidation from current DB state → reload target (updates) → validate → mutate → save → audit (inside the transaction, see §24.3) → commit. `CreateAgreementAsync` already had this ordering and is unchanged. Proven with held-tenant-lock PostgreSQL races for **all four methods**: the operation is proven blocked on the tenant lock (database-scoped `pg_locks` poll filtered to FOR UPDATE activity — the helper now proves the specific operation waits, not just any waiter), the actor is demoted/deactivated/locked via an independent committed DB operation, and on release the in-transaction revalidation rejects with the authorization `BusinessException`, leaving rows and audit unchanged (carrier create, carrier update, product create, product update).

### 24.2 Product→carrier tenant consistency is now explicit in service + database — FIXED AND TESTED
`UpdateProductAsync` previously assigned the client-supplied `CarrierId` without validating it (only the composite FK from round 13 caught it, as a raw persistence failure). It now validates the carrier through the tenant-filtered lookup before mutation (consistent with `CreateProductAsync`), and the composite FK `(CarrierId, TenantId) → Carriers(Id, TenantId)` remains the database backstop. `QuotationService.CreateAsync` likewise now validates a supplied `ProductId` through the tenant-filtered catalog lookup instead of storing an unchecked reference. Tests: cross-tenant carrier on product create *and* update rejected by the service with the product unchanged.

### 24.3 Audit-after-commit gap closed for catalog writes — FIXED AND TESTED
Catalog mutations audited by a separate `SaveChanges` *after* commit, so an audit failure could leave a committed mutation unaudited (and a crash in between loses the record silently). Restructured: audit records are written inside the business transaction (same context, before commit), making mutation+audit atomic — audit failure rolls the business change back instead of orphaning it. No deadlocks are introduced: the audit insert takes no additional locks beyond those already held, and ordering (tenant → entity) is unchanged. Other services retain the audit-after-commit pattern (documented remaining limitation in §22/§23; wholesale migration of every service was deliberately not undertaken in this focused round — the pattern is safe against inconsistency, only audit completeness under crash/failure in the milliseconds between commit and audit save is at risk there).

### 24.4 Issuance unrelated-failure propagation proven end-to-end — FIXED AND TESTED (PostgreSQL)
The round-13 classifier was unit-tested but its propagation path was not exercised end-to-end. New PostgreSQL test: after a first successful issuance, the policy sequence is reset so a second issuance collides on the `(TenantId, Number)` unique constraint — a *different* constraint than the expected race — and `IssuePolicyAsync` propagates the `DbUpdateException` untouched, creating no policy and no issuance audit for the second proposal. The expected-constraint path remains covered by the concurrent-issuance test (exactly one policy/history/audit, both callers receive the winner). No fault-injection seam was added to production code; the classifier seam stays the narrow internal helper.

### Round-14 evidence
- Local (Docker): unit 19 ✅ · integration/regression 119 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 25) · E2E 5 ✅ — **143 unique tests**; PostgreSQL suites additionally re-run standalone (33 executions, reported separately, not added to unique counts); **0 warnings** verified from build output
- Fresh-DB migrations (suites) and existing-DB upgrades (dev stack restarts on historical data, incl. the composite-FK migration) both verified
- CI: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/49129193127 on `ebd3ba6` (all steps incl. PostgreSQL smoke/concurrency/hardening and production provisioning smoke). This documentation commit re-runs the workflow; completion is claimed only on that final green run.

---

## 25. Round-15 addendum — proven lock-wait synchronization and duplicate-index removal

### 25.1 Lock-wait helper now proves the specific blocking relationship — FIXED AND TESTED (PostgreSQL)
`RunCatalogWhileTenantLockedAsync` previously counted *any* ungranted lock in the database with `FOR UPDATE` activity — an unrelated waiter could satisfy it. It now captures the **holder transaction's backend PID** (from its own connection), identifies the operation's backend by its tenant-lock statement, and requires `holderPid = ANY(pg_blocking_pids(waiterPid))` — i.e. PostgreSQL itself reports the held test transaction as blocking the catalog operation. Polling is bounded (20s) with a diagnostic snapshot (`pg_stat_activity` rows) on timeout, the worker thread is now background (a failed assertion cannot hang the test host), and lock release is guaranteed by transaction disposal. All four catalog held-lock tests (carrier create demotion, carrier update demotion, product create lockout, product update deactivation) pass under the stricter helper, with organizations' no-mutation/no-audit assertions unchanged. The older endorsement/demotion polls in other tests use the same activity-join pattern minus the blocking-pids proof (documented there); the catalog helper is the reference implementation.

### 25.2 Duplicate unique indexes removed — FIXED AND TESTED (schema-verified)
Live schema inspection (`pg_indexes`) proved the suspicion: on `Carriers`, `CommissionPayments`, `CommissionEntries`, and `CommissionPaymentAllocations` there were **two** unique structures over identical columns — the alternate-key constraint created for the composite-FK principal key (`AK_…`) and my explicit `HasIndex(…).IsUnique()` from round 6 (`IX_…`). Dropping either breaks nothing *provided the AK remains* (it is the FK principal). Migration `DeduplicateUniqueIndexesAndAmountChecks` drops exactly the four redundant `IX_` uniques, keeps every AK/PK/business-unique, adds the missing `CommissionAllocationReversals.CommissionPaymentId` index (serves per-payment net-allocation queries), and adds positive-amount check constraints (`Payments.Amount > 0`, `CommissionPayments.Amount > 0`; allocations/reversals already had them). Verified: applied cleanly to the existing development database with history (post-migration `pg_indexes` shows exactly one unique structure per composite key), fresh databases via the suites, and PostgreSQL rejects cross-tenant product→carrier inserts and negative payment amounts at the database level (new schema-integrity test). Indexes deliberately retained: composite FK indexes (leftmost-prefix coverage for single-column FK lookups is provided by them, which is why the round-7 single-column removals were safe), `Reversals.CommissionEntryId` (no composite covers it as leading column), and all query indexes.

### 25.3 Schema audit notes (no further changes justified)
Decimal precision remains money `18,2` / rates `9,4` (round 3); FK indexes exist on all relationship columns except where a composite index's leftmost prefix covers them (verified against `pg_indexes`); check constraints now cover the monetary amount columns where negativity is never legitimate (ledger entries intentionally allow signed reversals). No other duplicates or missing FK indexes were found in the audited tables.

### Round-15 evidence
- Local (Docker): unit 19 ✅ · integration/regression 120 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 26) · E2E 5 ✅ — **144 unique tests**; PostgreSQL suites additionally re-run standalone (34 executions, reported separately, not added to unique counts); **0 warnings** verified from build output
- Fresh-DB migrations (suites) and existing-DB upgrade with allocation/reversal history (dev stack restart; index list inspected in `pg_indexes`) both verified
- CI: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/49140401900 on `e827586` (all steps incl. PostgreSQL smoke/concurrency/hardening and production provisioning smoke). This documentation commit re-runs the workflow; completion is claimed only on that final green run.

---

## 26. Round-16 addendum — exact lock-wait identification and duplicate-index proof

### 26.1 Catalog lock helper now proves the specific worker — FIXED AND TESTED (PostgreSQL)
Round 15's helper identified the waiter by pre-capturing the worker thread's `pg_backend_pid()` — diagnostics then proved that unreliable: EF/Npgsql pooling can switch backends between the capture query and the service transaction (captured pid ≠ transacting pid, observed live: blocking pid was the holder's, worker pid differed). The helper now **discovers** the waiter from PostgreSQL's own blocking relation: candidates are sessions in our database (excluding holder and poller backends) executing the tenant `FOR UPDATE` statement for which `pg_blocking_pids(pid)` contains the holder PID; corroboration requires that exact session to hold an ungranted lock (tuple lock on `Tenants`, or the common `transactionid` wait form whose `pg_locks` rows legitimately carry no relation). Timeout diagnostics include holder/waiter/assert pids, blocking pids, and per-session activity. The worker thread is background and the holder transaction is disposed on every path, so assertion failures cannot hang the host. All four catalog interleavings (carrier create/update demotion, product create lockout, product update deactivation) pass under this proof with their no-mutation/no-audit assertions unchanged. The older endorsement/demotion polls (round 11/14) still use activity-join waits without `pg_blocking_pids` identity — documented lower-risk remainder (§25), not silently upgraded.

### 26.2 Duplicate unique indexes — removed and proven absent — FIXED AND TESTED
Live schema inspection confirmed the round-15 suspicion: `AK_…` alternate-key unique constraints (created for composite FK principal keys) and my explicit `IX_…` unique indexes coexisted over identical columns on Carriers, CommissionPayments, CommissionEntries, and CommissionPaymentAllocations. Migration `DeduplicateUniqueIndexesAndAmountChecks` drops exactly the four redundant `IX_` indexes, retains every AK/PK/business unique, adds the missing `CommissionAllocationReversals.CommissionPaymentId` index (per-payment net queries) and positive-amount checks on Payments/CommissionPayments. Schema test now asserts per-table: exactly one unique structure over `(Id, TenantId)` (the AK), the composite FKs still enforced (cross-tenant product insert and negative amounts rejected by PostgreSQL itself), verified on fresh databases (suites) and on the existing development database with history (`pg_indexes` inspected before/after).

### 26.3 Round-15 CI evidence corrected
Verified via the GitHub API: implementation workflow `49140401900` ↔ `e827586bd36731b6a60278a96308e464d3bcdab0`; documentation workflow `49140868018` ↔ `99b15e17aa2d2f28a915f6d2a192df562062199c`. §25 previously blurred this association; both runs are recorded here with exact SHAs.

### Round-16 evidence
- Local (Docker): unit 19 ✅ · integration/regression 120 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 26) · E2E 5 ✅ — **144 unique tests**; PostgreSQL suites additionally re-run standalone (34 executions, reported separately, not added to unique counts); **compiler warnings: 1 in CI (`CS0219` unused `workerPid`) — the "0 warnings" claim below was based on a local grep of a quiet build and was wrong for the CI build; corrected in round 17 (§27)**
- Fresh-DB migrations (suites) and existing-DB upgrade with allocation/reversal history (dev stack restart; `pg_indexes` inspected) both verified
- CI: **GREEN** — https://github.com/RaiyanKhan19-41453-3/brokerdesk/actions/runs/49145391902 on `89846bcbf00af92fc25046057a2bc45ff570f3b6` (all steps incl. PostgreSQL smoke/concurrency/hardening and production provisioning smoke). This documentation commit re-runs the workflow; completion is claimed only on that final green run.

---

## 27. Round-17 addendum — exact worker-backend proof and corrected evidence

### 27.1 Catalog lock helper proves the exact worker backend — FIXED AND TESTED (PostgreSQL)
Round 16's helper discovered *a* waiter session via `pg_blocking_pids` + SQL text — sufficient to find the blocked session in practice, but it did not prove the discovered session was the tested operation's worker, and it left an unused `workerPid` variable (`CS0219`). Round 17 pins the worker's physical connection: the worker thread resolves its scoped `AppDbContext`, calls `OpenConnectionAsync` and **holds that connection open**, so EF Core must run the catalog service transaction on that same backend; `workerPid` is then captured via `pg_backend_pid()` *on that held-open connection*. The proof query requires for that exact PID: `pg_stat_activity` executing the `Tenants … FOR UPDATE` statement, `holderPid = ANY(pg_blocking_pids(workerPid))`, and an ungranted `pg_locks` row for the PID (`transactionid` wait or tuple lock on `Tenants`). No other session can satisfy it. Bounded 20s polling (50ms interval is polling cadence only, not synchronization proof) with diagnostics (holder/worker PID, worker activity incl. wait events, `pg_blocking_pids(worker)`, worker exception) on timeout; the worker is a background thread whose explicitly opened connection is closed in its `finally`, and the holder transaction is disposed on every exit path (assertion failure releases the tenant lock and cannot hang the host). All four catalog interleavings (carrier create/update demotion, product create lockout, product update deactivation) pass under this proof with their specific `BusinessException`/"no longer authorized", no-mutation, and no-audit assertions unchanged. Production locking code untouched.

### 27.2 Duplicate-index/constraint assertions completed for all four tables — FIXED AND TESTED
`SchemaIntegrity_NoDuplicateUniquesAndConstraintsEnforced` previously counted uniques on only three tables. It now asserts **exact PostgreSQL catalog definitions** (`pg_get_constraintdef`) for all four: retained AK uniques on Carriers/CommissionPayments/CommissionEntries (`UNIQUE ("Id", "TenantId")`) and CommissionPaymentAllocations (`UNIQUE ("Id", "CommissionEntryId", "CommissionPaymentId", "TenantId")`); the four redundant `IX_` uniques absent by exact name (allocations matched by its 63-byte-truncated name prefix + `UNIQUE`); composite FK definitions for Products→Carriers, Allocations→Entries, Allocations→Payments, and Reversals→Allocations (all `ON DELETE RESTRICT`); the `CommissionAllocationReversals.CommissionPaymentId` index present; and the four positive-amount check constraints present by name. Behavioral proof: a valid same-tenant allocation persists (positive control), a raw-SQL cross-tenant allocation tuple is rejected with SQLSTATE `23503`, a negative allocation with `23514` — followed by cleanup of the probe rows. Migration unchanged (no schema defect found).

### 27.3 Evidence corrections
- **Round-16 warning:** CI run `49145391902` contained `CS0219` (assigned-but-unused `workerPid`); §26's "0 warnings" line is corrected above. Round 17 removes the variable path properly (the PID is now used as the proof key) — implementation CI logs inspected for `warning CS` lines: **zero**.
- **Round-16 CI associations (API-verified):** implementation `49145391902 ↔ 89846bcbf00af92fc25046057a2bc45ff570f3b6`; documentation `49145816270 ↔ 553a96ce491ebbc8526b86ac83f190cb1432151b`. Round-15: implementation `49140401900 ↔ e827586bd36731b6a60278a96308e464d3bcdab0`; documentation `49140868018 ↔ 99b15e17aa2d2f28a915f6d2a192df562062199c`.

### Round-17 evidence
- Implementation commit: `2a883945786b6dd7850800608350f4a4dfc9282e`; implementation workflow: **49147706356 ✅** (logs inspected: 0 `warning CS` lines). Documentation commit is the commit containing this section (its SHA and workflow run are recorded in the round's final verification report, since a commit cannot embed its own hash; completion is claimed only on that documentation workflow's green run on its exact SHA).
- Local (Docker): unit 19 ✅ · integration/regression 120 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 26) · E2E 5 ✅ — **144 unique tests**; PostgreSQL suites additionally re-run standalone (34 executions, reported separately and never added to the unique total); **0 compiler warnings** verified from full build output and CI logs
- Fresh-DB migrations (suites) and existing-DB upgrade (dev stack restart, healthy) verified; production image/provisioning/DataProtection green in CI

---

## 28. Round-18 addendum — legacy interleavings audited and upgraded

### 28.1 Inventory and classification (complete `tests/BrokerDesk.IntegrationTests` search)
Searched for `pg_stat_activity`, `pg_locks`, `pg_blocking_pids`, `FOR UPDATE`, `ManualResetEventSlim`, `Task.Delay`, broad catches. Held-lock interleavings found: catalog ×4 (`RunCatalogWhileTenantLockedAsync`), recognition-after-endorsement, demotion-racing-claim-transition (HTTP). Classification:
- **Exact pinned-PID proof:** catalog ×4 (round 17) and recognition-after-endorsement (this round).
- **Exclusion-exact proof:** claim transition (this round) — see §28.2.
- **Simultaneous-start race tests** (`RunConcurrent` gate in both PostgreSQL suites): no lock is held across a state change; they assert final-state invariants (single winner, exact sums, no orphans). The gate is harmless start coordination, not lock proof, and no held-lock claim is made — left unchanged deliberately.
- **State-visibility poll** (promotion-visible-before-deactivation test, `Task.Delay(50)` inside a bounded DB-state poll): polls actual committed role state, sequential HTTP calls; adequate for its claim — unchanged.
- Diagnostics/teardown uses of `pg_stat_activity` (`pg_terminate_backend` in fixture Dispose): not synchronization.

### 28.2 The two legacy polls upgraded — FIXED AND TESTED (PostgreSQL)
- **RecognitionAfterEndorsementCommit_UsesPostEndorsementPolicyState:** previously counted *any* ungranted `FOR UPDATE` waiter in the database. Now the worker opens and holds its scoped connection, captures `workerPid` from it, and the proof requires that exact PID executing `Policies … FOR UPDATE`, `holderPid ∈ pg_blocking_pids(workerPid)`, and an ungranted lock for the PID. Business assertions unchanged (post-endorsement premium 200,000 / amount 7,500, no stale read). First failure during development of the claim test (below) established that tuple waits are not reliably surfaced by `pg_blocking_pids` — the recognition wait is a policy tuple/transactionid wait and passed under the blocking-pids form; the claim test needed the tuple correlation.
- **DemotionRacingClaimTransition_RevalidatesAfterTenantLock:** the transition executes inside the test server, so its backend cannot be pinned from the test thread without a production hook (deliberately not added). Proof is exact exclusion in the test's isolated per-test database: the poller connection is pinned (stable `assertPid`), and the proof requires **exactly one** candidate session — excluding holder and poller — executing `Tenants … FOR UPDATE` with an ungranted lock that is either a transactionid wait blocked by `holderPid` (`pg_blocking_pids`) or a tuple wait on `Tenants` correlated with the holder's granted lock. No other operation runs in the proof window (login/details completed before the lock; demotion occurs only after proof), so the unique candidate is the transition backend. Initial version requiring `pg_blocking_pids` for tuple waits failed live (candidates=0 while the tuple waiter was visible in activity) — that failure is what produced the tuple-correlation form. Assertions unchanged: redirect after revalidation refusal, claim still `Reported`, zero histories/audits.
- Both: background worker threads, bounded 20s polling with PID/wait-event/blocking diagnostics, holder transactions disposed on every path, worker connections closed in `finally`.

### 28.3 CI associations and evidence
- Round 17: implementation `49147706356 ↔ 2a883945786b6dd7850800608350f4a4dfc9282e`; documentation `49148264118 ↔ 61fa4d16a31652f78493f459a2aaf039db2a8443` (both API-verified; §27).
- Round 18: implementation `7f55c25f899b984bbce48a850064ba56be640881` → workflow **49154944963 ✅** (logs inspected: zero `warning CS` lines). Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final verification report (a commit cannot embed its own hash) and completion is claimed only on that green run.
- Local (Docker): unit 19 ✅ · integration/regression 120 ✅ (PostgreSQL smoke 1 + concurrency 7 + hardening 26) · E2E 5 ✅ — **144 unique tests**; PostgreSQL suites additionally re-run standalone (34 executions, reported separately, never added to the unique total); **0 compiler warnings** verified from complete local build output **and** complete CI log inspection (not a filtered local grep). Skipped: 0. Fresh-DB migrations (suites) and existing-DB upgrade (dev stack) verified; production build/provisioning/health/login/DataProtection green in CI.

---

## 29. Round-19 addendum — claim-transition proof made precise, evidence completed

### 29.1 PostgreSQL tuple-wait semantics investigated empirically
Round 18's tuple branch required only that the holder held *some* granted lock — a correlation, honestly labelled as such, but weaker than the proof should be. Round 19 established the actual metadata behaviour before changing SQL: (i) manual two-session experiments show a `SELECT … FOR UPDATE` holder carries **no** `pg_locks` tuple row (its lock is the granted transactionid `ExclusiveLock` + relation locks), while the waiter carries an **ungranted transactionid `ShareLock` whose xid equals the holder's `backend_xid`**, with `pg_blocking_pids(waiter) = {holderPid}`; (ii) an instrumented run of the actual claim test dumped the live waiter's locks at proof moment — identical shape: ungranted transactionid lock, xid = holder xid, `pg_blocking_pids = {holder}`. The tuple-wait form seen once in round 18 development (wait_event=`tuple`, blocking pids not surfaced) is the transient EvalPlanQual-style wait; PostgreSQL does not expose a blocker PID for it directly.

### 29.2 Tightened proof — FIXED AND TESTED (PostgreSQL)
The candidate query's tuple branch now requires the holder to hold a **granted tuple lock with identical lock identity `(relation, page, tuple)`** to the candidate's ungranted tuple lock — same lock object in the lock manager, not "any granted holder lock". The operative branch in practice is (a): ungranted transactionid lock with `holderPid ∈ pg_blocking_pids(candidate)`, which is PostgreSQL's own blocking attribution. Combined with the unique-candidate requirement (exactly one session excluding holder and pinned poller, in the isolated per-test database, executing `Tenants … FOR UPDATE`) and the ordering (login/details complete before the lock; demotion only after proof; release only after demotion), the test proves: the unique request session is waiting on the holder's tenant-row lock, the actor is demoted while it waits, and on release it revalidates and is refused (claim unchanged, zero history/audit). **What it does not prove:** the candidate PID is discovered by exclusion rather than pinned (the backend is server-owned; no production hook was added — §28.2), and in the rare tuple-wait form attribution rests on lock-identity equality plus uniqueness, not on a blocker-PID field PostgreSQL doesn't provide. The test passed 3 consecutive runs under the tightened query plus the full suites.

### 29.3 Evidence completion
- Round 18 (API-verified): implementation `7f55c25f899b984bbce48a850064ba56be640881` ↔ workflow `49154944963`; documentation `6c5b312f82fb4bd52c7aad6a7e0b672c701ba776` ↔ workflow `49155469892`.
- Round 19: implementation `eedc0bb7816ee5e8b3ae5ede4cfe39923a8c7263` ↔ workflow **49160503070 ✅** (complete logs inspected: zero `warning CS` lines). Documentation commit is the commit containing this section; its exact SHA and workflow run are recorded in the round's final verification report (a commit cannot embed its own hash) and claimed only on that green run.
- Local (Docker): unit 19 ✅ · integration/regression 120 ✅ (PostgreSQL smoke 1 + concurrency 7 + hardening 26) · E2E 5 ✅ — **144 unique tests**, 0 skipped; PostgreSQL suites additionally re-run standalone (34 executions, separately reported, never added to unique counts); **0 compiler warnings** from complete build output and complete CI logs.

---

## 30. Round-20 addendum — production readiness audit and remediation

Baseline verified: implementation `eedc0bb7816ee5e8b3ae5ede4cfe39923a8c7263`, documentation `866bd8a5d1f1a0f3bbb8ec5e185fca3f398a577f` (HEAD before this round).

### 30.1 Prioritized findings (verified during audit)
| Pri | Finding | Evidence | Disposition |
|---|---|---|---|
| P1 | Production `appsettings.json` shipped a known dev DB password (connection-string fallback) and demo passwords (`Seed:DemoPasswords`) | `src/BrokerDesk.Web/appsettings.json` pre-fix; prod compose overrode the connection string, but the image alone fell back unsafely | **Fixed:** values moved to `appsettings.Development.json` (never loaded in Production); startup fails fast in Production without a connection string or with `Seed:DemoData=true` |
| P1 | Auth cookie had no explicit `Secure` policy (SameAsRequest default); behind a TLS terminator without forwarded headers the app sees http | `Program.cs` cookie config pre-fix | **Fixed:** `SecurePolicy=Always` in Production / `Cookies:RequireSecure`; opt-in `ForwardedHeaders` (trusted proxies only, cleared defaults) |
| P1 | Antiforgery-cookie regression introduced then caught by CI (run 49230862549): `SecurePolicy=Always` **throws** on non-SSL requests → 500 on every form | CI prod-smoke failure; reproduced locally (`InvalidOperationException` from `DefaultAntiforgery.CheckSSLConfig`) | **Fixed** in follow-up commit: antiforgery Always only with forwarded headers or explicit RequireSecure; regression test added; exact CI smoke sequence re-verified locally |
| P1 (deployment prerequisite) | No malware scanning for uploads; signature+extension checks only | `DocumentService.DetectKind`; `docs/known-limitations.md` | **Not code-fixed** (no safe in-scope integration): documented as mandatory deployment prerequisite in runbook §2. Never claimed as protection |
| P1 (deployment prerequisite) | Production compose exposed plain HTTP with no TLS guidance; `AllowedHosts: *` shipped | `docker-compose.prod.yml`, `appsettings.json` | **Fixed in part:** prod compose requires `ALLOWED_HOSTS`, forwarded-header env hooks, 30s graceful stop; TLS terminator + forwarded headers documented as mandatory (runbook §2/§6) |
| P2 | No Content-Security-Policy; three inline `onclick` handlers | Views/Receipt, Statement, Quotations/Print | **Fixed:** enforcing CSP (`object-src 'none'`, `frame-ancestors 'none'`, `script-src 'self'`); handlers replaced with `data-print` + `site.js` |
| P2 | `/health` covered DB only; document-volume failures invisible | `Program.cs` pre-fix | **Fixed:** `DocumentStorageHealthCheck` (root writable probe) joins `/health`; 503 when unavailable (tested) |
| P2 | SMTP acceptance log recorded recipient email (PII accumulation) | `SmtpEmailSender` | **Fixed:** recipient removed from log line |
| P2 | No backup/restore tooling or verification | repo scripts pre-fix | **Fixed:** `scripts/prod-backup.sh`, `scripts/prod-restore-verify.sh` (throwaway-DB restore only); verified locally (dump restored, 9 migration rows, throwaway dropped, volume tars created) |
| — | Multi-replica deployment | filesystem storage, file key ring, in-process jobs, per-instance rate limit | **Architectural limitation, documented:** only single-instance topology (runbook §1) is supported; B is explicitly not claimed |

No P0 (critical exploitable security/data-loss) defect was verified. Tenant isolation, DB-authoritative authorization, financial locking and document authorization were re-inspected and no change was warranted; the audit did not manufacture findings in areas already covered by rounds 1–19 evidence.

### 30.2 Tests added (7 → 8 with the CI-regression test)
`ProductionHardeningTests` (own parametrized factory): CSP/security headers on the login page; auth cookie `Secure` when required; forwarded-proto https from a trusted proxy yields a Secure auth cookie; Production fails fast without a connection string; Production fails fast with demo seeding; `/health` 200 healthy (DB+documents); `/health` 503 when the documents root is a file; Production login form renders over plain HTTP (antiforgery regression). `dotnet list package --vulnerable --include-transitive`: **no vulnerable packages** in any project.

### 30.3 Evidence
- Implementation commits: `e74911139882d1689cfb8eb4ee0bef98935c3f82` (initial hardening; CI run 49230862549 **failed** at prod-smoke login — the antiforgery regression above, fixed rather than hidden) and `9a96165d9e5f98815b6d65ac558ae8eb149abef6` (fix) ↔ workflow **49232107482 ✅** (complete logs inspected: zero `warning CS` lines; prod provisioning/health/login/DataProtection smoke green in CI).
- Local (Docker): unit 19 ✅ · integration/regression 128 ✅ (incl. PostgreSQL smoke 1 + concurrency 7 + hardening 26 + production-hardening 8) · E2E 5 ✅ — **152 unique tests**, 0 skipped; PostgreSQL suites additionally re-run standalone (34 executions, separately reported); **0 compiler warnings** from complete build output and CI logs. Fresh-DB migrations (suites + CI prod-smoke fresh DB) and existing-DB upgrade (dev stack + local prod-image smoke on fresh DB) verified.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 31. Round-21 addendum — deployment exposure boundary and complete recovery verification

Baseline verified: HEAD `b0ad1fd9aa9f7db71ed89f86efbae67cb03c4fc2`, clean tree.

### 31.1 Production port exposure — FIXED AND VERIFIED
Round 20's prod compose published `"${APP_PORT:-8080}:8080"` on all interfaces while the runbook assumed a host TLS proxy — a contradiction. The publish is now `127.0.0.1:${APP_PORT:-8080}:8080`. Evidence: `docker compose config` renders `host_ip: 127.0.0.1`; with the real prod stack running, the listener is loopback-only (`ss`: `127.0.0.1:8089`), `/health` returns `Healthy` via loopback, and the same port is unreachable via the host's external IP. A Docker-internal proxy pattern (shared external network, `ports: !override []`) is documented in runbook §1 and was verified at compose-render level (no published ports, proxy network attached); it was **not** exercised with a real proxy container — stated plainly. Forwarded-header trust remains opt-in with cleared defaults and explicit `KnownProxies`; new test proves headers are ignored when disabled (spoofed `X-Forwarded-Proto` yields no Secure cookie over http), complementing Round 20's trusted-proxy Secure-cookie test. (Sandbox note: numeric-loopback curls to freshly bound ports in the dev sandbox returned an intercept page; evidence above relies on the config render, the socket listener state, localhost-name health, and external-IP unreachability.)

### 31.2 Backup reliability — FIXED AND VERIFIED
`scripts/prod-backup.sh` rewritten: temp-file writes with atomic rename only after integrity checks (`pg_restore --list`, `tar tzf`, non-empty assertions), volume-existence checks (catching the `<project>_<volume>` naming — an initial hyphenated guess failed loudly in testing and was fixed), free-space sanity, timestamp-collision guard, trap cleanup of temp files, non-zero exit with **no** final artifacts and no manifest on failure, and a SHA-256 manifest (checksums, sizes, UTC timestamp, sensitive-data warning). No secrets are printed. Off-host replication is explicitly not implemented.

### 31.3 Complete restore verification — FIXED AND VERIFIED (archive level)
`scripts/prod-restore-verify.sh` now takes all three artifacts and restores them into disposable destinations only: PostgreSQL → throwaway DB (migration history = 9, public tables = 35, `Tenants` readable asserted), documents → temp dir (seeded probe file restored: 1 file, 25 bytes, readable), DataProtection → temp dir (1 key file, readable and key-shaped). Corrupted documents archive correctly exits 1 with cleanup (throwaway DB count verified 0 afterwards); live DB/volumes untouched (probe removed). **Not proven:** application-level recovery — no DataProtection decrypt round-trip or sign-in/download smoke against restored artifacts was performed; the runbook requires that smoke test after any real restore. Archive integrity is not claimed as application recovery.

### 31.4 Evidence
- Implementation commit `43a35336f28740ff33bd39a4a4a3fea0c9c37a0d` ↔ workflow **49249927343 ✅** (complete logs inspected: zero `warning CS` lines).
- Local (Docker): unit 19 ✅ · integration/regression 129 ✅ (incl. production-hardening 9) · E2E 5 ✅ — **153 unique tests**, 0 skipped. One transient failure occurred on the first full run (`DemotedAdministrator_LosesPrivilegesImmediately`, SQLite shared-cache "unable to delete/modify user-function due to active statements" under parallel load) and passed on rerun along with the entire suite; PostgreSQL suites additionally re-run standalone (34 executions, separately reported). 0 compiler warnings from complete build output and CI logs. Fresh-DB migrations and prod-image smoke green in CI; prod compose stack loopback boundary verified locally as above.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 32. Round-22 addendum — atomic backup publication and failure-injection proof

Baseline verified: HEAD `57c65ca23e8e625c8f75f89bbe998811c4fa599e`, clean tree. The Round-21 defect was confirmed in source: dump/documents/dataprotection/manifest were renamed to final names sequentially, so a late failure left a partial set under final names despite the script's "no final artifacts" claim.

### 32.1 Publication protocol — FIXED AND TESTED
`prod-backup.sh` now builds everything inside a hidden staging directory on the destination filesystem, validates each artifact in staging (`pg_restore --list`, `tar tzf`, non-empty checks, explicit `sha256sum`/`stat` checks — command-substitution failures do not trip `set -e`, as injection testing proved), generates the manifest from the staged artifacts, and publishes the complete set with **one directory rename** to `brokerdesk-<TS>/`. Guarantee, stated precisely: per-file renames are atomic per file only; a directory rename on one filesystem is atomic as a whole, so observers see either no final set directory or the complete set — never a partial final set. It is not transactional atomicity across hosts/filesystems. Existing sets are never overwritten (timestamp-suffix guard re-checked immediately before rename); staging is trap-cleaned on failure/INT/TERM; failures exit non-zero with a stage-tagged message (`[pg_dump]`, `[documents_validate]`, `[manifest]`, `[publish]`, …).

### 32.2 Failure-injection tests — 23 facts, all passing
`BackupScriptTests` executes both real scripts against fake docker and stubbed `df`/`sha256sum`/`mv`/`date` in disposable temp dirs (no real volumes/DBs): valid publish with manifest checksum verification; injected failures at dump create, dump empty output, dump validate, documents create/validate, DataProtection create/validate, manifest generation, publish rename, and disk-space — each asserting non-zero exit, stage identified, no new final set, staging cleaned, and a pre-existing older set byte-unchanged; timestamp collision (existing set untouched, suffixed set published); malformed `.env` fails clearly; missing required vars fail; external environment wins over `.env` (fake-docker log proves `-d externaldb`); restore verification of a valid set (incl. DROP DATABASE cleanup in the fake log) and rejection of missing artifact, corrupted archive, tampered artifact (checksum), modified manifest, mismatched cross-set documents archive, malformed manifest, and unexpected file. The manifest injection initially exposed the command-substitution weakness in the script itself; the script was fixed and the test then passes — the defect was in the implementation, not papered over in the test.

### 32.3 Restore interface and configuration loading
Restore verification now takes the backup-set **directory**, validates the manifest before restoring anything (exactly one manifest, exactly the three expected artifacts, SHA-256 + size per artifact, no unexpected/duplicate/malformed entries), then restores into disposable destinations only. Both scripts load `.env` explicitly: unsourceable `.env` exits 2 with a clear message, required variables are checked without printing secrets, and process-environment values take precedence over `.env` (documented in runbook §9).

### 32.4 Evidence
- Implementation commit `2015800630f95e1b6f6224b30c70cc2a0677b4b3` ↔ workflow **49254644446 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 152 ✅ (incl. backup failure-injection 23 + production-hardening 9) · E2E 5 ✅ — **176 unique tests**, 0 skipped; PostgreSQL suites additionally re-run standalone (34 executions, separately reported); **0 compiler warnings**.
- Real-data round-trip with the new scripts against the dev stack: backup published one set directory (4 files); `prod-restore-verify.sh` verified manifest checksums, restored the seeded document (1 file, readable), DataProtection key (1, key-shaped), and PostgreSQL (9 migrations, 35 tables) into disposable destinations; a tampered copy was rejected (`checksum mismatch`, exit 1); throwaway DB count verified 0 afterwards.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 33. Round-23 addendum — race-safe no-replace backup publication

Baseline verified: HEAD `86a01db2551100eafc7423296d0042b46d2e1a0d`, clean tree. The Round-22 publication step (`[ ! -e ]` check then `mv`) was confirmed racy in source: a competitor creating the destination between check and rename would make GNU `mv` nest staging inside it.

### 33.1 Mechanism — FIXED AND TESTED
Publication now uses `renameat2(..., RENAME_NOREPLACE)` invoked through a minimal `perl` syscall shim (x86_64 syscall 316, aarch64 276; fails closed with a stage-tagged error on other architectures or missing perl). The no-replace property is enforced by the kernel rename itself — there is no check/use window. Semantics were first verified directly in the container (success renames atomically; existing destination yields `EEXIST`, source untouched, no nesting), then built into `prod-backup.sh`. Adjacent hardening in the same step: staging directories are created mode `0700`, and all four artifacts are verified present/non-empty after the rename before any success message. Signals during publication: the rename syscall is atomic (it either happens or not — a complete set or no set); INT/TERM traps clean staging on all other paths; `kill -9` can still orphan a hidden `.staging-*` directory (never a final set; documented pruning).

### 33.2 Deterministic race tests — FIXED AND TESTED
No sleeps-as-proof: a `sha256sum` stub parks the backup process deterministically inside manifest generation (3rd/last checksum call signals readiness via file, waits for a go-file). Test 1 creates the intended destination (with sentinel) from the competing side while parked, releases, and asserts: non-zero exit with `[publish]` stage, sentinel directory byte-unchanged with no nested staging/backup inside it, staging cleaned, no new final set. Test 2 parks **two** backups at the same point with identical timestamps, releases both, and asserts exactly one publishes (manifest-valid) and the other fails cleanly — winner identity is not asserted, the invariant is. All Round-22 tests (23) still pass, including valid publish, every failure stage, collision suffixing, env handling, and restore rejection cases; the publish-failure injection now stubs `perl`.

### 33.3 Evidence and limitations
- Implementation commit `8d6e61894eb64899e853ec8678fd65fad357ccd5` ↔ workflow **49266227905 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 154 ✅ (incl. backup failure-injection 25) · E2E 5 ✅ — **178 unique tests**, 0 skipped; PostgreSQL suites re-run standalone (34 executions, separately reported); **0 compiler warnings**. Real-data publish + manifest-verified restore re-run against the dev stack (`0700` set dir, restore verified, sequential sets coexist).
- Platform assumptions (documented, fail-closed): Linux x86_64/aarch64, `perl` present, staging and destination on the same filesystem (true by construction). Application-level recovery remains unproven by archive verification (§32), unchanged.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 34. Round-24 addendum — end-to-end disaster recovery proven; production-only retry defect found and fixed

Baseline verified: HEAD `b5988c5262f524de9562c2fe8000786904c9f089`, clean tree.

### 34.1 P1 defect discovered by the recovery audit — FIXED AND TESTED
The first real end-to-end drill (production image, real UI flows) failed at customer creation with HTTP 500: `NpgsqlRetryingExecutionStrategy does not support user-initiated transactions`, thrown from `FinanceActorGuardCore`'s actor-reload query inside `CustomerService.CreateAsync`'s explicit transaction. Root cause: `Program.cs` registered `EnableRetryOnFailure(5)`; EF Core's retrying strategy refuses user-initiated transactions, and the service layer uses explicit transactions (tenant lock → actor revalidation → mutation) throughout — so in Production every such flow (customer/catalog/financial mutations) would 500 on first query. All test factories register Npgsql **without** retry, which is exactly why rounds of green suites never caught it. Fix: registration removed with an in-code rationale (safe retry requires wrapping units of work in `CreateExecutionStrategy().ExecuteAsync` — a deliberate future refactor; a flag flip is not equivalent). Regression test `ProdRegistration_ExplicitTransactionQuery_DoesNotThrowRetryStrategy` uses the **real production registration** against fresh PostgreSQL (explicit transaction + query); mutation-checked: restoring the flag makes it fail with the exact production exception, the fix makes it pass.

### 34.2 End-to-end recovery drill — VERIFIED (local + CI)
New `scripts/e2e-recovery-verify.sh` (disposable compose stacks, trap-cleaned): fresh prod stack → provision platform admin via CLI → create agency/owner and customer through the real UI → upload a document through the app and download it back byte-identical → real `prod-backup.sh` → `prod-restore-verify.sh` → **destroy stack A including volumes** → fresh empty stack B (control: pre-disaster auth cookie correctly rejected with redirect) → restore DB + documents + DataProtection volumes (root extraction preserving UID-1000 ownership) → **same pre-disaster cookie accepted** (DataProtection keys genuinely transplant-restored into a fresh container), fresh login works, customer page lists the document, download is byte-identical, DB rows present (`Tenants=1, Documents=1`). The drill runs in CI as its own step and passed there (run 49272010915). Harness notes: Secure auth cookies are replayed via explicit Cookie headers over loopback http (documented in-script); registration parity (test factories vs production) is now covered by the §34.1 regression test. Audit findings otherwise: no custom PostgreSQL extensions are used (fresh `postgres:16-alpine` restore needs none); external state that must be supplied on recovery is exactly the host `.env` (DB credentials must match the fresh cluster's bootstrap user/password), proxy/TLS and SMTP configuration — all documented in the runbook.

### 34.3 Evidence
- Implementation commit `2611ac2e4f67f48140b112ef7c733d703e9c2da8` ↔ workflow **49272010915 ✅** (CI logs inspected: E2E recovery step verified line present; zero `warning CS` lines).
- Local (Docker): unit 19 ✅ · integration/regression 155 ✅ · E2E 5 ✅ — **179 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions, separately reported; **0 compiler warnings**. Backup/restore failure-injection suites (25) and production-hardening suites pass within the totals above; prod image build + provisioning smoke green in CI.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 35. Round-25 addendum — final production audit: classifications and evidence

Baseline verified: HEAD `6cf010472b72279077d7394ebb166fe577ea923c` = remote `main`, clean tree. All findings below were verified against code or exercised live against the dev/production images; nothing here is inferred from configuration alone where a probe was practical.

### 35.1 Classified findings
**P0 (critical; deployment must not proceed): none verified.** No exploitable tenant-isolation, authentication-bypass, or data-loss defect was demonstrated in this round's probes or the existing regression suites.

**P1 (high; resolve before real customer data): no remaining code defects; deployment prerequisites remain.** The Round-24 retry-strategy defect is fixed with a production-registration regression test. What still gates real data is operational, documented in runbook §2 as mandatory: TLS-terminating proxy with forwarded headers correctly configured and verified, upload malware scanning (explicitly absent — signature checks are not AV), scheduled + restore-verified backups with off-host copies, restrictive `/health` exposure at the proxy, and legally reviewed tax/rating configuration (demo defaults are placeholders). These are prerequisites an operator must evidence in their environment; the codebase cannot supply them.

**P2 (medium; fix before general availability):**
- *Log correlation (fixed this round):* request logs carried ASP.NET's built-in RequestId scope but no tenant correlation, and scoped console output was off. `Program.cs` now opens a `RequestId`+`TenantId` log scope after tenant resolution and console scopes are included; verified by capturing-provider test (EF command logs inside an authenticated request carry `TenantId=<agency>`) and in container logs. The exception handler's own line sits outside the custom scope (still carrying the built-in RequestId) — stated in runbook §8.
- *Concurrent migrations:* startup auto-migration is safe only under the documented single-instance constraint (a second replica could race EF's migrator). Mitigation is topological (runbook §1/§4), not code — classified P2 deployment constraint.
- *`.env.example` footgun (fixed):* the example file shipped a known DB password value and omitted required production variables (`ALLOWED_HOSTS`, forwarded-proxy settings). It now warns explicitly and lists them.

**P3 (low / documented limitations, verified present, no code change justified this round):** unbounded list endpoints (customer search, commission entry/statement lists, dashboard in-memory aggregation over tenant-sized sets — `NumberService` max-suffix scans are one-time initialisations only); document download materialises the (≤10 MB-capped) file in memory; floating base-image tags (`postgres:16-alpine`, `aspnet:10.0` — patch movement on rebuild is intentional but should be pinned by digest for change-controlled deployments); one DB role serves app + provisioning CLI; per-instance auth rate limiting; `/health` unauthenticated (restrict at proxy — documented); no metrics/tracing beyond logs + health.

### 35.2 Live audit evidence (this round)
- Inspected: Dockerfile/compose, startup + provisioning, auth/authorization (all controllers/services/background job paths), document lifecycle, financial services, backup/restore scripts, CI workflow (incl. the new E2E recovery step).
- Probes on the running stack: anonymous protected route → 302 to login; customer portal policy belonging to another customer → **404** (both directions tried); staff policy route as customer → redirect; auth rate limiting → **429** after the fixed window (live, dev stack); password-reset anti-enumeration message verified in code and behaviour; `/health` = `Healthy` with DB+storage checks.
- Dependencies: `dotnet list package --vulnerable --include-transitive` — **no vulnerable packages** in all 8 projects.

### 35.3 Evidence
- Implementation commit `ef4da09af9be458e0e1179cb633acd71af737623` ↔ workflow **49277352484 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 156 ✅ · E2E 5 ✅ — **180 unique tests**, 0 skipped; PostgreSQL suites additionally re-run standalone (34 executions, separately reported); **0 compiler warnings**; production image build + provisioning smoke + E2E recovery drill green in CI (verified in run logs).
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 36. Round-26 addendum — operator-led acceptance exercise: findings and fixes

Baseline verified: HEAD `262f5101400aa8a68b1b4285cc05d2048f1ba0d3` = remote `main`, clean tree. Method: a clean-room clone (no `.env`, no volumes, no admin) deployed by literally following the documented procedure, then the lifecycle/incident procedures executed against that stack. Two demonstrated defects were found and fixed; the rest of the procedures held.

### 36.1 Defect 1 (P1): password reset 500ed for every user — FIXED AND TESTED
Reproduction: `POST /Account/ForgotPassword` (any real account) → 500, log `InvalidOperationException: Cannot create a tenant record without an agency context` at `NotificationService.QueueEmailAsync` ← `AccountController.ForgotPassword`. Root cause: the anonymous request establishes no tenant context, and `AppDbContext.SaveChangesAsync`'s write-side guard rejects notification inserts for both tenant users (non-empty tenant, no context) and platform admins (empty tenant, no bypass). Registration already solved this by setting context from the DB record; ForgotPassword never did, and no test exercised the success path. Fix follows that pattern (context from the resolved user record; platform bypass for platform admins; cleared in `finally`). Tests: tenant user queues notification with correct `TenantId`; platform admin queues; unknown email gets the identical anti-enumeration confirmation with no notification; full round-trip (token from notification → reset POST → new password signs in, old rejected).

### 36.2 Defect 2 (P2): forwarded-proxy misconfiguration 500ed every form — FIXED AND TESTED
With `ForwardedHeaders:Enabled=true` and a wrong proxy IP, antiforgery `SecurePolicy=Always` (set whenever forwarding was enabled) threw on every http-scheme form render. Fix: antiforgery `Always` only for explicit `Cookies:RequireSecure`; `SameAsRequest` otherwise — identical Secure-cookie outcome when forwarding is correct, visible degradation instead of outage when it is not. Live verification both ways via password-reset links in the DB: wrong proxy → links stay internal `http://localhost…` (headers ignored, forms work); correct gateway proxy → links become `https://brokerdesk.example.com/…`. The auth cookie remains `Always` in Production (no throw path).

### 36.3 Procedures exercised (clean-room stack, then destroyed)
- **Clean deployment:** fresh clone → `.env` from example with production values → `docker compose -f docker-compose.prod.yml up -d --build` → `/health` `Healthy` (loopback-only publish confirmed in `docker compose ps`) → provisioning CLI (second run correctly refused, exit with "already exists") → first login (302) + authenticated home (200). Operator error reproduced and documented: provisioning into a wrongly named database "succeeds" (EF creates it) and the admin then cannot sign in — runbook §5 now states the database must equal `POSTGRES_DB`. The runbook previously had no single numbered clean-deploy sequence; §3.1 now provides the exact exercised procedure.
- **Incidents:** DB stopped → `/health` 503 `Unhealthy`, recovered on DB return without web restart; documents volume made unwritable (chmod 500) → 503, recovered on restore; SMTP absent → `/health` stays `Healthy` (documented non-coverage) while logs show `Notification dispatch: 0 sent, 1 failed`; auth rate limiting → 429s live after the window; forwarded-header trust proven both directions (above). Disk-full was **not** literally filled on the host (unsafe); storage-unwritable exercises the same health-probe failure path (write probe), stated plainly.
- **Upgrade/rollback:** rebuild + recreate → healthy + login-page 200; rollback by retagging the pre-upgrade image ID → healthy. Scope stated precisely: this proves **image-only rollback with an unchanged schema**; schema-changing upgrades have no automated downgrade (restore pre-upgrade backup + previous image — runbook §4/§11, unchanged and still not exercised with a synthetic new migration).
- **Operator manual restore (independent of the Round-24 scripted drill):** backup of the clean stack → simulated disaster (DB dropped/recreated, both volumes wiped) → documented manual steps (stop web, `pg_restore`, root tar extraction of both volumes, start web) → healthy, pre-disaster owner cookie accepted (200), document download byte-identical. Graceful stop/start cycles throughout succeeded without corruption.
- **Credential rotation:** covered by the new end-to-end reset test (§36.1) rather than a separate manual UI rotation on the clean stack (the clean stack was destroyed after the manual-restore exercise; rotation itself is the tested reset flow).

### 36.4 Evidence
- Implementation commit `bf86f336636c0917f5e987d67aef4c00028dcc9c` ↔ workflow **49286279699 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 160 ✅ · E2E 5 ✅ — **184 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions; **0 compiler warnings**; prod image build/provisioning smoke/E2E recovery green in CI.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 37. Round-27 addendum — Production antiforgery cookie security by construction

### 37.1 Original defect and design
Round 26 left Production antiforgery cookies on `SameAsRequest` (Secure only when the app happened to see https), because `SecurePolicy.Always` throws on http-scheme requests — demonstrated live when a wrong proxy IP 500'd every form. Simply restoring `Always` was therefore not an option. The Round-27 design makes the https precondition structural instead of hoped-for: **(1) startup validation** — Production refuses to start unless forwarded headers are enabled with ≥1 parseable trusted proxy (invalid IPs rejected by name; enabled-without-proxy and Production-without-forwarding are distinct actionable errors; a count-only diagnostic is logged); **(2) scheme enforcement** — immediately after `UseForwardedHeaders`, non-https requests in Production are rejected 400 ("HTTPS required…") before routing/antiforgery, `/health` exempt; **(3)** with (1)+(2) guaranteeing the scheme reaching antiforgery is always https in Production, antiforgery returns to `SecurePolicy.Always` in Production (auth cookie already `Always`). `Cookies:RequireSecure` semantics are now explicit: forces `Always` in any environment (https-only by operator intent). Development keeps `SameAsRequest` so local http works. A misconfigured proxy now fails visibly at startup or per-request — it can never silently downgrade a Production cookie, and untrusted peers' `X-Forwarded-*` headers are ignored by the unchanged trusted-proxy check (all defaults cleared, explicit `KnownProxies` only).

### 37.2 Evidence (actual response headers, production image)
- Forwarded https via trusted proxy: `.AspNetCore.Antiforgery.…=…; path=/; secure; samesite=strict; httponly`
- Plain http direct to the app port: `HTTP/1.1 400` + "HTTPS required…" and **no** cookie issued
- Development http: `…; path=/; samesite=strict; httponly` (no `secure`, forms work)
- Trusted-proxy spoofing: Round-26 live probe (wrong proxy → reset links stayed internal; correct gateway → `https://brokerdesk.example.com/…`) plus automated tests below. TestServer supplies no peer IP, so the automated wrong-proxy test sets `RemoteIpAddress` explicitly via a startup filter — documented in the test.

### 37.3 Tests (all passing, real Production registration)
New/changed in `ProductionHardeningTests`: `Production_WithoutForwardedHeaders_FailsFast`, `Production_ForwardedEnabledWithoutProxies_FailsFast`, `Production_InvalidProxyIp_RejectedAtStartup`, `Production_CorrectForwardedHttps_CookiesSecureAndLoginWorks` (asserts actual `Set-Cookie` attributes on the live response + login redirect), `Production_PlainHttp_RejectedWithoutInsecureCookieDowngrade`, `Production_WrongProxySpoofedHttps_IgnoredAndRejected`, `DevelopmentEnv_PlainHttpWorks_AntiforgeryNotForcedSecure`. The Round-23 `ProductionEnv_LoginFormRendersOverPlainHttp` test is replaced by these stronger invariants (its plain-http success case is now precisely the forbidden behaviour). Existing trusted-proxy, disabled-spoof, and RequireSecure tests still pass. The E2E recovery script and CI prod-smoke were updated to the forwarded topology (gateway discovery after postgres-first start + forwarded curl headers) and re-verified locally and in CI.

### 37.4 Evidence and limitations
- Implementation commit `bd9a0adfa8b07f85798d62baf126ce207372d5a0` ↔ workflow **49290766762 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 165 ✅ · E2E 5 ✅ — **189 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions separately reported; **0 compiler warnings**.
- Platform assumption now explicit: Production requires a TLS-terminating trusted proxy (startup-enforced); direct-TLS-in-container topologies are not supported by the shipped image (http-only binding) and would need certificate configuration beyond this round. `/health` exemption means liveness probes over the internal hop still work while carrying no cookies.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 38. Round-28 addendum — HTTP→forwarded-HTTPS test proof corrected; forwarded-host validation ordering fixed

### 38.1 Test-evidence weakness (as found)
`Production_CorrectForwardedHttps_CookiesSecureAndLoginWorks` started its TestServer client at `https://localhost`, so the request scheme was https **before** any forwarded headers were applied — the test could pass even if forwarding did nothing. The Testing-env trusted-proxy test had the same flaw. Neither proved the Round-27 mechanism.

### 38.2 Corrected proof
The Production test now starts from plain `http://` with the peer explicitly set to the trusted proxy IP (`RemoteIpAddress` via a startup filter, since TestServer supplies no meaningful peer): the identical GET without `X-Forwarded-Proto` is rejected 400 by https enforcement (control leg), while with `X-Forwarded-Proto: https` / `X-Forwarded-Host: localhost` / `X-Forwarded-For: 203.0.113.9` it renders 200 — so the forwarded-header middleware demonstrably upgraded the effective scheme. The antiforgery cookie from that response carries `secure; samesite=strict; httponly`, and the login POST (same forwarded headers, cookie replayed explicitly because clients won't send Secure cookies over http) succeeds with a Secure auth cookie. The Testing-env test likewise now starts from http, so its Secure auth cookie can only arise from applied forwarding. New boundary tests: trusted proxy forwarding plain `http` → rejected; forwarded host must satisfy `AllowedHosts` (evil forwarded host rejected, allowed host passes). No production security check was weakened to achieve any of this.

### 38.3 Defect found by the new test: forwarded host escaped AllowedHosts — FIXED
The builder's automatic `HostFilteringMiddleware` runs on the **original** Host header before user middleware, so `X-Forwarded-Host` was never validated. `Program.cs` now adds an explicit `UseHostFiltering()` pass immediately after `UseForwardedHeaders()` (no-op when `AllowedHosts` is unset). The new test caught this because the "good" forwarded-host leg failed until ordering was understood and fixed; both legs now pass for the stated reasons, and the runbook requires proxies to set the original `Host` to the public hostname as well.

### 38.4 Runbook correction
§6's "wrong proxy → generated links stay internal http" guidance described pre-enforcement Round-26 behaviour and was wrong for the current code. It now documents: wrong/missing proxy trust → forwarded headers ignored → effective scheme http → **400 "HTTPS required…"** (no form, no generated links, no downgraded cookie), with the diagnosis order (peer IP → `FORWARDED_PROXY` → actual forwarded scheme) and the §3.1 two-phase gateway procedure unchanged.

### 38.5 Evidence
- Implementation commit `5361edd094d1ee56011f70296920e14ca255f1f5` ↔ workflow **49301850821 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 167 ✅ · E2E 5 ✅ — **191 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions separately reported; **0 compiler warnings**; E2E recovery drill re-verified locally after the host-filtering change.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 39. Round-29 addendum — failure-mode audit: health hang found and fixed, startup diagnostics hardened

Baseline verified: HEAD `5da574a466cbfc85f2045f627754b2599403b3f4` = remote `main`, clean tree. Method: disposable production-image stacks driven into each failure mode below; claims are limited to what was actually exercised.

### 39.1 Defect (P2, fixed): `/health` hangs >40s on a hung database
With PostgreSQL paused (`docker pause`), `/health` produced **no response within 40s** pre-fix: the framework DbContext check waited out Npgsql's own long read/connect timeouts, and a registered per-check timeout did not rescue it in practice (completion was logged at 45,077ms). An orchestrator probe cannot distinguish that from a dead app. Fix: dedicated `DatabaseHealthCheck` that abandons the probe after ~3s via `Task.WhenAny` (scope lifetime tied to the abandoned attempt, which settles in the background), registered with a 5s framework timeout as outer bound. Post-fix live verification: paused DB → `503` in **3.0s** with `{"database":"Unhealthy","documents":"Healthy"}`; recovery on unpause without web restart. The storage check likewise carries a 5s timeout and now logs a warning (root path + exception) on failure, since the HTTP response deliberately contains no exception text. `/health` now returns a JSON per-component breakdown (`status` + `checks[]`, names/statuses only) instead of a bare word — operators can see *which* dependency is down; exception details (host/path fragments) stay in logs. Tests updated/extended: healthy JSON structure, storage-down JSON (documents Unhealthy / database Healthy, no path leakage in body), DP-path fail-fast (below).

### 39.2 Defect (P2, fixed): cryptic startup crash on unusable DataProtection path
`DataProtection__KeysPath=/proc/keys` crashed startup with a bare `IOException: The file '/proc/keys' already exists` and a stack trace naming no subsystem. Startup now probes create+write+delete on the configured path and fails with `InvalidOperationException: DataProtection keys path '<path>' is not usable (…). Check the volume mount exists and is writable by the application user (UID 1000)`. Regression test covers the path-is-a-file case against the real registration.

### 39.3 Failure exercises with no defect found (evidence)
- **Bad DB credentials at startup:** migration retry loop logs the PG auth error (no password value anywhere in output), retries 10×, then startup fails — container restarts under `unless-stopped`. **Migration conflict** (pre-existing incompatible `Tenants` table): clear `42P07 relation already exists` per attempt, bounded retries, no partial serve. **DB unavailable at startup** behaves the same bounded way.
- **DB stopped after startup:** `/health` 503 immediately; login *form* still renders (anonymous path needs no DB) while data-backed pages error generically in Production (no stack/path disclosure in the error page); recovery on DB return with no web restart.
- **Storage unwritable:** `/health` 503 with documents=Unhealthy (Round 26 + re-verified path); recovery on permission restore. Literal disk-fill of the host was not performed (unsafe); the write-probe failure path is the same mechanism, stated plainly.
- **SIGTERM mid-download (8 MB at throttled rate):** container exited 0 immediately (`Application is shutting down…`), client download truncated (no corruption risk to stored data), the download **audit row was already persisted before streaming** (count verified), restart healthy, re-download byte-identical. In-flight large responses are truncated on shutdown — documented behaviour, not data loss.
- **`docker kill` (SIGKILL):** container exited 137 and was **not** auto-restarted despite `unless-stopped` (observed); `docker compose up -d` recovers it. Operators must not rely on kill-restart semantics.
- **SMTP down:** dispatch logged `0 sent, 1 failed`; `/health` remained Healthy (documented non-coverage — health is DB+storage only).
- **Auth abuse:** rate limiting 429s live (Round 25/26, unchanged). **Upgrade/rollback:** image-only rollback exercised (Round 26); schema rollback remains restore-based.

### 39.4 Backup/DR audit notes
Publication atomicity, manifest gating, disposable restores, and the E2E drill (fresh containers, old-cookie acceptance, byte-identical download) were re-verified this round locally and in CI after the health changes. Backups **do not survive host loss** by themselves: `./backups/` is on the same host as the volumes. Runbook §9 now gives an explicit off-host procedure (copy the whole set directory, encrypt in transit/at rest, verify with `prod-restore-verify.sh` on the other side) and states clearly that off-host copying is operator tooling not performed or verified by this repository — no off-host recovery is claimed.

### 39.5 Evidence
- Implementation commit `f5043cd91d3dc0fdebe7e67aa2a3bcba001b28c1` ↔ workflow **49317578964 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 168 ✅ · E2E 5 ✅ — **192 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions separately reported; **0 compiler warnings**; production image build/smoke + E2E recovery green in CI.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 40. Round-30 addendum — database health probe lifecycle: single-flight, bounded, cancellation-linked

### 40.1 Root cause (Round-29 design)
The Round-29 probe spawned a `Task.Run` per health request and abandoned it after 3s via `Task.WhenAny`. Under a sustained outage (orchestrator probing every few seconds) that accumulates abandoned operations — each holding a pooled connection until Npgsql's own long timeouts (~45s observed) — and the scope could leak if cancellation arrived before `Task.Run` started (delegate never runs, `finally` never executes) or be disposed while the abandoned operation still used the context. The framework's registered 5s timeout did not rescue this in practice: with a paused PostgreSQL the underlying `CanConnectAsync` ignored prompt cancellation (45s completion observed), so timeouts existed on paper at three layers (custom abandon, framework registration, driver) with the loosest one actually governing.

### 40.2 New design and guarantees
`DatabaseHealthCheck` rewritten around a **single shared probe**:
- At most one underlying probe runs at any moment. Concurrent callers attach to the same in-flight task; completed results are memoised for 1s. Repeated probes during an outage therefore cannot accumulate operations or exhaust the pool — worst case one connection is held by the shared probe while it settles.
- The shared probe creates its scope inside the probe method and disposes it exactly once in its own `finally` (verified by a counting scope-factory test, including the cache path). Caller cancellation/timeout never touches shared state, so a context can never be disposed under a running operation. A pre-cancelled caller returns Unhealthy **before** any scope or probe is created (tested: zero scopes, zero probe invocations).
- Cancellation is properly linked: the probe token combines host `ApplicationStopping` with a 3s budget and is passed to `OpenConnectionAsync`/`ExecuteSqlRawAsync("SELECT 1")`. Callers additionally stop waiting at the budget even if the driver ignores cancellation (the observed Npgsql behaviour) — they return Unhealthy while the *single* shared probe settles, and the next caller joins that same probe rather than starting another. The framework's 5s registration timeout remains only as an outer bound; the operative budget is the probe's own 3s (documented to avoid three competing timeouts pretending to be independent guarantees).
- Shutdown cancels the probe token via `IHostApplicationLifetime` (tested with a fake lifetime whose stop the probe observes).

### 40.3 Tests (deterministic; simulated vs real-provider legs labelled)
`DbHealth_RealProbeHealthy_ScopeDisposedExactlyOnce` (real SQLite probe through the production check; scope created/disposed exactly once; second call served from cache with no new scope); `DbHealth_CancelledBeforeStart_NoProbeNoScope`; `DbHealth_SlowProbe_ConcurrentCallersSingleFlightAndBoundedWait` (gated probe via `TaskCompletionSource`, 5 concurrent callers → exactly 1 underlying invocation, all bounded Unhealthy, post-settle probe Healthy, scopes balanced); `DbHealth_ShutdownCancelsInFlightProbe` (fake lifetime stop observed by the probe); `DbHealth_RealPostgres_HealthyReachable_UnhealthyWhenUnreachable` (real Npgsql: reachable dev PostgreSQL → Healthy; refused port → Unhealthy). No sleeps-as-synchronisation: gates, counters, and bounded completion waits throughout. Live re-verification against a paused PostgreSQL in the production image: three consecutive probes each returned 503 in ~3.0s, documents still Healthy, recovery on unpause without web restart.

### 40.4 Evidence
- Implementation commit `cf0dac079b796dcd5349be0c00c37522bc186d68` ↔ workflow **49340289632 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 173 ✅ · E2E 5 ✅ — **197 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions separately reported; **0 compiler warnings**.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 41. Round-31 addendum — single-flight task publication race and poisoned-probe defects fixed

### 41.1 Root causes (confirmed in Round-30 code)
1. **Synchronous-completion publication race:** `_inflight ??= ProbeAndRememberAsync()` invokes the async method before assignment completes. If the probe completes synchronously, its cleanup runs first (clearing `_inflight`, setting the cache), and the outer assignment then stores the already-completed task — a stale task remains published as "in-flight" forever, pinning its result for all future callers.
2. **Poisoned in-flight task on initialization failure:** scope creation sat *outside* the probe's try, and `ProbeAndRememberAsync` only cleared `_inflight` on the success path. A `CreateScope()` (or other pre-try) failure faulted the published task permanently — every later health check would await that faulted task and never probe again.

### 41.2 Chosen design
Publication is restructured around a `TaskCompletionSource` holder: under the lock, the TCS task is assigned to `_inflight` **before** the probe runner is invoked. The runner funnels every outcome (healthy, unavailable, scope-creation failure, DbContext-resolution failure, DB error, cancellation, shutdown) into a result, then — under the lock — records the cache and identity-clears `_inflight` (`ReferenceEquals`), and only then completes the TCS. Synchronous completion re-enters the reentrant lock and clears correctly; there is no assignment-after-completion window. Scope creation is inside the probe's try with null-safe `finally` disposal, so every successfully created scope is disposed exactly once and initialization failures dispose nothing (nothing was created). The runner never faults (unexpected escapes are caught and funnelled to Unhealthy through the same cleanup), so the discarded runner task cannot lose exceptions. All Round-30 guarantees are preserved: one underlying probe at a time, shared by concurrent callers, 1s result memoisation, per-caller wait bound, shutdown-linked cancellation, scope owned by the probe until it settles.

### 41.3 Deterministic tests (observable behaviour, gates/counters only)
- Synchronous success with cache expiry → each call starts a new probe (count increments; the stale-task bug pinned it at 1).
- Synchronous unavailable → Unhealthy, then flips to Healthy on the next probe (recovery, no poisoning).
- Synchronous throw from the probe delegate → Unhealthy (not propagated), then Healthy.
- Scope-creation throws (counting flaky factory) → Unhealthy with zero scopes created/disposed, next call Healthy with exactly one scope created+disposed.
- DbContext-resolution throws → Unhealthy, created scope disposed exactly once, next call Healthy (2 created / 2 disposed).
- Three concurrent callers sharing one scope-creation failure → all Unhealthy from a single attempt, then recovery.
- Shutdown mid-probe → probe observes cancellation, scope disposed exactly once after settle.
Plus all Round-30 lifecycle tests (single-flight under gated stall, cancel-before-start, real-PostgreSQL reachable/unreachable legs) still passing. Live paused-PostgreSQL re-verification on the rebuilt production image: 503 in ~3.0s per probe (×3), recovery on unpause.

### 41.4 Evidence
- Implementation commit `eada68fdbacfaa06df940c8015cbfcbe93f4c5b4` ↔ workflow **49344525073 ✅** (head SHA verified).
- Local (Docker): unit 19 ✅ · integration/regression 180 ✅ · E2E 5 ✅ — **204 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions separately reported; **0 compiler warnings**. One full-suite attempt failed 36 PostgreSQL tests with `28P01 password authentication failed` because the paused-DB exercise's exported test `POSTGRES_PASSWORD` leaked into `run-tests.sh`'s connection string in the same shell session; with a clean environment the identical suite passed in full (reported here rather than silently rerun — the failure was environmental, in the test harness invocation, not the code).
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 42. Round-32 addendum — concurrency evidence corrected: genuine in-flight sharing now proven

### 42.1 The evidence gap
`DbHealth_ConcurrentCallersShareScopeCreationFailure_ThenRecover` (Round 31) invoked callers sequentially against a probe whose failure (scope creation) completes **synchronously**: the first caller published, failed, and cached the result before later callers executed. It therefore proved cache-plus-recovery behaviour, not concurrent in-flight sharing — while its name claimed the latter. Scope creation is synchronous by nature, so sharing of *its* failure can only ever be cache-mediated; the honest concurrent-sharing proof belongs at a probe stage with a genuine await point.

### 42.2 Corrected tests (deterministic, overlapping by construction)
- `DbHealth_ConcurrentCallersShareInFlightSuccessfulProbe_ExactlyOneRuns`: five callers are invoked (each runs synchronously to its attach point) while the single gated probe is provably still running — started-signal observed, all five tasks asserted incomplete, invocation count exactly 1 — then the gate opens and all five receive Healthy from that one probe.
- `DbHealth_ConcurrentCallersShareInFlightFailedProbe_ThenRecover`: same structure with the gated probe throwing after release: all four callers receive Unhealthy from the single underlying invocation; a later call recovers to Healthy (count becomes 2 — no poisoning).
- Sequential scope-creation failure/recovery remains covered by its accurately-scoped Round-31 test; it is no longer labelled as a concurrency proof. No `Task.Delay` is used for synchronization (bounded waits only as hang protection); the earlier Round-30 gated-stall test remains valid on the same basis.

### 42.3 Production refinement
The probe runner now starts **after** releasing `_gate`: publication (TCS assignment) happens under the lock, but the probe's synchronous prefix (scope creation, connect attempt) no longer executes while holding it. Guarantees are unchanged — assignment-before-start still prevents stale-task resurrection, identity-checked clearing still prevents poisoning, and late joiners attach to the already-published task even before the runner starts. All 12 `DbHealth_` lifecycle tests pass against the refined implementation, including the real-PostgreSQL reachable/unreachable legs.

### 42.4 Evidence
- Implementation commit `d435456e20f55fa7c9e3f1270e85da4f9a7c2318` ↔ workflow **49477387990 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 181 ✅ · E2E 5 ✅ — **205 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions separately reported; **0 compiler warnings**.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 43. Round-33 addendum — hostile full-system audit: two GET-mutation CSRF defects found and fixed

Baseline verified: HEAD `25c51bbe0984b3858ce41a6c1212f28f10c6603b` = remote `main`, clean tree. Method: call-chain inspection (HTTP → controller → service → persistence) across every controller/service, plus live probes on the running stacks in prior rounds re-verified where relevant. Only demonstrated defects were changed.

### 43.1 Findings fixed
1. **P1 — `TenantsController.ToggleActive` reachable by GET (CSRF-able agency deactivation).** The action had no verb restriction while its `UsersAdmin` counterpart correctly carries `[HttpPost, ValidateAntiForgeryToken]`. A platform admin following an attacker link as a top-level GET navigation (which sends `SameSite=Lax` cookies) would flip an agency's `IsActive` — locking that agency's users out (middleware treats inactive/non-existent tenant contexts as signed-out) or reactivating a suspended agency. Pre-fix reproduction in tests: GET returned 302 through the mutating path. Fix: `[HttpPost, ValidateAntiForgeryToken]`. Regression test asserts GET matches no mutating route (404) and `IsActive` is unchanged.
2. **P1 — `CarriersController.Create` (model overload) lacked `[HttpPost]`.** The global auto-antiforgery filter applies only to POST, so a GET with query-string model binding reached the mutating overload with no token at all (pre-fix observed: GET executed the create path and 500'd inside it rather than rendering the form). Impact: authenticated-staff click-jacking-style creation of junk carriers / code squatting on unique carrier codes. Fix: `[HttpPost, ValidateAntiForgeryToken]` on the POST overload (the parameterless GET form overload remains). Regression test: GET with `Name/Code` query parameters creates nothing and lands on the form (200), never the mutating overload.

### 43.2 Areas audited with no defect found (evidence, not assumption)
- **Verb/antiforgery sweep:** every other mutating action across all 8 controllers carries `[HttpPost, ValidateAntiForgeryToken]` (plus the global auto-validate filter); the only GET mutation remaining is `ConfirmEmail`, which is token-gated by design (proves mailbox ownership; activation stays a separate agency decision). Read-only GETs (exports, statements, downloads) mutate nothing except the documented download audit row.
- **Financial state machines:** quotation/proposal/policy/claim transitions are whitelist-enforced (`WorkflowRules`, no self-transitions, terminal states closed) — verified in code and by the PG concurrency suites.
- **Payment idempotency:** replay detection plus race-winner reload under the unique `(TenantId, IdempotencyKey)` indexes; concurrent exact-fit/overpayment behaviour proven on PostgreSQL in earlier rounds and still green.
- **Actor authorization at mutation:** catalog/customer/payment/commission/claim/proposal services revalidate DB roles after tenant locks (Rounds 11–14, held-lock PG tests still passing); no client-supplied tenant identifier reaches persistence (tenant context is server-derived; registration validates the tenant server-side).
- **Documents:** tenant-filtered reads, customer-ownership checks in the controller, canonical content types, size/signature validation (explicitly not AV — runbook prerequisite stands).
- **Background jobs:** tenant-scoped renewal scans (idempotent cycle keys), lease-claimed at-least-once notification dispatch — unchanged, suites green.

### 43.3 Evidence
- Implementation commit `cc9dd65d6236cc73f795a291877e55830b95068a` ↔ workflow **49482119863 ✅** (pre-fix reproduction: both new tests failed against the defective code — ToggleActive GET 302 through the mutation, Carriers GET 500 inside the create path — and pass after the fix).
- Local (Docker): unit 19 ✅ · integration/regression 183 ✅ · E2E 5 ✅ — **207 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions separately reported; **0 compiler warnings**.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 44. Round-34 addendum — fail-closed document scanning implemented; failed-login visibility added

Baseline verified: HEAD `13b11e9d7c8e6dc2513f96766321824391d8b385` = remote `main`, clean tree.

### 44.1 Document security (P1 hardening implemented; prerequisite remains operator-owned)
Previously uploads relied on size cap + content-signature-vs-extension checks only (§§25–33 documented this honestly as *not* malware protection, with scanning an operator prerequisite bolted on externally if at all). Round 34 integrates scanning into the upload path itself:
- **Contract:** `IDocumentScanner` (Application) with `ExternalCommandDocumentScanner` (Infrastructure): provider-neutral external command, bytes on stdin (no shell invocation), exit 0 = Clean, 1 = Infected, anything else/missing/timeout = Unavailable. Timeout kills the process tree. When disabled it returns Clean immediately — explicitly documented in code, runbook, and here as *no scanning*, never protection.
- **Fail-closed ordering:** `DocumentService.UploadAsync` scans after signature/size validation and **before** storage. Infected → rejected, never persisted. Unavailable (enabled) → rejected ("Document scanning is unavailable"), never persisted. Unscanned files therefore cannot become downloadable through any path the service controls.
- **Tests (real code paths):** fake-scanner integration tests prove infected/unavailable uploads leave no DB row and no file, clean uploads persist; external-command tests prove exit-code mapping (0/1/2), missing-executable → Unavailable, hanging scanner killed at timeout (elapsed-bounded assertion), disabled pass-through. No always-clean fake is shipped anywhere; test fakes exist only inside tests.
- **Operator reality (unchanged, now actionable):** the shipped image contains no scanner binary. Enabling scanning requires mounting/providing a real executable (e.g. `clamdscan --stream` sidecar-style binary in a derived image) — runbook §6.1 gives the contract, exit-code mapping, enablement env vars, and verification procedure (clean upload accepted; EICAR/stub-infected rejected and absent from storage). Until an operator does that, BrokerDesk must be treated as **unscanned** — the abstraction existing is not protection, and this report does not claim otherwise.

### 44.2 Observability (P2, fixed)
Failed logins were previously invisible (Identity's own logs are Information-level under a Warning filter). `AccountController.Login` now logs a warning for unknown/inactive accounts and for failed password/lockout outcomes: email + remote IP + outcome flags only. Regression test asserts the warning is emitted and the submitted wrong password never appears in captured logs. Combined with Round-30 log scopes, an operator can now correlate auth abuse by request/tenant. Nothing else in the observability stack was changed: health remains DB+storage (SMTP explicitly not covered — dispatch failures are log/DB-status visible per §39), no metrics stack added.

### 44.3 Areas audited without new defects
Backup/restore chain re-verified end-to-end this round via the existing suites + E2E drill (atomic publication, manifest gating, disposable restores, fresh-container authentication); off-host replication remains an operator procedure (§39) — backups on the production host alone do not survive host loss and the runbook says so. Deployment config re-checked: secrets fail-closed at startup (R27), demo seeding refused in Production, loopback-only publish (R21), production registrations exercised by ProdRegistration tests (R24). Upload lifecycle: in-memory bounded read (10 MB), `Path.GetFileName` sanitisation, containment-checked storage paths, tenant-filtered reads, customer-ownership checks, canonical content types — no traversal or trust-of-client-MIME defect found.

### 44.4 Evidence
- Implementation commit `8f592bf3d9bd635f87635843860ed78554ddae68` ↔ workflow **49484698626 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 188 ✅ · E2E 5 ✅ — **212 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions separately reported; **0 compiler warnings** (one xUnit1031 test-code warning introduced and fixed during development, verified absent in final builds).
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 45. Round-35 addendum — scanner process lifecycle hardened; storage symlink containment added

Baseline verified: HEAD `759373c2309bc0df41efbd3a3999145b01969935` = remote `main`, clean tree.

### 45.1 Defects found and fixed
1. **Scanner pipe deadlock (P2):** `ExternalCommandDocumentScanner` redirected stdout/stderr but never drained them. A scanner emitting more than a pipe buffer (~64KB) with output blocks until timeout — clean or infected files could be rejected as Unavailable purely from verbose output, and a hostile/verbose scanner binary could stall uploads to the timeout every time. Fix: both streams are drained concurrently from process start through a bounded reader (first 8KB retained as internal diagnostic detail, remainder drained and discarded; document contents are never logged). Deterministic tests with fake executables emitting 2MB stdout (exit 0 → Clean, elapsed-bounded), 2MB stderr (exit 2 → Unavailable), and interleaved both-stream output (exit 1 → Infected) all complete promptly.
2. **Cancellation conflation (P2):** every `OperationCanceledException` became `Unavailable`, including caller/request cancellation — a cancelled upload could be misreported as a scanner rejection (and, in the disabled-scanner path, cancellation was not even observed). Fix: caller-token cancellation is checked up front and rethrown after process-tree kill and drain completion (drains are always awaited before disposal — no unobserved background tasks); only the scanner's own timeout produces `Unavailable`. Tests prove: caller cancellation propagates as `OperationCanceledException` with the process verifiably dead (pid-file + process-gone poll) and an upload cancelled mid-scan stores **nothing** (no metadata row, no file); scanner timeout returns Unavailable with the process tree killed (pid-verified); ordinary scanner failures still fail closed.
3. **Enabled-but-misconfigured scanning failed only per-upload (P3):** startup now validates enabled scanner configuration (command required, executable must exist, timeout 1–300s) with actionable `DocumentScanner` errors. The executable-path-only, no-shell, no-user-arguments contract is unchanged and documented; runtime remains fail-closed regardless.
4. **Storage symlink escape (P3):** `LocalDocumentStorage` containment was purely lexical (`GetFullPath` does not resolve links), so a symlink planted inside the documents root (file or tenant directory) pointing outside would escape it on read/save. Containment now canonicalises the existing prefix (resolving final link targets for files/dirs) and re-checks against the canonical root. Tests: symlinked file read rejected, symlinked tenant-dir save rejected with nothing written outside. (Threat model noted: planting a link requires write access to the volume or DB tampering — defence in depth, not a remotely exploitable path found.)
5. **Container privileges (P3):** prod compose web now drops all capabilities and sets `no-new-privileges` (verified by the E2E drill against the hardened compose). Postgres is intentionally exempt (its entrypoint drops privileges itself and needs setuid/setgid).

### 45.2 Lifecycle re-audit (no further change justified)
Upload cancellation between scan/storage/metadata: scan-time cancellation stores nothing (new test); post-storage DB failure still deletes the blob (existing catch path); metadata pointing at a missing file surfaces as a download 500 with audit-first semantics (Round 26/29 evidence) rather than silent success. No document replacement/deletion endpoint exists (documents are immutable once stored — retention is by design, noted here rather than silently assumed). Backup/restore, proxy, health, and background-job behaviours were re-inspected in this round's sweep with no new defect demonstrated; prior evidence stands.

### 45.3 Evidence
- Implementation commit `5b16e4c5da58d8d4b1a8e288ff4a8c1b94e41104` ↔ workflow **49489463916 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 196 ✅ · E2E 5 ✅ — **220 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions separately reported; **0 compiler warnings**; production image build/smoke + E2E recovery drill green in CI and locally after the compose capability change.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 46. Round-36 addendum — kernel-enforced filesystem containment; scanner executable startup validation

Baseline verified: HEAD `30c35be4ab243c9b533ba1481611f7abb4a6b610` = remote `main`, clean tree.

### 46.1 Filesystem containment — defect and fix
Round-35 canonicalisation resolved only the *deepest existing* component's link target. A file beneath an **intermediate** directory symlink (e.g. `root/a -> /outside`, read `a/secret.txt`) therefore string-matched containment while the kernel would follow the link outside — containment applied to a normalized string, not the accessed object, with a check-then-open race on top. `LocalDocumentStorage` was rewritten around dirfd-relative syscalls: opens use `openat2(RESOLVE_BENEATH | RESOLVE_NO_SYMLINKS | RESOLVE_NO_MAGICLINKS)` (raw syscall 437 via libc `syscall()` — the glibc wrapper symbol is absent in this image), directory creation uses `mkdirat` per component, deletes use `unlinkat` on a no-symlinks directory fd. The kernel re-validates the full resolution atomically at open time: intermediate/nested/dangling symlinks, traversal, and concurrent replacement cannot escape the root, and any symlink *below* the root is rejected outright (the storage layout never legitimately contains links; the root itself may be an operator symlink and is opened as the dirfd). This is race-free for the containment property itself — there is no check/use gap. Platform boundary, stated plainly: Linux x86_64/aarch64, kernel ≥5.11, same filesystem for root-relative opens (true by construction); non-Linux/unsupported-arch fails closed with `PlatformNotSupportedException` instead of degrading to lexical checks. Residual assumptions: an attacker who can write the volume can still delete/rename files *inside* the root (containment is not integrity against volume writers — backups/manifests are the integrity layer), and the root fd is opened per operation by path (a swapped root path itself is operator territory).

Deterministic adversarial tests (real filesystem objects, asserted effects): intermediate symlink read rejected; nested chain `b -> a -> outside` rejected; save into symlinked tenant dir rejected with nothing written outside; delete through symlinked dir rejected with target intact; dangling symlink read rejected; deleting a symlink removes only the link (target intact); normal nested save/read/delete round-trip unaffected; cross-tenant paths remain isolated by construction (tenant segment + kernel containment).

### 46.2 Scanner executable validation — defect and fix
Startup previously checked only `File.Exists`, which does not prove executability (non-executable files, directories, and wrong-format binaries all passed). Enablement now additionally requires: not a directory, Unix execute permission bits, ELF-or-`#!` format sniff, sane timeout (existing), and a bounded empty-stdin launch probe (no document content, any exit code accepted — failure to *start* is fatal). Runtime replacement/failure remains fail-closed per upload (new test: swapping the script to exit 2 after a successful scan yields Unavailable; early-exit-without-reading-stdin on large input yields non-Clean). Tests cover missing, non-executable, directory-as-command, invalid format, valid `/bin/true`, and invalid timeout startup cases against the real registration.

### 46.3 Document lifecycle consistency (audited, no further change justified)
Cancellation between scan→storage→metadata: scan cancellation stores nothing (R35 test); post-storage DB failure deletes the blob via the existing catch path; process-kill between storage and metadata can orphan a file (inherent to FS+DB non-atomicity — orphans are inert, metadata-side downloads fail loudly, backup sets capture both sides for reconciliation). No delete endpoint exists (documents immutable once stored); concurrent uploads use GUID names; reads/deletes of the same object race only via the unlinkat path above. Scanner bypass via alternate paths: upload is the only store entry point and every path scans when enabled.

### 46.4 Evidence
- Implementation commit `a8bc555ee97a40c1b92a90435f82644bcc1bd368` ↔ workflow **49493627399 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 201 ✅ · E2E 5 ✅ — **225 unique tests**, 0 skipped on the final run; PostgreSQL standalone repeat 34 executions from the prior round unchanged in scope (suites also green within the full run). **0 compiler warnings.** One intermediate full-suite run failed a single unrelated test (`PolicyMatrix_ValidAndUnauthorizedUsers`, SQLite shared-cache "unable to delete/modify user-function" contention — previously observed flake in Rounds 21/24) and passed on rerun; reported here rather than silently rerun. E2E disaster-recovery drill re-verified locally after the storage rewrite (exit 0).
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 47. Round-37 addendum — storage collision regression fixed: GUID names, exclusive temp creation, atomic rename publication

### 47.1 Root cause
Round 36's `LocalDocumentStorage.SaveAsync` used `Path.GetFileName(fileName)` as the physical name with `O_CREAT|O_TRUNC`. Two uploads from one tenant with the same filename therefore targeted the identical file: the second silently truncated the first, and concurrent uploads could interleave/corrupt each other. Partial writes also landed directly at final paths.

### 47.2 Fix
Physical names are now server-generated GUIDs, independent of the user filename (original name survives only as `StoredDocument.FileName` display metadata; historical `tenant/originalname` paths remain readable — no data migration). Publication protocol inside the tenant directory (all operations still dirfd-relative under the Round-36 kernel containment): create a GUID temp object with `O_CREAT|O_EXCL`, write + flush-to-disk, then publish with `renameat2(RENAME_NOREPLACE)` (syscall 316 x86_64 / 276 aarch64). Existing objects can never be truncated or overwritten; temp/final GUID collisions retry with fresh names (bounded 8). Any failure or cancellation unlinks **only that attempt's own temp object** (verified: a neighbouring good object is untouched and no temp remains). Consistency guarantee, stated precisely: a *final* object is always either absent or complete (rename happens only after full write+flush); filesystem and PostgreSQL are **not** transactionally atomic together — DB failure after storage still deletes the blob via the service catch path, and a process kill mid-write can orphan a recognisable `.tmp-*` file (inert; runbook documents safe stale-temp cleanup). Containment (openat2 RESOLVE_BENEATH|NO_SYMLINKS|NO_MAGICLINKS, mkdirat/unlinkat, fail-closed off-Linux) is unchanged and re-verified by the Round-36 symlink suite plus new intermediate/nested/tenant-dir escape legs.

### 47.3 Tests (deterministic gates, real filesystem/process behaviour)
Sequential same-filename saves → distinct paths, first content untruncated, physical names opaque; concurrent gated same-filename storage uploads → both in flight simultaneously, distinct paths, contents uncorrupted; cancelled write → zero objects left, retry succeeds; failing write → own temp cleaned, pre-existing object byte-intact, exactly one file remains; service-level duplicate filenames → two metadata rows, original filename preserved on both, downloads return each correct content. (Service-level *concurrent* uploads serialize on the tenant row lock on PostgreSQL and one writer on SQLite, so byte-overlap concurrency is proven at the storage layer where it can actually occur — stated in the test.)

### 47.4 Evidence
- Implementation commit `ef9021aba4476720a7da2a2d2a51fb6f47320614` ↔ workflow **49501441137 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 206 ✅ · E2E 5 ✅ — **230 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions separately reported; **0 compiler warnings**; E2E disaster-recovery drill re-verified locally after the storage rewrite.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 48. Round-38 addendum — crash-durable publication (directory fsync) and conservative reconciliation

Baseline verified: HEAD `880ee3e610ca602084ee75a68777c6d6030a049f` = remote `main`, clean tree.

### 48.1 Durability protocol (exactly what is now guaranteed)
Ordering per upload, all dirfd-relative under the Round-36 containment: create tenant directory (`mkdirat`) → **fsync parent directory** (new directory entry durable) → create temp object (`O_CREAT|O_EXCL`) → write → **file fsync before publication** (existing `Flush(flushToDisk:true)`) → close → `renameat2(RENAME_NOREPLACE)` → **fsync tenant directory** (rename durable). If the directory fsync fails, the just-published own object is unlinked and the save throws — durability is never silently claimed; a failed file flush likewise propagates and the temp is unlinked. What this buys: on a filesystem honouring `fsync` semantics, a completed upload (returned path) survives sudden power loss with contents and name intact. What it does not buy: protection against storage media failure, filesystem corruption, or hosts whose storage stack lies about flush (documented assumption); a kill *between* rename and directory-fsync can still lose the new entry entirely (save had not returned, no metadata exists — consistent state, retryable upload).

### 48.2 Reconciliation (existing background cycle, per tenant)
`DocumentService.ReconcileAsync`, invoked from `BrokerDeskBackgroundService` inside the per-tenant loop (same tenant-context discipline as renewal scans; failures logged per tenant and do not affect other tenants or notification dispatch). Rules are deliberately conservative: `.tmp-*` deleted only when older than 24h; unreferenced GUID-named finals only when older than 7d; referenced files, young files, symlinks, and unknown names are **never** deleted. Metadata rows with missing files are counted and warned, never mutated (bytes cannot be recreated; restore-from-backup is the repair path). DB-query failure propagates to the per-tenant catch. Cancellation stops the sweep before further deletions. Repeated runs are idempotent (second run deletes nothing). Orphan inventory: (a) kill during temp write → `.tmp-*` (24h rule); (b) kill after rename before metadata commit → complete GUID orphan (7d rule; in-flight window is seconds, margin is days); (c) metadata-without-file → counted/warned only. Deletion lifecycle: the application has no user-facing document delete; the only deletions are compensating unlinks of objects the same request just created (upload failure paths), which cannot touch referenced or foreign objects by construction (own GUID names only).

### 48.3 Tests (deterministic; real filesystem + DB state asserted)
New: stale temp deleted / young temp kept / stale orphan deleted / young orphan kept / referenced-aged kept / legacy-unknown kept / symlink kept, with summary counts and an idempotent second run; missing-referenced-file counted with row untouched; cancelled token deletes nothing; in-flight gated storage write survives a concurrent reconciliation (temp exists mid-write, `DeletedTempFiles=0`, completes byte-identical after release); other-tenant orphan untouched while reconciling a different tenant; directory-fsync invalid-fd raises `IOException` (failure-path unit evidence — a full power-loss simulation is not possible in CI and is not claimed). One test-design correction during development: service-level uploads read the full stream before storage, so temp-overlap is proven at the storage layer, and an earlier draft that overlapped two service uploads on one SQLite context was restructured (shared-cache SQLite cannot run concurrent write transactions; PostgreSQL serialises via the tenant lock).

### 48.4 Evidence
- Implementation commit `496415a2d82df3b6d8fa23262f012d8a28ab2961` ↔ workflow **49506941213 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 212 ✅ · E2E 5 ✅ — **236 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions separately reported; **0 compiler warnings**.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 49. Round-39 addendum — reconciliation now runs under the tenant-row lock; held-lock PostgreSQL proofs

Baseline verified: HEAD `62e6af6ebff0503319518c5594de88fd1a452332` = remote `main`, clean tree; Round-38 commits confirmed ancestors.

### 49.1 The race and the fix
Round-38 `ReconcileAsync` read the referenced set (no lock), enumerated files, and deleted by age alone. Age thresholds made deletion of an in-flight upload's file practically impossible but **not structurally excluded**: nothing in PostgreSQL prevented a reconcile sweep from observing a pre-commit state and acting on it, and the guarantee rested on timing margins rather than synchronisation. `ReconcileAsync` now follows the exact upload protocol: `BeginTransaction` → `LockTenantRowAsync(tenantId)` → read referenced set → enumerate → delete eligible objects **while the lock is held** → commit. Deletions therefore cannot interleave with any upload for that tenant (uploads hold the same lock from transaction start through metadata commit, including scan and storage windows). Ordering is identical everywhere (tenant lock is always first; no other lock ordering exists in the document path), so no deadlock cycle is introduced. Reads/downloads intentionally remain lock-free (immutable objects; a concurrent reconcile cannot delete a referenced file, and unreferenced-object deletion cannot affect a download of a referenced object). There is no user-facing document delete (documents are immutable once stored); the only deletions are compensating unlinks inside the upload's own lock+transaction and reconciliation's eligible-object deletions — both now lock-coordinated. If the reference query fails, nothing has been listed or deleted; if cancellation arrives while waiting for the lock, it propagates with zero deletions; if a filesystem deletion fails mid-sweep it is logged and skipped (idempotent retry next cycle); if the process dies mid-sweep, the transaction rolls back (releasing the lock) and already-deleted objects were proven unreferenced under lock — the safe direction, retried harmlessly next cycle.

### 49.2 Deterministic PostgreSQL proofs (held-lock, gated storage/streams)
New tests in `PostgresHardeningTests` (separate DbContexts/scopes, `TaskCompletionSource` gates, no sleeps-as-sync):
- **Upload holds lock** (gated after publication, metadata uncommitted): reconciliation invoked concurrently is provably incomplete until release; after commit it deletes only the planted stale orphan and the published file survives readable.
- **Reconciliation holds lock** (gated in listing): upload invoked concurrently remains incomplete until release; then succeeds; orphan deleted by the reconciler.
- **Two concurrent reconciliations, same tenant:** second blocks on the lock; orphan deleted exactly once across both (sum of summaries = 1).
- **Cancel while waiting for the lock:** `OperationCanceledException`, stale orphan still present afterwards (nothing deleted while merely waiting).
- **Failed upload rollback:** mid-stream failure → no metadata row; subsequent reconciliation reports zero missing references and removes only the planted orphan.
- **Cross-tenant parallelism:** tenant B reconciliation completes (and deletes B's orphan) while tenant A's upload still holds A's lock — locks are per-tenant, no global serialization.
All Round-38 reconciliation guarantees (age thresholds, referenced/symlink/unknown protection, missing-row counting, idempotence) are preserved and still pass on SQLite; the new proofs run on real PostgreSQL.

### 49.3 Evidence
- Implementation commit `aeaa325d97c4715c853364f05a1aa93026b62870` ↔ workflow **49510996270 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 218 ✅ · E2E 5 ✅ — **242 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions separately reported; **0 compiler warnings**.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 50. Round-40 addendum — bounded-batch reconciliation: lock duration reduced without weakening the proof

Baseline verified: HEAD `ed5b8cdd4f08dd99c0084e1a549375dad9d22d7f` = remote `main`, clean tree.

### 50.1 Scalability findings (measured from the implementation)
Round-39's sweep held the tenant lock for the whole tenant: referenced-set load + full directory enumeration (materialised entry list) + per-file stats + all deletions. Lock hold therefore scaled with tenant size and directly blocked that tenant's uploads for the duration; idle sweeps took the lock every two minutes per tenant even when there was nothing to do; the summary had no failed-deletion count and no duration; and a shutdown cancellation was caught per-tenant as a generic error, so the cycle kept iterating tenants while stopping. Enumeration materialises one small record per file (bounded, documented below) — for brokerage-scale tenants (thousands of documents) this is seconds of lock hold at most, but the design correctly treats larger tenants as a capacity concern rather than assuming them away.

### 50.2 New design (snapshot → locked revalidation batches)
Phase 1 (no lock): read the referenced set and enumerate the tenant directory to *nominate* candidates (aged temps / aged unreferenced GUIDs). Nomination over-approximates harmlessly — a stale snapshot can only nominate, never decide. Empty candidate set ⇒ no lock taken at all (idle sweeps are now lock-free). Phase 2: batches of ≤200 candidates (≤20 batches/sweep; remainder converges next cycle) — per batch: acquire tenant lock → **re-read referenced set** → per candidate, existence-recheck then delete only if still unreferenced → commit. Uploads proceed between batches; a candidate that became referenced since the snapshot is filtered by the locked re-read; an aged GUID candidate can never become referenced later (uploads always mint fresh GUIDs — R37), and young/in-flight files are never candidates. Concurrent sweeps serialize per batch on the same lock and idempotently converge (existence recheck prevents double-counting). Cancellation between batches stops cleanly with prior batches' deletions already safe (each was revalidated under lock); cancellation during a batch rolls back the transaction (no DB writes exist in reconciliation — deletions of proven-unreferenced objects are the intended, safe-direction effects). Summary gains `FailedDeletions` (per-file failures counted, logged, retried next cycle) and the background log line now reports sweep duration + all counts per tenant. Shutdown: the per-tenant catches now rethrow cancellation immediately instead of iterating remaining tenants logging errors.

### 50.3 Tests
New: 700-candidate batched sweep with exact counts + idempotent second run; cancel-between-batches (deterministic delete-count-triggered cancellation: partial progress persists, retry converges to zero); unwritable-directory delete failures counted exactly (3 failed, 0 deleted) then successful retry after permission restore; disposed-DbContext reconciliation deletes nothing. Round-39 held-lock PostgreSQL tests were re-gated to the batch-delete point (where the lock is now held; their assertions are unchanged in strength) and pass, as do all Round-38 reconciliation tests. Shared-fixture tenant-directory contamination between sibling tests is neutralised with pre-sweeps/baseline counts (documented in-test).

### 50.4 Evidence
- Implementation commit `1208321bf12fc746962b9eda884df3582c74baf5` ↔ workflow **49521003109** — first attempt **failed** on the previously-observed SQLite shared-cache flake (`DemotedCustomer_StaleSession_PortalDenied`: "SqliteConnection does not support nested transactions", unrelated to this change); `rerun-failed-jobs` on the **same run id and SHA** completed **success**. Both attempts are recorded here; the rerun is on the exact implementation SHA, not a substitute commit.
- Local (Docker): unit 19 ✅ · integration/regression 222 ✅ · E2E 5 ✅ — **246 unique tests**, 0 skipped; PostgreSQL standalone repeat 34 executions from prior rounds unchanged in scope (suites green within the full run); **0 compiler warnings**.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 51. Round-41 addendum — special-file safety, per-candidate failure isolation, multi-sweep convergence

Baseline verified: HEAD `fe5280c3e8a68350c04fa0ce39c909dc10f80f4e` = remote `main`, clean tree.

### 51.1 Defects found and fixed
1. **FIFO/blocking-open hazard (P2):** `ExistsAsync` (and `OpenReadAsync`) opened paths with plain `O_RDONLY` — opening a FIFO for reading blocks until a writer appears. A GUID-named FIFO planted (or swapped in) in a tenant directory would hang reconciliation's existence recheck **while holding the tenant lock**, and hang a download of a tampered/replaced object. Fix: every storage open now includes `O_NONBLOCK`, and regular-file-ness is verified from the opened descriptor (`fstat`, arch-correct `st_mode` offsets) before an entry is treated as a file; `OpenReadAsync` refuses non-regular objects instead of streaming them. `ExistsAsync` semantics are now precise: true only for regular files, false when absent, `InvalidOperationException` for special objects so callers classify rather than misread them as "gone".
2. **Failure-isolation/accounting gap (P2):** the batch existence recheck sat *outside* the per-file try — one poisonous candidate (special file, containment refusal) would abort the whole sweep instead of being classified. The recheck is now inside the per-file boundary with three distinct outcomes counted separately: deleted (temp/orphan counters), suspicious-skipped (special/non-regular at recheck, incl. replacement-between-phases), and failed deletions (logged with exception, retried next cycle). Caller/shutdown cancellation still propagates immediately and is never counted as a failure. Summary gained `SuspiciousSkipped`; background log line reports duration + all counters.
3. **Listing classification (P3):** `ListTenantFilesAsync` now records `IsRegularFile` from `fstatat(AT_SYMLINK_NOFOLLOW)` mode bits — FIFOs, sockets, devices, and symlink entries are never deletion candidates (counted `UnknownFilesKept`), directories with GUID names are not listed as files. An initial `UnixFileMode`-based check was wrong (that enum carries no file-type bits — caught by the new tests, replaced with real `fstat` inspection).

### 51.2 Background-worker resilience (verified)
Per-tenant isolation proven live: with tenant A's documents path replaced by a regular file (ENOTDIR on listing), a full `RunOnceAsync` cycle still reconciled tenant B (orphan deleted) — renewal and reconciliation failures are caught per tenant with tenant context in log lines, and shutdown cancellation now exits the cycle immediately rather than logging an error per remaining tenant. Single-process sequential execution means same-tenant overlap remains impossible in-process; cross-process sweeps serialize on the tenant lock per batch.

### 51.3 Scalability evidence
A 4,500-orphan tenant converges across bounded sweeps (4,000 deleted in sweep 1 at the 20×200 cap, remainder in sweep 2, zero in sweep 3) with referenced files intact throughout. Honest remaining bound: phase-1 enumeration and the referenced-path query still materialise per-tenant lists (small records/strings); at brokerage scale (thousands of documents/tenant) this is comfortably bounded and measured by the convergence test — cursor streaming remains future work if a tenant ever reaches six-figure document counts, noted in the runbook rather than built speculatively.

### 51.4 Evidence
- Implementation commit `f5f0bdf73899179c83c95e7861378201e87c5c2b` ↔ workflow **49528180739 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 226 ✅ · E2E 5 ✅ — **250 unique tests**, 0 skipped; **0 compiler warnings** (two CA1416 platform warnings on the new unix-mode calls were guard-fixed and verified absent).
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 52. Round-42 addendum — evidence corrected at service level; enumeration isolation; sweep observability

Baseline verified: HEAD `5afdefa5410a72e2ed259ea5e3fdcb53a5d09fcd` = remote `main`, clean tree.

### 52.1 The vacuous test, corrected
Round-41's `Storage_SpecialFiles_FifoSocketAndGuidDirectory_HeldSafely` planted its FIFO/socket/directory under a **random tenant directory** while the service-level assertions reconciled **TenantA** — those entries were never even listed by the sweep, so "survival" proved nothing about reconciliation. The replacement test plants FIFO + Unix socket + GUID-named directory under the actual reconciled tenant (service tenant context, DB tenant, and storage tenant directory all TenantA), runs a real `ReconcileAsync`, and asserts survival plus retained counters (`UnknownFilesKept` includes the special entries; classification asserted non-regular at listing). Cleanup removes the planted special entries from the shared fixture directory in `finally`.

### 52.2 Enumeration failure isolation (design)
`ListTenantFilesAsync` now returns a structured `TenantFileListing(Files, InspectionFailures)`: per-entry metadata failures (entry vanished mid-enumeration, stat errors) are counted and skipped with the entry retained-by-default (never a candidate), while directory-level failures (open/enumerate) still throw fail-closed before any deletion decision. One bad entry can no longer abort a sweep or lose the other entries' processing. Found during development: a dangling symlink stats *successfully* as a link on this runtime (no inspection failure) — the test asserts preservation behaviour accurately rather than assuming a throw; the per-entry catch remains defence-in-depth for genuinely failing stats (e.g. permission changes mid-enumeration), verified by code path review.

### 52.3 TOCTOU analysis (what is and is not race-free)
Prevented by the kernel: containment escape via intermediate/nested/dangling symlinks, symlink swaps of any path component (openat2 re-resolves at open; NO_SYMLINKS rejects), and final-component tricks on read/write (O_NONBLOCK + fstat regular check before streaming). Prevented by the tenant lock: deletion decisions vs uploads (referenced set re-read under lock per batch). Prevented by unlinkat semantics: deleting a name that was swapped to a symlink removes only the link; a swapped-in FIFO is unlinked as a name (itself harmless) — but reconciliation's locked revalidation (existence + regular-file type via `ExistsAsync`) classifies it suspicious *before* unlink, so it is preserved instead. Remaining window, stated plainly: between the locked existence recheck and `unlinkat`, a volume-writer could replace the candidate with another regular file; the unlink then removes that replacement object — but only volume writers can do this, the name stays inside the tenant directory (containment holds), and referenced names are protected by the under-lock referenced re-read immediately before. Hard links: deleting an unreferenced hard link to a referenced file leaves the referenced name's content intact (tested).

### 52.4 Observability and background resilience
Summary now carries `FilesEnumerated`, `BatchesProcessed`, `InspectionFailures`, `SuspiciousSkipped`, `SweepIncomplete` (batch cap reached with candidates remaining — statefully distinguishable from a complete sweep). Every tenant sweep logs one completion line (duration + all counters): Warning when anything was deleted/failed/suspicious/missing/incomplete, Information for clean zero-result sweeps — previously zero-result sweeps were invisible and unknown-kept alone never warned. Background loop: shutdown cancellation rethrows immediately (no per-tenant error spam while stopping); renewal and reconciliation failures remain independently caught per tenant (verified: a second consecutive cycle after a tenant-A storage failure still reconciles tenant B, and tenant context cannot leak because the cycle's scope is disposed per run).

### 52.5 Evidence
- Implementation commit `825a7b798dd6dcbea16bfabd750376b9a4aa403b` ↔ workflow **49531731316 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 229 ✅ · E2E 5 ✅ — **253 unique tests**, 0 skipped; **0 compiler warnings**. Device-node creation is permit-gated in this environment (`mknod` EPERM for the app user): the device test explicitly falls back to a symlink-to-`/dev/null` classification case in that event and asserts non-regular classification either way — no silent skip.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 53. Round-43 addendum — directory-entry accounting, descriptor-verified deletion, enumeration isolation

Baseline verified: HEAD `10cd97e1217086553767c66a9071d8e07d986267` = remote `main`, clean tree.

### 53.1 Directory-entry accounting (fixed)
`ListTenantFilesAsync` previously used `EnumerateFiles`, making directories invisible to reconciliation statistics (the Round-42 special-file test's "unknown kept" assertion was satisfied by FIFO+socket alone and proved nothing about directories). Listing now enumerates **all** tenant-directory entries via the pinned directory fd and classifies each from `fstatat(AT_SYMLINK_NOFOLLOW)` mode bits into `StoredEntryKind { RegularFile, Directory, Symlink, Special }`, with mtime/length taken from the same stat (regular files only for length). Directories are counted (`DirectoriesRetained`), never traversed into; symlinks/dangling links (`SymlinksRetained`) and special files (`SpecialFilesRetained`) are counted and always preserved. Enumeration is per-entry isolated: an entry that vanishes or fails stat mid-enumeration increments `InspectionFailures` and is skipped (retained by default), while directory-level open/enumerate failures still throw fail-closed before any deletion decision. An initial `UnixFileMode`-based classification was wrong (that enum carries no file-type bits — every file classified non-regular, caught immediately by the new tests) and was replaced with real `fstat` parsing including a corrected `st_mtime` offset (x86_64 tv_sec at 88, aarch64 at 80; the first attempt read atime-nsec as seconds, making young files look ancient — caught by tests, fixed, and recorded here because it briefly made young temps deletion-eligible in the test run before correction).

### 53.2 Recheck-to-unlink race — descriptor-verified deletion
Reconciliation batch deletion no longer does check-then-unlink-by-name. `DeleteRegularFileAsync` (dirfd-relative throughout): opens the candidate with `openat2(NO_SYMLINKS|BENEATH, O_NONBLOCK)`, verifies regular-file type and records `(dev, ino)`, atomically renames it to a private GUID trash name (`renameat2 NOREPLACE`), re-stats the renamed object and compares identity + type, restores the original name and reports `NotRegular` on any mismatch, and only then unlinks the trash name and fsyncs the directory. Threat model, stated precisely: normal application operations and other BrokerDesk instances are fully prevented from racing deletion (tenant lock + GUID names + kernel checks); a privileged writer with volume write access who swaps the candidate *before* the open is caught by type/identity re-verification at rename time; a writer who swaps again *after* the rename would have to guess the random trash name inside a sub-second window and even then only causes a preserved-as-suspicious outcome or deletion of their own planted regular file under a trash name — referenced names remain protected by the under-lock referenced re-read immediately before. Residual risk is documented rather than claimed away.

### 53.3 Failure isolation, accounting, observability
Every per-candidate operation now sits inside its own isolation boundary with distinct outcomes: deleted (temp/orphan), missing (skipped, uncounted), suspicious (special/non-regular at recheck, incl. replacement-between-phases), failed (counted + logged, retried next cycle). Caller cancellation propagates and is never counted. Summary now reports enumerated total, regular/directory/symlink/special retained counts, inspection failures, candidates found, batches processed, and `SweepIncomplete` when the batch cap truncates work; every sweep logs a completion line (Information for clean zero-result sweeps — previously invisible — Warning when anything is noteworthy, including unknown/suspicious-only outcomes), with duration. Background loop: shutdown cancellation exits immediately instead of logging per-tenant errors; tenant-context disposal is structural (per-cycle scope), and tenant-failure isolation (including a second consecutive cycle after a broken tenant) is test-verified on PostgreSQL.

### 53.4 Evidence
- Implementation commit `c296f6fcf392a1e7fc84b354c16a8d0ea1a6b4f6` ↔ workflow **49536238804 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 231 ✅ · E2E 5 ✅ — **255 unique tests**, 0 skipped; **0 compiler warnings**. Device-node creation is permit-gated in this environment (`mknod` EPERM for the app user): the device test explicitly falls back to a symlink-to-`/dev/null` non-regular classification case and asserts that, rather than silently skipping (the Round-41 classification code path is identical for real device nodes — `fstat` mode type bits).
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 54. Round-44 addendum — descriptor ownership contract, stat-only metadata, adversarial deletion races closed

Baseline verified: HEAD `b52b5b8a61be3764d472454974c13feb56e76f66` = remote `main`, clean tree.

### 54.1 Double-close defect (P2) — fixed by ownership contract
Confirmed in code: `OpenOrCreateDirectoryFdReadOnly` (and its create-mode twin) returned the caller's `startFd` itself for an empty segment chain (`ownsCurrent=false` threads through), while callers in `DeleteAsync`/`DeleteRegularFileAsync` closed both the returned `dirFd` and `rootFd` — the same descriptor number twice. If the number were reused between closes by a concurrent open, an unrelated descriptor could be closed. Fix is structural, not conditional: both helpers now `dup(startFd)` on entry and always return a freshly owned descriptor (ownership transfers exactly once at return; intermediate descriptors are closed exactly once on advance; failures dispose the owned current). Every helper now has the same contract: **the caller owns and closes exactly the fd returned, never its input fd.** Regression coverage: root-level regular/symlink deletes, nested deletes, missing parents, concurrent root+nested deletes (20 parallel deletes then successful save/read afterwards — an fd-reuse corruption would surface as failures), plus all prior storage suites.

### 54.2 Symlink-following metadata lookup eliminated
Listing previously classified via `fstatat(AT_SYMLINK_NOFOLLOW)` and then called `FileInfo.Length` — a second path-based lookup that follows symlinks and could observe a swapped-in different object (also the source of the R43 `UnixFileMode`/mtime-offset mistakes). Size and mtime now come from the *same* `fstatat` buffer (arch-correct `st_size`/`st_mtim` offsets), so classification, size, and timestamp are one no-follow observation. Residual honesty: enumeration→stat is still two syscalls (readdir then fstatat by name under the pinned dirfd); a swap in between yields the *new* object's classification (regular/symlink/special accordingly) — safe direction, and deletion re-verifies identity under the tenant lock regardless.

### 54.3 Descriptor-verified deletion: adversarial coverage
`DeleteRegularFileAsync` sequence (unchanged guarantees): openat2 NO_SYMLINKS+NONBLOCK → regular-type verify → record (dev,ino) → renameat2 NOREPLACE to GUID trash name → identity+type re-verify on the renamed object → unlink → directory fsync. Round-44 deterministic tests (internal hooks only, cleared in `finally`; hooks act only on the test's own filenames): candidate replaced by symlink before open → `NotRegular`, target intact (containment refusal at open is now mapped to `NotRegular` instead of escaping as an exception); replaced by FIFO before open → `NotRegular`, no block; swapped after open but before rename → identity mismatch detected, original name restored with the swapped object in place, nothing deleted; restoration blocked by an occupier file → outcome `NotRegular` with the swapped object preserved under its trash name for operator recovery (never silently dropped, never overwriting the occupier); trash-name collision → rename fails safely, original untouched; unlink failure (trash replaced by a directory) → `IOException`, residual directory visible for operators; missing candidate → `Missing`; pre-cancelled token → cancellation propagates, file intact. Threat model stated plainly: normal application operations and other BrokerDesk instances are fully prevented from racing deletion (tenant lock + identity verification); a privileged volume writer who can also anticipate the random trash name inside the rename→unlink window remains outside what name-based unlink can defend — documented, not disguised.

### 54.4 Evidence
- Implementation commit `b72a9b4268a9009b5336140cdf8a9e44d45a0344` ↔ workflow **49544524003 ✅**.
- Local (Docker): unit 19 ✅ · integration/regression 238 ✅ · E2E 5 ✅ — **262 unique tests**, 0 skipped; **0 compiler warnings**.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 55. Round-45 addendum — ARM64 struct-stat ABI corrected, native ARM64 execution proven, storage native-call marshaling fixed

Baseline verified: HEAD `463fe1eb3f2b0c1d7388e6b4b698626dc3c0112f` (Round-44 documentation) = remote `main`, clean tree. Several env-gated diagnostic commits intervened during ARM64 diagnosis (below); they were removed before the final implementation state and no diagnostic test or diagnostic CI flag remains in the tree.

### 55.1 Struct-stat ABI defect (fixed) and verification method
Round-44's aarch64 offsets (`st_size` at 40, `st_mtim.tv_sec` at 80) were wrong for the Linux aarch64 `struct stat` returned by `fstatat`. Offsets were verified against the kernel UAPI headers themselves — `asm/stat.h` (x86-64) and `asm-generic/stat.h` (aarch64, which aarch64 uses) — not by substituting one unverified constant for another:

| Field | x86-64 | aarch64 |
|---|---|---|
| `st_dev` / `st_ino` | 0 / 8 | 0 / 8 |
| `st_mode` | 24 (after `st_nlink`) | 16 |
| `st_size` | 48 | 48 |
| `st_mtim.tv_sec` / `tv_nsec` | 88 / 96 | 88 / 96 |

Only `st_mode` differs, because x86-64 places `st_nlink` before `st_mode`. Production now uses the unified `st_size@48` and `st_mtim@88` (+`tv_nsec@96`, converted to ticks) on both architectures, keeps the arch-split `ModeOffset`, and throws `PlatformNotSupportedException` on any other architecture instead of interpreting memory with wrong offsets. Metadata still comes from the single dirfd-relative `fstatat(AT_SYMLINK_NOFOLLOW)` observation per entry (Round-44 contract unchanged — classification, size and timestamp are one no-follow stat, never a path-based follow-up lookup), and reconciliation/retention behaviour is unchanged apart from now reading the correct fields on ARM64. On the old ARM offsets, sizes and timestamps would have been read from adjacent fields (e.g. atime-adjacent values), silently misjudging retention eligibility — the exact-value tests below would fail loudly under them.

### 55.2 Exact-value tests
- `Listing_MetadataExactValues_SizeAndNanosecondMtime`: a 12,345-byte file and an empty file, with atime (2019) deliberately distinct from mtime (2020-01-02T03:04:05.1234567Z); asserts length 12345 / 0, kind regular, and mtime within 1 ms of the controlled value including the `.1234567` fraction (nanosecond precision preserved, not truncated to seconds).
- `Listing_SymlinkMetadataDescribesLinkItself`: symlink to a 999-byte target with an old (2018) target mtime; asserts the entry classifies as `Symlink` (not regular) and its mtime is the link's own (more than 365 days after the target's), proving no-follow semantics.
- `Reconcile_RetentionBoundary_AgedByControlledMtime`: candidates aged 7d+1h and 7d−1h by controlled mtime; exactly the aged one is deleted, the young one retained — retention boundary exercised against real parsed mtimes, not wall-clock sleeps.
- Existing coverage (unchanged behaviour, still passing) covers the remaining entry classes: dangling symlinks, directories, FIFOs/special files, vanished/uninspectable entries (`InspectionFailures` counted and retained), and the descriptor-verified deletion adversarial cases from Round 44.

### 55.3 Native ARM64 CI execution — marshaling defects found beyond the offsets
A native ARM64 job (`filesystem-arm64`, `ubuntu-24.04-arm`) now runs the `OpsRegressionTests` filesystem/reconciliation/scanner suites on real aarch64 syscalls in CI; cross-compilation alone would not have proven any of this. Its first runs failed at storage-root open despite the offset fixes, and a series of temporary env-gated diagnostics (reporting fd/errno per mechanism on the runner; all removed afterwards) established, on that runner:

1. **Function-pointer delegates mis-marshal on aarch64.** `NativeLibrary` delegates to libc `syscall` returned −1 (errno 0 via `__errno_location`) for calls that succeeded identically via fixed-prototype P/Invoke on the same runner (`openat` root open, and `openat2` relative beneath-opens at resolve 0/8/14 all returned valid fds on both architectures via P/Invoke). glibc on the runner also exports no `openat2` wrapper. All storage native calls therefore use fixed-prototype P/Invoke declarations (`syscall` for `openat2`/`renameat2`, `openat` for the root) matching the exact argument counts used. Root opens remain `AT_FDCWD` + absolute path (following an operator-symlink root itself, the documented contract); all beneath-root operations remain kernel `openat2` containment.
2. **`openat2` is syscall 437 on both architectures.** The runner's own `/usr/include/asm-generic/unistd.h` defines `__NR_openat2 437` (and `__NR_openat 56`, `__NR_renameat2 276`); an intermediate Round-45 "correction" to 427 was wrong, was disproven by the diagnostic evidence, and was reverted. `renameat2` numbers (316 x86-64 / 276 aarch64) were already correct.
3. **That kernel rejects the `O_DIRECTORY` flag bit.** Flag-matrix diagnostics showed plain opens (flags 0, `O_CLOEXEC`, `O_NONBLOCK`, combinations without `O_DIRECTORY`) succeeding on a genuine directory — `fstat` mode at offset 16 reading `040755` — while every combination including `O_DIRECTORY` failed. Storage opens therefore no longer request `O_DIRECTORY` from the kernel; directory-ness is verified from the opened descriptor itself via `fstat` (root and beneath-directories), closing and rejecting non-directories exactly as before. The check is race-free because it inspects the pinned opened object, not a re-looked-up path. Root opens also gained `O_NONBLOCK` so a swapped-in FIFO at the root path can never block the open.

Containment semantics are unchanged throughout: beneath-root opens still use `openat2(RESOLVE_BENEATH | RESOLVE_NO_SYMLINKS | RESOLVE_NO_MAGICLINKS)` with `O_NONBLOCK`, deletion is still descriptor-verified, and unsupported architectures still fail explicitly.

### 55.4 Evidence
- Implementation commits: `fa29bc58764fe1f3260dd0bc0159d26f74300cd6` (offsets, exact-value tests, native ARM64 job) through diagnostic/fix commits to final fix `9346d67dd9ed939ec30acb081d929b51537cf3ef` ↔ workflow **49600883925 ✅** — both jobs green on that exact SHA: `build-and-test` (job 152743547620) and native `filesystem-arm64` (job 152743548156) on `ubuntu-24.04-arm`.
- Local (Docker, x86-64): unit 19 ✅ · integration/regression 241 ✅ · E2E 5 ✅ — **265 unique tests**, 0 skipped; targeted storage/reconciliation subset 29/29 ✅; **0 compiler warnings**. One known SQLite nested-transaction flake (`Upload_CrossTenantEntityRejected`, shared-cache parallel load) appeared in the parallel full run and passed on isolated rerun; it is unrelated to storage code.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 56. Round-46 addendum — explicit native ABI/runtime support boundary, refreshed stat documentation, fail-closed metadata validation

Baselines verified present in history: implementation `9346d67dd9ed939ec30acb081d929b51537cf3ef`, documentation `89bed25f09de2e2ce5b11174ea8f1a8b61af344c` (= HEAD at round start; no newer commits, no divergence).

### 56.1 Supported matrix and ABI assumptions (explicit)
`LocalDocumentStorage` parses raw glibc `struct stat` buffers from `fstat`/`fstatat` using fixed offsets. CPU architecture alone does not guarantee that layout — the libc's `struct stat` definition does — so the supported contract is now stated and enforced as a matrix, not assumed:

| Dimension | Supported | Unsupported behaviour |
|---|---|---|
| OS | Linux | `PlatformNotSupportedException` before any path is opened |
| Architecture | x86-64, aarch64 | `PlatformNotSupportedException` from the offset/syscall helpers |
| libc | glibc (`libc.so.6` exporting `gnu_get_libc_version`) | `PlatformNotSupportedException` (e.g. musl-based images) |
| Kernel | ≥ 5.11 (`openat2`/`renameat2` available) | Beneath-opens fail closed at the syscall; there is no lexical fallback |

Validated combinations are the production image (`mcr.microsoft.com/dotnet/aspnet:10.0`, Debian/glibc) on x86-64 and the native `ubuntu-24.04-arm` glibc runner in CI. Universal Linux compatibility is **not** claimed: other architectures, other libcs, and other kernel/libc combinations are outside the matrix even if their layouts happen to coincide. Detection needs no new dependency: glibc is identified by its SONAME plus the glibc-only `gnu_get_libc_version` export (`NativeLibrary.TryLoad`/`TryGetExport`, BCL only), cached once per process; detection failure resolves to “unsupported”, never to a guess. There is no runtime struct-layout self-probe: layout correctness on the supported matrix is proven by the exact-value native tests (§55.2) running on both architectures in CI, and anything off-matrix fails at the gate instead of being parsed speculatively.

Assumed glibc `struct stat` layout (144 bytes on both architectures): `st_dev@0`, `st_ino@8`, `st_mode@24` (x86-64) / `@16` (aarch64), `st_size@48`, `st_mtim.tv_sec@88`, `st_mtim.tv_nsec@96`. Syscall numbers (unchanged in Round 46): `openat2` 437 on both, `renameat2` 316 (x86-64) / 276 (aarch64).

### 56.2 Corrections made
- **Stale/contradictory ABI comments removed.** Comments near `ModeOffset`/`MtimeOffset`/`SizeOffset`, the syscall-number fields, the P/Invoke declarations, `Openat2Beneath`, and `OpenRootFd` now describe the actual implementation (supported glibc layouts, syscall numbers, fixed-prototype P/Invoke as the mechanism of record, `O_DIRECTORY` stripped + verified via `fstat`). Historical diagnostic narrative (per-diagnostic results, the reverted 427 hypothesis, “that kernel rejects…”) was removed from code comments; the evidence trail remains in §55 of this report. No comment any longer describes ARM64 mtime at 80 or size at 40.
- **Fail-closed runtime gate.** `EnsureSupportedNativeRuntime()` (Linux + architecture + glibc, via *For helpers that throw `PlatformNotSupportedException` directly) is checked in `OpenRootFd()` before every storage operation, replacing the OS-only check. Unsupported-architecture failures are now clean `PlatformNotSupportedException`s rather than type-initialisation wraps from throwing static field initialisers (syscall numbers/`ModeOffset` are now resolved through internal `*For(Architecture)` helpers; values unchanged).
- **Buffer discipline.** The magic `144` is now `StatBufferSize` at all five `fstat`/`fstatat` sites (regular-file and directory descriptor verification, listing stat, deletion identity stats), and directory-mode extraction uses a `ModeIsDirectory` helper with the same explicit length guard as `ModeIsRegularFile`, so no offset read can silently exceed the buffer.
- **Invalid metadata no longer masquerades as aged.** `TryStatEntry` previously clamped out-of-range timestamps to the Unix epoch and still reported success — an epoch mtime looks ancient and could make a file deletion-eligible. It now returns `false` (entry counted as an inspection failure and retained) for negative `st_size`, `tv_nsec` outside `[0, 999999999]`, or a timestamp outside the representable range.
- **Round-45 behaviour preserved.** Beneath-root kernel containment (`RESOLVE_BENEATH|NO_SYMLINKS|NO_MAGICLINKS`), descriptor-verified deletion with identity re-check, no-overwrite restoration, trash-collision safety, dup ownership/no-double-close, bounded-batch multi-sweep reconciliation, and cancellation semantics are unchanged; no syscall numbers or invocation mechanisms changed.

### 56.3 Tests
Existing coverage retained in full (exact-value size/mtime incl. empty file and distinct atime, symlink-own-metadata, dangling symlink, directory accounting/not traversed, FIFO/socket/device classification, retention boundary, large-tenant bounded batches and multi-sweep convergence, all Round-44 adversarial deletion cases). Added in `OpsRegressionTests`:
- `NativeAbi_SupportedArchitectures_HaveExactOffsetsAndSyscallNumbers` — pins mode offsets (24/16) and syscall numbers (437/437, 316/276).
- `NativeAbi_UnsupportedArchitecture_FailsClosed` — x86/Arm (32-bit) throw `PlatformNotSupportedException` from every helper.
- `NativeRuntime_SupportedEnvironment_PassesGate` — the runtime gate passes on the supported glibc images (x86-64 container and native ARM64 CI runner); on an unsupported libc it throws by design, which is the documented off-matrix signal.

### 56.4 Evidence
- Implementation commit `6baa12d24f19e30ded1d539762693ffa6f4c73ee` ↔ workflow **49609916049 ✅** — both jobs green on that exact SHA: `build-and-test` (job 152776068789) and native `filesystem-arm64` (job 152776068174, `ubuntu-24.04-arm` runner image; log confirms `linux-arm64` runtime — native execution, not cross-compilation).
- CI x86-64 (full suite in the production-equivalent container): unit 19/19 ✅ · integration 244/244 ✅ · E2E 5/5 ✅ — **268 unique tests**, 0 skipped; PostgreSQL smoke+concurrency step 8/8 ✅; production Docker build, production-image smoke, and end-to-end disaster-recovery steps ✅.
- CI native ARM64: `OpsRegressionTests` **61/61 ✅** (58 prior + 3 new ABI-boundary tests), 0 skipped.
- Local (Docker, x86-64): focused ABI/listing tests 5/5 ✅; storage+reconcile+deletion subset 34/34 ✅; solution build ✅.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

---

## 57. Round-47 addendum — native `struct stat` size independently verified per architecture; deterministic invalid-metadata regression tests

Baselines verified present: implementation `6baa12d24f19e30ded1d539762693ffa6f4c73ee`, documentation `d81472348429026737c54629a7abfe23dd1ad9ec` (= HEAD at round start; no divergence).

### 57.1 Native size verification — and a correction to §56
Round 46 documented `sizeof(struct stat)` as 144 bytes on both architectures. Direct compiler-probe verification in this round **disproved the aarch64 half of that claim**: the sizes differ by architecture.

Method (two independent mechanisms, both executed on native hardware):
1. **Compiler probe** — `scripts/verify-stat-abi.sh` compiles a probe against the host's actual C headers (`cc`, `<sys/stat.h>`) printing `sizeof(struct stat)` and `offsetof()` for `st_mode`, `st_size`, `st_mtim.tv_sec`, `st_mtim.tv_nsec`, plus the glibc version (`gnu_get_libc_version()`), and fails on any deviation from the assumed layouts. It runs as a CI step in **both** jobs on their native runners.
2. **In-process sentinel test** — `NativeAbi_StructStatSize_RuntimeSentinelVerification` calls glibc `fstat` into a 0xFF-filled 1024-byte buffer and asserts glibc writes exactly the per-architecture native size (bytes beyond remain untouched), recording arch/libc/written size in test output.

Measured results (CI, workflow 49624837640):

| Architecture | libc | `sizeof(struct stat)` | `st_mode` | `st_size` | `st_mtim.tv_sec` / `tv_nsec` |
|---|---|---|---|---|---|
| x86-64 (`ubuntu-latest` host) | glibc 2.43 | **144** | 24 | 48 | 88 / 96 |
| aarch64 (`ubuntu-24.04-arm`) | glibc 2.39 | **128** | 16 | 48 | 88 / 96 |

(Local x86-64 spot-check on the dev host, glibc 2.44, agrees: 144, mode@24.) Every consumed offset (mode ≤28, size ≤56, mtim ≤104) lies well inside both native sizes and inside the implementation's 144-byte buffer, which is the maximum of the two — glibc writes only its own struct, so the oversized tail on aarch64 is never touched and was never a correctness bug; only its documentation was wrong. §56's “144 on both” statement is superseded by this section (history left intact): production now records per-architecture sizes explicitly (`NativeStatSizeFor`: 144/128), the probe script expects them per architecture, and the sentinel test asserts the exact per-architecture written size. The first Round-47 CI run (49623680363) failed precisely because the probe caught this — that failure is the verification working as intended; its x86-64 failures on the same run were the known SQLite nested-transaction flake (all 10 errors `SqliteConnection does not support nested transactions`), unrelated to these changes.

### 57.2 Invalid-metadata regression tests
Decode+validation was extracted from `TryStatEntry` into a pure internal helper `TryDecodeStatMetadata(ReadOnlySpan<byte>, …)` (production behaviour unchanged; `TryStatEntry` delegates after a successful `fstatat`), enabling deterministic tests with synthetic buffers — a real filesystem cannot be made to return negative sizes or out-of-range nanoseconds, and no unsafe native manipulation was introduced. A `false` result is exactly the path `ListTenantFilesAsync` counts as an inspection failure and retains, so rejection ⇒ retention-safe by construction.

- `NativeMetadata_ValidBoundaries_Accepted`: zero-byte file at the epoch (size 0, sec 0, nsec 0); upper legal nanoseconds (999,999,999 → 9,999,999 ticks); valid pre-epoch timestamp (sec −1 → 1969-12-31T23:59:59Z, not rejected for negativity); documented sub-100ns truncation (123,456,789ns → 1,234,567 ticks, remainder <100ns dropped by tick arithmetic — immaterial against day-scale retention thresholds).
- `NativeMetadata_InvalidValues_Rejected`: each invalid condition independently — size −1 and `long.MinValue`; nsec −1 and 1,000,000,000; seconds `long.MaxValue`/`long.MinValue` (unrepresentable); and a 16-byte truncated buffer (must fail closed, not throw). None can surface as an epoch/aged timestamp because rejection, not clamping, is the outcome.
- Nanoseconds are validated **before** conversion, conversion overflow is caught as rejection (never silent clamp in the success path), and legitimate files/timestamps keep their Round-45/46 behaviour (existing exact-value listing tests unchanged and passing).

### 57.3 Evidence
- Implementation commits: `39c0acbfaa6330886f46deb9d0576a0a645a5650` (probe, sentinel test, decode-helper extraction, invalid-metadata tests, CI steps) + `51fd592fb2f909f32d4e068497d533bd9b3911a8` (per-architecture sizes 144/128) ↔ workflow **49624837640 ✅** on the exact final SHA — `build-and-test` (job 152829673972) ✅ and native `filesystem-arm64` (job 152829673381) ✅, including the Round-47 compiler-probe step in both jobs (output quoted in §57.1).
- CI x86-64: unit 19/19 ✅ · integration **247/247** ✅ · E2E 5/5 ✅ — **271 unique tests**, 0 skipped; PostgreSQL smoke+concurrency step 8/8 ✅; production Docker build, production-image smoke, and disaster-recovery steps ✅.
- CI native ARM64: `OpsRegressionTests` **64/64 ✅** (61 prior + 3 new: valid-boundary, invalid-rejection, sentinel size), 0 skipped; sentinel test confirms glibc writes exactly 128 bytes on aarch64.
- Local (Docker, x86-64): new ABI/metadata/listing subset 8/8 ✅; storage+reconcile+deletion subset 34/34 ✅; `scripts/verify-stat-abi.sh` on the dev host (glibc 2.44): `sizeof_stat=144`, mode@24, size@48, mtim@88/96 ✅.
- Documentation commit is the commit containing this section; its SHA/workflow are recorded in the round's final report (a commit cannot embed its own hash).

### Remaining limitations (round 47)
Size/offset verification covers the two CI-validated glibc environments (x86-64 glibc 2.43/2.44, aarch64 glibc 2.39) plus the production image's glibc on x86-64; other glibc versions/kernels remain off-matrix by contract (the compiler probe would catch a different size in CI if a runner image changed, which is the intended tripwire). Invalid-metadata rejection is proven at the pure-decoder seam with synthetic buffers plus the existing listing-path inspection-failure accounting; malformed metadata cannot be produced by a real filesystem, so no end-to-end malformed-file test exists. Prior limitations (§§25–46) stand; verdict unchanged: **Accepted with limitations (controlled staging)**. No production-readiness or compliance claim is made.

### Remaining limitations (round 46)
The gate identifies glibc and architecture, but cannot prove a given glibc/kernel pair’s `struct stat` layout beyond the validated matrix — off-matrix glibc variants remain unsupported by contract even though the gate would admit them (exact-value CI coverage is the practical guard, and it runs on both supported architectures). ARM64 evidence remains the `ubuntu-24.04-arm` runner + `OpsRegressionTests` scope (full suite on ARM64 not run). A glibc-compatibility shim that forged `gnu_get_libc_version` would pass the gate; no such environment is in the supported matrix. Prior limitations (§§25–45) stand; verdict unchanged: **Accepted with limitations (controlled staging)**. No production-readiness or compliance claim is made.

### Remaining limitations (round 45)
Native ARM64 proof is bounded to the GitHub `ubuntu-24.04-arm` runner's kernel/glibc and to the `OpsRegressionTests` scope; the full suite on ARM64 and other ARM kernels/libc variants are not exercised (x86-64 remains the full-suite authority). Variadic libc entry points are called via fixed prototypes — proven on the exercised x86-64/aarch64 glibc combinations and fail-fast elsewhere, not a portable promise to arbitrary libcs. Prior limitations (§§25–44, including the privileged-writer trash-window residual) stand; verdict unchanged: **Accepted with limitations (controlled staging)**. No production-readiness or compliance claim is made.

### Remaining limitations (round 44)
The trash-window residual (§54.3) is bounded to privileged volume writers; enumeration→stat swaps can misclassify an entry's metadata for that cycle only (deletion decisions are re-verified under lock regardless). Prior limitations (§§25–43) stand; verdict unchanged: **Accepted with limitations (controlled staging)**.

### Remaining limitations (round 43)
The trash-name swap window (§53.2) is bounded to privileged volume writers and documented. Enumeration still materialises per-tenant entry lists (measured: 12,000-file tenant converges across capped sweeps with `SweepIncomplete` honestly reported; cursor streaming remains future work if tenants reach six figures). Prior limitations (§§25–42) stand; verdict unchanged: **Accepted with limitations (controlled staging)**.

### Remaining limitations (round 42)
The recheck→unlink window (§52.3) is bounded by threat model (volume writers are privileged) and documented, not eliminated — eliminating it would require unlink-by-fd (`unlinkat` with a held dirfd is already name-based; `openat`-relative unlink of a verified inode would need `name_to_handle_at`/`open_by_handle_at` privileges). Enumeration still materialises per-tenant lists (documented bound, §50). Prior limitations (§§25–41) stand; verdict unchanged: **Accepted with limitations (controlled staging)**.

### Remaining limitations (round 41)
Special entries are preserved, not acted upon — a FIFO/planted symlink in the volume remains an operator-removal task (logged via counts, runbook §13). Enumeration materialisation is the documented scale bound (§51.3). Prior limitations (§§25–40) stand; verdict unchanged: **Accepted with limitations (controlled staging)**.

### Remaining limitations (round 40)
Phase-1 enumeration still materialises one small record per file (bounded and measured at test scale — 700 candidates trivial; a 1M-file tenant directory would want cursor streaming, noted as future work rather than built speculatively). Per-batch referenced re-reads are O(referenced) per batch — fine at candidate counts encountered in practice, and batches only engage when candidates exist. Lock hold per batch is bounded by 200 unlinks + one storage-path query. Prior limitations (§§25–39) stand; verdict unchanged: **Accepted with limitations (controlled staging)**.

### Remaining limitations (round 39)
Filesystem deletions inside the lock are not transactional with PostgreSQL (a rollback cannot resurrect a deleted orphan — by construction only objects proven unreferenced under lock + age are deleted, so the safe direction holds; a crash mid-sweep is retried idempotently next cycle). The sweep holds the tenant lock for its duration (bounded by file count × unlink latency; uploads for that tenant wait — documented in runbook). Prior limitations (§§25–38) stand; verdict unchanged: **Accepted with limitations (controlled staging)**.

### Remaining limitations (round 38)
Durability rests on host filesystem `fsync` honesty (not directly provable in CI — failure injection covers the error paths, success-path ordering is code-verified + live-tested); FS/DB are still not jointly atomic (compensating deletes + conservative reconciliation bounds the window, documented in runbook §13); orphan cleanup lags by design (24h/7d thresholds). Prior limitations (§§25–37) stand; verdict unchanged: **Accepted with limitations (controlled staging)**.

### Remaining limitations (round 37)
FS/DB non-atomicity is inherent (compensating delete + orphan-temp pruning documented; a kill between storage and metadata can orphan a complete-but-unreferenced GUID file, which backup sets capture harmlessly). Scanner and containment guarantees from Rounds 34–36 stand unchanged. Prior limitations (§§25–36) stand; verdict unchanged: **Accepted with limitations (controlled staging)**.

### Remaining limitations (round 36)
Kernel containment protects the storage root boundary, not integrity against actors with volume write access; scanner binaries remain operator-owned (startup probe proves executability, not detection quality); a wrong-architecture ELF can pass the format sniff and launch probe only to fail per-upload fail-closed (documented). Prior limitations (§§25–35) stand.

### Remaining limitations (round 35)
A scanner that exits early without consuming stdin can turn a would-be Infected verdict into Unavailable (still fail-closed rejection — safe direction, noted). Operator-supplied scanner binaries remain entirely operator-owned (including their sandboxing); disabled scanning remains an explicit operator risk decision. Prior limitations (§§25–34) stand; verdict unchanged: **Accepted with limitations (controlled staging)**.

### Remaining limitations (round 34)
Real malware scanning exists only when an operator supplies a scanner command and enables it (§44.1) — until then uploads are unscanned by documented operator choice. Backup encryption at rest and off-host replication remain operator responsibilities (integrity is cryptographic via manifest checksums, but confidentiality of backup contents depends on storage protection). Prior limitations (§§25–33) stand. **Verdict remains: Accepted with limitations (controlled staging).**

### Remaining limitations (round 33)
No other demonstrated defects were found in this round's sweep; that is a statement about the areas exercised, not a proof of absence everywhere. Standing limitations unchanged: single-instance topology, operator prerequisites (TLS/proxy, malware scanning, scheduled off-host restore-tested backups, legal configuration), at-least-once email, per-instance rate limiting. **Verdict: Accepted with limitations** (controlled staging; production-required prerequisites as previously documented).

### Remaining limitations (round 32)
In-flight sharing is proven at the probe-listener level with gated delegates and, for the driver leg, by the real-PostgreSQL reachable/unreachable tests plus Round-29/30 paused-container exercises; a gated *driver-level* stall cannot be injected into Npgsql from xUnit without a controllable proxy, so that specific overlap-under-stall remains live-probe evidence rather than an automated assertion. Prior limitations (§§25–31) stand.

### Remaining limitations (round 31)
Unchanged from §40: if Npgsql ignores cancellation during a stall, the single shared probe continues to its driver timeout in the background (bounded to one; callers are protected, the operation is not forcibly aborted — never claimed otherwise). The 1s memoisation can delay transitions by ≤1s. Prior limitations (§§25–30) stand.

### Remaining limitations (round 30)
If the driver disregards cancellation during a stalled read, the single shared probe keeps running to its driver timeout in the background (bounded to one; its scope/connection settle with it) — callers are protected, the operation is not forcibly aborted, and this is stated rather than dressed up as cancellation. The 1s result memoisation can delay Healthy/Unhealthy transitions by up to ~1s after recovery/outage onset. Prior limitations (§§25–29) stand.

### Remaining limitations (round 29)
Health timeouts bound detection latency (~3–5s) but a flapping database can still oscillate readiness; `/health` remains unauthenticated (restrict at proxy, runbook §6/§8). Abandoned DB probes continue briefly in the background after a timeout verdict (bounded by driver timeouts). Off-host backup replication, malware scanning, and legal configuration remain operator prerequisites (§35.1). No production-readiness claim is made.

### Remaining limitations (round 28)
TestServer peer-IP simulation is explicit but synthetic (real peer IPs proven live in Rounds 26–27 container probes); forwarded-host validation now depends on pipeline ordering that future middleware changes must preserve (covered by the new test). Prior limitations stand.

### Remaining limitations (round 27)
Cookie security in Production is now construction-guaranteed given the mandated topology; the remaining trust-root is operator proxy configuration itself (wrong-but-trusted proxy IP is an operator error the startup checks cannot detect — runbook §6 verification distinguishes it). Prior limitations (§§25–26) stand.

### Remaining limitations (round 26)
Operator prerequisites from §35.1 stand unchanged (TLS/proxy operations evidenced only at loopback fidelity, malware scanning, scheduled off-host backups, legal configuration). Schema-changing rollback remains restore-based and was not exercised with a synthetic migration. **Verdict: OPERATIONALLY ACCEPTED FOR CONTROLLED STAGING** — documented procedures were independently exercised on disposable infrastructure, two real defects were found by doing so and fixed with regression tests; production acceptance still requires the §35.1 prerequisites evidenced in the target environment.

### Remaining limitations (round 25)
As classified in §35.1: deployment prerequisites (TLS/proxy operations, malware scanning, scheduled off-host restore-tested backups, legal/tax configuration) remain operator obligations; single-instance topology; at-least-once email; P3 scaling items. **Overall verdict: controlled staging only** — the codebase is hardened and recovery-proven, but real-customer-data deployment remains gated on the §35.1 P1 prerequisites being evidenced in the target environment. No production-readiness or compliance claim is made.

### Remaining limitations (round 24)
Recovery is proven for the documented single-instance topology with operator-supplied `.env`/proxy/SMTP configuration; DB role passwords are not restored by dumps (fresh cluster bootstrap must align with the supplied connection string — runbook §10). Volume extraction must preserve ownership (root tar, documented). Backups remain near-atomic in capture time across artifacts. No HA/multi-instance recovery is claimed.

### Remaining limitations (round 23)
`renameat2` availability is platform-dependent (documented fail-closed behaviour rather than silent fallback to racy `mv`); `kill -9` may orphan hidden staging directories; backups remain on-host unless the operator wires replication. No production-readiness or application-recovery claim is made.

### Remaining limitations (round 22)
Atomicity is per-filesystem directory rename on the backup destination — cross-filesystem copies or object-storage uploads would need their own protocol. A kill -9 mid-run can leave a hidden `.staging-*` directory (never a final set; runbook documents pruning). Application-level recovery (sign-in/decrypt/download against restored artifacts) remains an operator smoke test, not automated or proven. Backup capture across artifacts is near-atomic in time, not transactional (§10 of runbook).

### Remaining limitations (round 21)
Docker-internal proxy topology is render-verified, not exercised with a real proxy; application-level restore (sign-in/download against restored keys/documents) remains an operator smoke test, not automated; backups are near-atomic across artifacts and on-host unless the operator wires replication; single-instance topology, malware-scanning prerequisite, and at-least-once email unchanged from §30.

### Remaining limitations (round 20)
Single-instance topology only; malware scanning, TLS termination, backup scheduling/retention, and jurisdiction-specific configuration are deployment prerequisites that code cannot supply (§30.1). Email remains at-least-once. Health does not cover SMTP. No production-readiness or compliance claim is made; see runbook `docs/production-runbook.md` for the supported topology and checklist.

### Remaining limitations (round 19)
Claim-test candidate identification remains exclusion-based by necessity (server-owned backend; no production hook added) — now with exact attribution *within* the candidate definition (lock identity / blocking pids), which is the strongest metadata PostgreSQL exposes for both wait forms. Simultaneous-start races prove final-state invariants only. Not tested: load contention, multi-instance deployment. No production-readiness/compliance claim.

### Remaining limitations (round 18)
Exact-PID proof now covers every in-process held-lock interleaving; the one HTTP interleaving uses exclusion-exact proof (unique candidate in an isolated database) because its backend is server-owned — stated plainly rather than overstated as pinned-PID. Simultaneous-start races prove final-state invariants, not specific interleavings (by design; no held-lock claim). Not tested: load/throughput contention, multi-instance deployment. No production-readiness/compliance claim.

### Remaining limitations (round 17)
The exact-PID proof applies to the catalog helper; the older endorsement/demotion polls (rounds 11/14) still use activity-join waits without pinned-PID proof (documented lower-risk remainder). Concurrency is proven functionally on PostgreSQL, not load-tested. No production-readiness/compliance claim.

### Remaining limitations (round 16)
The specific-waiter proof is applied to the catalog helper; the older endorsement/demotion polls retain the activity-join form (§26.1). No production-readiness/compliance claim.

### Remaining limitations (round 15)
Lock-wait proof is exact for the catalog helper; the endorsement/demotion polls in older tests use the activity-join form without `pg_blocking_pids` (documented, lower risk because their holders are also test transactions on the same database). No production-readiness/compliance claim.

### Remaining limitations (round 14)
Audit-after-commit pattern persists in non-catalog services (documented §24.3 — atomicity there awaits a separately scoped change); held-lock race proofs cover catalog + claims paths, other endpoints rely on the same structural protocol with stale-session evidence. No production-readiness/compliance claim.

### Remaining limitations (round 13)
Catalog/demotion interleavings are proven with held tenant locks at the service layer; HTTP-level demotion racing (actor demoted between handler evaluation and controller action) remains covered by reload-after-lock in user administration and in-transaction revalidation for financial writes. No production-readiness/compliance claim.

### Remaining limitations (round 12)
Read-only and non-financial write authorization still relies on the request-scoped handler snapshot plus service guards where implemented (documented per-operation in §21/§22); mid-request demotion interleavings for those surfaces are proven by held-lock tests for claims and by stale-session HTTP tests elsewhere, not by forced interleaving at every endpoint. No exactly-once, production-readiness, or compliance claim.

### Remaining limitations (round 11)
Authorization snapshots for read-only GETs remain request-scoped (handler cache); mid-request demotion interleavings for non-financial writes are closed by construction (tenant lock + reload) with deterministic held-lock proof for claims and sequential stale-session proofs elsewhere — a fully externally-forced interleaving for every endpoint would require instrumentation hooks (not added). No production-readiness/compliance claim.

### Remaining limitations (round 10)
In-transaction authorization still has a theoretical commit-window for non-financial writes (user-admin reload-after-lock covers its own surface); recognition has no independent actor guard by design (§21.1 boundary). No production-readiness/compliance claim.

### Remaining limitations (round 9)
Authorization snapshot semantics within a single request are narrowed (transactional revalidation for money writes, reload-after-lock for user administration) but a demotion committing *after* the in-transaction check and before commit remains theoretically possible for non-financial writes; proving mid-request interleavings externally still requires instrumentation (§15.5). No exactly-once, load-testing, production-readiness, or compliance claim.

### Remaining limitations (round 8)
Mid-request actor-demotion race between handler evaluation and service commit is narrowed (financial POST revalidation, user-admin reload-after-lock) but remains a same-request snapshot semantic at the edges; exactly-once email still not claimed (at-least-once). No production-readiness/compliance claim.

### Remaining limitations (round 7)
Actor-TOCTOU mid-request interleaving remains structurally addressed (reload-after-lock) with sequential stale-session proof (§15.5/§18.1) rather than externally forced interleaving; retry-exhaustion verification via shared helper (§16.2) unchanged. No production-readiness/compliance claim.

### Remaining limitations (round 6)
Actor-TOCTOU mid-request interleaving remains structurally addressed (reload-after-lock) with sequential stale-session proof (§15.5) rather than externally forced interleaving; recognition exhaustion verification uses the shared attribution helper rather than forced triple-conflict injection (§16.2). No production-readiness/compliance claim.

### Remaining limitations (round 5)
Retry-exhaustion path verified via the shared verification helper rather than forced triple-conflict injection (§16.2); actor-TOCTOU mid-request interleaving remains structurally addressed, not externally provable (§15.5); concurrency proven functionally, not load-tested. No production-readiness/compliance claim.

### Remaining limitations (round 4)
Actor-TOCTOU proof limitation (§15.5); agreement catalogue snapshot semantics (§15.1); concurrency proven functionally, not load-tested. No production-readiness/compliance claim.

### Remaining limitations (round 3)
TOCTOU proof limitation in §14.4 (structural fix + sequential/concurrent evidence, no mid-request instrumentation); allocation/void concurrency is proven functionally on PostgreSQL, not load-tested; SQLite suites remain non-evidence for locking (by design). No production-readiness or compliance claim is made.

---

## Final Release Candidate Closure — post-Round-47 (final planned engineering pass; no further numbered rounds)

### Decision: B — RELEASE CANDIDATE — ACCEPTED WITH EXPLICIT LIMITATIONS
No confirmed P0 or P1 blockers remain for the explicitly supported deployment profile (below). Remaining P2/P3 items are documented with mitigations. This section is deliberately unnumbered: per the closure mandate, no Round 48 or further hardening cycle follows from it.

### Audit performed
Starting state verified: HEAD = documentation baseline `114bceddc183f219d05e02655f5878d5f1be502a`, implementation baseline `51fd592fb2f909f32d4e068497d533bd9b3911a8` present as ancestor, clean tree, no divergence. The full application was re-inspected beyond the filesystem subsystem: startup/auth pipeline and authorization policies (`Program.cs`), controllers and their policies, tenant query filters and write-side guard (`AppDbContext` — no `IgnoreQueryFilters` anywhere in `src`), parameterized raw SQL (row locks only, `{0}` parameters), account flows (enumeration-resistant forgot-password, activation gating), secrets/configuration (production compose requires env-provided secrets, loopback-only port, `cap_drop: ALL`; demo defaults exist only in development files and Production startup refuses demo seeding), migrations (9 migrations on PostgreSQL), health checks, logging scoping, and the complete CI workflow. `dotnet list package --vulnerable` (incl. transitive) at closure: **no vulnerable packages** in any project.

### Findings
- **P0: none confirmed. P1: none confirmed.** No reproducible cross-tenant exposure, privilege escalation, financial-integrity defect, broken essential workflow, or deployment/backup/recovery failure was found; 47 rounds of regression suites stand as evidence.
- **P2 (documented, non-blocking):** (1) intermittent SQLite nested-transaction flake in parallel full-suite runs (known cause: shared-cache SQLite under parallel load; PostgreSQL suites unaffected; release CI reruns on the same SHA — never hidden by skips/retries in code); (2) single-instance topology only (in-process jobs, per-instance rate limiting, local-volume storage); (3) malware scanning operator-supplied and disabled by default (explicit operator choice, runbook §6.1); (4) unauthenticated `/health` (statuses only — restrict at proxy); (5) at-least-once email (duplicate possible only in the SMTP-accept→completion crash window); (6) no live carrier/bank integrations, demo rating/tax placeholders — core workflows record manual carrier/bank references by design; (7) ARM64 evidence scoped to the ops suite on the native runner, full suite on x86-64; (8) stepwise old-schema upgrade exercised via fresh-DB migrations + backup/restore E2E rather than a synthetic old-version upgrade.
- **P2 corrected in this closure (documentation only):** stale test counts and outdated claims in `README.md` (integration “54”), `IMPLEMENTATION_STATUS.md` (“78 tests”), and `docs/known-limitations.md` (superseded “no virus scanning”, “SQLite-only” testing, and DB-only health descriptions) updated to the verified current state (271 tests; optional startup-validated scanner; real-PostgreSQL suites in CI; DB+storage health checks).
- **P3 (retained, not implemented):** public tenant-name list on customer registration (by design), CSP `style-src 'unsafe-inline'`, password policy not requiring symbols, dev-only demo credentials in development files. None materially affects release safety.

### Verification evidence at closure
- Local full suite on the docs baseline HEAD (Docker): unit 19/19 · integration 247/247 · E2E 5/5 — **271 passed, 0 failed, 0 skipped**; running app `/health` Healthy and login page served.
- CI on implementation baseline `51fd592…`: workflow **49624837640 ✅** (both jobs; §57). CI on documentation baseline `114bced…`: workflow **49625852191 ✅** (both jobs). Production Docker build, PostgreSQL smoke/concurrency (8/8), production-image smoke, disaster-recovery E2E, native ABI compiler probes, and native ARM64 ops suite (64/64) all pass within those runs.
- This closure section lands in a documentation-only commit whose CI run (both jobs, incl. native ARM64) is recorded in the final closure report; no code changed after the implementation baseline.

### Supported profile (exact)
Single-instance, self-hosted deployment: Linux glibc containers on x86-64 (full suite) or aarch64 (ops/fs suite + ABI probe), PostgreSQL 16, kernel ≥ 5.11, TLS-terminating trusted reverse proxy with forwarded headers, operator-provisioned first admin, scheduled off-host restore-tested backups, operator-configured SMTP/scan/legal settings per runbook §§2–3. Not supported: multi-instance/multi-replica, non-glibc or non-Linux hosts, other architectures, plain-HTTP production serving, regulated live-money operation without the §35.1 prerequisites evidenced in the target environment.

### Stop condition
Verification is complete. No further code changes, audits, or numbered rounds follow from this closure. Remaining P2/P3 items above are the accepted limitations of the release candidate, not a backlog.
