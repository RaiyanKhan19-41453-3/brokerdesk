namespace BrokerDesk.Domain;

/// <summary>Explicit, testable status-transition rules. Invalid transitions throw with a business message.</summary>
public static class WorkflowRules
{
    public static void EnsureQuotationCanTransition(QuotationStatus from, QuotationStatus to)
    {
        var allowed = from switch
        {
            QuotationStatus.Draft => new[] { QuotationStatus.QuotesReceived, QuotationStatus.Rejected, QuotationStatus.Expired },
            QuotationStatus.QuotesReceived => new[] { QuotationStatus.Presented, QuotationStatus.Accepted, QuotationStatus.Rejected, QuotationStatus.Expired },
            QuotationStatus.Presented => new[] { QuotationStatus.Accepted, QuotationStatus.Rejected, QuotationStatus.Expired },
            QuotationStatus.Accepted => new[] { QuotationStatus.Converted },
            _ => Array.Empty<QuotationStatus>()
        };
        if (!allowed.Contains(to))
            throw new InvalidOperationException($"Quotation cannot move from {from} to {to}.");
    }

    public static void EnsureProposalCanTransition(ProposalStatus from, ProposalStatus to)
    {
        var allowed = from switch
        {
            ProposalStatus.Draft => new[] { ProposalStatus.Submitted, ProposalStatus.Withdrawn },
            ProposalStatus.Submitted => new[] { ProposalStatus.UnderReview, ProposalStatus.InfoRequested, ProposalStatus.Approved, ProposalStatus.Rejected, ProposalStatus.Withdrawn },
            ProposalStatus.UnderReview => new[] { ProposalStatus.InfoRequested, ProposalStatus.Approved, ProposalStatus.Rejected, ProposalStatus.Withdrawn },
            ProposalStatus.InfoRequested => new[] { ProposalStatus.Submitted, ProposalStatus.Withdrawn },
            _ => Array.Empty<ProposalStatus>()
        };
        if (!allowed.Contains(to))
            throw new InvalidOperationException($"Proposal cannot move from {from} to {to}.");
    }

    public static void EnsurePolicyCanTransition(PolicyStatus from, PolicyStatus to)
    {
        var allowed = from switch
        {
            PolicyStatus.Pending => new[] { PolicyStatus.Active, PolicyStatus.Cancelled },
            PolicyStatus.Active => new[] { PolicyStatus.Expired, PolicyStatus.Cancelled, PolicyStatus.Lapsed, PolicyStatus.Renewed },
            PolicyStatus.Expired => new[] { PolicyStatus.Renewed, PolicyStatus.Lapsed },
            _ => Array.Empty<PolicyStatus>()
        };
        if (!allowed.Contains(to))
            throw new InvalidOperationException($"Policy cannot move from {from} to {to}.");
    }

    public static void EnsureClaimCanTransition(ClaimStatus from, ClaimStatus to)
    {
        var allowed = from switch
        {
            ClaimStatus.Reported => new[] { ClaimStatus.SubmittedToInsurer, ClaimStatus.Closed },
            ClaimStatus.SubmittedToInsurer => new[] { ClaimStatus.Acknowledged, ClaimStatus.UnderReview, ClaimStatus.InfoRequired },
            ClaimStatus.Acknowledged => new[] { ClaimStatus.UnderReview, ClaimStatus.InfoRequired },
            ClaimStatus.UnderReview => new[] { ClaimStatus.InfoRequired, ClaimStatus.Approved, ClaimStatus.PartiallyApproved, ClaimStatus.Rejected },
            ClaimStatus.InfoRequired => new[] { ClaimStatus.UnderReview, ClaimStatus.SubmittedToInsurer, ClaimStatus.Closed },
            ClaimStatus.Approved => new[] { ClaimStatus.Settled, ClaimStatus.Closed },
            ClaimStatus.PartiallyApproved => new[] { ClaimStatus.Settled, ClaimStatus.Closed },
            ClaimStatus.Rejected => new[] { ClaimStatus.Closed },
            ClaimStatus.Settled => new[] { ClaimStatus.Closed },
            _ => Array.Empty<ClaimStatus>()
        };
        if (!allowed.Contains(to))
            throw new InvalidOperationException($"Claim cannot move from {from} to {to}.");
    }

    public static bool IsRenewalEligible(PolicyStatus status, DateTime endDateUtc, DateTime nowUtc, int graceDays = 30)
    {
        if (status is PolicyStatus.Cancelled or PolicyStatus.Renewed or PolicyStatus.Lapsed) return false;
        if (status == PolicyStatus.Pending) return false;
        return nowUtc <= endDateUtc.AddDays(graceDays);
    }

    public static string RenewalCycleKey(Guid policyId, DateTime endDateUtc) =>
        $"{policyId:N}:{endDateUtc:yyyyMMdd}";

    public static bool CanCustomerAcceptQuotation(Quotation q, QuotationOption? selected, DateTime nowUtc)
    {
        if (q.Status is not (QuotationStatus.Presented or QuotationStatus.QuotesReceived)) return false;
        if (selected is null) return false;
        return selected.ValidUntilUtc >= nowUtc && q.ExpiresAtUtc >= nowUtc;
    }
}
