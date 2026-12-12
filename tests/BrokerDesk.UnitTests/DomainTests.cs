using BrokerDesk.Domain;

namespace BrokerDesk.UnitTests;

public class PremiumCalculatorTests
{
    private static PremiumInput Sample(decimal tax = 0m, decimal sumInsured = 1_800_000m) =>
        new(SumInsured: sumInsured, BasePremiumFlat: 8500m, RatePerThousandOfSumInsured: 14m,
            AddOnPremium: 0m, PolicyFee: 500m, TaxRatePercent: tax, DeductiblePercent: 1m);

    [Fact]
    public void CalculatesTransparentBreakdown()
    {
        var b = PremiumCalculator.Calculate(Sample(), "BDT");
        // sum component = 1,800,000/1000*14 = 25,200; base = 33,700; subtotal = 34,200; tax 0.
        Assert.Equal(25200m, b.SumInsuredComponent);
        Assert.Equal(33700m, b.BasePremium);
        Assert.Equal(34200m, b.SubtotalBeforeTax);
        Assert.Equal(0m, b.TaxAmount);
        Assert.Equal(34200m, b.TotalPremium);
        Assert.Equal(34200m, b.CommissionablePremium);
        Assert.Equal(18000m, b.DeductibleAmount); // 1% of sum insured
        Assert.Equal("BDT", b.CurrencyCode);
    }

    [Fact]
    public void TaxIsAddedOnTopAndExcludedFromCommissionablePremium()
    {
        var b = PremiumCalculator.Calculate(Sample(tax: 10m), "bdt");
        Assert.Equal(3420m, b.TaxAmount);
        Assert.Equal(37620m, b.TotalPremium);
        Assert.Equal(34200m, b.CommissionablePremium);
    }

    [Fact]
    public void RejectsNonPositiveSumInsured()
    {
        Assert.Throws<ArgumentException>(() => PremiumCalculator.Calculate(Sample(sumInsured: 0m), "BDT"));
    }

    [Fact]
    public void RejectsInvalidCurrency()
    {
        Assert.Throws<ArgumentException>(() => PremiumCalculator.Calculate(Sample(), "BD"));
        Assert.Throws<ArgumentException>(() => PremiumCalculator.Calculate(Sample(), "BDTK"));
        Assert.Throws<ArgumentException>(() => PremiumCalculator.Calculate(Sample(), null!));
    }

    [Fact]
    public void RejectsNegativeComponentsAndExcessiveDeductible()
    {
        var bad = Sample() with { AddOnPremium = -1m };
        Assert.Throws<ArgumentException>(() => PremiumCalculator.Calculate(bad, "BDT"));
        var badDeductible = Sample() with { DeductiblePercent = 101m };
        Assert.Throws<ArgumentException>(() => PremiumCalculator.Calculate(badDeductible, "BDT"));
    }

    [Fact]
    public void RoundingIsHalfAwayFromZero()
    {
        // 1500/1000*0.005 = 0.0075 -> base flat 0 + 0.01 components exercise decimal rounding; assert 2dp outputs.
        var b = PremiumCalculator.Calculate(new PremiumInput(3333m, 0m, 7m, 0m, 0m, 0m, 0m), "USD");
        Assert.Equal(23.33m, b.SumInsuredComponent); // 3.333*7 = 23.331 -> 23.33
        Assert.Equal(23.33m, b.TotalPremium);
    }
}

public class CommissionCalculatorTests
{
    [Fact]
    public void PercentageOfCommissionablePremium()
    {
        Assert.Equal(5130m, CommissionCalculator.CalculatePercentage(34200m, 15m));
    }

    [Fact]
    public void FixedCommissionIgnoresPremium()
    {
        Assert.Equal(2500m, CommissionCalculator.Calculate(CommissionType.Fixed, 999999m, 0m, 2500m));
    }

    [Fact]
    public void RejectsOutOfRangePercent()
    {
        Assert.Throws<ArgumentException>(() => CommissionCalculator.CalculatePercentage(100m, 101m));
        Assert.Throws<ArgumentException>(() => CommissionCalculator.CalculatePercentage(100m, -1m));
        Assert.Throws<ArgumentException>(() => CommissionCalculator.Calculate(CommissionType.Fixed, 100m, 0m, -5m));
    }
}

public class MoneyRulesTests
{
    [Fact]
    public void ValidateAmountRejectsZeroAndNegative()
    {
        Assert.Throws<ArgumentException>(() => MoneyRules.ValidateAmount(0m));
        Assert.Throws<ArgumentException>(() => MoneyRules.ValidateAmount(-10m));
        MoneyRules.ValidateAmount(0.01m);
    }

    [Fact]
    public void RoundUsesMidpointAwayFromZero()
    {
        Assert.Equal(1.01m, MoneyRules.Round(1.005m));
        Assert.Equal(2.68m, MoneyRules.Round(2.675m));
    }
}

