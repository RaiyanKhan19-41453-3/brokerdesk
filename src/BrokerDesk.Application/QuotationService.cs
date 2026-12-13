using BrokerDesk.Domain;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Application;

public sealed record QuotationCreate(Guid CustomerId, Guid? ProductId, BusinessLine BusinessLine, decimal SumInsured, string CurrencyCode, string? RiskSummary, DateTime DesiredStartDateUtc, int ValidDays);

public sealed record OptionCalculateInput(Guid CarrierId, Guid? ProductId, decimal SumInsured, decimal AddOnPremium, string CurrencyCode);

public sealed record OptionManualInput(Guid CarrierId, string? CarrierQuoteReference, decimal BasePremium, decimal AddOnPremium, decimal PolicyFee, decimal TaxRatePercent, decimal DeductibleAmount, decimal CoverageLimit, string? CoverageNotes, string? ExclusionsNotes, DateTime ValidUntilUtc);

public sealed class QuotationService(IApplicationDbContext db, ITenantContext tenant, CatalogService catalog, NumberService numbers, ITenantUserDirectory userDirectory)
{

    private async Task EnsureStaffActorAsync(CancellationToken ct) =>
        await FinanceActorGuardCore.EnsureActorWithRolesAsync(userDirectory, tenant,
            RoleNames.Staff.Append(RoleNames.PlatformAdministrator).ToArray(), ct);

