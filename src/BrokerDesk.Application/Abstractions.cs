using System.Runtime.CompilerServices;
using BrokerDesk.Domain;
using Microsoft.EntityFrameworkCore;
[assembly: InternalsVisibleTo("BrokerDesk.IntegrationTests")]

namespace BrokerDesk.Application;

/// <summary>
/// Ambient tenant/user context. In web requests it is populated from the authenticated
/// user's claims by middleware; in background jobs it is set per-tenant inside a scope.
/// The EF query filters in the infrastructure DbContext read this context, which makes
/// tenant isolation a data-layer security boundary rather than UI filtering.
/// </summary>
public interface ITenantContext
{
    Guid? TenantId { get; }
    Guid? UserId { get; }
    string? UserName { get; }
    Guid? CustomerId { get; }
    bool IsPlatformAdmin { get; }
    bool IsCustomer { get; }
    void Set(Guid? tenantId, Guid? userId, string? userName, bool isPlatformAdmin = false, bool isCustomer = false, Guid? customerId = null);
    void Clear();
}

public sealed class TenantContext : ITenantContext
{
    public Guid? TenantId { get; private set; }
    public Guid? UserId { get; private set; }
    public string? UserName { get; private set; }
    public Guid? CustomerId { get; private set; }
    public bool IsPlatformAdmin { get; private set; }
    public bool IsCustomer { get; private set; }

    public void Set(Guid? tenantId, Guid? userId, string? userName, bool isPlatformAdmin = false, bool isCustomer = false, Guid? customerId = null)
    {
        TenantId = tenantId; UserId = userId; UserName = userName;
        IsPlatformAdmin = isPlatformAdmin; IsCustomer = isCustomer; CustomerId = customerId;
    }

    public void Clear()
    {
        TenantId = null; UserId = null; UserName = null; CustomerId = null;
        IsPlatformAdmin = false; IsCustomer = false;
    }
}

/// <summary>Abstraction over the EF DbContext so application services stay persistence-agnostic and testable.</summary>
public interface IApplicationDbContext
{
    DbSet<Tenant> Tenants { get; }
    DbSet<Customer> Customers { get; }
    DbSet<CustomerNote> CustomerNotes { get; }
    DbSet<CustomerActivity> CustomerActivities { get; }
    DbSet<InsuranceCarrier> Carriers { get; }
    DbSet<InsuranceProduct> Products { get; }
    DbSet<CommissionAgreement> CommissionAgreements { get; }
    DbSet<Quotation> Quotations { get; }
    DbSet<QuotationOption> QuotationOptions { get; }
    DbSet<Proposal> Proposals { get; }
    DbSet<ProposalHistory> ProposalHistories { get; }
    DbSet<Policy> Policies { get; }
    DbSet<PolicyEndorsement> PolicyEndorsements { get; }
    DbSet<PolicyHistory> PolicyHistories { get; }
    DbSet<PolicyRenewal> PolicyRenewals { get; }
    DbSet<Payment> Payments { get; }
    DbSet<FinancialLedgerEntry> LedgerEntries { get; }
    DbSet<CommissionEntry> CommissionEntries { get; }
    DbSet<CommissionPayment> CommissionPayments { get; }
    DbSet<CommissionPaymentAllocation> CommissionPaymentAllocations { get; }
    DbSet<CommissionAllocationReversal> CommissionAllocationReversals { get; }
    DbSet<TenantSequence> TenantSequences { get; }
    DbSet<Claim> Claims { get; }
    DbSet<ClaimHistory> ClaimHistories { get; }
    DbSet<StoredDocument> Documents { get; }
    DbSet<Notification> Notifications { get; }
    DbSet<AuditLog> AuditLogs { get; }
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
    Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction BeginTransaction();
    Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? CurrentTransaction { get; }
    /// <summary>True when the configured provider is PostgreSQL (row-lock SQL is available).</summary>
    bool IsPostgreSql { get; }
    /// <summary>Within the current transaction, take a PostgreSQL row lock on the policy (no-op on other providers where the transaction itself serialises writers). Must be called inside a transaction.</summary>
    Task LockPolicyRowAsync(Guid policyId, CancellationToken ct = default);
    /// <summary>Within the current transaction, take a PostgreSQL row lock on the tenant row (serialises tenant-scoped privileged operations such as last-owner checks). Must be called inside a transaction.</summary>
    Task LockTenantRowAsync(Guid tenantId, CancellationToken ct = default);
    Task LockCarrierRowAsync(Guid carrierId, CancellationToken ct = default);
    Task LockPaymentRowAsync(Guid paymentId, CancellationToken ct = default);
    Task LockClaimRowAsync(Guid claimId, CancellationToken ct = default);
    Task LockProposalRowAsync(Guid proposalId, CancellationToken ct = default);
    Task LockQuotationRowAsync(Guid quotationId, CancellationToken ct = default);
    Task LockCommissionEntryRowAsync(Guid entryId, CancellationToken ct = default);
    /// <summary>Detach all tracked entities (used to reset state after a rolled-back transaction).</summary>
    void DetachAll();
    Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry Entry(object entity);
}

