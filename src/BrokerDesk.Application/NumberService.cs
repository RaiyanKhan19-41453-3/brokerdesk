using BrokerDesk.Domain;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Application;

/// <summary>
/// Concurrency-safe per-tenant business-number allocation.
///
/// Replaces the unsafe Count()+1 pattern. Allocation runs in its own transaction:
/// the tenant-sequence row is atomically incremented (UPDATE … SET NextValue = NextValue + 1)
/// and read back inside the same transaction, so the row lock serialises concurrent
/// allocators on PostgreSQL (SQLite serialises writers likewise). The first allocation
/// for a sequence initialises NextValue from the maximum existing business number + 1
/// so pre-existing history never collides. Unique indexes on the formatted numbers
/// remain the final protection.
/// </summary>
public sealed class NumberService(IApplicationDbContext db, ITenantContext tenant)
{
    public const string Quotation = "Quotation";
    public const string Proposal = "Proposal";
    public const string Policy = "Policy";
    public const string Payment = "Payment";
    public const string Claim = "Claim";

    /// <param name="currentMaxProvider">Returns the highest already-issued numeric suffix for this sequence (0 when none), used once to initialise the counter.</param>
    public async Task<string> NextAsync(string sequenceName, string prefix, Func<Task<int>> currentMaxProvider, CancellationToken ct = default)
    {
        var tenantId = Guard.RequireTenant(tenant);
        // Join the caller's transaction when one is active (e.g. payment recording locks the
        // policy first, then allocates a receipt number inside the same atomic transaction).
        var ownsTx = db.CurrentTransaction is null;
        using var tx = ownsTx ? db.BeginTransaction() : null;
        var row = await db.TenantSequences.FirstOrDefaultAsync(s => s.TenantId == tenantId && s.SequenceName == sequenceName, ct);
        if (row is null)
        {
            var initial = await currentMaxProvider() + 1;
            // Stored one below the first allocatable value: AllocateInTransactionAsync increments before returning.
            row = new TenantSequence { TenantId = tenantId, SequenceName = sequenceName, NextValue = initial - 1 };
            db.TenantSequences.Add(row);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Another allocator created the row first (unique index). Detach and re-read.
                db.TenantSequences.Entry(row).State = EntityState.Detached;
                row = await db.TenantSequences.FirstAsync(s => s.TenantId == tenantId && s.SequenceName == sequenceName, ct);
            }
        }

        var allocated = await AllocateInTransactionAsync(row, ct);
        if (ownsTx) await tx!.CommitAsync(ct);
        return $"{prefix}-{allocated:D5}";
    }

    private async Task<int> AllocateInTransactionAsync(TenantSequence row, CancellationToken ct)
    {
        // Atomic increment in the database, then read our own row's new value.
        // The UPDATE takes a row lock held until this transaction commits.
        await db.TenantSequences
            .Where(s => s.Id == row.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.NextValue, s => s.NextValue + 1), ct);
        var updated = await db.TenantSequences.AsNoTracking().FirstAsync(s => s.Id == row.Id, ct);
        return updated.NextValue;
    }

    // Helpers to compute the current maximum numeric suffix from existing references.
    public async Task<int> MaxQuotationSuffixAsync(CancellationToken ct = default) => await MaxSuffixAsync(async () =>
        await db.Quotations.AsNoTracking().Select(q => q.Number).ToListAsync(ct));
    public async Task<int> MaxProposalSuffixAsync(CancellationToken ct = default) => await MaxSuffixAsync(async () =>
        await db.Proposals.AsNoTracking().Select(p => p.Number).ToListAsync(ct));
    public async Task<int> MaxPolicySuffixAsync(CancellationToken ct = default) => await MaxSuffixAsync(async () =>
        await db.Policies.AsNoTracking().Select(p => p.Number).ToListAsync(ct));
    public async Task<int> MaxPaymentSuffixAsync(CancellationToken ct = default) => await MaxSuffixAsync(async () =>
        await db.Payments.AsNoTracking().Select(p => p.ReceiptNumber).ToListAsync(ct));
    public async Task<int> MaxClaimSuffixAsync(CancellationToken ct = default) => await MaxSuffixAsync(async () =>
        await db.Claims.AsNoTracking().Select(c => c.Number).ToListAsync(ct));

    private static async Task<int> MaxSuffixAsync(Func<Task<List<string>>> numbers)
    {
        var all = await numbers();
        var max = 0;
        foreach (var n in all)
        {
            var suffix = n?.Split('-').LastOrDefault();
            if (int.TryParse(suffix, out var v) && v > max) max = v;
        }
        return max;
    }
}
