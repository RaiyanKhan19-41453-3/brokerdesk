using BrokerDesk.Domain;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Application;

/// <summary>
/// Commission accounting with durable allocations.
///
/// Recognition: entitlement is computed from cumulative recorded premium for the policy
/// in deterministic chronological order (PaymentDateUtc, CreatedAtUtc, Id) — never from
/// GUID ordering. Only the incremental difference vs already-recognised (net of reversal
/// adjustments) is recognised, capped at the contractual full commission. Idempotent per
/// payment via a unique key; concurrent duplicates resolve to the existing entry.
///
/// Carrier payments: cash is allocated partially across entries via
/// <see cref="CommissionPaymentAllocation"/> rows. An entry becomes Paid only when fully
/// allocated. Unapplied cash = payment amount − net allocations (derived, always consistent).
///
/// Voids/clawback: voiding a premium payment reverses its allocations (cash becomes
/// unapplied/recoverable) and posts a negative adjustment commission entry linked via
/// ReversesEntryId plus a reversing ledger entry. Originals are never rewritten.
/// </summary>
public sealed class CommissionService(IApplicationDbContext db, ITenantContext tenant, CatalogService catalog)
{
    public async Task<CommissionEntry?> RecognizeForPaymentAsync(Payment payment, CancellationToken ct = default)
    {
        if (payment.Status != PaymentStatus.Recorded || payment.PolicyId is null) return null;
        var policy = await db.Policies.Include(p => p.Product).FirstOrDefaultAsync(p => p.Id == payment.PolicyId, ct);
        if (policy is null) return null;

        var key = $"COMM-PAY-{payment.Id:N}";
        var existing = await db.CommissionEntries.FirstOrDefaultAsync(c => c.IdempotencyKey == key, ct);
        if (existing is not null) return existing;

        var agreement = await catalog.ResolveAgreementAsync(policy.CarrierId, policy.ProductId, DateTime.UtcNow, ct);
        decimal percent, fixedAmount; CommissionType type;
        if (agreement is not null)
        {
            type = agreement.Type; percent = agreement.Percent; fixedAmount = agreement.FixedAmount;
        }
        else
        {
            type = CommissionType.Percentage;
            percent = policy.Product?.DefaultCommissionPercent ?? 0m;
            fixedAmount = 0m;
        }

        var fullCommission = CommissionCalculator.Calculate(type, policy.CommissionablePremium, percent, fixedAmount);

        // Deterministic, order-independent entitlement: cumulative ELIGIBLE premium is the
        // total of all currently-recorded receipts for the policy (the payment being recognised
        // must be among them). Entitlement is computed from that total and only the incremental
        // difference vs already-recognised (net of reversals) is booked now. This converges to
        // exactly the contractual entitlement regardless of the order payments were recorded in
        // (including backdated receipts) — unlike the previous GUID-ordering defect, and unlike
        // a strict "up to this payment" cutoff, which permanently under-recognises when a
        // later-dated payment is recorded before an earlier-dated one.
        var cumulativePaid = await db.Payments.AsNoTracking()
            .Where(p => p.PolicyId == policy.Id && p.Status == PaymentStatus.Recorded)
            .SumAsync(p => p.Amount, ct);
        if (cumulativePaid <= 0) return null;

        var targetRecognised = policy.Premium > 0
            ? MoneyRules.Round(fullCommission * Math.Min(1m, cumulativePaid / policy.Premium))
            : fullCommission;
        var alreadyNet = await db.CommissionEntries.AsNoTracking()
            .Where(c => c.PolicyId == policy.Id)
            .SumAsync(c => c.Amount, ct);
        var amount = MoneyRules.Round(targetRecognised - alreadyNet);
        if (amount <= 0) return null;

        var entry = new CommissionEntry
        {
            TenantId = payment.TenantId, PolicyId = policy.Id, PaymentId = payment.Id, CarrierId = policy.CarrierId,
            AgentUserId = policy.AgentUserId, Type = type, RatePercent = percent, FixedAmount = fixedAmount,
            CommissionablePremium = policy.CommissionablePremium, Amount = amount, CurrencyCode = policy.CurrencyCode,
            Status = CommissionStatus.Recognized, IdempotencyKey = key, RecognizedAtUtc = DateTime.UtcNow
        };

        var ownsTx = db.CurrentTransaction is null;
        using var tx = ownsTx ? db.BeginTransaction() : null;
        try
        {
            db.CommissionEntries.Add(entry);
            db.LedgerEntries.Add(new FinancialLedgerEntry
            {
                TenantId = payment.TenantId, Type = LedgerEntryType.CommissionEarned, Amount = amount,
                CurrencyCode = policy.CurrencyCode, ReferenceType = nameof(CommissionEntry), ReferenceId = entry.Id,
                Description = $"Commission recognised for payment {payment.ReceiptNumber} ({percent}% of commissionable premium {policy.CommissionablePremium:N2} {policy.CurrencyCode})"
            });
            await db.SaveChangesAsync(ct);
            if (ownsTx) await tx!.CommitAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Concurrent recognition won the unique-key race; return the winner (idempotent).
            if (ownsTx) await tx!.DisposeAsync();
            db.CommissionEntries.Entry(entry).State = EntityState.Detached;
            var winner = await db.CommissionEntries.AsNoTracking().FirstOrDefaultAsync(c => c.IdempotencyKey == key, ct);
            if (winner is not null) return winner;
            throw;
        }
        await AuditWriter.WriteAsync(db, tenant, "Commission.Recognize", nameof(CommissionEntry), entry.Id.ToString(), $"{amount} {entry.CurrencyCode}", ct);
        return entry;
    }

