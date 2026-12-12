using BrokerDesk.Domain;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Application;

public sealed record PaymentRecordInput(Guid CustomerId, Guid? PolicyId, decimal Amount, string CurrencyCode, PaymentMethod Method, string? Reference, DateTime PaymentDateUtc, string? Notes, string? IdempotencyKey);

public sealed class PaymentService(IApplicationDbContext db, ITenantContext tenant, NumberService numbers, CommissionService commissions, ITenantUserDirectory userDirectory)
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
    /// Record a premium receipt — concurrency-safe against double-spending the same outstanding
    /// premium. The transaction begins BEFORE any balance is read; for policy-linked payments the
    /// policy row is locked (`SELECT … FOR UPDATE` on PostgreSQL via <see cref="IApplicationDbContext.LockPolicyRowAsync"/>),
    /// so a competing recording for the same policy blocks until this transaction commits or rolls
    /// back, then re-reads the outstanding balance including this payment. Different policies lock
    /// different rows and proceed in parallel. Unique indexes on (TenantId, IdempotencyKey) and
    /// (TenantId, ReceiptNumber) are the final safeguard; a unique-violation loser re-reads by
    /// idempotency key and returns the winner only when the financial payload matches exactly.
    /// Financial records are append-only: corrections are made by voiding (reversing ledger entry).
    /// </summary>
    public async Task<Payment> RecordAsync(PaymentRecordInput input, CancellationToken ct = default)
    {
        MoneyRules.ValidateCurrency(input.CurrencyCode);
        MoneyRules.ValidateAmount(input.Amount);
        var tenantId = Guard.RequireTenant(tenant);
        var amount = MoneyRules.Round(input.Amount);
        var currency = input.CurrencyCode.Trim().ToUpperInvariant();

        // Fast path (outside tx): exact replay of a committed request.
        var existing = await FindByIdempotencyKeyAsync(input, tenantId, amount, currency, ct);
        if (existing is not null) return existing;

        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await RecordOnceAsync(input, tenantId, amount, currency, ct);
            }
            catch (DbUpdateConcurrencyException) when (attempt < maxAttempts)
            {
                db.DetachAll();
                continue; // retryable: re-run the whole locked transaction (idempotency rechecked inside)
            }
        }
    }

    /// <summary>
    /// Transactional actor revalidation (round 9): inside the payment transaction, after the
    /// tenant-row lock is held (serialising against role changes/deactivations, which take the
    /// same tenant lock in user administration), the acting user's CURRENT database roles must
    /// still grant finance access. This closes the check-to-commit TOCTOU window for money writes.
    /// </summary>
    internal async Task EnsureActorCurrentlyAuthorizedAsync(CancellationToken ct) =>
        await FinanceActorGuardCore.EnsureCurrentlyAuthorizedAsync(userDirectory, tenant, ct);

    private async Task<Payment> RecordOnceAsync(PaymentRecordInput input, Guid tenantId, decimal amount, string currency, CancellationToken ct)
    {
        using var tx = db.BeginTransaction();
        try
        {
            await db.LockTenantRowAsync(tenantId, ct);
            await EnsureActorCurrentlyAuthorizedAsync(ct);
            // Re-check idempotency inside the transaction (concurrent duplicate may have committed).
            var replay = await FindByIdempotencyKeyAsync(input, tenantId, amount, currency, ct);
            if (replay is not null) { await tx.CommitAsync(ct); return replay; }

            var customer = await db.Customers.FirstOrDefaultAsync(c => c.Id == input.CustomerId, ct)
                ?? throw new BusinessException("Customer was not found.");
            Policy? policy = null;
            if (input.PolicyId.HasValue)
            {
                // Lock BEFORE reading the balance: competitors for this policy now serialise here.
                await db.LockPolicyRowAsync(input.PolicyId.Value, ct);
                policy = await db.Policies.FirstOrDefaultAsync(p => p.Id == input.PolicyId, ct)
                    ?? throw new BusinessException("Policy was not found.");
                if (policy.CustomerId != customer.Id) throw new BusinessException("The policy does not belong to the selected customer.");
                if (!string.Equals(policy.CurrencyCode, currency, StringComparison.OrdinalIgnoreCase))
                    throw new BusinessException("Payment currency must match the policy currency. Different currencies are never silently aggregated.");
                if (policy.Status is PolicyStatus.Cancelled or PolicyStatus.Lapsed)
                    throw new BusinessException("Payments cannot be recorded against a cancelled or lapsed policy.");
                var alreadyPaid = await db.Payments
                    .Where(p => p.PolicyId == policy.Id && p.Status == PaymentStatus.Recorded)
                    .SumAsync(p => p.Amount, ct);
                var outstanding = policy.Premium - alreadyPaid;
                if (amount > outstanding)
                    throw new BusinessException($"Payment of {amount} {currency} exceeds the outstanding premium of {MoneyRules.Round(outstanding)} {currency} for policy {policy.Number}. Overpayments are not accepted; record the exact outstanding amount or an endorsement must increase the premium first.");
            }

            var receiptNumber = await numbers.NextAsync(NumberService.Payment, "RC", () => numbers.MaxPaymentSuffixAsync(ct), ct);
            var payment = new Payment
            {
                TenantId = tenantId, ReceiptNumber = receiptNumber, CustomerId = customer.Id, PolicyId = policy?.Id,
                Amount = amount, CurrencyCode = currency,
                Method = input.Method, Reference = input.Reference,
                PaymentDateUtc = DateTime.SpecifyKind(input.PaymentDateUtc, DateTimeKind.Utc),
                Status = PaymentStatus.Recorded, RecordedByUserId = tenant.UserId, Notes = input.Notes,
                IdempotencyKey = input.IdempotencyKey
            };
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
        catch (DbUpdateException)
        {
            // Unique-violation race (idempotency key or receipt number): rollback leaves nothing behind.
            await tx.DisposeAsync();
            db.DetachAll();
            var winner = await FindByIdempotencyKeyAsync(input, tenantId, amount, currency, ct);
            if (winner is not null) return winner;
            throw;
        }
    }

    /// <summary>Find a committed payment by tenant-scoped idempotency key; verify the financial payload matches exactly or reject reuse.</summary>
    private async Task<Payment?> FindByIdempotencyKeyAsync(PaymentRecordInput input, Guid tenantId, decimal amount, string currency, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.IdempotencyKey)) return null;
        var existing = await db.Payments.FirstOrDefaultAsync(p => p.IdempotencyKey == input.IdempotencyKey && p.TenantId == tenantId, ct);
        if (existing is null) return null;
        var samePayload = existing.CustomerId == input.CustomerId
            && existing.PolicyId == input.PolicyId
            && existing.Amount == amount
            && string.Equals(existing.CurrencyCode, currency, StringComparison.OrdinalIgnoreCase)
            && existing.Method == input.Method
            // PostgreSQL timestamptz stores microsecond precision; compare at that granularity.
            && TruncateToMicroseconds(existing.PaymentDateUtc) == TruncateToMicroseconds(DateTime.SpecifyKind(input.PaymentDateUtc, DateTimeKind.Utc));
        if (!samePayload)
            throw new BusinessException("This idempotency key was already used for a different payment. Supply a new key for a new payment.");
        return existing;
    }


    /// <summary>
    /// Void a receipt: reversing ledger entry for the premium, and commission correction via
    /// <see cref="CommissionService.ReverseForVoidedPaymentAsync"/> in the same transaction —
    /// including clawback adjustment entries and reversed carrier-payment allocations when
    /// commission had already been paid. Original records are preserved.
    /// </summary>
    public async Task VoidAsync(Guid paymentId, string reason, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new BusinessException("A reason is required to void a payment.");
        using var tx = db.BeginTransaction();
        // Lock order (consistent everywhere): tenant row first (serialises against actor
        // demotion/deactivation and other financial writes), then policy, then payment.
        // Both reads happen INSIDE the transaction, so a concurrent void either commits first
        // (this attempt then sees Voided after acquiring the locks and is rejected with no
        // duplicate reversal) or waits and revalidates against committed state.
        var peek = await db.Payments.AsNoTracking().Where(p => p.Id == paymentId)
            .Select(p => new { p.PolicyId, p.TenantId }).FirstOrDefaultAsync(ct)
            ?? throw new BusinessException("Payment was not found.");
        await db.LockTenantRowAsync(peek.TenantId, ct);
        await EnsureActorCurrentlyAuthorizedAsync(ct);
        if (peek.PolicyId.HasValue) await db.LockPolicyRowAsync(peek.PolicyId.Value, ct);
        await db.LockPaymentRowAsync(paymentId, ct);
        var payment = await GetAsync(paymentId, ct);
        if (payment.Status != PaymentStatus.Recorded) throw new BusinessException("Only a recorded payment can be voided.");
        payment.Status = PaymentStatus.Voided;
        payment.Notes = (payment.Notes is null ? string.Empty : payment.Notes + " ") + $"VOIDED: {reason}";
        payment.UpdatedAtUtc = DateTime.UtcNow;
        db.LedgerEntries.Add(new FinancialLedgerEntry
        {
            TenantId = payment.TenantId, Type = LedgerEntryType.PremiumReversal, Amount = -payment.Amount,
            CurrencyCode = payment.CurrencyCode, ReferenceType = nameof(Payment), ReferenceId = payment.Id,
            Description = $"Reversal of {payment.ReceiptNumber}: {reason}"
        });
        // Joins the current transaction (no nested BeginTransaction).
        await commissions.ReverseForVoidedPaymentAsync(payment, reason, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Payment.Void", nameof(Payment), payment.Id.ToString(), $"{payment.ReceiptNumber}: {reason}", ct);
    }

    private static DateTime TruncateToMicroseconds(DateTime value) =>
        new(value.Ticks - (value.Ticks % 10), DateTimeKind.Utc);

    /// <summary>Outstanding premium per policy: premium (as endorsed) minus recorded (non-voided) receipts, same currency only. Never negative: overpayment is rejected at recording time.</summary>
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
