using System.Text;
using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using BrokerDesk.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Web.Controllers;

[Authorize]
public class DocumentsController(DocumentService service, AppDbContext db, ITenantContext tenantContext) : Controller
{
    public async Task<IActionResult> Index(string? entityType, Guid? entityId, CancellationToken ct = default)
    {
        if (User.IsInRole(RoleNames.Customer))
        {
            if (tenantContext.CustomerId is null) return RedirectToAction("Index", "Portal");
            return RedirectToAction("Documents", "Portal");
        }
        var query = db.Documents.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(entityType)) query = query.Where(d => d.EntityType == entityType);
        if (entityId.HasValue) query = query.Where(d => d.EntityId == entityId);
        ViewData["Title"] = "Documents";
        return View(await query.OrderByDescending(d => d.CreatedAtUtc).Take(200).ToListAsync(ct));
    }

    public IActionResult Upload(string entityType, Guid entityId, DocumentCategory category = DocumentCategory.Other)
    {
        if (User.IsInRole(RoleNames.Customer) && entityType != "Claim")
            return RedirectToAction("Documents", "Portal");
        ViewData["EntityType"] = entityType;
        ViewData["EntityId"] = entityId;
        ViewData["Category"] = category;
        ViewData["Title"] = "Upload document";
        return View();
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Upload(string entityType, Guid entityId, DocumentCategory category, IFormFile? file, CancellationToken ct = default)
    {
        if (file is null || file.Length == 0)
        {
            TempData["Error"] = "Choose a file to upload.";
            return RedirectToAction(nameof(Index), new { entityType, entityId });
        }
        try
        {
            // Customers may upload only against their own records (verified through the entity).
            if (User.IsInRole(RoleNames.Customer))
            {
                var ownClaim = await db.Claims.AsNoTracking().FirstOrDefaultAsync(c => c.Id == entityId && c.CustomerId == tenantContext.CustomerId, ct);
                if (ownClaim is null && !(entityType == "Policy" && await db.Policies.AnyAsync(p => p.Id == entityId && p.CustomerId == tenantContext.CustomerId, ct))
                    && !(entityType == "Customer" && tenantContext.CustomerId == entityId))
                {
                    TempData["Error"] = "You can only upload documents for your own records.";
                    return RedirectToAction("Documents", "Portal");
                }
            }
            await using var stream = file.OpenReadStream();
            var doc = await service.UploadAsync(stream, file.FileName, file.ContentType, category, entityType, entityId, ct);
            TempData["Success"] = $"Document '{doc.FileName}' uploaded securely (outside the web root).";
        }
        catch (BusinessException ex) { TempData["Error"] = ex.Message; }
        return entityType switch
        {
            "Policy" => RedirectToAction("Details", "Policies", new { id = entityId }),
            "Claim" when User.IsInRole(RoleNames.Customer) => RedirectToAction("ClaimDetails", "Portal", new { id = entityId }),
            "Claim" => RedirectToAction("Details", "Claims", new { id = entityId }),
            "Customer" => RedirectToAction("Details", "Customers", new { id = entityId }),
            _ => RedirectToAction(nameof(Index), new { entityType, entityId })
        };
    }

    public async Task<IActionResult> Download(Guid id, CancellationToken ct = default)
    {
        try
        {
            var doc = await service.GetAsync(id, ct);
            if (User.IsInRole(RoleNames.Customer) && !await CustomerOwnsDocumentAsync(doc, ct))
                return Forbid();
            await using var stream = await service.OpenReadAsync(id, ct);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, ct);
            db.AuditLogs.Add(new AuditLog { TenantId = tenantContext.TenantId, ActorUserId = tenantContext.UserId, ActorName = tenantContext.UserName, Action = "Document.Download", EntityType = "StoredDocument", EntityId = doc.Id.ToString(), Description = doc.FileName });
            await db.SaveChangesAsync(ct);
            return File(ms.ToArray(), doc.ContentType, doc.FileName);
        }
        catch (BusinessException ex) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Index)); }
    }

    private async Task<bool> CustomerOwnsDocumentAsync(StoredDocument doc, CancellationToken ct)
    {
        var customerId = tenantContext.CustomerId ?? Guid.Empty;
        return doc.EntityType switch
        {
            "Customer" => doc.EntityId == customerId,
            "Policy" => await db.Policies.AnyAsync(p => p.Id == doc.EntityId && p.CustomerId == customerId, ct),
            "Claim" => await db.Claims.AnyAsync(c => c.Id == doc.EntityId && c.CustomerId == customerId, ct),
            "Quotation" => await db.Quotations.AnyAsync(q => q.Id == doc.EntityId && q.CustomerId == customerId, ct),
            _ => false
        };
    }
}