    /// <summary>
    /// Reverse commission recognised for a voided payment. Reverses any carrier-payment
    /// allocations against the entries (that cash becomes unapplied/recoverable), posts a
    /// negative adjustment entry per original (unique key prevents double reversal) and a
    /// reversing ledger entry. Joins the caller's transaction when one is active.
    /// </summary>
    public async Task ReverseForVoidedPaymentAsync(Payment payment, string reason, CancellationToken ct = default)
    {
        var originals = await db.CommissionEntries
            .Where(c => c.PaymentId == payment.Id && c.ReversesEntryId == null)
            .ToListAsync(ct);

        var ownsTx = db.CurrentTransaction is null;
        using var tx = ownsTx ? db.BeginTransaction() : null;

        foreach (var entry in originals)
        {
            var reversalKey = $"COMM-REV-{entry.Id:N}";
            if (await db.CommissionEntries.AnyAsync(c => c.IdempotencyKey == reversalKey, ct)) continue;

            var allocations = await db.CommissionPaymentAllocations
                .Where(a => a.CommissionEntryId == entry.Id && a.ReversedAtUtc == null)
                .ToListAsync(ct);
            foreach (var allocation in allocations)
            {
                allocation.ReversedAtUtc = DateTime.UtcNow;
                allocation.ReversedByUserId = tenant.UserId;
                allocation.ReversalReason = $"Premium payment {payment.ReceiptNumber} voided: {reason}";
            }

            var adjustment = new CommissionEntry
            {
                TenantId = entry.TenantId, PolicyId = entry.PolicyId, PaymentId = payment.Id, CarrierId = entry.CarrierId,
                AgentUserId = entry.AgentUserId, Type = entry.Type, RatePercent = entry.RatePercent, FixedAmount = entry.FixedAmount,
                CommissionablePremium = entry.CommissionablePremium, Amount = -entry.Amount, CurrencyCode = entry.CurrencyCode,
                Status = CommissionStatus.Reversed, IdempotencyKey = reversalKey, RecognizedAtUtc = DateTime.UtcNow,
                ReversesEntryId = entry.Id
            };
            db.CommissionEntries.Add(adjustment);
            db.LedgerEntries.Add(new FinancialLedgerEntry
            {
                TenantId = entry.TenantId, Type = LedgerEntryType.CommissionReversal, Amount = -entry.Amount,
                CurrencyCode = entry.CurrencyCode, ReferenceType = nameof(CommissionEntry), ReferenceId = adjustment.Id,
                Description = $"Commission reversal for voided payment {payment.ReceiptNumber} ({reason}); original entry {entry.Id} preserved"
            });

            // Entry is no longer settled: its cash allocations were reversed above.
            if (entry.Status == CommissionStatus.Paid)
            {
                entry.Status = CommissionStatus.Recognized;
                entry.PaidAtUtc = null;
                entry.UpdatedAtUtc = DateTime.UtcNow;
            }
        }

        if (ownsTx)
        {
            await db.SaveChangesAsync(ct);
            await tx!.CommitAsync(ct);
        }
    }

    public async Task<List<CommissionEntry>> SearchAsync(CommissionStatus? status, Guid? carrierId, CancellationToken ct = default)
    {
        var q = db.CommissionEntries.Include(c => c.Carrier).Include(c => c.Policy).AsQueryable();
        if (status.HasValue) q = q.Where(c => c.Status == status);
        if (carrierId.HasValue) q = q.Where(c => c.CarrierId == carrierId);
        return await q.OrderByDescending(c => c.CreatedAtUtc).ToListAsync(ct);
    }

