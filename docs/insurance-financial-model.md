# Insurance Financial Model (BrokerDesk)

## Premium composition

BrokerDesk never stores a bare "total" without components on quotations. For a calculated (illustrative demo) offer:

```
sumInsuredComponent = sumInsured / 1000 × ratePerThousand        (product demo rating)
basePremium         = basePremiumFlat + sumInsuredComponent
subtotal            = basePremium + addOnPremium + policyFee
taxAmount           = subtotal × taxRatePercent / 100
totalPremium        = subtotal + taxAmount
commissionablePremium = subtotal          (tax excluded — carriers pay commission on premium, not tax)
deductibleAmount    = sumInsured × deductiblePercent / 100
```

All values `decimal`, rounded half-away-from-zero to 2dp at each computed step (`MoneyRules.Round`, `PremiumCalculator`). For **manual** carrier offers the agency enters base/add-ons/fee/tax-rate; tax and total are recomputed by the same rules — an entered total can never silently disagree with its parts. Worked example (demo motor product): sum insured 1,800,000 BDT → component 25,200 + flat 8,500 = base 33,700; + fee 500 = 34,200 subtotal/total at 0% tax; commissionable 34,200; deductible 1% = 18,000. (Unit-tested.)

**Illustrative warning:** demo rating fields (`BasePremiumFlat`, `RatePerThousandOfSumInsured`) are fictional configuration on the product, clearly labelled in the UI. Production agencies would replace them with carrier-filed rates or manual offers.

## Premium accounting

- **Receipts** (`Payment` + `FinancialLedgerEntry[PremiumReceipt]`) are recorded against customer and optionally policy. Currency must match a linked policy's currency; cross-currency aggregation is rejected everywhere (reports group by currency).
- **Outstanding receivables** per policy = `Premium` (as endorsed) − Σ recorded receipts. Partial payments are normal.
- **Corrections** are voids: `Payment.Status=Voided` + reversing ledger entry (negative amount) + reversal of un-paid commission. Originals remain visible.

## Commission model

Resolution order: product-specific `CommissionAgreement` → carrier-wide agreement → product `DefaultCommissionPercent`. Type is percentage-of-commissionable-premium or fixed.

**Recognition (simplification, documented):** commission is recognised when premium is received, pro-rated by cumulative paid proportion of the policy premium, capped at the full policy commission:

```
fullCommission      = type(commissionablePremium × percent | fixed)
cumulativeProportion= min(1, (priorReceived + thisPayment) / policyPremium)
targetRecognised    = fullCommission × cumulativeProportion
newEntry            = targetRecognised − alreadyRecognised   (skip if ≤ 0)
```

Each recognition is idempotent per payment (`IdempotencyKey = COMM-PAY-{paymentId}`) and posts a `CommissionEarned` ledger entry — retries cannot double-count revenue (E2E Scenario 3 asserts this). Status: `Recognized` → `Paid` when a carrier payment covers it.

**Carrier payments** (`CommissionPayment` + ledger `CommissionPaid`) allocate FIFO across recognised entries for that carrier+currency; fully-covered entries become `Paid` with `PaidAtUtc`. Partial coverage leaves entries `Recognized` (v1 simplification: allocation is whole-entry FIFO, not split entries).

## Reporting definitions

- **Premium production / GWP:** Σ `Policy.Premium` for policies created in period (per currency).
- **Quote conversion:** (Accepted + Converted quotations) / all quotations in period.
- **Earned commission:** `Recognized + Paid` amounts (per currency). **Paid commission:** cash recorded from carriers.
- **Claims amounts:** estimated (customer/agency estimate), approved (insurer decision), paid (insurer settled) — reported separately, never totalled across currencies.

## Rounding & precision

`numeric(18,2)` columns; `MidpointRounding.AwayFromZero` at 2dp. Percentages are decimals (e.g. `15` means 15%). No floating point in any money path.
