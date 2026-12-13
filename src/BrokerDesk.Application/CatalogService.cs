using BrokerDesk.Domain;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Application;

public sealed record CarrierUpsert(string Name, string Code, string? Email, string? Phone, string? Website, string? Address, CarrierStatus Status, string? SupportedBusinessLines, string? Notes);

public sealed record ProductUpsert(Guid CarrierId, string Name, BusinessLine BusinessLine, string? Description, string? CoverageSummary, string? Exclusions, string? EligibilityNotes, decimal DefaultSumInsured, decimal MinSumInsured, decimal MaxSumInsured, decimal BasePremiumFlat, decimal RatePerThousandOfSumInsured, decimal DeductiblePercent, decimal PolicyFee, decimal DefaultCommissionPercent, bool IsActive);

public sealed class CatalogService(IApplicationDbContext db, ITenantContext tenant, ITenantUserDirectory userDirectory)
{

    private async Task EnsureStaffActorAsync(CancellationToken ct) =>
        await FinanceActorGuardCore.EnsureActorWithRolesAsync(userDirectory, tenant,
            RoleNames.Staff.Append(RoleNames.PlatformAdministrator).ToArray(), ct);

    public async Task<List<InsuranceCarrier>> ListCarriersAsync(CancellationToken ct = default) =>
        await db.Carriers.OrderBy(c => c.Name).ToListAsync(ct);

    public async Task<InsuranceCarrier> GetCarrierAsync(Guid id, CancellationToken ct = default) =>
        await Guard.RequireFound(db.Carriers.FirstOrDefaultAsync(c => c.Id == id, ct), "Carrier");

    public async Task<InsuranceCarrier> CreateCarrierAsync(CarrierUpsert input, CancellationToken ct = default)
    {
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await EnsureStaffActorAsync(ct);
        if (string.IsNullOrWhiteSpace(input.Name)) throw new BusinessException("Carrier name is required.");
        if (string.IsNullOrWhiteSpace(input.Code)) throw new BusinessException("Carrier code is required.");
        var carrier = new InsuranceCarrier
        {
            TenantId = Guard.RequireTenant(tenant), Name = input.Name.Trim(), Code = input.Code.Trim().ToUpperInvariant(),
            Email = input.Email, Phone = input.Phone, Website = input.Website, Address = input.Address,
            Status = input.Status, SupportedBusinessLines = input.SupportedBusinessLines, Notes = input.Notes
        };
        db.Carriers.Add(carrier);
        await db.SaveChangesAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Carrier.Create", nameof(InsuranceCarrier), carrier.Id.ToString(), carrier.Name, ct);
        await tx.CommitAsync(ct);
        return carrier;
    }

    public async Task<InsuranceCarrier> UpdateCarrierAsync(Guid id, CarrierUpsert input, CancellationToken ct = default)
    {
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await EnsureStaffActorAsync(ct);
        var carrier = await GetCarrierAsync(id, ct);
        await db.Entry(carrier).ReloadAsync(ct);
        carrier.Name = input.Name.Trim(); carrier.Code = input.Code.Trim().ToUpperInvariant();
        carrier.Email = input.Email; carrier.Phone = input.Phone; carrier.Website = input.Website; carrier.Address = input.Address;
        carrier.Status = input.Status; carrier.SupportedBusinessLines = input.SupportedBusinessLines; carrier.Notes = input.Notes;
        carrier.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Carrier.Update", nameof(InsuranceCarrier), carrier.Id.ToString(), carrier.Name, ct);
        await tx.CommitAsync(ct);
        return carrier;
    }

    public async Task<List<InsuranceProduct>> ListProductsAsync(bool activeOnly = false, CancellationToken ct = default)
    {
        var q = db.Products.Include(p => p.Carrier).AsQueryable();
        if (activeOnly) q = q.Where(p => p.IsActive);
        return await q.OrderBy(p => p.Name).ToListAsync(ct);
    }

    public async Task<InsuranceProduct> GetProductAsync(Guid id, CancellationToken ct = default) =>
        await Guard.RequireFound(db.Products.Include(p => p.Carrier).FirstOrDefaultAsync(p => p.Id == id, ct), "Product");

    public async Task<InsuranceProduct> CreateProductAsync(ProductUpsert input, CancellationToken ct = default)
    {
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await EnsureStaffActorAsync(ct);
        ValidateProduct(input);
        await GetCarrierAsync(input.CarrierId, ct);
        var product = new InsuranceProduct
        {
            TenantId = Guard.RequireTenant(tenant), CarrierId = input.CarrierId, Name = input.Name.Trim(),
            BusinessLine = input.BusinessLine, Description = input.Description, CoverageSummary = input.CoverageSummary,
            Exclusions = input.Exclusions, EligibilityNotes = input.EligibilityNotes, DefaultSumInsured = input.DefaultSumInsured,
            MinSumInsured = input.MinSumInsured, MaxSumInsured = input.MaxSumInsured, BasePremiumFlat = input.BasePremiumFlat,
            RatePerThousandOfSumInsured = input.RatePerThousandOfSumInsured, DeductiblePercent = input.DeductiblePercent,
            PolicyFee = input.PolicyFee, DefaultCommissionPercent = input.DefaultCommissionPercent, IsActive = input.IsActive
        };
        db.Products.Add(product);
        await db.SaveChangesAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Product.Create", nameof(InsuranceProduct), product.Id.ToString(), product.Name, ct);
        await tx.CommitAsync(ct);
        return product;
    }