public class WorkflowRuleTests
{
    [Fact]
    public void QuotationHappyPath()
    {
        WorkflowRules.EnsureQuotationCanTransition(QuotationStatus.Draft, QuotationStatus.QuotesReceived);
        WorkflowRules.EnsureQuotationCanTransition(QuotationStatus.QuotesReceived, QuotationStatus.Presented);
        WorkflowRules.EnsureQuotationCanTransition(QuotationStatus.Presented, QuotationStatus.Accepted);
        WorkflowRules.EnsureQuotationCanTransition(QuotationStatus.Accepted, QuotationStatus.Converted);
    }

    [Fact]
    public void QuotationCannotSkipAcceptance()
    {
        Assert.Throws<InvalidOperationException>(() =>
            WorkflowRules.EnsureQuotationCanTransition(QuotationStatus.Draft, QuotationStatus.Converted));
        Assert.Throws<InvalidOperationException>(() =>
            WorkflowRules.EnsureQuotationCanTransition(QuotationStatus.Converted, QuotationStatus.Accepted));
    }

    [Fact]
    public void ProposalRequiresCarrierDecisionBeforeIssuance()
    {
        WorkflowRules.EnsureProposalCanTransition(ProposalStatus.Draft, ProposalStatus.Submitted);
        WorkflowRules.EnsureProposalCanTransition(ProposalStatus.UnderReview, ProposalStatus.Approved);
        Assert.Throws<InvalidOperationException>(() =>
            WorkflowRules.EnsureProposalCanTransition(ProposalStatus.Draft, ProposalStatus.Approved));
        Assert.Throws<InvalidOperationException>(() =>
            WorkflowRules.EnsureProposalCanTransition(ProposalStatus.Approved, ProposalStatus.Submitted));
    }

    [Fact]
    public void PolicyTransitions()
    {
        WorkflowRules.EnsurePolicyCanTransition(PolicyStatus.Pending, PolicyStatus.Active);
        WorkflowRules.EnsurePolicyCanTransition(PolicyStatus.Active, PolicyStatus.Renewed);
        Assert.Throws<InvalidOperationException>(() =>
            WorkflowRules.EnsurePolicyCanTransition(PolicyStatus.Cancelled, PolicyStatus.Active));
    }

    [Fact]
    public void ClaimTransitionsFollowInsurerProcess()
    {
        WorkflowRules.EnsureClaimCanTransition(ClaimStatus.Reported, ClaimStatus.SubmittedToInsurer);
        WorkflowRules.EnsureClaimCanTransition(ClaimStatus.UnderReview, ClaimStatus.PartiallyApproved);
        WorkflowRules.EnsureClaimCanTransition(ClaimStatus.Settled, ClaimStatus.Closed);
        Assert.Throws<InvalidOperationException>(() =>
            WorkflowRules.EnsureClaimCanTransition(ClaimStatus.Reported, ClaimStatus.Approved));
        Assert.Throws<InvalidOperationException>(() =>
            WorkflowRules.EnsureClaimCanTransition(ClaimStatus.Closed, ClaimStatus.UnderReview));
    }

    [Fact]
    public void RenewalEligibilityWindow()
    {
        var now = new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);
        Assert.True(WorkflowRules.IsRenewalEligible(PolicyStatus.Active, now.AddDays(10), now));
        Assert.True(WorkflowRules.IsRenewalEligible(PolicyStatus.Expired, now.AddDays(-10), now));
        Assert.False(WorkflowRules.IsRenewalEligible(PolicyStatus.Active, now.AddDays(-40), now));
        Assert.False(WorkflowRules.IsRenewalEligible(PolicyStatus.Cancelled, now.AddDays(5), now));
        Assert.False(WorkflowRules.IsRenewalEligible(PolicyStatus.Renewed, now.AddDays(5), now));
        Assert.False(WorkflowRules.IsRenewalEligible(PolicyStatus.Pending, now.AddDays(5), now));
    }

    [Fact]
    public void RenewalCycleKeyIsStablePerPolicyAndCycle()
    {
        var policyId = Guid.NewGuid();
        var end = new DateTime(2026, 12, 31, 15, 30, 0, DateTimeKind.Utc);
        var key1 = WorkflowRules.RenewalCycleKey(policyId, end);
        var key2 = WorkflowRules.RenewalCycleKey(policyId, end.AddHours(2));
        Assert.Equal(key1, key2);
        Assert.NotEqual(key1, WorkflowRules.RenewalCycleKey(policyId, end.AddDays(1)));
    }

    [Fact]
    public void CustomerAcceptanceRequiresLiveOffer()
    {
        var now = DateTime.UtcNow;
        var q = new Quotation { Status = QuotationStatus.Presented, ExpiresAtUtc = now.AddDays(1) };
        var option = new QuotationOption { ValidUntilUtc = now.AddDays(1) };
        Assert.True(WorkflowRules.CanCustomerAcceptQuotation(q, option, now));

        var expiredOption = new QuotationOption { ValidUntilUtc = now.AddDays(-1) };
        Assert.False(WorkflowRules.CanCustomerAcceptQuotation(q, expiredOption, now));
        Assert.False(WorkflowRules.CanCustomerAcceptQuotation(q, null, now));

        var draft = new Quotation { Status = QuotationStatus.Draft, ExpiresAtUtc = now.AddDays(1) };
        Assert.False(WorkflowRules.CanCustomerAcceptQuotation(draft, option, now));
    }
}
