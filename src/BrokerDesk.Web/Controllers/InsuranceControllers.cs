using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using BrokerDesk.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Web.Controllers;

[Authorize(Policy = "SalesAccess")]
public class QuotationsController(QuotationService service, CatalogService catalog, ProposalPolicyService proposals, AppDbContext db) : Controller
{
    public async Task<IActionResult> Index(string? search, QuotationStatus? status, int page = 1, CancellationToken ct = default)
    {
        ViewData["Title"] = "Quotations";
        return View(Paging.Paginate(await service.SearchAsync(search, status, ct), page));
    }

    public async Task<IActionResult> Create(CancellationToken ct)
    {
        var model = new QuotationCreateViewModel
        {
            Customers = await CustomersAsync(ct), Products = await catalog.ListProductsAsync(true, ct)
        };
        return View(model);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(QuotationCreateViewModel model, CancellationToken ct = default)
    {
        model.Customers = await CustomersAsync(ct); model.Products = await catalog.ListProductsAsync(true, ct);
        if (!ModelState.IsValid) return View(model);
        try
        {
            var q = await service.CreateAsync(new QuotationCreate(model.CustomerId, model.ProductId, model.BusinessLine, model.SumInsured, model.CurrencyCode, model.RiskSummary, model.DesiredStartDate, model.ValidDays), ct);
            TempData["Success"] = $"Quotation {q.Number} created. Add carrier options next.";
            return RedirectToAction(nameof(Details), new { id = q.Id });
        }
        catch (Exception ex) when (ex is BusinessException or ArgumentException) { ModelState.AddModelError(string.Empty, ex.Message); return View(model); }
    }

    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        try
        {
            var q = await service.GetAsync(id, ct);
            ViewData["CalcModel"] = new CalcOptionViewModel
            {
                SumInsured = q.SumInsured, CurrencyCode = q.CurrencyCode, ProductId = q.ProductId,
                Carriers = await catalog.ListCarriersAsync(ct), Products = await catalog.ListProductsAsync(true, ct)
            };
            ViewData["ManualModel"] = new ManualOptionViewModel { CoverageLimit = q.SumInsured, Carriers = await catalog.ListCarriersAsync(ct) };
            ViewData["Title"] = $"Quotation {q.Number}";
            return View(q);
        }
        catch (BusinessException ex) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Index)); }
    }

    public async Task<IActionResult> Compare(Guid id, CancellationToken ct)
    {
        var q = await service.GetAsync(id, ct);
        ViewData["Title"] = $"Compare offers — {q.Number}";
        return View(q);
    }

    public async Task<IActionResult> Print(Guid id, CancellationToken ct)
    {
        var q = await service.GetAsync(id, ct);
        return View(q);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddCalculatedOption(Guid id, CalcOptionViewModel model, CancellationToken ct = default)
    {
        try
        {
            await service.AddCalculatedOptionAsync(id, new OptionCalculateInput(model.CarrierId, model.ProductId, model.SumInsured, model.AddOnPremium, model.CurrencyCode), ct);
            TempData["Success"] = "Illustrative option calculated. This is a demo estimate, not an insurer-approved price.";
        }
        catch (Exception ex) when (ex is BusinessException or ArgumentException) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddManualOption(Guid id, ManualOptionViewModel model, CancellationToken ct = default)
    {
        try
        {
            await service.AddManualOptionAsync(id, new OptionManualInput(model.CarrierId, model.CarrierQuoteReference, model.BasePremium, model.AddOnPremium, model.PolicyFee, model.TaxRatePercent, model.DeductibleAmount, model.CoverageLimit, model.CoverageNotes, model.ExclusionsNotes, model.ValidUntil), ct);
            TempData["Success"] = "Carrier offer recorded. Totals were recomputed from the components.";
        }
        catch (Exception ex) when (ex is BusinessException or ArgumentException) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Present(Guid id, CancellationToken ct = default)
    {
        try { await service.MarkPresentedAsync(id, ct); TempData["Success"] = "Quotation marked as presented to the customer."; }
        catch (Exception ex) when (ex is BusinessException or InvalidOperationException) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Accept(Guid id, Guid optionId, string? notes, CancellationToken ct = default)
    {
        try { await service.AcceptAsync(id, optionId, notes, ct); TempData["Success"] = "Customer accepted the selected offer. A proposal still requires carrier underwriting before any policy is issued."; }
        catch (Exception ex) when (ex is BusinessException or InvalidOperationException) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Reject(Guid id, string? notes, CancellationToken ct = default)
    {
        try { await service.RejectAsync(id, notes, ct); TempData["Success"] = "Quotation marked as rejected."; }
        catch (Exception ex) when (ex is BusinessException or InvalidOperationException) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateProposal(Guid id, string? checklist, CancellationToken ct = default)
    {
        try
        {
            var proposal = await proposals.CreateFromQuotationAsync(id, checklist, ct);
            TempData["Success"] = $"Proposal {proposal.Number} created.";
            return RedirectToAction("Details", "Proposals", new { id = proposal.Id });
        }
        catch (Exception ex) when (ex is BusinessException or InvalidOperationException) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Details), new { id }); }
    }

    private async Task<List<Customer>> CustomersAsync(CancellationToken ct) =>
        await db.Customers.AsNoTracking().OrderBy(c => c.FirstName).ToListAsync(ct);
}

[Authorize(Policy = "StaffOnly")]
public class ProposalsController(ProposalPolicyService service) : Controller
{
    public async Task<IActionResult> Index(ProposalStatus? status, int page = 1, CancellationToken ct = default)
    {
        ViewData["Title"] = "Proposals & underwriting";
        return View(Paging.Paginate(await service.SearchAsync(null, status, ct), page));
    }

    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        try { ViewData["Title"] = "Proposal"; return View(await service.GetAsync(id, ct)); }
        catch (BusinessException ex) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Index)); }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Transition(Guid id, ProposalStatus status, string? carrierReference, string? notes, CancellationToken ct = default)
    {
        try { await service.TransitionAsync(id, status, carrierReference, notes, ct); TempData["Success"] = $"Proposal moved to {status}."; }
        catch (Exception ex) when (ex is BusinessException or InvalidOperationException) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> IssuePolicy(Guid id, string carrierPolicyNumber, DateTime startDate, int termMonths = 12, CancellationToken ct = default)
    {
        try
        {
            var policy = await service.IssuePolicyAsync(id, carrierPolicyNumber, startDate, termMonths, ct);
            TempData["Success"] = $"Policy {policy.Number} issued.";
            return RedirectToAction("Details", "Policies", new { id = policy.Id });
        }
        catch (Exception ex) when (ex is BusinessException or InvalidOperationException) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Details), new { id }); }
    }
}