    public async Task<InsuranceProduct> UpdateProductAsync(Guid id, ProductUpsert input, CancellationToken ct = default)
    {
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await EnsureStaffActorAsync(ct);
        ValidateProduct(input);
        var product = await GetProductAsync(id, ct);
        await db.Entry(product).ReloadAsync(ct);
        await GetCarrierAsync(input.CarrierId, ct); // tenant-scoped: foreign/missing carriers rejected before mutation
        product.CarrierId = input.CarrierId; product.Name = input.Name.Trim(); product.BusinessLine = input.BusinessLine;
        product.Description = input.Description; product.CoverageSummary = input.CoverageSummary; product.Exclusions = input.Exclusions;
        product.EligibilityNotes = input.EligibilityNotes; product.DefaultSumInsured = input.DefaultSumInsured;
        product.MinSumInsured = input.MinSumInsured; product.MaxSumInsured = input.MaxSumInsured; product.BasePremiumFlat = input.BasePremiumFlat;
        product.RatePerThousandOfSumInsured = input.RatePerThousandOfSumInsured; product.DeductiblePercent = input.DeductiblePercent;
        product.PolicyFee = input.PolicyFee; product.DefaultCommissionPercent = input.DefaultCommissionPercent; product.IsActive = input.IsActive;
        product.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Product.Update", nameof(InsuranceProduct), product.Id.ToString(), product.Name, ct);
        await tx.CommitAsync(ct);
        return product;
    }

    /// <summary>Resolve the commission agreement in force: product-specific agreement wins over carrier-wide, then product default rate.</summary>
    public async Task<CommissionAgreement?> ResolveAgreementAsync(Guid carrierId, Guid? productId, DateTime atUtc, CancellationToken ct = default)
    {
        var agreements = await db.CommissionAgreements
            .Where(a => a.CarrierId == carrierId && a.IsActive && a.EffectiveFromUtc <= atUtc && (a.EffectiveToUtc == null || a.EffectiveToUtc >= atUtc))
            .OrderByDescending(a => a.ProductId == productId && productId != null)
            .ThenByDescending(a => a.EffectiveFromUtc)
            .ToListAsync(ct);
        return agreements.FirstOrDefault(a => a.ProductId == productId) ?? agreements.FirstOrDefault(a => a.ProductId == null) ?? agreements.FirstOrDefault();
    }

    public async Task<List<CommissionAgreement>> ListAgreementsAsync(Guid? carrierId = null, CancellationToken ct = default)
    {
        var q = db.CommissionAgreements.AsQueryable();
        if (carrierId.HasValue) q = q.Where(a => a.CarrierId == carrierId);
        return await q.OrderByDescending(a => a.EffectiveFromUtc).ToListAsync(ct);
    }

    public async Task<CommissionAgreement> CreateAgreementAsync(CommissionAgreement agreement, CancellationToken ct = default)
    {
        var ownsTx = db.CurrentTransaction is null;
        using var tx = ownsTx ? db.BeginTransaction() : null;
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await EnsureStaffActorAsync(ct);
        agreement.TenantId = Guard.RequireTenant(tenant);
        if (agreement.Type == CommissionType.Percentage && (agreement.Percent < 0 || agreement.Percent > 100))
            throw new BusinessException("Commission percent must be between 0 and 100.");
        db.CommissionAgreements.Add(agreement);
        await db.SaveChangesAsync(ct);
        if (ownsTx) await tx!.CommitAsync(ct);
        return agreement;
    }

    private static void ValidateProduct(ProductUpsert input)
    {
        if (string.IsNullOrWhiteSpace(input.Name)) throw new BusinessException("Product name is required.");
        if (input.DefaultSumInsured <= 0) throw new BusinessException("Default sum insured must be greater than zero.");
        if (input.MaxSumInsured > 0 && input.MinSumInsured > input.MaxSumInsured)
            throw new BusinessException("Minimum sum insured cannot exceed the maximum.");
        if (input.DeductiblePercent < 0 || input.DeductiblePercent > 100)
            throw new BusinessException("Deductible percent must be between 0 and 100.");
        if (input.DefaultCommissionPercent < 0 || input.DefaultCommissionPercent > 100)
            throw new BusinessException("Default commission percent must be between 0 and 100.");
    }
}
