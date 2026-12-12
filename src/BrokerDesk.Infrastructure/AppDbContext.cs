using BrokerDesk.Application;
using BrokerDesk.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace BrokerDesk.Infrastructure;

public class ApplicationUser : IdentityUser<Guid>
{
    public Guid? TenantId { get; set; }
    public Guid? CustomerId { get; set; }
    public string FullName { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public Tenant? Tenant { get; set; }
    public Customer? Customer { get; set; }
}

public class AppDbContext(DbContextOptions<AppDbContext> options, ITenantContext tenantContext)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options), IApplicationDbContext
{
    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<CustomerNote> CustomerNotes => Set<CustomerNote>();
    public DbSet<CustomerActivity> CustomerActivities => Set<CustomerActivity>();
    public DbSet<InsuranceCarrier> Carriers => Set<InsuranceCarrier>();
    public DbSet<InsuranceProduct> Products => Set<InsuranceProduct>();
    public DbSet<CommissionAgreement> CommissionAgreements => Set<CommissionAgreement>();
    public DbSet<Quotation> Quotations => Set<Quotation>();
    public DbSet<QuotationOption> QuotationOptions => Set<QuotationOption>();
    public DbSet<Proposal> Proposals => Set<Proposal>();
    public DbSet<ProposalHistory> ProposalHistories => Set<ProposalHistory>();
    public DbSet<Policy> Policies => Set<Policy>();
    public DbSet<PolicyEndorsement> PolicyEndorsements => Set<PolicyEndorsement>();
    public DbSet<PolicyHistory> PolicyHistories => Set<PolicyHistory>();
    public DbSet<PolicyRenewal> PolicyRenewals => Set<PolicyRenewal>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<FinancialLedgerEntry> LedgerEntries => Set<FinancialLedgerEntry>();
    public DbSet<CommissionEntry> CommissionEntries => Set<CommissionEntry>();
    public DbSet<CommissionPayment> CommissionPayments => Set<CommissionPayment>();
    public DbSet<Claim> Claims => Set<Claim>();
    public DbSet<ClaimHistory> ClaimHistories => Set<ClaimHistory>();
    public DbSet<StoredDocument> Documents => Set<StoredDocument>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    public Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction BeginTransaction() => Database.BeginTransaction();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<ApplicationUser>(b =>
        {
            b.HasOne(u => u.Tenant).WithMany().HasForeignKey(u => u.TenantId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(u => u.Customer).WithMany().HasForeignKey(u => u.CustomerId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<Tenant>(b =>
        {
            b.HasIndex(t => t.Slug).IsUnique();
            b.Property(t => t.DefaultTaxRatePercent).HasPrecision(18, 2);
        });

        // Money / percent columns: fixed precision, never floating point.
        foreach (var entityType in builder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(decimal))
                    property.SetColumnType("numeric(18,2)");
            }
            foreach (var fk in entityType.GetForeignKeys())
                fk.DeleteBehavior = DeleteBehavior.Restrict;
        }

        builder.Entity<Customer>(b =>
        {
            b.HasIndex(c => new { c.TenantId, c.Email }).IsUnique();
            b.HasIndex(c => new { c.TenantId, c.Status });
            b.HasIndex(c => c.AssignedAgentUserId);
        });
        builder.Entity<InsuranceCarrier>(b => b.HasIndex(c => new { c.TenantId, c.Code }).IsUnique());
        builder.Entity<InsuranceProduct>(b => b.HasIndex(p => new { p.TenantId, p.CarrierId, p.IsActive }));
        builder.Entity<Quotation>(b =>
        {
            b.HasIndex(q => new { q.TenantId, q.Number }).IsUnique();
            b.HasIndex(q => new { q.TenantId, q.Status, q.ExpiresAtUtc });
            b.HasOne(q => q.Customer).WithMany().HasForeignKey(q => q.CustomerId);
            b.HasOne(q => q.Product).WithMany().HasForeignKey(q => q.ProductId);
            b.HasMany(q => q.Options).WithOne().HasForeignKey(o => o.QuotationId);
        });
        builder.Entity<QuotationOption>(b => b.HasOne(o => o.Carrier).WithMany().HasForeignKey(o => o.CarrierId));
        builder.Entity<Proposal>(b =>
        {
            b.HasIndex(p => new { p.TenantId, p.Number }).IsUnique();
            b.HasMany(p => p.History).WithOne().HasForeignKey(h => h.ProposalId);
        });
        builder.Entity<Policy>(b =>
        {
            b.HasIndex(p => new { p.TenantId, p.Number }).IsUnique();
            b.HasIndex(p => new { p.TenantId, p.Status, p.EndDateUtc });
            b.HasIndex(p => new { p.TenantId, p.CarrierPolicyNumber });
            b.Property(p => p.RowVersion).IsRowVersion();
            b.HasMany(p => p.Endorsements).WithOne().HasForeignKey(e => e.PolicyId);
            b.HasMany(p => p.History).WithOne().HasForeignKey(h => h.PolicyId);
        });
        builder.Entity<PolicyRenewal>(b =>
        {
            b.HasIndex(r => new { r.TenantId, r.CycleKey }).IsUnique();
            b.HasOne(r => r.Policy).WithMany().HasForeignKey(r => r.PolicyId);
            b.HasOne(r => r.Customer).WithMany().HasForeignKey(r => r.CustomerId);
        });
        builder.Entity<Payment>(b =>
        {
            b.HasIndex(p => new { p.TenantId, p.ReceiptNumber }).IsUnique();
            b.HasIndex(p => new { p.TenantId, p.IdempotencyKey }).IsUnique();
            b.Property(p => p.RowVersion).IsRowVersion();
        });
        builder.Entity<FinancialLedgerEntry>(b => b.HasIndex(l => new { l.TenantId, l.ReferenceType, l.ReferenceId }));
        builder.Entity<CommissionEntry>(b =>
        {
            b.HasIndex(c => c.IdempotencyKey).IsUnique();
            b.HasIndex(c => new { c.TenantId, c.Status, c.CarrierId });
            b.Property(c => c.RowVersion).IsRowVersion();
        });
        builder.Entity<Claim>(b =>
        {
            b.HasIndex(c => new { c.TenantId, c.Number }).IsUnique();
            b.HasIndex(c => new { c.TenantId, c.Status });
            b.HasMany(c => c.History).WithOne().HasForeignKey(h => h.ClaimId);
        });
        builder.Entity<Notification>(b => b.HasIndex(n => n.IdempotencyKey).IsUnique());
        builder.Entity<StoredDocument>(b => b.HasIndex(d => new { d.TenantId, d.EntityType, d.EntityId }));
        builder.Entity<AuditLog>(b => b.HasIndex(a => new { a.TenantId, a.CreatedAtUtc }));

        ApplyTenantFilter<Customer>(builder);
        ApplyTenantFilter<CustomerNote>(builder);
        ApplyTenantFilter<CustomerActivity>(builder);
        ApplyTenantFilter<InsuranceCarrier>(builder);
        ApplyTenantFilter<InsuranceProduct>(builder);
        ApplyTenantFilter<CommissionAgreement>(builder);
        ApplyTenantFilter<Quotation>(builder);
        ApplyTenantFilter<QuotationOption>(builder);
        ApplyTenantFilter<Proposal>(builder);
        ApplyTenantFilter<ProposalHistory>(builder);
        ApplyTenantFilter<Policy>(builder);
        ApplyTenantFilter<PolicyEndorsement>(builder);
        ApplyTenantFilter<PolicyHistory>(builder);
        ApplyTenantFilter<PolicyRenewal>(builder);
        ApplyTenantFilter<Payment>(builder);
        ApplyTenantFilter<FinancialLedgerEntry>(builder);
        ApplyTenantFilter<CommissionEntry>(builder);
        ApplyTenantFilter<CommissionPayment>(builder);
        ApplyTenantFilter<Claim>(builder);
        ApplyTenantFilter<ClaimHistory>(builder);
        ApplyTenantFilter<StoredDocument>(builder);
        ApplyTenantFilter<Notification>(builder);
    }

    /// <summary>
    /// Global query filter: a row is visible only to its own tenant. Platform administrators
    /// (no tenant) bypass the filter for platform-level administration. This is enforced by
    /// EF Core at the data layer for every query, including joins and navigation loads.
    /// </summary>
    private void ApplyTenantFilter<T>(ModelBuilder builder) where T : TenantEntity
    {
        builder.Entity<T>().HasQueryFilter(e => tenantContext.IsPlatformAdmin || e.TenantId == tenantContext.TenantId);
    }

    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        foreach (var entry in ChangeTracker.Entries<TenantEntity>())
        {
            if (entry.State == EntityState.Added && entry.Entity.TenantId == Guid.Empty && tenantContext.TenantId.HasValue)
                entry.Entity.TenantId = tenantContext.TenantId.Value;
            if (entry.State == EntityState.Modified)
                entry.Entity.UpdatedAtUtc = now;
        }
        return await base.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>Design-time factory so EF migrations can be created inside the Docker SDK container.</summary>
public sealed class AppDbContextFactory : Microsoft.EntityFrameworkCore.Design.IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var tenant = new TenantContext();
        tenant.Set(null, null, null, isPlatformAdmin: true);
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
                ?? "Host=localhost;Port=5432;Database=brokerdesk_dev;Username=brokerdesk;Password=brokerdesk_dev_password")
            .Options;
        return new AppDbContext(options, tenant);
    }
}
