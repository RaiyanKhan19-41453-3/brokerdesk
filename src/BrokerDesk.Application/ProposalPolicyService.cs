using BrokerDesk.Domain;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Application;

public sealed class ProposalPolicyService(IApplicationDbContext db, ITenantContext tenant, QuotationService quotations, NumberService numbers, ITenantUserDirectory userDirectory)
{
    /// <summary>Staff-actor revalidation from current DB state (tenant ownership + staff/PA role), invoked inside the operation's transaction after locks where present.</summary>
    private async Task EnsureStaffActorAsync(CancellationToken ct)
    {
        var actor = await FinanceActorGuardCore.EnsureActorInCurrentTenantAsync(userDirectory, tenant, ct);
        if (!actor.Roles.Intersect(RoleNames.Staff.Append(RoleNames.PlatformAdministrator)).Any())
            throw new BusinessException("The acting user is no longer authorized for policy servicing operations.");
    }

    public async Task<List<Proposal>> SearchAsync(string? search, ProposalStatus? status, CancellationToken ct = default)
    {
        var q = db.Proposals.Include(p => p.Customer).Include(p => p.Carrier).AsQueryable();
        if (status.HasValue) q = q.Where(p => p.Status == status);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            q = q.Where(p => p.Number.ToLower().Contains(s) || (p.CarrierReference != null && p.CarrierReference.ToLower().Contains(s)));
        }
        return await q.OrderByDescending(p => p.CreatedAtUtc).ToListAsync(ct);
    }

    public async Task<Proposal> GetAsync(Guid id, CancellationToken ct = default) =>
        await Guard.RequireFound(db.Proposals.Include(p => p.Customer).Include(p => p.Carrier).Include(p => p.History)
            .FirstOrDefaultAsync(p => p.Id == id, ct), "Proposal");

    public async Task<Proposal> CreateFromQuotationAsync(Guid quotationId, string? checklist, CancellationToken ct = default)
    {
        var tenantId = Guard.RequireTenant(tenant);
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(tenantId, ct);
        await EnsureStaffActorAsync(ct);
        await db.LockQuotationRowAsync(quotationId, ct);
        var quotation = await quotations.GetAsync(quotationId, ct);
        if (quotation.Status != QuotationStatus.Accepted || quotation.SelectedOptionId is null)
            throw new BusinessException("Only an accepted quotation with a selected offer can become a proposal.");
        var option = quotation.Options.First(o => o.Id == quotation.SelectedOptionId);
        var number = await numbers.NextAsync(NumberService.Proposal, "PR", () => numbers.MaxProposalSuffixAsync(ct), ct);
        var proposal = new Proposal
        {
            TenantId = tenantId, Number = number,
            QuotationId = quotation.Id, QuotationOptionId = option.Id,
            CustomerId = quotation.CustomerId, CarrierId = option.CarrierId, ProductId = quotation.ProductId,
            Status = ProposalStatus.Draft, DocumentChecklist = checklist,
            PreparedByUserId = tenant.UserId,
            History = new List<ProposalHistory> { new() { TenantId = tenantId, Status = ProposalStatus.Draft, Note = "Proposal prepared from accepted quotation.", ChangedByUserId = tenant.UserId } }
        };
        db.Proposals.Add(proposal);
        WorkflowRules.EnsureQuotationCanTransition(quotation.Status, QuotationStatus.Converted);
        quotation.Status = QuotationStatus.Converted;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Proposal.Create", nameof(Proposal), proposal.Id.ToString(), proposal.Number, ct);
        return proposal;
    }

    public async Task TransitionAsync(Guid id, ProposalStatus to, string? carrierReference, string? notes, CancellationToken ct = default)
    {
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await db.LockProposalRowAsync(id, ct);
        var proposal = await GetAsync(id, ct);
        await EnsureStaffActorAsync(ct);
        WorkflowRules.EnsureProposalCanTransition(proposal.Status, to);
        proposal.Status = to;
        if (!string.IsNullOrWhiteSpace(carrierReference)) proposal.CarrierReference = carrierReference.Trim();
        if (!string.IsNullOrWhiteSpace(notes)) proposal.UnderwritingNotes = notes;
        if (to == ProposalStatus.Submitted) proposal.SubmittedAtUtc = DateTime.UtcNow;
        if (to is ProposalStatus.Approved or ProposalStatus.Rejected) proposal.ReviewedAtUtc = DateTime.UtcNow;
        proposal.UpdatedAtUtc = DateTime.UtcNow;
        db.ProposalHistories.Add(new ProposalHistory { TenantId = proposal.TenantId, ProposalId = proposal.Id, Status = to, Note = notes, ChangedByUserId = tenant.UserId });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Proposal.Transition", nameof(Proposal), proposal.Id.ToString(), $"{proposal.Number} -> {to}", ct);
    }

    /// <summary>Issue a policy only after the carrier has approved the proposal. A customer clicking "Accept" never issues cover.</summary>
    public async Task<Policy> IssuePolicyAsync(Guid proposalId, string carrierPolicyNumber, DateTime startDateUtc, int termMonths, CancellationToken ct = default)
    {
        var tenantId = Guard.RequireTenant(tenant);
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(tenantId, ct);
        await db.LockProposalRowAsync(proposalId, ct);
        var proposal = await GetAsync(proposalId, ct);
        await EnsureStaffActorAsync(ct);
        if (proposal.Status != ProposalStatus.Approved)
            throw new BusinessException("A policy can only be issued after the carrier approves the proposal.");
        if (string.IsNullOrWhiteSpace(carrierPolicyNumber)) throw new BusinessException("Carrier policy number is required.");
        var existing = await db.Policies.FirstOrDefaultAsync(p => p.ProposalId == proposalId, ct);
        if (existing is not null) return existing; // tx disposed without changes

        var quotation = await db.Quotations.Include(q => q.Options).FirstAsync(q => q.Id == proposal.QuotationId, ct);
        var option = quotation.Options.First(o => o.Id == proposal.QuotationOptionId);
        var number = await numbers.NextAsync(NumberService.Policy, "PO", () => numbers.MaxPolicySuffixAsync(ct), ct);
        var start = DateTime.SpecifyKind(startDateUtc, DateTimeKind.Utc);
        var end = start.AddMonths(Math.Max(1, termMonths));
        var policy = new Policy
        {
            TenantId = tenantId, Number = number, CarrierPolicyNumber = carrierPolicyNumber.Trim(),
            CustomerId = proposal.CustomerId, CarrierId = proposal.CarrierId, ProductId = proposal.ProductId,
            QuotationId = quotation.Id, ProposalId = proposal.Id, AgentUserId = quotation.AssignedAgentUserId,
            Status = PolicyStatus.Active, SumInsured = option.CoverageLimit, Premium = option.TotalPremium,
            CommissionablePremium = option.CommissionablePremium, CurrencyCode = option.CurrencyCode,
            DeductibleAmount = option.DeductibleAmount, CoverageSummary = option.CoverageNotes,
            StartDateUtc = start, EndDateUtc = end, RenewalDateUtc = end,
            History = new List<PolicyHistory> { new() { TenantId = tenantId, Action = "Issued", Description = $"Issued after carrier approval. Carrier policy no. {carrierPolicyNumber}", ChangedByUserId = tenant.UserId } }
        };
        db.Policies.Add(policy);
        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex, "IX_Policies_TenantId_ProposalId"))
        {
            // The expected uniqueness conflict only: a concurrent issuance won the
            // (TenantId, ProposalId) race. Roll back fully, then return the winner ONLY after
            // verifying it belongs to this tenant and proposal (and the same quotation).
            // Every other database failure propagates untouched.
            await tx.DisposeAsync();
            db.DetachAll();
            var winner = await db.Policies.AsNoTracking().FirstOrDefaultAsync(p => p.ProposalId == proposalId, ct);
            if (winner is not null && winner.TenantId == tenantId && winner.QuotationId == proposal.QuotationId) return winner;
            throw;
        }
        await AuditWriter.WriteAsync(db, tenant, "Policy.Issue", nameof(Policy), policy.Id.ToString(), policy.Number, ct);
        return policy;
    }


    /// <summary>Provider-isolated unique-violation check (Npgsql PostgresException metadata read via reflection; no Npgsql reference in Application).</summary>
    private static bool IsUniqueViolation(DbUpdateException ex, string constraintName)
    {
        var inner = ex.InnerException;
        if (inner is null) return false;
        return IsExpectedUniqueViolation(
            inner.GetType().Name,
            inner.GetType().GetProperty("SqlState")?.GetValue(inner) as string,
            inner.GetType().GetProperty("ConstraintName")?.GetValue(inner) as string,
            constraintName);
    }

    /// <summary>Pure classification seam (unit-testable): only SQLSTATE 23505 on the exact expected constraint from a Postgres provider exception counts as the issuance race.</summary>
    internal static bool IsExpectedUniqueViolation(string? exceptionTypeName, string? sqlState, string? constraintName, string expectedConstraintName) =>
        exceptionTypeName == "PostgresException" && sqlState == "23505" && constraintName == expectedConstraintName;

    public async Task<List<Policy>> SearchPoliciesAsync(string? search, PolicyStatus? status, Guid? carrierId, Guid? agentId, CancellationToken ct = default)
    {
        var q = db.Policies.Include(p => p.Customer).Include(p => p.Carrier).Include(p => p.Product).AsQueryable();
        if (status.HasValue) q = q.Where(p => p.Status == status);
        if (carrierId.HasValue) q = q.Where(p => p.CarrierId == carrierId);
        if (agentId.HasValue) q = q.Where(p => p.AgentUserId == agentId);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            q = q.Where(p => p.Number.ToLower().Contains(s) || (p.CarrierPolicyNumber != null && p.CarrierPolicyNumber.ToLower().Contains(s))
                || p.Customer!.Email.ToLower().Contains(s));
        }
        return await q.OrderByDescending(p => p.CreatedAtUtc).ToListAsync(ct);
    }

    public async Task<Policy> GetPolicyAsync(Guid id, CancellationToken ct = default) =>
        await Guard.RequireFound(db.Policies.Include(p => p.Customer).Include(p => p.Carrier).Include(p => p.Product)
            .Include(p => p.Endorsements).Include(p => p.History)
            .FirstOrDefaultAsync(p => p.Id == id, ct), "Policy");

    public async Task AddEndorsementAsync(Guid policyId, string type, string description, decimal additionalPremium, string currencyCode, DateTime effectiveUtc, CancellationToken ct = default)
    {
        MoneyRules.ValidateCurrency(currencyCode);
        MoneyRules.EnsureNotNegative(additionalPremium, "Additional premium");
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await db.LockPolicyRowAsync(policyId, ct);
        var policy = await GetPolicyAsync(policyId, ct);
        await EnsureStaffActorAsync(ct);
        if (!string.Equals(policy.CurrencyCode, currencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new BusinessException("Endorsement currency must match the policy currency.");
        db.PolicyEndorsements.Add(new PolicyEndorsement
        {
            TenantId = policy.TenantId, PolicyId = policy.Id, Type = type, Description = description,
            AdditionalPremium = MoneyRules.Round(additionalPremium), CurrencyCode = currencyCode.Trim().ToUpperInvariant(),
            EffectiveDateUtc = DateTime.SpecifyKind(effectiveUtc, DateTimeKind.Utc), CreatedByUserId = tenant.UserId
        });
        policy.Premium = MoneyRules.Round(policy.Premium + additionalPremium);
        policy.CommissionablePremium = MoneyRules.Round(policy.CommissionablePremium + additionalPremium);
        policy.UpdatedAtUtc = DateTime.UtcNow;
        db.PolicyHistories.Add(new PolicyHistory { TenantId = policy.TenantId, PolicyId = policy.Id, Action = "Endorsement", Description = $"{type}: {description}", ChangedByUserId = tenant.UserId });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task TransitionPolicyAsync(Guid policyId, PolicyStatus to, string? description, CancellationToken ct = default)
    {
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await db.LockPolicyRowAsync(policyId, ct);
        var policy = await GetPolicyAsync(policyId, ct);
        await EnsureStaffActorAsync(ct);
        WorkflowRules.EnsurePolicyCanTransition(policy.Status, to);
        policy.Status = to; policy.UpdatedAtUtc = DateTime.UtcNow;
        db.PolicyHistories.Add(new PolicyHistory { TenantId = policy.TenantId, PolicyId = policy.Id, Action = to.ToString(), Description = description, ChangedByUserId = tenant.UserId });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Policy.Transition", nameof(Policy), policy.Id.ToString(), $"{policy.Number} -> {to}", ct);
    }
}
