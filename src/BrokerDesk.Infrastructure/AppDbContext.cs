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
    public DbSet<CommissionPaymentAllocation> CommissionPaymentAllocations => Set<CommissionPaymentAllocation>();
    public DbSet<CommissionAllocationReversal> CommissionAllocationReversals => Set<CommissionAllocationReversal>();
    public DbSet<TenantSequence> TenantSequences => Set<TenantSequence>();
    public DbSet<Claim> Claims => Set<Claim>();
    public DbSet<ClaimHistory> ClaimHistories => Set<ClaimHistory>();
    public DbSet<StoredDocument> Documents => Set<StoredDocument>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    public Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction BeginTransaction() => Database.BeginTransaction();
    public Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? CurrentTransaction => Database.CurrentTransaction;
    public bool IsPostgreSql => Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;
    public void DetachAll() => ChangeTracker.Clear();
    public override Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry Entry(object entity) => base.Entry(entity);

    public async Task LockPolicyRowAsync(Guid policyId, CancellationToken ct = default)
    {
        if (!IsPostgreSql) return;
        // SELECT ... FOR UPDATE: competing transactions block on this row until the holder commits/rolls back.
        await Database.ExecuteSqlRawAsync("SELECT \"Id\" FROM \"Policies\" WHERE \"Id\" = {0} FOR UPDATE", new object[] { policyId }, ct);
    }

    public async Task LockTenantRowAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (!IsPostgreSql) return;
        await Database.ExecuteSqlRawAsync("SELECT \"Id\" FROM \"Tenants\" WHERE \"Id\" = {0} FOR UPDATE", new object[] { tenantId }, ct);
    }

    public async Task LockCarrierRowAsync(Guid carrierId, CancellationToken ct = default)
    {
        if (!IsPostgreSql) return;
        await Database.ExecuteSqlRawAsync("SELECT \"Id\" FROM \"Carriers\" WHERE \"Id\" = {0} FOR UPDATE", new object[] { carrierId }, ct);
    }

    public async Task LockPaymentRowAsync(Guid paymentId, CancellationToken ct = default)
    {
        if (!IsPostgreSql) return;
        await Database.ExecuteSqlRawAsync("SELECT \"Id\" FROM \"Payments\" WHERE \"Id\" = {0} FOR UPDATE", new object[] { paymentId }, ct);
    }

    public async Task LockClaimRowAsync(Guid claimId, CancellationToken ct = default)
    {
        if (!IsPostgreSql) return;
        await Database.ExecuteSqlRawAsync("SELECT \"Id\" FROM \"Claims\" WHERE \"Id\" = {0} FOR UPDATE", new object[] { claimId }, ct);
    }

    public async Task LockProposalRowAsync(Guid proposalId, CancellationToken ct = default)
    {
        if (!IsPostgreSql) return;
        await Database.ExecuteSqlRawAsync("SELECT \"Id\" FROM \"Proposals\" WHERE \"Id\" = {0} FOR UPDATE", new object[] { proposalId }, ct);
    }

    public async Task LockQuotationRowAsync(Guid quotationId, CancellationToken ct = default)
    {
        if (!IsPostgreSql) return;
        await Database.ExecuteSqlRawAsync("SELECT \"Id\" FROM \"Quotations\" WHERE \"Id\" = {0} FOR UPDATE", new object[] { quotationId }, ct);
    }

    public async Task LockCommissionEntryRowAsync(Guid entryId, CancellationToken ct = default)
    {
        if (!IsPostgreSql) return;
        await Database.ExecuteSqlRawAsync("SELECT \"Id\" FROM \"CommissionEntries\" WHERE \"Id\" = {0} FOR UPDATE", new object[] { entryId }, ct);
    }

    public async Task LockUserRowAsync(Guid userId, CancellationToken ct = default)
    {
        if (!IsPostgreSql) return;
        await Database.ExecuteSqlRawAsync("SELECT \"Id\" FROM \"AspNetUsers\" WHERE \"Id\" = {0} FOR UPDATE", new object[] { userId }, ct);
    }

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
        });

        // Deliberate decimal precision (never floating point):
        // - monetary values: numeric(18,2)
        // - percentages and per-thousand rating factors: numeric(9,4) so configured
        //   rates such as 12.3456 are not silently rounded to two places.
        foreach (var entityType in builder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(decimal))
                {
                    var isRate = property.Name.EndsWith("Percent", StringComparison.Ordinal)
                        || property.Name == nameof(InsuranceProduct.RatePerThousandOfSumInsured);
                    property.SetColumnType(isRate ? "numeric(9,4)" : "numeric(18,2)");
                }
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
        builder.Entity<InsuranceCarrier>(b => b.HasIndex(c => new { c.Id, c.TenantId }).IsUnique());
        builder.Entity<InsuranceProduct>(b =>
        {
            b.HasIndex(p => new { p.TenantId, p.CarrierId, p.IsActive });
            // Tenant consistency enforced by the database: a product can only reference a carrier of the same tenant.
            b.HasOne(p => p.Carrier).WithMany()
                .HasForeignKey(p => new { p.CarrierId, p.TenantId })
                .HasPrincipalKey(c => new { c.Id, c.TenantId });
        });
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
            b.HasIndex(p => new { p.TenantId, p.QuotationId }).IsUnique();
            b.HasMany(p => p.History).WithOne().HasForeignKey(h => h.ProposalId);
        });
        builder.Entity<Policy>(b =>
        {
            b.HasIndex(p => new { p.TenantId, p.Number }).IsUnique();
            b.HasIndex(p => new { p.TenantId, p.Status, p.EndDateUtc });
            b.HasIndex(p => new { p.TenantId, p.CarrierPolicyNumber });
            b.HasIndex(p => new { p.TenantId, p.ProposalId }).IsUnique();
            if (IsPostgreSql) b.Property<uint>("xmin").IsRowVersion(); // PostgreSQL system column; SQLite has none (locks/tx still apply in tests)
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
            if (IsPostgreSql) b.Property<uint>("xmin").IsRowVersion(); // PostgreSQL system column; SQLite has none (locks/tx still apply in tests)
        });
        builder.Entity<FinancialLedgerEntry>(b => b.HasIndex(l => new { l.TenantId, l.ReferenceType, l.ReferenceId }));
        builder.Entity<CommissionEntry>(b =>
        {
            b.HasIndex(c => c.IdempotencyKey).IsUnique();
            b.HasIndex(c => new { c.TenantId, c.Status, c.CarrierId });
            if (IsPostgreSql) b.Property<uint>("xmin").IsRowVersion(); // PostgreSQL system column; SQLite has none (locks/tx still apply in tests)
        });
        builder.Entity<Claim>(b =>
        {
            b.HasIndex(c => new { c.TenantId, c.Number }).IsUnique();
            b.HasIndex(c => new { c.TenantId, c.Status });
            b.HasMany(c => c.History).WithOne().HasForeignKey(h => h.ClaimId);
        });
        builder.Entity<CommissionPayment>(b => b.HasIndex(p => new { p.Id, p.TenantId }).IsUnique());
        builder.Entity<CommissionEntry>(b => b.HasIndex(c => new { c.Id, c.TenantId }).IsUnique());
        builder.Entity<CommissionPaymentAllocation>(b =>
        {
            b.HasIndex(a => new { a.Id, a.CommissionEntryId, a.CommissionPaymentId, a.TenantId }).IsUnique();
            b.ToTable(t => t.HasCheckConstraint("CK_Allocations_Amount_Positive", "\"Amount\" > 0"));
            b.HasOne(a => a.CommissionPayment).WithMany(p => p.Allocations)
                .HasForeignKey(a => new { a.CommissionPaymentId, a.TenantId })
                .HasPrincipalKey(p => new { p.Id, p.TenantId });
            b.HasOne(a => a.CommissionEntry).WithMany()
                .HasForeignKey(a => new { a.CommissionEntryId, a.TenantId })
                .HasPrincipalKey(c => new { c.Id, c.TenantId });
        });
        builder.Entity<TenantSequence>(b => b.HasIndex(s => new { s.TenantId, s.SequenceName }).IsUnique());
        builder.Entity<CommissionAllocationReversal>(b =>
        {
            b.HasIndex(r => r.CommissionEntryId);
            // The reversal's denormalised entry/payment/tenant identifiers must agree with the
            // referenced allocation — enforced by the database, not just application logic.
            b.ToTable(t => t.HasCheckConstraint("CK_Reversals_Amount_Positive", "\"Amount\" > 0"));
            b.HasOne(r => r.Allocation).WithMany()
                .HasForeignKey(r => new { r.AllocationId, r.CommissionEntryId, r.CommissionPaymentId, r.TenantId })
                .HasPrincipalKey(a => new { a.Id, a.CommissionEntryId, a.CommissionPaymentId, a.TenantId });
        });
        builder.Entity<CommissionEntry>(b => b.HasIndex(c => c.ReversesEntryId));
        builder.Entity<Notification>(b =>
        {
            b.HasIndex(n => n.IdempotencyKey).IsUnique();
            b.HasIndex(n => new { n.Status, n.NextAttemptAtUtc });
        });
        builder.Entity<StoredDocument>(b => b.HasIndex(d => new { d.TenantId, d.EntityType, d.EntityId }));
        builder.Entity<AuditLog>(b =>
        {
            b.HasIndex(a => new { a.TenantId, a.CreatedAtUtc });
            // Tenantless (platform) audit rows are visible only to platform administrators;
            // agency users see only their own tenant's rows. Enforced for every query.
            b.HasQueryFilter(a => tenantContext.IsPlatformAdmin || a.TenantId == tenantContext.TenantId);
        });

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
        ApplyTenantFilter<CommissionPaymentAllocation>(builder);
        ApplyTenantFilter<CommissionAllocationReversal>(builder);
        ApplyTenantFilter<TenantSequence>(builder);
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

    /// <summary>
    /// Write-side tenant enforcement (complementing the read-side query filters):
    /// non-platform actors may only insert rows for their own tenant and may never
    /// change a row's TenantId. Platform administrators (and provisioning/seed under a
    /// platform context) bypass, by design and only there.
    /// </summary>
    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        foreach (var entry in ChangeTracker.Entries<TenantEntity>())
        {
            if (entry.State == EntityState.Added)
            {
                if (entry.Entity.TenantId == Guid.Empty)
                {
                    if (tenantContext.TenantId.HasValue)
                        entry.Entity.TenantId = tenantContext.TenantId.Value;
                    else if (!tenantContext.IsPlatformAdmin)
                        throw new InvalidOperationException("Cannot create a tenant record without an agency context.");
                }
                else if (!tenantContext.IsPlatformAdmin && tenantContext.TenantId.HasValue
                    && entry.Entity.TenantId != tenantContext.TenantId.Value)
                {
                    throw new InvalidOperationException("Cross-tenant write rejected: new records must belong to the current agency.");
                }
                else if (!tenantContext.IsPlatformAdmin && !tenantContext.TenantId.HasValue)
                {
                    throw new InvalidOperationException("Cannot create a tenant record without an agency context.");
                }
            }
            if (entry.State == EntityState.Modified)
            {
                entry.Entity.UpdatedAtUtc = now;
                if (!tenantContext.IsPlatformAdmin)
                {
                    var originalTenantId = entry.OriginalValues.GetValue<Guid>(nameof(TenantEntity.TenantId));
                    if (entry.Entity.TenantId != originalTenantId)
                        throw new InvalidOperationException("Tenant ownership of a record cannot be changed.");
                }
            }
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