[Authorize(Policy = "StaffOnly")]
public class NotificationsController(NotificationService service) : Controller
{
    public async Task<IActionResult> Index(int page = 1, CancellationToken ct = default)
    {
        var all = await service.GetRecentAsync(500, ct);
        ViewData["Title"] = "Notification history";
        return View(Paging.Paginate(all, page));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> DispatchNow(CancellationToken ct = default)
    {
        var (sent, failed) = await service.DispatchPendingAsync(null, ct);
        TempData["Success"] = $"Dispatch complete: {sent} sent, {failed} failed. A notification is marked 'Sent' only after the SMTP server accepts it (Mailpit locally).";
        return RedirectToAction(nameof(Index));
    }
}

[Authorize(Policy = "ReportsAccess")]
public class ReportsController(AppDbContext db, PaymentService payments, CommissionService commissions, ITenantContext tenantContext) : Controller
{
    public IActionResult Index()
    {
        ViewData["Title"] = "Reports";
        return View();
    }

    public async Task<IActionResult> PremiumProduction(DateTime? from, DateTime? to, Guid? carrierId, CancellationToken ct = default)
    {
        var (fromUtc, toUtc) = Range(from, to);
        var q = db.Policies.AsNoTracking().Where(p => p.CreatedAtUtc >= fromUtc && p.CreatedAtUtc <= toUtc);
        if (carrierId.HasValue) q = q.Where(p => p.CarrierId == carrierId);
        var policies = await q.Include(p => p.Carrier).Include(p => p.Product).ToListAsync(ct);
        ViewData["Carriers"] = await db.Carriers.AsNoTracking().ToListAsync(ct);
        ViewData["Title"] = "Premium production report";
        return View(policies);
    }

    public async Task<IActionResult> Conversion(DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        var (fromUtc, toUtc) = Range(from, to);
        var quotes = await db.Quotations.AsNoTracking().Where(q => q.CreatedAtUtc >= fromUtc && q.CreatedAtUtc <= toUtc).ToListAsync(ct);
        ViewData["ByStatus"] = quotes.GroupBy(q => q.Status).OrderBy(g => g.Key).Select(g => (g.Key, g.Count())).ToList();
        ViewData["Total"] = quotes.Count;
        ViewData["Converted"] = quotes.Count(q => q.Status is QuotationStatus.Accepted or QuotationStatus.Converted);
        ViewData["Title"] = "Quotation conversion report";
        return View(quotes);
    }

    public async Task<IActionResult> Receivables(CancellationToken ct = default)
    {
        var policies = await db.Policies.AsNoTracking().Include(p => p.Customer).Where(p => p.Status == PolicyStatus.Active || p.Status == PolicyStatus.Pending).ToListAsync(ct);
        var paid = await db.Payments.AsNoTracking().Where(p => p.Status == PaymentStatus.Recorded && p.PolicyId != null).ToListAsync(ct);
        var rows = policies.Select(p => new ReceivableRow(p, p.Premium - paid.Where(x => x.PolicyId == p.Id).Sum(x => x.Amount)))
            .Where(r => r.Outstanding > 0).OrderByDescending(r => r.Outstanding).ToList();
        ViewData["ByCurrency"] = await payments.GetOutstandingByCurrencyAsync(ct);
        ViewData["Title"] = "Outstanding receivables";
        return View(rows);
    }

    public sealed record ReceivableRow(Policy Policy, decimal Outstanding);