    /// <summary>Net allocated amount for an entry (reversed allocations excluded).</summary>
    public async Task<decimal> GetAllocatedNetAsync(Guid commissionEntryId, CancellationToken ct = default) =>
        await db.CommissionPaymentAllocations.AsNoTracking()
            .Where(a => a.CommissionEntryId == commissionEntryId && a.ReversedAtUtc == null)
            .SumAsync(a => a.Amount, ct);

    /// <summary>Effective amount still owed by the carrier on an entry: entry amount + adjustments − net allocations.</summary>
    public async Task<decimal> GetEntryOutstandingAsync(CommissionEntry entry, CancellationToken ct = default)
    {
        var adjustments = await db.CommissionEntries.AsNoTracking()
            .Where(c => c.ReversesEntryId == entry.Id).SumAsync(c => c.Amount, ct);
        var allocated = await GetAllocatedNetAsync(entry.Id, ct);
        return entry.Amount + adjustments - allocated;
    }

    /// <summary>Unapplied cash on a carrier payment: amount received minus net allocations against entries.</summary>
    public async Task<decimal> GetUnappliedAsync(CommissionPayment payment, CancellationToken ct = default)
    {
        var allocated = await db.CommissionPaymentAllocations.AsNoTracking()
            .Where(a => a.CommissionPaymentId == payment.Id && a.ReversedAtUtc == null)
            .SumAsync(a => a.Amount, ct);
        return MoneyRules.Round(payment.Amount - allocated);
    }

    public async Task<List<CommissionPaymentAllocation>> GetAllocationsForPaymentAsync(Guid commissionPaymentId, CancellationToken ct = default) =>
        await db.CommissionPaymentAllocations.AsNoTracking()
            .Where(a => a.CommissionPaymentId == commissionPaymentId)
            .OrderBy(a => a.CreatedAtUtc).ToListAsync(ct);

