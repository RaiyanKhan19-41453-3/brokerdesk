using BrokerDesk.Domain;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Application;

public sealed record PaymentRecordInput(Guid CustomerId, Guid? PolicyId, decimal Amount, string CurrencyCode, PaymentMethod Method, string? Reference, DateTime PaymentDateUtc, string? Notes, string? IdempotencyKey);

public sealed class PaymentService(IApplicationDbContext db, ITenantContext tenant)
{
    public async Task<List<Payment>> SearchAsync(string? search, Guid? customerId, Guid? policyId, CancellationToken ct = default)
    {
        var q = db.Payments.Include(p => p.Customer).Include(p => p.Policy).AsQueryable();
        if (customerId.HasValue) q = q.Where(p => p.CustomerId == customerId);
        if (policyId.HasValue) q = q.Where(p => p.PolicyId == policyId);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            q = q.Where(p => p.ReceiptNumber.ToLower().Contains(s) || (p.Reference != null && p.Reference.ToLower().Contains(s)));
        }
        return await q.OrderByDescending(p => p.PaymentDateUtc).ToListAsync(ct);
    }

    public async Task<Payment> GetAsync(Guid id, CancellationToken ct = default) =>
        await Guard.RequireFound(db.Payments.Include(p => p.Customer).Include(p => p.Policy).FirstOrDefaultAsync(p => p.Id == id, ct), "Payment");

    /// <summary>
    /// Record a premium receipt. Financial records are append-only: a correction is made by
    /// voiding, which writes a reversing ledger entry. Idempotency keys make retries safe.
    /// </summary>
    public async Task<Payment> RecordAsync(PaymentRecordInput input, CancellationToken ct = default)
    {
        MoneyRules.ValidateCurrency(input.CurrencyCode);
        MoneyRules.ValidateAmount(input.Amount);
        var tenantId = Guard.RequireTenant(tenant);

        if (!string.IsNullOrWhiteSpace(input.IdempotencyKey))
        {
            var existing = await db.Payments.FirstOrDefaultAsync(p => p.IdempotencyKey == input.IdempotencyKey && p.TenantId == tenantId, ct);
            if (existing is not null) return existing;
        }

        var customer = await db.Customers.FirstOrDefaultAsync(c => c.Id == input.CustomerId, ct)
            ?? throw new BusinessException("Customer was not found.");
        Policy? policy = null;
        if (input.PolicyId.HasValue)
        {
            policy = await db.Policies.FirstOrDefaultAsync(p => p.Id == input.PolicyId, ct)
                ?? throw new BusinessException("Policy was not found.");
            if (policy.CustomerId != customer.Id) throw new BusinessException("The policy does not belong to the selected customer.");
            if (!string.Equals(policy.CurrencyCode, input.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new BusinessException("Payment currency must match the policy currency. Different currencies are never silently aggregated.");
        }

        var count = await db.Payments.CountAsync(p => p.TenantId == tenantId, ct);
        var payment = new Payment
        {
            TenantId = tenantId, ReceiptNumber = $"RC-{count + 1:D5}", CustomerId = customer.Id, PolicyId = policy?.Id,
            Amount = MoneyRules.Round(input.Amount), CurrencyCode = input.CurrencyCode.Trim().ToUpperInvariant(),
            Method = input.Method, Reference = input.Reference,
            PaymentDateUtc = DateTime.SpecifyKind(input.PaymentDateUtc, DateTimeKind.Utc),
            Status = PaymentStatus.Recorded, RecordedByUserId = tenant.UserId, Notes = input.Notes,
            IdempotencyKey = input.IdempotencyKey
        };

        using var tx = db.BeginTransaction();
        db.Payments.Add(payment);
        db.LedgerEntries.Add(new FinancialLedgerEntry
        {
            TenantId = tenantId, Type = LedgerEntryType.PremiumReceipt, Amount = payment.Amount,
            CurrencyCode = payment.CurrencyCode, ReferenceType = nameof(Payment), ReferenceId = payment.Id,
            Description = $"Premium receipt {payment.ReceiptNumber} for customer {customer.DisplayName}"
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Payment.Record", nameof(Payment), payment.Id.ToString(), payment.ReceiptNumber, ct);
        return payment;
    }

    public async Task VoidAsync(Guid paymentId, string reason, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new BusinessException("A reason is required to void a payment.");
        var payment = await GetAsync(paymentId, ct);
        if (payment.Status != PaymentStatus.Recorded) throw new BusinessException("Only a recorded payment can be voided.");
        using var tx = db.BeginTransaction();
        payment.Status = PaymentStatus.Voided;
        payment.Notes = (payment.Notes is null ? string.Empty : payment.Notes + " ") + $"VOIDED: {reason}";
        payment.UpdatedAtUtc = DateTime.UtcNow;
        db.LedgerEntries.Add(new FinancialLedgerEntry
        {
            TenantId = payment.TenantId, Type = LedgerEntryType.PremiumReversal, Amount = -payment.Amount,
            CurrencyCode = payment.CurrencyCode, ReferenceType = nameof(Payment), ReferenceId = payment.Id,
            Description = $"Reversal of {payment.ReceiptNumber}: {reason}"
        });
        var commission = await db.CommissionEntries.Where(c => c.PaymentId == payment.Id && c.Status != CommissionStatus.Paid).ToListAsync(ct);
        foreach (var c in commission) c.Status = CommissionStatus.Reversed;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Payment.Void", nameof(Payment), payment.Id.ToString(), $"{payment.ReceiptNumber}: {reason}", ct);
    }

    /// <summary>Outstanding premium per policy: premium + endorsements minus recorded (non-voided) receipts, same currency only.</summary>
    public async Task<Dictionary<string, decimal>> GetOutstandingByCurrencyAsync(CancellationToken ct = default)
    {
        var policies = await db.Policies.AsNoTracking().ToListAsync(ct);
        var payments = await db.Payments.AsNoTracking().Where(p => p.Status == PaymentStatus.Recorded).ToListAsync(ct);
        var result = new Dictionary<string, decimal>();
        foreach (var policy in policies.Where(p => p.Status is PolicyStatus.Active or PolicyStatus.Pending))
        {
            var paid = payments.Where(p => p.PolicyId == policy.Id).Sum(p => p.Amount);
            var outstanding = policy.Premium - paid;
            if (outstanding > 0)
                result[policy.CurrencyCode] = (result.TryGetValue(policy.CurrencyCode, out var v) ? v : 0m) + outstanding;
        }
        return result;
    }

    public async Task<List<FinancialLedgerEntry>> GetLedgerAsync(int take = 100, CancellationToken ct = default) =>
        await db.LedgerEntries.AsNoTracking().OrderByDescending(l => l.CreatedAtUtc).Take(take).ToListAsync(ct);
}