    public async Task<IActionResult> AgentPerformance(CancellationToken ct = default)
    {
        var users = await db.Users.AsNoTracking()
            .Where(u => u.IsActive && (tenantContext.IsPlatformAdmin || u.TenantId == tenantContext.TenantId))
            .OrderBy(u => u.FullName).ToListAsync(ct);
        var policies = await db.Policies.AsNoTracking().ToListAsync(ct);
        var commission = await db.CommissionEntries.AsNoTracking().ToListAsync(ct);
        var rows = users.Select(u => new
        {
            User = u,
            Customers = 0,
            Policies = policies.Count(p => p.AgentUserId == u.Id),
            PremiumText = string.Join(" · ", policies.Where(p => p.AgentUserId == u.Id).GroupBy(p => p.CurrencyCode).Select(g => Fmt.Money(g.Sum(p => p.Premium), g.Key))),
            CommissionText = string.Join(" · ", commission.Where(c => c.AgentUserId == u.Id && c.Status != CommissionStatus.Reversed).GroupBy(c => c.CurrencyCode).Select(g => Fmt.Money(g.Sum(c => c.Amount), g.Key)))
        }).Where(r => r.Policies > 0).OrderByDescending(r => r.Policies).ToList();
        ViewData["Title"] = "Agent performance";
        return View(rows);
    }

    public async Task<IActionResult> ClaimsBreakdown(CancellationToken ct = default)
    {
        var claims = await db.Claims.AsNoTracking().ToListAsync(ct);
        ViewData["ByStatus"] = claims.GroupBy(c => c.Status).OrderBy(g => g.Key).Select(g => (Status: g.Key, Count: g.Count(), Estimated: g.Sum(c => c.EstimatedAmount))).ToList();
        ViewData["Title"] = "Claims breakdown";
        return View(claims);
    }

    public async Task<IActionResult> Commissions(CancellationToken ct = default)
    {
        ViewData["Summary"] = await commissions.GetSummaryByCurrencyAsync(ct);
        ViewData["Title"] = "Commission report";
        return View(await commissions.SearchAsync(null, null, ct));
    }

    public async Task<IActionResult> ExportPremium(DateTime? from, DateTime? to, CancellationToken ct = default)
    {
        var (fromUtc, toUtc) = Range(from, to);
        var policies = await db.Policies.AsNoTracking()
            .Include(p => p.Customer).Include(p => p.Carrier)
            .Where(p => p.CreatedAtUtc >= fromUtc && p.CreatedAtUtc <= toUtc).ToListAsync(ct);
        var sb = new StringBuilder();
        sb.AppendLine("Policy,Customer,Carrier,Premium,Currency,Status,Start,End");
        foreach (var p in policies)
            sb.AppendLine(string.Join(",", CustomersController.Csv(p.Number), CustomersController.Csv(p.Customer?.DisplayName), CustomersController.Csv(p.Carrier?.Name), p.Premium.ToString(System.Globalization.CultureInfo.InvariantCulture), CustomersController.Csv(p.CurrencyCode), p.Status, p.StartDateUtc.ToString("yyyy-MM-dd"), p.EndDateUtc.ToString("yyyy-MM-dd")));
        return File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", "premium-production.csv");
    }

    private static (DateTime From, DateTime To) Range(DateTime? from, DateTime? to) =>
        (from.HasValue ? DateTime.SpecifyKind(from.Value, DateTimeKind.Utc) : DateTime.UtcNow.AddYears(-1),
         to.HasValue ? DateTime.SpecifyKind(to.Value, DateTimeKind.Utc).AddDays(1) : DateTime.UtcNow.AddDays(1));
}

[Authorize(Policy = "StaffOnly")]
public class LearningController : Controller
{
    public IActionResult Index()
    {
        ViewData["Title"] = "Learning Center";
        return View(LearningContent.Topics);
    }

    public IActionResult Topic(string slug)
    {
        var topic = LearningContent.Topics.FirstOrDefault(t => t.Slug == slug);
        if (topic is null) return RedirectToAction(nameof(Index));
        ViewData["Title"] = topic.Title;
        return View(topic);
    }
}