[Authorize(Policy = "StaffOnly")]
public class PoliciesController(ProposalPolicyService service) : Controller
{
    public async Task<IActionResult> Index(string? search, PolicyStatus? status, int page = 1, CancellationToken ct = default)
    {
        ViewData["Title"] = "Policies";
        return View(Paging.Paginate(await service.SearchPoliciesAsync(search, status, null, null, ct), page));
    }

    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        try
        {
            var policy = await service.GetPolicyAsync(id, ct);
            ViewData["Title"] = $"Policy {policy.Number}";
            return View(policy);
        }
        catch (BusinessException ex) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Index)); }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddEndorsement(Guid id, string type, string description, decimal additionalPremium, string currencyCode, DateTime effectiveDate, CancellationToken ct = default)
    {
        try { await service.AddEndorsementAsync(id, type, description, additionalPremium, currencyCode, effectiveDate, ct); TempData["Success"] = "Endorsement recorded. Premium and commissionable premium were updated with a history entry."; }
        catch (Exception ex) when (ex is BusinessException or ArgumentException) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Transition(Guid id, PolicyStatus status, string? description, CancellationToken ct = default)
    {
        try { await service.TransitionPolicyAsync(id, status, description, ct); TempData["Success"] = $"Policy moved to {status} with history recorded."; }
        catch (Exception ex) when (ex is BusinessException or InvalidOperationException) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }
}
