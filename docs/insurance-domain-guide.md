# Insurance Domain Guide — how brokerage actually works

*Written for a software engineer learning the industry. BrokerDesk implements this lifecycle; the [Learning Center](../src/BrokerDesk.Web/LearningContent.cs) in the app teaches the same material in context.*

## 1. The industry in one page

Insurance transfers risk: many policyholders pay premiums into a pool; the few who suffer insured losses are paid from it. Three kinds of business matter here:

- **Insurer / carrier / insurance company** — bears the risk, prices it (underwriting + rating), issues policies, assesses and pays claims. Examples in BrokerDesk seed data are fictional demos.
- **Agency / brokerage** — an intermediary selling on behalf of one or more carriers. Agencies earn **commission** from carriers and service customers between purchase and renewal. BrokerDesk is built for agencies.
- **Customer / policyholder** — buys cover, pays premium, reports claims. The *insured* is whoever/whatever is covered (often the policyholder; sometimes a family member, employee or asset). A *beneficiary* receives a payout in life cover.

Money flow: customer → premium → (agency collects, keeps commission, remits balance) → carrier. On a claim: carrier → settlement → beneficiary/customer. The agency's revenue is commission, not premium.

## 2. Worked example: motor insurance, end to end

1. **Lead & customer record.** Tanvir owns a Toyota. The agency records his details and vehicle (make, year, value, use, driver history) — risk information.
2. **Quotation requests.** The agent asks carriers for prices. Each returns an offer (premium, deductible/excess, limit, exclusions, validity). Agencies may also compute *indicative* premiums from rating factors — BrokerDesk's demo calculator does exactly this and labels it illustrative.
3. **Comparison & choice.** Offers are compared on total premium **and** deductible, coverage limit and exclusions — cheapest is not automatically best. The customer accepts one offer.
4. **Proposal.** The accepted offer becomes a formal **proposal** with a document checklist (licence, ID, registration). Acceptance by the customer does **not** create cover.
5. **Underwriting.** The carrier evaluates the risk: accept, accept with conditions/loadings, request more information, or decline. Only carrier approval leads to issuance.
6. **Issuance.** The carrier issues the policy with its own policy number. BrokerDesk records number, term, sum insured, premium breakdown and documents.
7. **Premium collection.** The customer pays the agency (possibly in instalments). The agency records receipts and remits to the carrier net of commission per its agreement.
8. **Servicing.** Changes mid-term (add a driver, increase limit) are **endorsements** with adjusted premium. The policy record keeps full history.
9. **Claim.** After an accident the customer gives **first notification of loss (FNOL)**. The agency submits documents to the carrier; a loss adjuster/surveyor may inspect; the carrier decides liability and amount (**approved**), then pays (**settled**). Estimated, approved and paid amounts differ — BrokerDesk tracks all three.
10. **Renewal.** Near expiry the agency re-quotes and renews (or the customer declines/lapses). Renewal reminders at 30/15/7/0 days are typical agency practice — BrokerDesk automates the queue.

## 3. Roles inside an agency (BrokerDesk roles)

| Role | Typical work |
|---|---|
| Agency owner / administrator | Runs the firm, users, reports, agreements |
| Agent / broker | Customers, quotations, proposals, renewals |
| Operations officer | Documents, servicing, endorsements |
| Finance officer | Receipts, ledger, commission reconciliation |
| Claims officer | FNOL intake, insurer liaison, evidence chasing |
| Customer (portal) | Own policies/offers/payments/claims |

## 4. Business lines in BrokerDesk v1

Motor (own-damage/third-party/fleet), travel, property/home, SME/business packs, and a health demo product. The product model is config-driven (coverage text, exclusions, limits, deductible %, fee, demo rating, default commission) so new lines are data, not code.

## 5. Key BrokerDesk modelling choices

- A **quotation** can hold many **options** (one per carrier); exactly one may be selected/accepted.
- A **proposal** references one accepted option; a **policy** references the approved proposal. State machines in `WorkflowRules` forbid skipping steps.
- Money always carries a **currency code**; different currencies are never summed together.
- Carrier decisions (underwriting outcome, claim outcome) are recorded as *received from carrier*, with carrier references — the agency never fabricates them.

## 6. What BrokerDesk is not

Not a carrier core system: no risk-bearing, no filed rating manuals, no claim adjudication, no reinsurance, no regulatory reporting. A commercial version would integrate carrier APIs/portals per agreement and adopt jurisdiction tax/disclosure rules configured per tenant (demo default: BDT, no default tax).
