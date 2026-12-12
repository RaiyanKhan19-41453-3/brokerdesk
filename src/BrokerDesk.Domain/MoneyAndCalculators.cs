namespace BrokerDesk.Domain;

public static class MoneyRules
{
    public static decimal Round(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);

    public static void ValidateCurrency(string? currency)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3 || !currency.Trim().All(char.IsLetter))
            throw new ArgumentException("Currency code must be a 3-letter ISO-style code (for example BDT or USD).", nameof(currency));
    }

    public static void ValidateAmount(decimal amount, string amountName = "Amount")
    {
        if (amount <= 0) throw new ArgumentException($"{amountName} must be greater than zero.");
    }

    public static void EnsureNotNegative(decimal amount, string amountName = "Amount")
    {
        if (amount < 0) throw new ArgumentException($"{amountName} must not be negative.");
    }
}

public sealed record PremiumInput(
    decimal SumInsured,
    decimal BasePremiumFlat,
    decimal RatePerThousandOfSumInsured,
    decimal AddOnPremium,
    decimal PolicyFee,
    decimal TaxRatePercent,
    decimal DeductiblePercent);

public sealed record PremiumBreakdown(
    decimal BasePremium,
    decimal SumInsuredComponent,
    decimal AddOnPremium,
    decimal PolicyFee,
    decimal SubtotalBeforeTax,
    decimal TaxAmount,
    decimal TotalPremium,
    decimal CommissionablePremium,
    decimal DeductibleAmount,
    string CurrencyCode);

/// <summary>
/// Transparent illustrative premium engine. Every component is returned so the UI can
/// explain exactly how a number was produced. Rates come from the configured product,
/// never from hidden constants in controllers.
/// </summary>
public static class PremiumCalculator
{
    public static PremiumBreakdown Calculate(PremiumInput input, string currencyCode)
    {
        MoneyRules.ValidateCurrency(currencyCode);
        if (input.SumInsured <= 0) throw new ArgumentException("Sum insured must be greater than zero.", nameof(input));
        MoneyRules.EnsureNotNegative(input.BasePremiumFlat, "Base premium");
        MoneyRules.EnsureNotNegative(input.RatePerThousandOfSumInsured, "Rate");
        MoneyRules.EnsureNotNegative(input.AddOnPremium, "Add-on premium");
        MoneyRules.EnsureNotNegative(input.PolicyFee, "Policy fee");
        MoneyRules.EnsureNotNegative(input.TaxRatePercent, "Tax rate");
        MoneyRules.EnsureNotNegative(input.DeductiblePercent, "Deductible percent");
        if (input.DeductiblePercent > 100) throw new ArgumentException("Deductible percent cannot exceed 100.");

        var sumComponent = MoneyRules.Round(input.SumInsured / 1000m * input.RatePerThousandOfSumInsured);
        var basePremium = MoneyRules.Round(input.BasePremiumFlat + sumComponent);
        var subtotal = MoneyRules.Round(basePremium + input.AddOnPremium + input.PolicyFee);
        var tax = MoneyRules.Round(subtotal * input.TaxRatePercent / 100m);
        var total = MoneyRules.Round(subtotal + tax);
        var commissionable = subtotal;
        var deductible = MoneyRules.Round(input.SumInsured * input.DeductiblePercent / 100m);

        return new PremiumBreakdown(basePremium, sumComponent, MoneyRules.Round(input.AddOnPremium),
            MoneyRules.Round(input.PolicyFee), subtotal, tax, total, commissionable, deductible,
            currencyCode.Trim().ToUpperInvariant());
    }
}

public static class CommissionCalculator
{
    public static decimal CalculatePercentage(decimal commissionablePremium, decimal percent)
    {
        MoneyRules.EnsureNotNegative(commissionablePremium, "Commissionable premium");
        MoneyRules.EnsureNotNegative(percent, "Commission percent");
        if (percent > 100) throw new ArgumentException("Commission percent cannot exceed 100.");
        return MoneyRules.Round(commissionablePremium * percent / 100m);
    }

    public static decimal Calculate(CommissionType type, decimal commissionablePremium, decimal percent, decimal fixedAmount)
    {
        if (type == CommissionType.Fixed)
        {
            MoneyRules.EnsureNotNegative(fixedAmount, "Fixed commission");
            return MoneyRules.Round(fixedAmount);
        }
        return CalculatePercentage(commissionablePremium, percent);
    }
}
