using BrokerDesk.Domain;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Application;

public sealed class CommissionService(IApplicationDbContext db, ITenantContext tenant, CatalogService catalog)
{
    /// <summary>
    /// Recognise commission for a recorded premium payment. Idempotent per payment:
    /// calling twice returns the existing entry instead of double-counting revenue.
    /// Simplified business rule (documented): commission is recognised on receipt of premium
    /// in proportion to the payment, capped at the full policy commission. For a full single
    /// payment this equals the standard percentage of commissionable premium.
    /// </summary>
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

        // Pro-rate by amount paid vs policy premium so partial payments recognise partial commission.
        var priorPaid = await db.Payments.Where(p => p.PolicyId == policy.Id && p.Status == PaymentStatus.Recorded && p.Id < payment.Id).SumAsync(p => p.Amount, ct);
        var cumulativeProportion = policy.Premium > 0
            ? Math.Min(1m, (priorPaid + payment.Amount) / policy.Premium)
            : 1m;
        var fullCommission = CommissionCalculator.Calculate(type, policy.CommissionablePremium, percent, fixedAmount);
        var recognized = MoneyRules.Round(fullCommission * cumulativeProportion);
        var alreadyRecognized = await db.CommissionEntries
            .Where(c => c.PolicyId == policy.Id && c.Status != CommissionStatus.Reversed)
            .SumAsync(c => c.Amount, ct);
        var amount = recognized - alreadyRecognized;
        if (amount <= 0) return null;

        var entry = new CommissionEntry
        {
            TenantId = payment.TenantId, PolicyId = policy.Id, PaymentId = payment.Id, CarrierId = policy.CarrierId,
            AgentUserId = policy.AgentUserId, Type = type, RatePercent = percent, FixedAmount = fixedAmount,
            CommissionablePremium = policy.CommissionablePremium, Amount = amount, CurrencyCode = policy.CurrencyCode,
            Status = CommissionStatus.Recognized, IdempotencyKey = key, RecognizedAtUtc = DateTime.UtcNow
        };
        using var tx = db.BeginTransaction();
        db.CommissionEntries.Add(entry);
        db.LedgerEntries.Add(new FinancialLedgerEntry
        {
            TenantId = payment.TenantId, Type = LedgerEntryType.CommissionEarned, Amount = amount,
            CurrencyCode = policy.CurrencyCode, ReferenceType = nameof(CommissionEntry), ReferenceId = entry.Id,
            Description = $"Commission recognised for payment {payment.ReceiptNumber} ({percent}% of commissionable premium {policy.CommissionablePremium:N2} {policy.CurrencyCode})"
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Commission.Recognize", nameof(CommissionEntry), entry.Id.ToString(), $"{amount} {entry.CurrencyCode}", ct);
        return entry;
    }

    public async Task<List<CommissionEntry>> SearchAsync(CommissionStatus? status, Guid? carrierId, CancellationToken ct = default)
    {
        var q = db.CommissionEntries.Include(c => c.Carrier).Include(c => c.Policy).AsQueryable();
        if (status.HasValue) q = q.Where(c => c.Status == status);
        if (carrierId.HasValue) q = q.Where(c => c.CarrierId == carrierId);
        return await q.OrderByDescending(c => c.CreatedAtUtc).ToListAsync(ct);
    }

    /// <summary>Record a carrier commission payment to the agency and allocate it FIFO against recognised entries (those become Paid).</summary>
    public async Task<CommissionPayment> RecordCarrierPaymentAsync(Guid carrierId, decimal amount, string currencyCode, DateTime paymentDateUtc, string? reference, string? notes, CancellationToken ct = default)
    {
        MoneyRules.ValidateCurrency(currencyCode);
        MoneyRules.ValidateAmount(amount);
        var carrier = await db.Carriers.FirstOrDefaultAsync(c => c.Id == carrierId, ct)
            ?? throw new BusinessException("Carrier was not found.");
        var tenantId = Guard.RequireTenant(tenant);
        using var tx = db.BeginTransaction();
        var cp = new CommissionPayment
        {
            TenantId = tenantId, CarrierId = carrier.Id, Amount = MoneyRules.Round(amount),
            CurrencyCode = currencyCode.Trim().ToUpperInvariant(),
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
            .Where(c => c.CarrierId == carrierId && c.CurrencyCode == cp.CurrencyCode && c.Status == CommissionStatus.Recognized)
            .OrderBy(c => c.CreatedAtUtc).ToListAsync(ct);
        foreach (var entry in open)
        {
            if (remaining <= 0) break;
            // Entries are settled when the cumulative paid allocation covers them; partial coverage keeps them Recognized.
            if (entry.Amount <= remaining)
            {
                entry.Status = CommissionStatus.Paid;
                entry.PaidAtUtc = DateTime.UtcNow;
                remaining -= entry.Amount;
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Commission.CarrierPayment", nameof(CommissionPayment), cp.Id.ToString(), $"{amount} {cp.CurrencyCode} from {carrier.Name}", ct);
        return cp;
    }

    public async Task<Dictionary<string, CommissionSummary>> GetSummaryByCurrencyAsync(CancellationToken ct = default)
    {
        var entries = await db.CommissionEntries.AsNoTracking().ToListAsync(ct);
        var result = new Dictionary<string, CommissionSummary>();
        foreach (var e in entries)
        {
            if (!result.TryGetValue(e.CurrencyCode, out var s)) { s = new CommissionSummary(); result[e.CurrencyCode] = s; }
            switch (e.Status)
            {
                case CommissionStatus.Recognized: s.Recognized += e.Amount; break;
                case CommissionStatus.Payable: s.Payable += e.Amount; break;
                case CommissionStatus.Paid: s.Paid += e.Amount; break;
                case CommissionStatus.Pending: s.Pending += e.Amount; break;
            }
        }
        return result;
    }

    public sealed class CommissionSummary { public decimal Pending, Recognized, Payable, Paid; }
}