/// <summary>Tenant-aware read model over Identity users. The Application layer never queries Identity tables directly;
/// agency-scoped user lookups go through this port so tenant filtering cannot be forgotten.</summary>
public sealed record TenantUserInfo(Guid Id, string FullName, string Email, Guid? TenantId, Guid? CustomerId, bool IsActive, IReadOnlyList<string> Roles, bool IsLockedOut = false);

public interface ITenantUserDirectory
{
    Task<TenantUserInfo?> GetByIdAsync(Guid userId, CancellationToken ct = default);
    /// <summary>Users of one tenant (active only when <paramref name="activeOnly"/>), optionally restricted to users holding any of <paramref name="roles"/>.</summary>
    Task<List<TenantUserInfo>> ListTenantUsersAsync(Guid tenantId, bool activeOnly = true, string[]? roles = null, CancellationToken ct = default);
    Task<bool> HasAnyRoleAsync(Guid userId, params string[] roles);
}

/// <summary>
/// Transactional actor revalidation for financial writes (round 9): invoked INSIDE the
/// financial transaction after the tenant-row lock is held, so a concurrent demotion or
/// deactivation (which takes the same tenant lock) either committed before this check
/// (and is honoured) or waits until this transaction commits. Fail-closed when the acting
/// user cannot be established from current database state.
/// </summary>
public static class FinanceActorGuardCore
{
    public static readonly string[] FinanceRoles =
        [Domain.RoleNames.PlatformAdministrator, Domain.RoleNames.AgencyOwner, Domain.RoleNames.AgencyAdministrator, Domain.RoleNames.FinanceOfficer];

    /// <summary>
    /// Resolve the acting user from current database state and verify tenant ownership:
    /// ordinary agency actors must belong to the active tenant; only a current database
    /// PlatformAdministrator is exempt from the tenant match. Fails closed on any doubt.
    /// </summary>
    public static async Task<TenantUserInfo> EnsureActorInCurrentTenantAsync(ITenantUserDirectory directory, ITenantContext tenant, CancellationToken ct)
    {
        if (tenant.UserId is null) throw new BusinessException("Financial operations require an authenticated finance actor.");
        var actor = await directory.GetByIdAsync(tenant.UserId.Value, ct);
        if (actor is null || !actor.IsActive || actor.IsLockedOut)
            throw new BusinessException("The acting user is no longer authorized for financial operations.");
        if (actor.Roles.Contains(Domain.RoleNames.PlatformAdministrator)) return actor;
        if (!actor.TenantId.HasValue || !tenant.TenantId.HasValue || actor.TenantId.Value != tenant.TenantId.Value)
            throw new BusinessException("The acting user does not belong to the active agency.");
        return actor;
    }

    public static async Task EnsureCurrentlyAuthorizedAsync(ITenantUserDirectory directory, ITenantContext tenant, CancellationToken ct)
    {
        var actor = await EnsureActorInCurrentTenantAsync(directory, tenant, ct);
        if (!actor.Roles.Intersect(FinanceRoles).Any())
            throw new BusinessException("The acting user is no longer authorized for financial operations.");
    }

    /// <summary>Actor must belong to the active tenant (or be a current platform administrator) and hold any of <paramref name="roles"/> in current DB state.</summary>
    public static async Task<TenantUserInfo> EnsureActorWithRolesAsync(ITenantUserDirectory directory, ITenantContext tenant, string[] roles, CancellationToken ct)
    {
        var actor = await EnsureActorInCurrentTenantAsync(directory, tenant, ct);
        if (!actor.Roles.Intersect(roles).Any())
            throw new BusinessException("The acting user is no longer authorized for this operation.");
        return actor;
    }
}

public interface IEmailSender
{
    Task SendAsync(string toEmail, string subject, string body, CancellationToken cancellationToken = default);
}

