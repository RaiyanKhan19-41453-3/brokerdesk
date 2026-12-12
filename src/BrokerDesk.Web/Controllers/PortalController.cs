using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using BrokerDesk.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Web.Controllers;

/// <summary>
/// Customer self-service portal. Every query is additionally constrained to the signed-in
/// customer's own record (defence in depth on top of the tenant query filter), so changing
/// an ID in the URL can never expose another customer's data.
/// </summary>
[Authorize(Policy = "CustomerOnly")]
public class PortalController(AppDbContext db, ITenantContext tenantContext, ClaimService claims, DocumentService documents, QuotationService quotations) : Controller
{
    private Guid CustomerId => tenantContext.CustomerId ?? Guid.Empty;
    private bool HasCustomer => tenantContext.CustomerId.HasValue && tenantContext.CustomerId.Value != Guid.Empty;

    public async Task<IActionResult> Index(CancellationToken ct = default)
    {
        if (!HasCustomer) { ViewData["Title"] = "My portal"; return View("NoAccount"); }
        var customer = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == CustomerId, ct);
        ViewData["Customer"] = customer;
        ViewData["Policies"] = await db.Policies.AsNoTracking().Where(p => p.CustomerId == CustomerId).OrderByDescending(p => p.EndDateUtc).ToListAsync(ct);
        ViewData["OpenClaims"] = await db.Claims.AsNoTracking().Where(c => c.CustomerId == CustomerId && c.Status != ClaimStatus.Closed).CountAsync(ct);
        ViewData["Outstanding"] = await OutstandingAsync(ct);
        ViewData["Title"] = "My BrokerDesk";
        return View();
    }

    public async Task<IActionResult> Policies(CancellationToken ct = default)
    {
        ViewData["Title"] = "My policies";
        return View(await db.Policies.AsNoTracking().Where(p => p.CustomerId == CustomerId).Include(p => p.Product).Include(p => p.Carrier).OrderByDescending(p => p.EndDateUtc).ToListAsync(ct));
    }

    public async Task<IActionResult> PolicyDetails(Guid id, CancellationToken ct = default)
    {
        var policy = await db.Policies.AsNoTracking().Include(p => p.Product).Include(p => p.Carrier).Include(p => p.Endorsements)
            .FirstOrDefaultAsync(p => p.Id == id && p.CustomerId == CustomerId, ct);
        if (policy is null) return NotFound();
        ViewData["Documents"] = await documents.ListForEntityAsync("Policy", id, ct);
        ViewData["Title"] = $"Policy {policy.Number}";
        return View(policy);
    }

    public async Task<IActionResult> Quotations(CancellationToken ct = default)
    {
        ViewData["Title"] = "My quotations";
        return View(await db.Quotations.AsNoTracking().Include(q => q.Options).ThenInclude(o => o.Carrier)
            .Where(q => q.CustomerId == CustomerId).OrderByDescending(q => q.CreatedAtUtc).ToListAsync(ct));
    }

    public async Task<IActionResult> QuoteDetails(Guid id, CancellationToken ct = default)
    {
        var quote = await db.Quotations.AsNoTracking().Include(q => q.Options).ThenInclude(o => o.Carrier).Include(q => q.Product)
            .FirstOrDefaultAsync(q => q.Id == id && q.CustomerId == CustomerId, ct);
        if (quote is null) return NotFound();
        ViewData["Title"] = $"Quotation {quote.Number}";
        return View(quote);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AcceptQuote(Guid id, Guid optionId, CancellationToken ct = default)
    {
        var quote = await db.Quotations.FirstOrDefaultAsync(q => q.Id == id && q.CustomerId == CustomerId, ct);
        if (quote is null) return NotFound();
        try
        {
            await quotations.AcceptAsync(id, optionId, "Accepted via customer portal.", ct);
            TempData["Success"] = "Offer accepted. Your agent will now prepare a proposal for the insurer — cover begins only after the carrier confirms issuance.";
        }
        catch (Exception ex) when (ex is BusinessException or InvalidOperationException) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(QuoteDetails), new { id });
    }

    public async Task<IActionResult> Payments(CancellationToken ct = default)
    {
        ViewData["Outstanding"] = await OutstandingAsync(ct);
        ViewData["Title"] = "My payments";
        return View(await db.Payments.AsNoTracking().Include(p => p.Policy).Where(p => p.CustomerId == CustomerId).OrderByDescending(p => p.PaymentDateUtc).ToListAsync(ct));
    }

    public async Task<IActionResult> Claims(CancellationToken ct = default)
    {
        ViewData["Title"] = "My claims";
        return View(await db.Claims.AsNoTracking().Where(c => c.CustomerId == CustomerId).OrderByDescending(c => c.ReportedDateUtc).ToListAsync(ct));
    }

    public async Task<IActionResult> ReportClaim(Guid? policyId, CancellationToken ct = default)
    {
        var model = new ClaimReportViewModel
        {
            PolicyId = policyId ?? Guid.Empty,
            Policies = await db.Policies.AsNoTracking().Where(p => p.CustomerId == CustomerId && p.Status == PolicyStatus.Active).ToListAsync(ct)
        };
        ViewData["Title"] = "Report a claim (FNOL)";
        return View(model);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ReportClaim(ClaimReportViewModel model, CancellationToken ct = default)
    {
        model.Policies = await db.Policies.AsNoTracking().Where(p => p.CustomerId == CustomerId && p.Status == PolicyStatus.Active).ToListAsync(ct);
        if (!ModelState.IsValid) return View(model);
        try
        {
            var claim = await claims.ReportAsync(new ClaimCreate(model.PolicyId, model.IncidentDate, model.Description, model.EstimatedAmount, model.CurrencyCode), CustomerId, ct);
            TempData["Success"] = $"Claim {claim.Number} reported. Your claims officer will review and submit it to the insurer.";
            return RedirectToAction(nameof(ClaimDetails), new { id = claim.Id });
        }
        catch (Exception ex) when (ex is BusinessException or ArgumentException) { ModelState.AddModelError(string.Empty, ex.Message); return View(model); }
    }

    public async Task<IActionResult> UploadClaimDocument(Guid claimId, CancellationToken ct = default)
    {
        var claim = await db.Claims.AsNoTracking().FirstOrDefaultAsync(c => c.Id == claimId && c.CustomerId == CustomerId, ct);
        if (claim is null) return NotFound();
        ViewData["Claim"] = claim;
        ViewData["Title"] = "Upload claim document";
        return View();
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UploadClaimDocument(Guid claimId, IFormFile? file, CancellationToken ct = default)
    {
        var claim = await db.Claims.AsNoTracking().FirstOrDefaultAsync(c => c.Id == claimId && c.CustomerId == CustomerId, ct);
        if (claim is null) return NotFound();
        if (file is null || file.Length == 0) { TempData["Error"] = "Choose a file to upload."; return RedirectToAction(nameof(ClaimDetails), new { id = claimId }); }
        try
        {
            await using var stream = file.OpenReadStream();
            await documents.UploadAsync(stream, file.FileName, file.ContentType, DocumentCategory.ClaimEvidence, "Claim", claimId, ct);
            TempData["Success"] = "Document uploaded to your claim.";
        }
        catch (BusinessException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(ClaimDetails), new { id = claimId });
    }

    public async Task<IActionResult> ClaimDetails(Guid id, CancellationToken ct = default)
    {
        var claim = await db.Claims.AsNoTracking().Include(c => c.Policy).Include(c => c.History)
            .FirstOrDefaultAsync(c => c.Id == id && c.CustomerId == CustomerId, ct);
        if (claim is null) return NotFound();
        ViewData["Documents"] = await documents.ListForEntityAsync("Claim", id, ct);
        ViewData["Title"] = $"Claim {claim.Number}";
        return View(claim);
    }

    public async Task<IActionResult> Documents(CancellationToken ct = default)
    {
        var policyIds = await db.Policies.AsNoTracking().Where(p => p.CustomerId == CustomerId).Select(p => p.Id).ToListAsync(ct);
        var claimIds = await db.Claims.AsNoTracking().Where(c => c.CustomerId == CustomerId).Select(c => c.Id).ToListAsync(ct);
        var docs = await db.Documents.AsNoTracking().Where(d =>
            (d.EntityType == "Customer" && d.EntityId == CustomerId) ||
            (d.EntityType == "Policy" && policyIds.Contains(d.EntityId)) ||
            (d.EntityType == "Claim" && claimIds.Contains(d.EntityId))).OrderByDescending(d => d.CreatedAtUtc).ToListAsync(ct);
        ViewData["Title"] = "My documents";
        return View(docs);
    }

    public async Task<IActionResult> Notifications(CancellationToken ct = default)
    {
        ViewData["Title"] = "Notifications";
        return View(await db.Notifications.AsNoTracking().Where(n => n.CustomerId == CustomerId || n.UserId == tenantContext.UserId)
            .OrderByDescending(n => n.CreatedAtUtc).Take(50).ToListAsync(ct));
    }

    private async Task<Dictionary<string, decimal>> OutstandingAsync(CancellationToken ct)
    {
        var policies = await db.Policies.AsNoTracking().Where(p => p.CustomerId == CustomerId && p.Status == PolicyStatus.Active).ToListAsync(ct);
        var payments = await db.Payments.AsNoTracking().Where(p => p.CustomerId == CustomerId && p.Status == PaymentStatus.Recorded && p.PolicyId != null).ToListAsync(ct);
        var result = new Dictionary<string, decimal>();
        foreach (var p in policies)
        {
            var outstanding = p.Premium - payments.Where(x => x.PolicyId == p.Id).Sum(x => x.Amount);
            if (outstanding > 0) result[p.CurrencyCode] = (result.TryGetValue(p.CurrencyCode, out var v) ? v : 0m) + outstanding;
        }
        return result;
    }
}