    /// <summary>Record a carrier commission payment and allocate it FIFO (partial allocations supported; surplus stays unapplied on the payment).</summary>
    public async Task<CommissionPayment> RecordCarrierPaymentAsync(Guid carrierId, decimal amount, string currencyCode, DateTime paymentDateUtc, string? reference, string? notes, CancellationToken ct = default)
    {
        MoneyRules.ValidateCurrency(currencyCode);
        MoneyRules.ValidateAmount(amount);
        var carrier = await db.Carriers.FirstOrDefaultAsync(c => c.Id == carrierId, ct)
            ?? throw new BusinessException("Carrier was not found.");
        var tenantId = Guard.RequireTenant(tenant);
        var currency = currencyCode.Trim().ToUpperInvariant();

        using var tx = db.BeginTransaction();
        var cp = new CommissionPayment
        {
            TenantId = tenantId, CarrierId = carrier.Id, Amount = MoneyRules.Round(amount),
            CurrencyCode = currency,
            PaymentDateUtc = DateTime.SpecifyKind(paymentDateUtc, DateTimeKind.Utc),
            Reference = reference, Notes = notes, RecordedByUserId = tenant.UserId
        };
        db.CommissionPayments.Add(cp);
        db.LedgerEntries.Add(new FinancialLedgerEntry
        {
            TenantId = tenantId, Type = LedgerEntryType.CommissionPaid, Amount = MoneyRules.Round(amount),
            CurrencyCode = cp.CurrencyCode, ReferenceType = nameof(CommissionPayment), ReferenceId = cp.Id,
            Description = $"Commission received from {carrier.Name} ({reference})"
        });

        var remaining = cp.Amount;
        var open = await db.CommissionEntries
            .Where(c => c.CarrierId == carrierId && c.CurrencyCode == currency && c.ReversesEntryId == null
                && (c.Status == CommissionStatus.Recognized || c.Status == CommissionStatus.Payable))
            .OrderBy(c => c.CreatedAtUtc).ToListAsync(ct);

        foreach (var entry in open)
        {
            if (remaining <= 0) break;
            // Touch the entry row so its RowVersion detects concurrent allocation attempts.
            entry.UpdatedAtUtc = DateTime.UtcNow;
            var outstanding = await GetEntryOutstandingAsync(entry, ct);
            if (outstanding <= 0) continue;
            var allocationAmount = Math.Min(remaining, outstanding);
            db.CommissionPaymentAllocations.Add(new CommissionPaymentAllocation
            {
                TenantId = tenantId, CommissionPaymentId = cp.Id, CommissionEntryId = entry.Id,
                Amount = MoneyRules.Round(allocationAmount), CurrencyCode = currency
            });
            remaining -= allocationAmount;
            var allocatedAfter = await GetAllocatedNetAsync(entry.Id, ct) + allocationAmount;
            var effective = entry.Amount + await db.CommissionEntries.AsNoTracking()
                .Where(c => c.ReversesEntryId == entry.Id).SumAsync(c => c.Amount, ct);
            if (allocatedAfter >= effective)
            {
                entry.Status = CommissionStatus.Paid;
                entry.PaidAtUtc = DateTime.UtcNow;
            }
        }

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new BusinessException("Commission entries changed concurrently while recording this payment. Please retry.");
        }
        await AuditWriter.WriteAsync(db, tenant, "Commission.CarrierPayment", nameof(CommissionPayment), cp.Id.ToString(), $"{amount} {cp.CurrencyCode} from {carrier.Name}", ct);
        return cp;
    }

    /// <summary>Reverse a single allocation (cash application error). The entry returns to outstanding; cash becomes unapplied on its payment.</summary>
    public async Task<CommissionPaymentAllocation> ReverseAllocationAsync(Guid allocationId, string reason, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new BusinessException("A reason is required to reverse an allocation.");
        var allocation = await Guard.RequireFound(
            db.CommissionPaymentAllocations.FirstOrDefaultAsync(a => a.Id == allocationId, ct), "Commission allocation");
        if (allocation.ReversedAtUtc is not null) throw new BusinessException("This allocation has already been reversed.");
        using var tx = db.BeginTransaction();
        allocation.ReversedAtUtc = DateTime.UtcNow;
        allocation.ReversedByUserId = tenant.UserId;
        allocation.ReversalReason = reason;
        var entry = await db.CommissionEntries.FirstOrDefaultAsync(c => c.Id == allocation.CommissionEntryId, ct);
        if (entry is not null && entry.Status == CommissionStatus.Paid)
        {
            entry.Status = CommissionStatus.Recognized;
            entry.PaidAtUtc = null;
            entry.UpdatedAtUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Commission.AllocationReverse", nameof(CommissionPaymentAllocation), allocation.Id.ToString(), reason, ct);
        return allocation;
    }

    /// <summary>
    /// Per-currency summary derived from entries + allocations:
    /// EarnedNet = originals (not directly reversed) + adjustment entries;
    /// Paid = net allocations still applied; Recognized = EarnedNet − Paid (outstanding earned, floored at 0);
    /// ClawbackRecoverable = reversed allocation amounts (cash to return/recover);
    /// Unapplied = carrier cash received − Paid allocations applied… reported per currency as received − net allocated.
    /// </summary>
    public async Task<Dictionary<string, CommissionSummary>> GetSummaryByCurrencyAsync(CancellationToken ct = default)
    {
        var entries = await db.CommissionEntries.AsNoTracking().ToListAsync(ct);
        var allocations = await db.CommissionPaymentAllocations.AsNoTracking().ToListAsync(ct);
        var payments = await db.CommissionPayments.AsNoTracking().ToListAsync(ct);
        var result = new Dictionary<string, CommissionSummary>();

        CommissionSummary For(string currency)
        {
            if (!result.TryGetValue(currency, out var s)) { s = new CommissionSummary(); result[currency] = s; }
            return s;
        }

        foreach (var e in entries)
        {
            var s = For(e.CurrencyCode);
            if (e.ReversesEntryId is null && e.Status != CommissionStatus.Reversed) s.EarnedNet += e.Amount;
            else if (e.ReversesEntryId is not null) s.EarnedNet += e.Amount; // negative adjustment
            if (e.Status == CommissionStatus.Pending) s.Pending += e.Amount;
            if (e.Status == CommissionStatus.Payable) s.Payable += e.Amount;
        }
        foreach (var a in allocations)
        {
            var s = For(a.CurrencyCode);
            if (a.ReversedAtUtc is null) s.Paid += a.Amount;
            else s.ClawbackRecoverable += a.Amount;
        }
        foreach (var p in payments)
        {
            For(p.CurrencyCode).Received += p.Amount;
        }
        foreach (var (currency, s) in result)
        {
            s.Unapplied = s.Received - s.Paid;
            s.Recognized = Math.Max(0m, s.EarnedNet - s.Paid);
        }
        return result;
    }

    public sealed class CommissionSummary
    {
        public decimal Pending, Payable;
        /// <summary>Originals + adjustments (net earned).</summary>
        public decimal EarnedNet;
        /// <summary>Net allocations still applied (cash settled against entries).</summary>
        public decimal Paid;
        /// <summary>Earned but not yet settled (EarnedNet − Paid, floored at 0).</summary>
        public decimal Recognized;
        /// <summary>Cash received from carriers.</summary>
        public decimal Received;
        /// <summary>Received − Paid: cash not yet allocated to entries.</summary>
        public decimal Unapplied;
        /// <summary>Reversed allocation amounts: cash previously applied to reversed business, recoverable/returnable.</summary>
        public decimal ClawbackRecoverable;
    }
}
