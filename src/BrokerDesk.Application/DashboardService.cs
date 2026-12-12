using BrokerDesk.Domain;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Application;

public sealed class DashboardData
{
    public int TotalCustomers { get; set; }
    public int ActiveCustomers { get; set; }
    public int ActivePolicies { get; set; }
    public int NewQuotations30d { get; set; }
    public decimal QuoteConversionRate { get; set; }
    public int PoliciesExpiring30d { get; set; }
    public int OpenClaims { get; set; }
    public int PendingRenewals { get; set; }
    public Dictionary<string, decimal> PremiumByCurrency { get; set; } = new();
    public Dictionary<string, decimal> OutstandingByCurrency { get; set; } = new();
    public Dictionary<string, decimal> EarnedCommissionByCurrency { get; set; } = new();
    public Dictionary<string, decimal> ReceivedPaymentsByCurrency { get; set; } = new();
    public List<(string Label, decimal Value)> PremiumByLine { get; set; } = new();
    public List<(string Label, decimal Value)> PremiumByMonth { get; set; } = new();
    public List<(string Label, int Count)> ClaimsByStatus { get; set; } = new();
    public List<AuditLog> RecentActivity { get; set; } = new();
    public List<PolicyRenewal> UpcomingRenewals { get; set; } = new();
    public List<Claim> RecentClaims { get; set; } = new();
}

public sealed class DashboardService(IApplicationDbContext db, PaymentService payments, CommissionService commissions)
{
    public async Task<DashboardData> GetAsync(bool agentScoped = false, Guid? agentUserId = null, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var data = new DashboardData();

        var customers = db.Customers.AsNoTracking().AsQueryable();
        var policies = db.Policies.AsNoTracking().AsQueryable();
        var quotations = db.Quotations.AsNoTracking().AsQueryable();
        if (agentScoped && agentUserId.HasValue)
        {
            customers = customers.Where(c => c.AssignedAgentUserId == agentUserId);
            policies = policies.Where(p => p.AgentUserId == agentUserId);
            quotations = quotations.Where(q => q.AssignedAgentUserId == agentUserId);
        }

        data.TotalCustomers = await customers.CountAsync(ct);
        data.ActiveCustomers = await customers.CountAsync(c => c.Status == CustomerStatus.Active, ct);
        data.ActivePolicies = await policies.CountAsync(p => p.Status == PolicyStatus.Active, ct);
        data.NewQuotations30d = await quotations.CountAsync(q => q.CreatedAtUtc >= now.AddDays(-30), ct);

        var totalQuotes = await quotations.CountAsync(ct);
        var converted = await quotations.CountAsync(q => q.Status == QuotationStatus.Accepted || q.Status == QuotationStatus.Converted, ct);
        data.QuoteConversionRate = totalQuotes == 0 ? 0m : Math.Round(converted * 100m / totalQuotes, 1);

        data.PoliciesExpiring30d = await policies.CountAsync(p => p.Status == PolicyStatus.Active && p.EndDateUtc <= now.AddDays(30) && p.EndDateUtc >= now, ct);
        data.OpenClaims = await db.Claims.AsNoTracking().CountAsync(c => c.Status != ClaimStatus.Closed && c.Status != ClaimStatus.Settled, ct);
        data.PendingRenewals = await db.PolicyRenewals.AsNoTracking().CountAsync(r => r.Status == RenewalStatus.Pending, ct);

        var activePolicies = await policies.Where(p => p.Status == PolicyStatus.Active).ToListAsync(ct);
        foreach (var p in activePolicies)
            data.PremiumByCurrency[p.CurrencyCode] = (data.PremiumByCurrency.TryGetValue(p.CurrencyCode, out var v) ? v : 0m) + p.Premium;

        data.OutstandingByCurrency = await payments.GetOutstandingByCurrencyAsync(ct);

        var commissionSummary = await commissions.GetSummaryByCurrencyAsync(ct);
        foreach (var (currency, s) in commissionSummary)
            data.EarnedCommissionByCurrency[currency] = s.Recognized + s.Paid;

        var received = await db.Payments.AsNoTracking().Where(p => p.Status == PaymentStatus.Recorded).ToListAsync(ct);
        foreach (var p in received)
            data.ReceivedPaymentsByCurrency[p.CurrencyCode] = (data.ReceivedPaymentsByCurrency.TryGetValue(p.CurrencyCode, out var v) ? v : 0m) + p.Amount;

        var withProduct = await policies.Include(p => p.Product).AsNoTracking().Where(p => p.Status == PolicyStatus.Active).ToListAsync(ct);
        data.PremiumByLine = withProduct
            .GroupBy(p => p.Product?.BusinessLine.ToString() ?? "Unspecified")
            .Select(g => (g.Key, g.Sum(p => p.Premium))).OrderByDescending(x => x.Item2).ToList();

        data.PremiumByMonth = policies
            .Where(p => p.Status == PolicyStatus.Active && p.CreatedAtUtc >= now.AddMonths(-5))
            .AsEnumerable()
            .GroupBy(p => new DateTime(p.CreatedAtUtc.Year, p.CreatedAtUtc.Month, 1))
            .OrderBy(g => g.Key)
            .Select(g => ($"{g.Key:MMM yyyy}", g.Sum(p => p.Premium))).ToList();

        var claims = await db.Claims.AsNoTracking().ToListAsync(ct);
        data.ClaimsByStatus = claims.GroupBy(c => c.Status.ToString())
            .Select(g => (g.Key, g.Count())).OrderByDescending(x => x.Item2).ToList();
        data.RecentClaims = claims.OrderByDescending(c => c.ReportedDateUtc).Take(5).ToList();

        data.UpcomingRenewals = await db.PolicyRenewals.AsNoTracking()
            .Include(r => r.Policy).Include(r => r.Customer)
            .Where(r => r.Status == RenewalStatus.Pending)
            .OrderBy(r => r.DueDateUtc).Take(8).ToListAsync(ct);

        data.RecentActivity = await db.AuditLogs.AsNoTracking().OrderByDescending(a => a.CreatedAtUtc).Take(10).ToListAsync(ct);
        return data;
    }
}
