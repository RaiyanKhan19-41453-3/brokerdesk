# Insurance Business Workflows (as implemented in BrokerDesk)

## 1. Customer → quotation → policy

```mermaid
flowchart TD
    A[Lead / customer created] --> B[Quotation request<br/>risk information]
    B --> C[Carrier offers<br/>calculated demo or manual]
    C --> D[Side-by-side comparison]
    D -->|customer accepts an offer| E[Proposal<br/>+ document checklist]
    E --> F[Submitted to carrier]
    F --> G{Carrier underwriting}
    G -->|more info| F
    G -->|declined| X[Proposal rejected]
    G -->|approved| H[Policy issued<br/>carrier policy no.]
    H --> I[Premium receipts]
    I --> J[Commission recognised]
    J --> K[Carrier commission payment<br/>reconciled]
    H --> L[Servicing: endorsements]
    H --> M[Renewal queue before expiry]
```

State rules enforced by `WorkflowRules`: quotation Draft→QuotesReceived→Presented→Accepted→Converted; proposal Draft→Submitted→(UnderReview↔InfoRequested)→Approved/Rejected; policy issuance requires proposal `Approved`.

## 2. Renewal workflow

```mermaid
flowchart TD
    P[Active policy] --> S{Background scan<br/>within reminder window?}
    S -->|first time in cycle| R[Create PolicyRenewal<br/>unique CycleKey]
    S -->|already exists| S
    R --> N[Queue reminder notification<br/>idempotent per stage]
    N --> Q[Agency works queue:<br/>Contacted → Quoted]
    Q -->|renewed| RP[New policy / renewed record]
    Q -->|declined| D[Marked declined]
    Q -->|no response| LA[Policy lapses at expiry]
```

Reminder offsets are tenant-configurable (`Tenant.RenewalReminderDays`, default `30,15,7,0`). Re-running the scan creates no duplicates (unique `(TenantId, CycleKey)` + notification idempotency keys) — covered by E2E Scenario 2.

## 3. Payment & commission workflow

```mermaid
sequenceDiagram
    participant Cust as Customer
    participant Fin as Finance officer
    participant BD as BrokerDesk
    participant Carr as Carrier (manual record)
    Cust->>Fin: pays premium (full/partial)
    Fin->>BD: Record receipt (idempotency key, currency checked)
    BD->>BD: Ledger entry PremiumReceipt
    BD->>BD: Recognise commission pro-rata<br/>(idempotent per payment)
    Carr->>Fin: commission statement/payment
    Fin->>BD: Record carrier payment
    BD->>BD: Allocate FIFO → entries Paid
    Note over BD: Mistakes: Void payment → reversing<br/>ledger entry + unpaid commission reversed
```

## 4. Claims workflow

```mermaid
flowchart LR
    FNOL[FNOL reported<br/>staff or portal] --> SUB[Submitted to insurer]
    SUB --> ACK[Acknowledged]
    ACK --> REV[Under review]
    REV -->|needs documents| INFO[Info required] --> REV
    REV --> APP[Approved / partially approved<br/>insurer decision]
    REV --> REJ[Rejected<br/>insurer decision]
    APP --> SET[Settled<br/>paid amount recorded]
    SET --> CLO[Closed]
    REJ --> CLO
```

BrokerDesk records insurer references and amounts; the customer is emailed queued updates on transitions. Estimated ≠ approved ≠ paid are stored separately.

## 5. Documents & notifications (cross-cutting)

Uploads from customer/policy/claim contexts land in private storage with metadata (category, SHA-256, uploader). Notifications (renewal reminders, receipts, claim updates, invitations, password resets) are queued in-table, dispatched by SMTP, and only marked `Sent` on server acceptance; failures retain reasons for the notifications history screen.