/// <summary>Storage boundary for uploaded documents. Implementations must keep files outside the web root.</summary>
public enum StoredEntryKind { RegularFile, Directory, Symlink, Special }

public sealed record StoredFileEntry(string RelativePath, long Length, DateTime LastWriteUtc, bool IsSymlink, bool IsRegularFile, StoredEntryKind Kind);

/// <summary>Outcome of a descriptor-verified regular-file deletion (Round 43): the object was
/// renamed to a private trash name, identity-checked against the opened descriptor, then unlinked.</summary>
public enum DocumentDeleteOutcome { Deleted, Missing, NotRegular }

/// <summary>Result of a tenant directory listing: successfully classified entries plus a count of
/// entries whose metadata could not be safely established (vanished mid-enumeration, stat
/// failures). Inspection failures are retained-by-default (never deletion candidates) and are
/// reported so one bad entry never aborts a sweep or hides a problem.</summary>
public sealed record TenantFileListing(IReadOnlyList<StoredFileEntry> Files, int InspectionFailures);

public interface IDocumentStorage
{
    Task<string> SaveAsync(Guid tenantId, Stream content, string fileName, CancellationToken cancellationToken = default);
    Task<Stream> OpenReadAsync(string storagePath, CancellationToken cancellationToken = default);
    Task DeleteAsync(string storagePath, CancellationToken cancellationToken = default);
    /// <summary>Lists direct children of the tenant directory (containment-checked, dirfd-based).
    /// Missing tenant directory yields an empty list. Symlinks are reported, never followed.</summary>
    Task<TenantFileListing> ListTenantFilesAsync(Guid tenantId, CancellationToken cancellationToken = default);
    /// <summary>Containment-checked probe: true iff a regular file exists at the stored relative
    /// path; false if absent; throws InvalidOperationException for non-regular objects
    /// (FIFO/device/socket/directory) so callers can classify them as suspicious.</summary>
    Task<bool> ExistsAsync(string storagePath, CancellationToken cancellationToken = default);
    /// <summary>Deletes the object at a stored relative path ONLY if it is (still) a regular file:
    /// opens it dirfd-relative (no-symlinks, non-blocking), verifies type+identity, renames it to a
    /// private trash name, re-verifies identity, then unlinks. Missing -> Missing; swapped-in
    /// non-regular or identity-mismatched objects are restored to their name and reported NotRegular.</summary>
    Task<DocumentDeleteOutcome> DeleteRegularFileAsync(string storagePath, CancellationToken cancellationToken = default);
}

/// <summary>Malware-scan verdict for an uploaded document. Unavailable means the configured
/// scanner could not produce a verdict (missing command, timeout, unexpected exit) — uploads
/// are rejected fail-closed in that state when scanning is enabled.</summary>
public enum DocumentScanVerdict { Clean, Infected, Unavailable }

public sealed record DocumentScanResult(DocumentScanVerdict Verdict, string? Detail);

/// <summary>Scans uploaded document bytes before they are stored. Implementations must never
/// return Clean for content they did not actually scan (when enabled).</summary>
public interface IDocumentScanner
{
    Task<DocumentScanResult> ScanAsync(string fileName, byte[] content, CancellationToken cancellationToken = default);
}

public sealed class BusinessException : Exception
{
    public BusinessException(string message) : base(message) { }
}

public static class Guard
{
    public static Guid RequireTenant(ITenantContext tenant) =>
        tenant.TenantId ?? throw new BusinessException("No agency (tenant) is associated with the current user.");

    public static async Task<T> RequireFound<T>(Task<T?> query, string entityName) where T : class
    {
        var entity = await query;
        return entity ?? throw new BusinessException($"{entityName} was not found.");
    }
}

public static class AuditWriter
{
    public static async Task WriteAsync(IApplicationDbContext db, ITenantContext tenant, string action, string entityType, string? entityId, string? description = null, CancellationToken ct = default)
    {
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenant.TenantId,
            ActorUserId = tenant.UserId,
            ActorName = tenant.UserName,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            Description = description,
            CorrelationId = Guid.NewGuid().ToString("N")
        });
        await db.SaveChangesAsync(ct);
    }
}

public static class NumberGenerator
{
    public static async Task<string> NextAsync(IApplicationDbContext db, ITenantContext tenant, string prefix, Func<Task<int>> countWithinTenant, CancellationToken ct = default)
    {
        var count = await countWithinTenant();
        return $"{prefix}-{(count + 1):D5}";
    }
}
