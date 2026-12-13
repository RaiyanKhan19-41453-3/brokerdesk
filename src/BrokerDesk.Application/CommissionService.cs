using System.Globalization;
using BrokerDesk.Domain;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Application;

/// <summary>
/// Commission accounting — deterministic per-receipt attribution model.
///
/// INVARIANT (the financial contract this class maintains):
///   Let F = full contractual commission for the policy (agreement applied to
///   commissionable premium). Let valid receipts for the policy be ordered
///   chronologically by (PaymentDateUtc, CreatedAtUtc, Id) with cumulative sums C_i.
///   Receipt i is ATTRIBUTED  A_i = B_i − B_(i−1),  where B_i = Round2(F × min(1, C_i / Premium))
///   (B_0 = 0). ΣA_i = Round2(F × min(1, Σvalid / Premium)) ≤ F — attribution can never
///   exceed the contractual entitlement, and every valid receipt's attributed amount is a pure
///   function of the valid-receipt set (not of processing order).
///
/// Recognition/voids maintain: for every premium payment p (valid or voided),
///   Σ commission entries for p (principal + adjustments) == A_p   (A_p = 0 when voided),
/// by posting append-only adjustment entries whenever the valid set changes (new backdated
/// receipt, void, recognition). Originals are never rewritten. Carrier allocations against a
/// payment's principal entry are reversed down to A_p when attribution shrinks (clawback cash
/// becomes unapplied/recoverable); they are never silently rewritten either (reversal rows).
///
/// Concurrency: every rebalance runs inside a transaction that first locks the policy row
/// (SELECT … FOR UPDATE on PostgreSQL), serialising competing recognition/void operations for
/// the same policy. Different policies lock different rows. Unique idempotency keys
/// (COMM-PAY-{paymentId}, COMM-ADJ-…) are the final safeguard.
///
/// Carrier payments: cash is allocated partially across principal entries via
/// <see cref="CommissionPaymentAllocation"/> rows; an entry is Paid only when allocated ≥ its
/// effective amount (principal + adjustments). Unapplied cash = received − net allocations.
/// </summary>
public sealed class CommissionService(IApplicationDbContext db, ITenantContext tenant, CatalogService catalog, ITenantUserDirectory userDirectory)
{
    /// <summary>
    /// Recognition with lock-before-read ordering and honest concurrency handling:
    /// peek only the lock keys → begin/join tx → lock policy → lock payment → reload payment,
    /// policy and product from the database → revalidate → rebalance (agreement resolved inside
    /// the transaction at rebalance time — a deliberate snapshot at statement time under
    /// READ COMMITTED; catalogue edits are not covered by the policy lock).
    /// Service-owned transactions retry the whole operation on DbUpdateConcurrencyException
    /// (bounded, fresh reads each attempt); only a verified persisted principal for this exact
    /// payment/policy/tenant may be returned after exhaustion. Caller-owned transactions
    /// propagate conflicts to their owner — never swallowed, never replaced.
    /// </summary>
    public async Task<CommissionEntry?> RecognizeForPaymentAsync(Payment payment, CancellationToken ct = default)
    {
        if (payment.PolicyId is null) return null;
        var ownsTx = db.CurrentTransaction is null;
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var principal = await RecognizeOnceAsync(payment.Id, ownsTx, ct);
                if (ownsTx && principal is not null)
                    await AuditWriter.WriteAsync(db, tenant, "Commission.Recognize", nameof(CommissionEntry), principal.Id.ToString(), $"{principal.Amount} {principal.CurrencyCode}", ct);
                return principal;
            }
            catch (DbUpdateConcurrencyException ex)
            {
                if (!ownsTx) throw; // caller owns the transaction: propagate, never swallow
                db.DetachAll();
                if (attempt < maxAttempts) continue;
                // Exhausted: a duplicate result is legitimate ONLY if the principal verifiably
                // exists AND the persisted attribution invariant already holds for this payment.
                // An old principal with stale attribution must never be reported as success.
                var winner = await db.CommissionEntries.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.IdempotencyKey == $"COMM-PAY-{payment.Id:N}"
                        && c.PaymentId == payment.Id && c.PolicyId == payment.PolicyId && c.TenantId == payment.TenantId, ct);
                if (winner is not null && payment.PolicyId.HasValue
                    && await VerifyAttributionAsync(payment.PolicyId.Value, payment.Id, ct))
                    return winner;
                throw new BusinessException(
                    $"Commission recognition failed after {maxAttempts} attempts due to concurrent modification ({ex.Message}). Attribution could not be verified; no success is reported. Please retry.");
            }
        }
    }

    private async Task<CommissionEntry?> RecognizeOnceAsync(Guid paymentId, bool ownsTx, CancellationToken ct)
    {
        using var tx = ownsTx ? db.BeginTransaction() : null;
        // Preliminary lookup INSIDE the transaction, only to learn the lock keys.
        var peek = await db.Payments.AsNoTracking().Where(p => p.Id == paymentId)
            .Select(p => new { p.PolicyId }).FirstOrDefaultAsync(ct);
        if (peek?.PolicyId is null) return null;

        await db.LockPolicyRowAsync(peek.PolicyId.Value, ct);
        await db.LockPaymentRowAsync(paymentId, ct);

        // Reload after locks: tracked instances (if any) are refreshed from committed state.
        var freshPayment = await db.Payments.FirstAsync(p => p.Id == paymentId, ct);
        await db.Entry(freshPayment).ReloadAsync(ct);
        if (freshPayment.Status != PaymentStatus.Recorded || freshPayment.PolicyId != peek.PolicyId) return null;

        var policy = await db.Policies.Include(p => p.Product).FirstAsync(p => p.Id == peek.PolicyId.Value, ct);
        await db.Entry(policy).ReloadAsync(ct);
        if (policy.Product is not null) await db.Entry(policy.Product).ReloadAsync(ct);

        // No actor guard here by design: recognition is an internal consequence of guarded
        // payment recording (FinanceActorGuardCore checked in PaymentService) or of voiding
        // (likewise guarded); it has no direct HTTP surface.
        var principals = await RebalancePolicyAsync(policy, null, ct);
        if (ownsTx)
        {
            await db.SaveChangesAsync(ct);
            await tx!.CommitAsync(ct);
        }
        return principals.TryGetValue(paymentId, out var principal) ? principal : null;
    }

    /// <summary>
    /// Rebalance after a void: the voided receipt drops out of the valid set (attribution → 0,
    /// allocations reversed, clawback adjustment posted) and remaining receipts absorb their
    /// recomputed attribution. Joins the caller's transaction (PaymentService.VoidAsync).
    /// </summary>
    public async Task ReverseForVoidedPaymentAsync(Payment payment, string reason, CancellationToken ct = default)
    {
        if (payment.PolicyId is null) return;
        // Lock BEFORE loading the policy used for calculation (the void caller already holds
        // policy+payment locks; locking again in the same transaction is a no-op re-acquire).
        await db.LockPolicyRowAsync(payment.PolicyId.Value, ct);
        var policy = await db.Policies.Include(p => p.Product).FirstOrDefaultAsync(p => p.Id == payment.PolicyId, ct);
        if (policy is null) return;
        await db.Entry(policy).ReloadAsync(ct);
        if (policy.Product is not null) await db.Entry(policy.Product).ReloadAsync(ct);
        await RebalancePolicyAsync(policy, reason, ct);
        // Caller owns SaveChanges/commit when a transaction is already active; otherwise save here.
        if (db.CurrentTransaction is null) await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Recompute per-receipt attribution for a policy and post adjustment/principal entries so
    /// each payment's net recognised commission equals its attribution. Caller must already hold
    /// the policy row lock inside a transaction. Returns principal entries by payment id.
    /// </summary>
    /// <summary>Deterministic per-receipt attribution targets for a policy's currently valid receipts.</summary>
    private async Task<(Dictionary<Guid, decimal> Targets, decimal CumulativeTotal)> ComputeAttributionTargetsAsync(Policy policy, decimal fullCommission, CancellationToken ct)
    {
        // Valid receipts in deterministic chronological order. The in-memory Status filter also
        // honours a same-transaction void that has not been flushed yet (tracked entity values).
        var receipts = (await db.Payments
            .Where(p => p.PolicyId == policy.Id && p.Status == PaymentStatus.Recorded)
            .OrderBy(p => p.PaymentDateUtc).ThenBy(p => p.CreatedAtUtc).ThenBy(p => p.Id)
            .ToListAsync(ct)).Where(p => p.Status == PaymentStatus.Recorded).ToList();

        var targets = new Dictionary<Guid, decimal>();
        decimal cumulative = 0m, previousBoundary = 0m;
        foreach (var receipt in receipts)
        {
            cumulative += receipt.Amount;
            var boundary = policy.Premium > 0
                ? MoneyRules.Round(fullCommission * Math.Min(1m, cumulative / policy.Premium))
                : fullCommission;
            targets[receipt.Id] = boundary - previousBoundary;
            previousBoundary = boundary;
        }
        return (targets, receipts.Sum(r => r.Amount));
    }

    /// <summary>
    /// Verify the attribution invariant for one payment against committed state:
    /// Σ principal+adjustment entries for the payment == current deterministic attribution
    /// (0 when the receipt is voided/not valid). Used on the retry-exhaustion path so a stale
    /// principal can never be reported as a successful recognition.
    /// </summary>
    public async Task<bool> VerifyAttributionAsync(Guid policyId, Guid paymentId, CancellationToken ct = default)
    {
        var policy = await db.Policies.AsNoTracking().Include(p => p.Product).FirstOrDefaultAsync(p => p.Id == policyId, ct);
        if (policy is null) return false;
        var agreement = await catalog.ResolveAgreementAsync(policy.CarrierId, policy.ProductId, DateTime.UtcNow, ct);
        var (type, percent, fixedAmount) = agreement is not null
            ? (agreement.Type, agreement.Percent, agreement.FixedAmount)
            : (CommissionType.Percentage, policy.Product?.DefaultCommissionPercent ?? 0m, 0m);
        var fullCommission = CommissionCalculator.Calculate(type, policy.CommissionablePremium, percent, fixedAmount);
        var (targets, _) = await ComputeAttributionTargetsAsync(policy, fullCommission, ct);
        var expected = targets.TryGetValue(paymentId, out var t) ? t : 0m;
        var net = await db.CommissionEntries.AsNoTracking()
            .Where(c => c.PaymentId == paymentId && c.PolicyId == policyId).SumAsync(c => c.Amount, ct);
        return MoneyRules.Round(net) == MoneyRules.Round(expected);
    }

    private async Task<Dictionary<Guid, CommissionEntry>> RebalancePolicyAsync(Policy policy, string? reversalReason, CancellationToken ct)
    {
        var agreement = await catalog.ResolveAgreementAsync(policy.CarrierId, policy.ProductId, DateTime.UtcNow, ct);
        decimal percent, fixedAmount; CommissionType type;
        if (agreement is not null) { type = agreement.Type; percent = agreement.Percent; fixedAmount = agreement.FixedAmount; }
        else { type = CommissionType.Percentage; percent = policy.Product?.DefaultCommissionPercent ?? 0m; fixedAmount = 0m; }
        var fullCommission = CommissionCalculator.Calculate(type, policy.CommissionablePremium, percent, fixedAmount);

        var (targets, cumulativeTotal) = await ComputeAttributionTargetsAsync(policy, fullCommission, ct);

        // Shared entry-locking protocol: lock every existing entry for this policy in
        // deterministic (CreatedAtUtc, Id) order BEFORE reading entries or allocation balances.
        // Carrier settlement takes the same entry locks (after its carrier lock); manual
        // allocation reversal takes the single entry lock. No path acquires policy/carrier
        // locks after entry locks, so no lock-order cycle exists.
        var existingEntryIds = await db.CommissionEntries.AsNoTracking()
            .Where(c => c.PolicyId == policy.Id)
            .OrderBy(c => c.CreatedAtUtc).ThenBy(c => c.Id)
            .Select(c => c.Id)
            .ToListAsync(ct);
        foreach (var entryId in existingEntryIds)
            await db.LockCommissionEntryRowAsync(entryId, ct);

        var allEntries = await db.CommissionEntries
            .Where(c => c.PolicyId == policy.Id)
            .OrderBy(c => c.CreatedAtUtc)
            .ToListAsync(ct);
        var paymentIds = new HashSet<Guid>(targets.Keys);
        foreach (var e in allEntries) if (e.PaymentId.HasValue) paymentIds.Add(e.PaymentId.Value);

        var principals = new Dictionary<Guid, CommissionEntry>();
        foreach (var paymentId in paymentIds)
        {
            var target = targets.TryGetValue(paymentId, out var t) ? t : 0m;
            var entriesForPayment = allEntries.Where(e => e.PaymentId == paymentId).ToList();
            var principal = entriesForPayment.FirstOrDefault(e => e.ReversesEntryId == null);
            var net = entriesForPayment.Sum(e => e.Amount);
            var delta = MoneyRules.Round(target - net);

            if (delta != 0m)
            {
                if (principal is null)
                {
                    principal = new CommissionEntry
                    {
                        TenantId = policy.TenantId, PolicyId = policy.Id, PaymentId = paymentId, CarrierId = policy.CarrierId,
                        AgentUserId = policy.AgentUserId, Type = type, RatePercent = percent, FixedAmount = fixedAmount,
                        CommissionablePremium = policy.CommissionablePremium, Amount = delta, CurrencyCode = policy.CurrencyCode,
                        Status = CommissionStatus.Recognized, IdempotencyKey = $"COMM-PAY-{paymentId:N}", RecognizedAtUtc = DateTime.UtcNow
                    };
                    db.CommissionEntries.Add(principal);
                    AddLedger(policy, LedgerEntryType.CommissionEarned, delta, principal.Id,
                        $"Commission attributed to receipt {paymentId} for policy {policy.Number}");
                }
                else
                {
                    var adjustmentKey = $"COMM-ADJ-{paymentId:N}-{target.ToString("0.00", CultureInfo.InvariantCulture)}-{cumulativeTotal.ToString("0.00", CultureInfo.InvariantCulture)}";
                    if (!await db.CommissionEntries.AnyAsync(c => c.IdempotencyKey == adjustmentKey, ct))
                    {
                        var adjustment = new CommissionEntry
                        {
                            TenantId = policy.TenantId, PolicyId = policy.Id, PaymentId = paymentId, CarrierId = policy.CarrierId,
                            AgentUserId = policy.AgentUserId, Type = type, RatePercent = percent, FixedAmount = fixedAmount,
                            CommissionablePremium = policy.CommissionablePremium, Amount = delta, CurrencyCode = policy.CurrencyCode,
                            Status = delta > 0 ? CommissionStatus.Recognized : CommissionStatus.Reversed,
                            IdempotencyKey = adjustmentKey, RecognizedAtUtc = DateTime.UtcNow, ReversesEntryId = principal.Id
                        };
                        db.CommissionEntries.Add(adjustment);
                        AddLedger(policy,
                            delta > 0 ? LedgerEntryType.CommissionEarned : LedgerEntryType.CommissionReversal,
                            delta, adjustment.Id,
                            delta > 0
                                ? $"Commission rebalance increase for receipt {paymentId} (policy {policy.Number})"
                                : $"Commission rebalance decrease for receipt {paymentId}: {reversalReason ?? "attribution recomputed"}");
                    }
                }
            }
            if (principal is null) continue;
            principals[paymentId] = principal;

            // Partially reverse excess carrier allocations (append-only reversal records;
            // original allocation rows are preserved and only flagged when fully reversed).
            var allocatedNet = await GetAllocatedNetAsync(principal.Id, ct);
            if (allocatedNet > target)
            {
                var excess = allocatedNet - target;
                var allocations = await db.CommissionPaymentAllocations
                    .Where(a => a.CommissionEntryId == principal.Id)
                    .OrderByDescending(a => a.CreatedAtUtc).ThenByDescending(a => a.Id)
                    .ToListAsync(ct);
                foreach (var allocation in allocations)
                {
                    if (excess <= 0) break;
                    var remainingForAllocation = await GetAllocationNetAsync(allocation.Id, ct);
                    if (remainingForAllocation <= 0) continue;
                    var take = Math.Min(excess, remainingForAllocation);
                    db.CommissionAllocationReversals.Add(new CommissionAllocationReversal
                    {
                        TenantId = policy.TenantId, AllocationId = allocation.Id,
                        CommissionEntryId = principal.Id, CommissionPaymentId = allocation.CommissionPaymentId,
                        Amount = MoneyRules.Round(take), CurrencyCode = allocation.CurrencyCode,
                        Reason = reversalReason ?? "Commission attribution decreased (rebalance)",
                        ReversedByUserId = tenant.UserId
                    });
                    excess -= take;
                    allocatedNet -= take;
                    if (remainingForAllocation - take <= 0)
                    {
                        allocation.ReversedAtUtc = DateTime.UtcNow;
                        allocation.ReversedByUserId = tenant.UserId;
                        allocation.ReversalReason = reversalReason ?? "Commission attribution decreased (rebalance)";
                    }
                }
            }

            // Principal status follows settlement against its effective (target) amount.
            principal.Status = target > 0 && allocatedNet >= target ? CommissionStatus.Paid : CommissionStatus.Recognized;
            principal.PaidAtUtc = principal.Status == CommissionStatus.Paid ? (principal.PaidAtUtc ?? DateTime.UtcNow) : null;
            principal.UpdatedAtUtc = DateTime.UtcNow;
        }
        return principals;

        void AddLedger(Policy p, LedgerEntryType ledgerType, decimal amount, Guid referenceId, string description)
        {
            db.LedgerEntries.Add(new FinancialLedgerEntry
            {
                TenantId = p.TenantId, Type = ledgerType, Amount = amount, CurrencyCode = p.CurrencyCode,
                ReferenceType = nameof(CommissionEntry), ReferenceId = referenceId, Description = description
            });
        }
    }

    public async Task<List<CommissionEntry>> SearchAsync(CommissionStatus? status, Guid? carrierId, CancellationToken ct = default)
    {
        var q = db.CommissionEntries.Include(c => c.Carrier).Include(c => c.Policy).AsQueryable();
        if (status.HasValue) q = q.Where(c => c.Status == status);
        if (carrierId.HasValue) q = q.Where(c => c.CarrierId == carrierId);
        return await q.OrderByDescending(c => c.CreatedAtUtc).ToListAsync(ct);
    }

    /// <summary>Net allocated amount for one allocation: original amount minus its reversal records.</summary>
    public async Task<decimal> GetAllocationNetAsync(Guid allocationId, CancellationToken ct = default)
    {
        var allocation = await db.CommissionPaymentAllocations.AsNoTracking()
            .Where(a => a.Id == allocationId).Select(a => a.Amount).FirstOrDefaultAsync(ct);
        var reversed = await db.CommissionAllocationReversals.AsNoTracking()
            .Where(r => r.AllocationId == allocationId).SumAsync(r => r.Amount, ct);
        return allocation - reversed;
    }

    /// <summary>Net allocated amount for an entry: Σ allocation amounts − Σ reversal records (legacy fully-reversed rows were migrated into reversal records).</summary>
    public async Task<decimal> GetAllocatedNetAsync(Guid commissionEntryId, CancellationToken ct = default)
    {
        var allocated = await db.CommissionPaymentAllocations.AsNoTracking()
            .Where(a => a.CommissionEntryId == commissionEntryId).SumAsync(a => a.Amount, ct);
        var reversed = await db.CommissionAllocationReversals.AsNoTracking()
            .Where(r => r.CommissionEntryId == commissionEntryId).SumAsync(r => r.Amount, ct);
        return allocated - reversed;
    }

    /// <summary>Net allocated amount across one carrier payment (allocations minus reversal records).</summary>
    public async Task<decimal> GetAllocatedNetForPaymentAsync(Guid commissionPaymentId, CancellationToken ct = default)
    {
        var allocated = await db.CommissionPaymentAllocations.AsNoTracking()
            .Where(a => a.CommissionPaymentId == commissionPaymentId).SumAsync(a => a.Amount, ct);
        var reversed = await db.CommissionAllocationReversals.AsNoTracking()
            .Where(r => r.CommissionPaymentId == commissionPaymentId).SumAsync(r => r.Amount, ct);
        return allocated - reversed;
    }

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
        var allocated = await GetAllocatedNetForPaymentAsync(payment.Id, ct);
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
        var tenantId = Guard.RequireTenant(tenant);
        var currency = currencyCode.Trim().ToUpperInvariant();

        using var tx = db.BeginTransaction();
        // Lock order: tenant -> carrier -> commission entries. Tenant lock serialises against
        // actor demotion/deactivation (same lock in user administration); actor authority is
        // revalidated from current DB roles inside this transaction before any money moves.
        // Carrier lock then serialises allocations per carrier (different carriers never block);
        // entry locks (deterministic order) meet rebalances at their entry locks — no cycle,
        // because no path takes tenant/carrier locks after entry locks.
        await db.LockTenantRowAsync(tenantId, ct);
        await FinanceActorGuardCore.EnsureCurrentlyAuthorizedAsync(userDirectory, tenant, ct);
        var carrier = await db.Carriers.FirstOrDefaultAsync(c => c.Id == carrierId, ct)
            ?? throw new BusinessException("Carrier was not found.");
        await db.LockCarrierRowAsync(carrierId, ct);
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
            .OrderBy(c => c.CreatedAtUtc).ThenBy(c => c.Id).ToListAsync(ct);
        foreach (var entry in open)
            await db.LockCommissionEntryRowAsync(entry.Id, ct);

        foreach (var entry in open)
        {
            if (remaining <= 0) break;
            // Reload after entry locks so amounts/status are current committed state.
            await db.Entry(entry).ReloadAsync(ct);
            entry.UpdatedAtUtc = DateTime.UtcNow; // touch so xmin detects any concurrent writer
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
        using var tx = db.BeginTransaction();
        var peek = await db.CommissionPaymentAllocations.AsNoTracking()
            .Where(a => a.Id == allocationId).Select(a => new { a.CommissionEntryId, a.TenantId }).FirstOrDefaultAsync(ct)
            ?? throw new BusinessException("Commission allocation was not found.");
        await db.LockTenantRowAsync(peek.TenantId, ct);
        await FinanceActorGuardCore.EnsureCurrentlyAuthorizedAsync(userDirectory, tenant, ct);
        await db.LockCommissionEntryRowAsync(peek.CommissionEntryId, ct);
        var allocation = await Guard.RequireFound(
            db.CommissionPaymentAllocations.FirstOrDefaultAsync(a => a.Id == allocationId, ct), "Commission allocation");
        await db.Entry(allocation).ReloadAsync(ct);
        var remainingNet = await GetAllocationNetAsync(allocation.Id, ct);
        if (remainingNet <= 0) throw new BusinessException("This allocation has already been fully reversed.");
        db.CommissionAllocationReversals.Add(new CommissionAllocationReversal
        {
            TenantId = allocation.TenantId, AllocationId = allocation.Id,
            CommissionEntryId = allocation.CommissionEntryId, CommissionPaymentId = allocation.CommissionPaymentId,
            Amount = MoneyRules.Round(remainingNet), CurrencyCode = allocation.CurrencyCode,
            Reason = reason, ReversedByUserId = tenant.UserId
        });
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
    /// Per-currency summary: EarnedNet = Σ all entries except legacy directly-reversed principals
    /// (principal + adjustment entries net to each payment's attribution);
    /// Paid = net allocations still applied; Recognized = EarnedNet − Paid (floored at 0);
    /// ClawbackRecoverable = reversed allocation amounts; Unapplied = received − Paid.
    /// </summary>
    public async Task<Dictionary<string, CommissionSummary>> GetSummaryByCurrencyAsync(CancellationToken ct = default)
    {
        var entries = await db.CommissionEntries.AsNoTracking().ToListAsync(ct);
        var allocations = await db.CommissionPaymentAllocations.AsNoTracking().ToListAsync(ct);
        var reversals = await db.CommissionAllocationReversals.AsNoTracking().ToListAsync(ct);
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
            if (!(e.Status == CommissionStatus.Reversed && e.ReversesEntryId == null)) s.EarnedNet += e.Amount;
            if (e.Status == CommissionStatus.Pending) s.Pending += e.Amount;
            if (e.Status == CommissionStatus.Payable) s.Payable += e.Amount;
        }
        foreach (var a in allocations) For(a.CurrencyCode).Paid += a.Amount;
        foreach (var r in reversals)
        {
            var s = For(r.CurrencyCode);
            s.Paid -= r.Amount;               // net allocated
            s.ClawbackRecoverable += r.Amount; // cash previously applied, now recoverable/unapplied
            s.GrossReversed += r.Amount;
        }
        foreach (var p in payments) For(p.CurrencyCode).Received += p.Amount;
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
        public decimal EarnedNet;
        public decimal Paid;
        public decimal Recognized;
        public decimal Received;
        public decimal Unapplied;
        public decimal ClawbackRecoverable;
        /// <summary>Total reversal-record amounts (= ClawbackRecoverable; kept explicit for report reconciliation).</summary>
        public decimal GrossReversed;
    }
}
