namespace BrokerDesk.Web;

public sealed record LearningTopic(string Slug, string Title, string Teaser, string ContextualHelp, List<(string Heading, string Body)> Sections);

public static class LearningContent
{
    public static readonly List<LearningTopic> Topics = new()
    {
        new("how-insurance-works", "How insurance brokerage works", "From first customer conversation to renewal: who does what, and how money moves.",
            "BrokerDesk mirrors the real brokerage lifecycle. Follow a record's status history at each stage — nothing jumps straight from 'interested' to 'insured'.",
            new()
            {
                ("The players", "The insurer (carrier) bears the risk and pays claims. The agency/broker sells and services policies on behalf of one or more carriers and earns commission. The customer (policyholder) pays the premium. Agents advise and administer; finance staff reconcile money; claims officers coordinate between customer and insurer. Nobody in the agency underwrites risk or approves claims — those decisions belong to the carrier and are recorded here as carrier decisions."),
                ("A motor policy, end to end", "1) The agency collects customer and vehicle details. 2) It requests quotes from carriers. 3) Offers are compared side by side (premium, deductible, limits, exclusions). 4) The customer accepts an offer. 5) The agent prepares a proposal and submits it. 6) The carrier's underwriter approves or declines. 7) Only then is the policy issued with a carrier policy number. 8) The customer pays premium to the agency, which remits it to the carrier (less commission). 9) If an accident happens, the customer reports a claim (FNOL); the agency submits it to the carrier; the carrier assesses and settles. 10) Near expiry, the agency manages renewal."),
                ("Why BrokerDesk is shaped this way", "Every screen in BrokerDesk corresponds to one step above. Statuses prevent skipping steps: a quotation must be accepted before a proposal exists, and a proposal must be carrier-approved before a policy can be issued.")
            }),
        new("glossary", "Insurance glossary", "Plain-language definitions of the terms used across BrokerDesk.",
            "Use this glossary whenever a term appears on a screen. Definitions here match how the fields are used in BrokerDesk.",
            new()
            {
                ("Premium", "The price of insurance cover for a period (usually one year), paid by the policyholder. BrokerDesk stores premium, tax and fee components separately so every total is explainable."),
                ("Sum insured / coverage limit", "The maximum amount the insurer will pay for a covered loss. The deductible is the part of each claim the policyholder bears themselves."),
                ("Exclusions", "Events or circumstances the policy does not cover (for example racing or deliberate damage). Always compare exclusions, not just price."),
                ("Underwriting", "The carrier's process of evaluating a proposed risk and deciding whether to accept it, on what terms, and at what price. BrokerDesk records the carrier's decision; it does not underwrite."),
                ("Endorsement", "A formal change to an issued policy (for example adding a driver or increasing cover), recorded with its own premium adjustment and history."),
                ("FNOL", "First Notification of Loss — the first report that something insured may have been damaged or lost. It starts the claims process."),
                ("Gross written premium (GWP)", "Total premium written by an agency/carrier in a period before reinsurance or refunds. BrokerDesk premium-production reports show this from issued premium fields."),
                ("Commission", "The agency's revenue: a percentage (or fixed amount) of the commissionable premium paid by the carrier under an agreement. Earned when premium is recognised; payable after the carrier confirms the statement; paid when cash is received and reconciled.")
            }),
        new("quotations-and-premiums", "Quotations and premium calculation", "How illustrative premiums are built — and why they are never presented as real prices.",
            "BrokerDesk's calculator is transparent by design: base premium + sum-insured component + add-ons + fees, then tax. Commissionable premium excludes tax.",
            new()
            {
                ("Calculated vs manual offers", "BrokerDesk supports two offer types. Calculated offers use the demo rating configured on the product (flat base + rate per 1,000 of sum insured + add-ons + policy fee, then tax). Manual offers record a quote actually received from a carrier; BrokerDesk recomputes tax and totals so an entered total can never silently disagree with its components."),
                ("Comparing offers properly", "The comparison page lines up total premium, deductible, coverage limit, exclusions and validity side by side. The cheapest premium is often the narrowest cover — check the deductible and exclusions columns before deciding."),
                ("Illustrative means illustrative", "Demo rates are fictional. A real agency's premiums come from each carrier's filed rating manual. BrokerDesk marks calculated offers accordingly and never presents a demo calculation as an insurer-approved price.")
            }),
        new("money-and-commissions", "Money: payments, ledger and commissions", "Receipts, reversals, earned vs payable commission, and reconciliation.",
            "Financial records in BrokerDesk are append-only. Corrections happen through reversal entries, never by editing history.",
            new()
            {
                ("Premium receipts", "When a customer pays, finance records a receipt against the customer and (where known) the policy. The ledger entry is created in the same transaction. Currencies are never mixed: a BDT payment against a USD policy is rejected."),
                ("Partial payments", "A policy can be paid in instalments. Outstanding receivables = premium (including endorsements) minus recorded receipts. Commission recognition follows the money: it is pro-rated by the cumulative proportion of premium received, capped at the full policy commission, and idempotent so a retried request cannot double-count."),
                ("Earned, payable, paid", "Earned/recognised: commission expected based on received premium. Payable: confirmed on a carrier statement as due. Paid: cash received from the carrier and reconciled. BrokerDesk shows recognised and paid separately per currency and allocates carrier payments FIFO to recognised entries."),
                ("Voids and reversals", "Mistakes are corrected by voiding a payment, which writes a reversing ledger entry and reverses un-paid commission. The original record remains visible for audit.")
            }),
        new("policies-and-renewals", "Policies, endorsements and renewals", "Servicing cover after issue, and the renewal work queue.",
            "A background job scans for policies nearing expiry at your agency's configured reminder offsets (default 30/15/7/0 days).",
            new()
            {
                ("Policy lifecycle", "Pending → Active → Expired/Lapsed/Renewed/Cancelled. Endorsements amend cover mid-term and adjust premium; every change is appended to policy history rather than overwritten."),
                ("Renewals", "Retention is where agencies make most of their value. The renewal scan creates one work item per policy per cycle (unique CycleKey) and queues reminder notifications — re-running the job never duplicates either. Agents then contact the customer, obtain a renewal quotation, and record the outcome.")
            }),
        new("claims", "Claims: FNOL to settlement", "How BrokerDesk tracks claims without pretending to decide them.",
            "Claim statuses record the insurer's process. The agency coordinates documents and communication; the carrier decides liability and amount.",
            new()
            {
                ("The claims journey", "Reported (FNOL) → Submitted to insurer → Acknowledged → Under review (possibly information requested) → Approved / partially approved / rejected by the insurer → Settled (paid) → Closed. Estimated, approved and paid amounts are tracked separately because they are different numbers at different times."),
                ("Your role in a claim", "Check the policy was in force on the incident date, gather evidence promptly, submit accurately, chase the insurer, and keep the timeline updated. BrokerDesk shows the full history so the customer, agent and claims officer share one version of events.")
            })
    };

    public static string HelpFor(string context) => context switch
    {
        "Commission" => "Commission is paid by the carrier to the agency as a percentage of the commissionable premium (premium excluding tax). It becomes 'recognised' when premium is received, and 'paid' when the carrier's payment is recorded and reconciled here.",
        "Quotation" => "A quotation is not cover. It is an offer (or an illustrative calculation) that the customer may accept; cover exists only after the carrier approves a proposal and issues a policy.",
        "Claim" => "The agency records the first notification of loss and the carrier's decisions. It does not approve or pay claims itself.",
        "Renewal" => "Renewal items are created automatically by a background scan before expiry. Work the queue oldest-due first and record every customer contact.",
        "Payment" => "Receipts are append-only. To correct a mistake, void the payment — a reversing ledger entry preserves the audit trail.",
        _ => "See the Learning Center for a plain-language explanation of this module and how BrokerDesk uses it."
    };
}