    public async Task<List<Quotation>> SearchAsync(string? search, QuotationStatus? status, CancellationToken ct = default)
    {
        var q = db.Quotations.Include(x => x.Customer).Include(x => x.Product).AsQueryable();
        if (status.HasValue) q = q.Where(x => x.Status == status);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            q = q.Where(x => x.Number.ToLower().Contains(s) || x.Customer!.Email.ToLower().Contains(s)
                || x.Customer.FirstName.ToLower().Contains(s) || x.Customer.LastName.ToLower().Contains(s));
        }
        return await q.OrderByDescending(x => x.CreatedAtUtc).ToListAsync(ct);
    }

    public async Task<Quotation> GetAsync(Guid id, CancellationToken ct = default)
    {
        var q = await Guard.RequireFound(db.Quotations.Include(x => x.Customer).Include(x => x.Product)
            .Include(x => x.Options).ThenInclude(o => o.Carrier)
            .FirstOrDefaultAsync(x => x.Id == id, ct), "Quotation");
        return q;
    }

    public async Task<Quotation> CreateAsync(QuotationCreate input, CancellationToken ct = default)
    {
        MoneyRules.ValidateCurrency(input.CurrencyCode);
        if (input.SumInsured <= 0) throw new BusinessException("Sum insured must be greater than zero.");
        var guard = Guard.RequireTenant(tenant);
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(guard, ct);
        await EnsureStaffActorAsync(ct);
        var customer = await db.Customers.FirstOrDefaultAsync(c => c.Id == input.CustomerId, ct)
            ?? throw new BusinessException("Customer was not found.");
        if (input.ProductId.HasValue)
            await catalog.GetProductAsync(input.ProductId.Value, ct); // tenant-filtered: foreign/missing products rejected
        var tenantId = guard;
        var number = await numbers.NextAsync(NumberService.Quotation, "QT", () => numbers.MaxQuotationSuffixAsync(ct), ct);
        var quotation = new Quotation
        {
            TenantId = tenantId,
            Number = number,
            CustomerId = customer.Id, ProductId = input.ProductId, BusinessLine = input.BusinessLine,
            SumInsured = input.SumInsured, CurrencyCode = input.CurrencyCode.Trim().ToUpperInvariant(),
            RiskSummary = input.RiskSummary, DesiredStartDateUtc = DateTime.SpecifyKind(input.DesiredStartDateUtc, DateTimeKind.Utc),
            ExpiresAtUtc = DateTime.UtcNow.AddDays(Math.Max(1, input.ValidDays)),
            AssignedAgentUserId = tenant.UserId ?? customer.AssignedAgentUserId
        };
        db.Quotations.Add(quotation);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Quotation.Create", nameof(Quotation), quotation.Id.ToString(), quotation.Number, ct);
        return quotation;
    }

    /// <summary>Illustrative calculation from the configured product rating. The breakdown is stored and shown to the customer.</summary>
    public async Task<QuotationOption> AddCalculatedOptionAsync(Guid quotationId, OptionCalculateInput input, CancellationToken ct = default)
    {
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await EnsureStaffActorAsync(ct);
        await db.LockQuotationRowAsync(quotationId, ct);
        var quotation = await GetAsync(quotationId, ct);
        await db.Entry(quotation).ReloadAsync(ct);
        var productId = input.ProductId ?? quotation.ProductId;
        if (productId is null) throw new BusinessException("Select a product before calculating an illustrative premium.");
        var product = await catalog.GetProductAsync(productId.Value, ct);
        await catalog.GetCarrierAsync(input.CarrierId, ct);
        var taxRate = await GetTenantTaxRateAsync(quotation.TenantId, ct);
        var breakdown = PremiumCalculator.Calculate(new PremiumInput(
            input.SumInsured, product.BasePremiumFlat, product.RatePerThousandOfSumInsured,
            input.AddOnPremium, product.PolicyFee, taxRate, product.DeductiblePercent), input.CurrencyCode);

        var option = new QuotationOption
        {
            TenantId = quotation.TenantId, QuotationId = quotation.Id, CarrierId = input.CarrierId,
            BasePremium = breakdown.BasePremium, AddOnPremium = breakdown.AddOnPremium, PolicyFee = breakdown.PolicyFee,
            TaxRatePercent = taxRate, TaxAmount = breakdown.TaxAmount, TotalPremium = breakdown.TotalPremium,
            CommissionablePremium = breakdown.CommissionablePremium, CoverageLimit = input.SumInsured,
            DeductibleAmount = breakdown.DeductibleAmount, CurrencyCode = breakdown.CurrencyCode,
            CoverageNotes = $"Illustrative calculation based on {product.Name} demo rating (base flat + rate per 1,000 of sum insured). Not an insurer-approved price.",
            ValidUntilUtc = quotation.ExpiresAtUtc
        };
        db.QuotationOptions.Add(option);
        if (quotation.Status == QuotationStatus.Draft)
            WorkflowRules.EnsureQuotationCanTransition(quotation.Status, QuotationStatus.QuotesReceived);
        if (quotation.Status == QuotationStatus.Draft) quotation.Status = QuotationStatus.QuotesReceived;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Quotation.CalculateOption", nameof(QuotationOption), option.Id.ToString(), $"{quotation.Number} / {input.CarrierId}", ct);
        return option;
    }

    /// <summary>Record a manually received insurer quotation. Tax and total are recomputed transparently, never trusted from input.</summary>
    public async Task<QuotationOption> AddManualOptionAsync(Guid quotationId, OptionManualInput input, CancellationToken ct = default)
    {
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await EnsureStaffActorAsync(ct);
        await db.LockQuotationRowAsync(quotationId, ct);
        var quotation = await GetAsync(quotationId, ct);
        await db.Entry(quotation).ReloadAsync(ct);
        await catalog.GetCarrierAsync(input.CarrierId, ct);
        MoneyRules.EnsureNotNegative(input.BasePremium, "Base premium");
        MoneyRules.EnsureNotNegative(input.AddOnPremium, "Add-on premium");
        MoneyRules.EnsureNotNegative(input.PolicyFee, "Policy fee");
        MoneyRules.EnsureNotNegative(input.TaxRatePercent, "Tax rate");
        var subtotal = MoneyRules.Round(input.BasePremium + input.AddOnPremium + input.PolicyFee);
        var tax = MoneyRules.Round(subtotal * input.TaxRatePercent / 100m);
        var option = new QuotationOption
        {
            TenantId = quotation.TenantId, QuotationId = quotation.Id, CarrierId = input.CarrierId,
            CarrierQuoteReference = input.CarrierQuoteReference, BasePremium = input.BasePremium,
            AddOnPremium = input.AddOnPremium, PolicyFee = input.PolicyFee, TaxRatePercent = input.TaxRatePercent,
            TaxAmount = tax, TotalPremium = MoneyRules.Round(subtotal + tax), CommissionablePremium = subtotal,
            CoverageLimit = input.CoverageLimit, DeductibleAmount = input.DeductibleAmount,
            CurrencyCode = quotation.CurrencyCode, CoverageNotes = input.CoverageNotes, ExclusionsNotes = input.ExclusionsNotes,
            ValidUntilUtc = DateTime.SpecifyKind(input.ValidUntilUtc, DateTimeKind.Utc)
        };
        db.QuotationOptions.Add(option);
        if (quotation.Status == QuotationStatus.Draft) quotation.Status = QuotationStatus.QuotesReceived;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Quotation.ManualOption", nameof(QuotationOption), option.Id.ToString(), quotation.Number, ct);
        return option;
    }

    public async Task MarkPresentedAsync(Guid quotationId, CancellationToken ct = default)
    {
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await EnsureStaffActorAsync(ct);
        await db.LockQuotationRowAsync(quotationId, ct);
        var q = await GetAsync(quotationId, ct);
        await db.Entry(q).ReloadAsync(ct);
        if (!q.Options.Any()) throw new BusinessException("Add at least one carrier option before presenting the quotation.");
        WorkflowRules.EnsureQuotationCanTransition(q.Status, QuotationStatus.Presented);
        q.Status = QuotationStatus.Presented; q.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task AcceptAsync(Guid quotationId, Guid optionId, string? notes, CancellationToken ct = default)
    {
        var tenantId = Guard.RequireTenant(tenant);
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(tenantId, ct);
        await db.LockQuotationRowAsync(quotationId, ct);
        var q = await GetAsync(quotationId, ct);
        var actor = await FinanceActorGuardCore.EnsureActorInCurrentTenantAsync(userDirectory, tenant, ct);
        var isOwningCustomer = actor.CustomerId.HasValue && actor.CustomerId.Value == q.CustomerId;
        var isStaff = actor.Roles.Intersect(RoleNames.Staff.Append(RoleNames.PlatformAdministrator)).Any();
        if (!isOwningCustomer && !isStaff)
            throw new BusinessException("Only the customer who owns this quotation or authorized staff can accept an offer.");
        var option = q.Options.FirstOrDefault(o => o.Id == optionId)
            ?? throw new BusinessException("The selected offer was not found on this quotation.");
        if (!WorkflowRules.CanCustomerAcceptQuotation(q, option, DateTime.UtcNow))
            throw new BusinessException("This quotation cannot be accepted in its current state or the selected offer has expired.");
        q.SelectedOptionId = optionId;
        foreach (var o in q.Options) o.IsSelected = o.Id == optionId;
        q.CustomerDecisionNotes = notes; q.AcceptedAtUtc = DateTime.UtcNow;
        WorkflowRules.EnsureQuotationCanTransition(q.Status, QuotationStatus.Accepted);
        q.Status = QuotationStatus.Accepted;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Quotation.Accept", nameof(Quotation), q.Id.ToString(), q.Number, ct);
    }

    public async Task RejectAsync(Guid quotationId, string? notes, CancellationToken ct = default)
    {
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await EnsureStaffActorAsync(ct);
        await db.LockQuotationRowAsync(quotationId, ct);
        var q = await GetAsync(quotationId, ct);
        await db.Entry(q).ReloadAsync(ct);
        WorkflowRules.EnsureQuotationCanTransition(q.Status, QuotationStatus.Rejected);
        q.Status = QuotationStatus.Rejected; q.CustomerDecisionNotes = notes;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>System sweep (no acting user): expires quotations in the caller's tenant scope. Intentionally not actor-guarded — invoked by system/background contexts only, never by end-user requests.</summary>
    public async Task ExpireOverdueAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var overdue = await db.Quotations
            .Where(q => (q.Status == QuotationStatus.Draft || q.Status == QuotationStatus.QuotesReceived || q.Status == QuotationStatus.Presented) && q.ExpiresAtUtc < now)
            .ToListAsync(ct);
        foreach (var q in overdue) q.Status = QuotationStatus.Expired;
        if (overdue.Any()) await db.SaveChangesAsync(ct);
    }

    private async Task<decimal> GetTenantTaxRateAsync(Guid tenantId, CancellationToken ct)
    {
        var t = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(x => x.Id == tenantId, ct);
        return t?.DefaultTaxRatePercent ?? 0m;
    }
}
