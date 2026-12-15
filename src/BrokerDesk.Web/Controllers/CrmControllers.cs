using System.Text;
using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using BrokerDesk.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Web.Controllers;

[Authorize(Policy = "StaffOnly")]
public class CustomersController(CustomerService service, AppDbContext db, ITenantContext tenantContext) : Controller
{
    public async Task<IActionResult> Index(string? search, CustomerStatus? status, Guid? agent, int page = 1, CancellationToken ct = default)
    {
        var all = await service.SearchAsync(search, status, agent, ct);
        ViewData["Agents"] = new SelectList(await StaffUsersAsync(ct), "Id", "FullName", agent);
        ViewData["Title"] = "Customers";
        return View(Paging.Paginate(all, page));
    }

    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        try
        {
            var customer = await service.GetAsync(id, ct);
            var tid = customer.TenantId;
            ViewData["Customer"] = customer;
            ViewData["Policies"] = await db.Policies.AsNoTracking().Where(p => p.TenantId == tid && p.CustomerId == id).OrderByDescending(p => p.StartDateUtc).ToListAsync(ct);
            ViewData["Quotations"] = await db.Quotations.AsNoTracking().Where(q => q.TenantId == tid && q.CustomerId == id).OrderByDescending(q => q.CreatedAtUtc).ToListAsync(ct);
            ViewData["Claims"] = await db.Claims.AsNoTracking().Where(c => c.TenantId == tid && c.CustomerId == id).OrderByDescending(c => c.ReportedDateUtc).ToListAsync(ct);
            ViewData["Payments"] = await db.Payments.AsNoTracking().Where(p => p.TenantId == tid && p.CustomerId == id).OrderByDescending(p => p.PaymentDateUtc).ToListAsync(ct);
            ViewData["Notes"] = await db.CustomerNotes.AsNoTracking().Where(n => n.TenantId == tid && n.CustomerId == id).OrderByDescending(n => n.CreatedAtUtc).ToListAsync(ct);
            ViewData["Activities"] = await service.GetActivitiesAsync(id, ct);
            ViewData["Documents"] = await db.Documents.AsNoTracking().Where(d => d.TenantId == tid && d.EntityType == "Customer" && d.EntityId == id).ToListAsync(ct);
            ViewData["AssignedAgentName"] = customer.AssignedAgentUserId.HasValue
                ? (await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == customer.AssignedAgentUserId && u.TenantId == tid, ct))?.FullName
                : null;
            ViewData["Title"] = customer.DisplayName;
            return View(customer);
        }
        catch (BusinessException ex) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Index)); }
    }

    public async Task<IActionResult> Create(CancellationToken ct) => View(await FormModelAsync(new CustomerFormViewModel(), ct));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CustomerFormViewModel model, CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return View(await FormModelAsync(model, ct));
        try
        {
            var created = await service.CreateAsync(ToUpsert(model), ct);
            TempData["Success"] = "Customer created.";
            return RedirectToAction(nameof(Details), new { id = created.Id });
        }
        catch (BusinessException ex) { ModelState.AddModelError(string.Empty, ex.Message); return View(await FormModelAsync(model, ct)); }
    }

    public async Task<IActionResult> Edit(Guid id, CancellationToken ct)
    {
        var c = await service.GetAsync(id, ct);
        var model = new CustomerFormViewModel
        {
            Id = c.Id, Type = c.Type, FirstName = c.FirstName, LastName = c.LastName, CompanyName = c.CompanyName,
            Email = c.Email, Phone = c.Phone, Mobile = c.Mobile, Address = c.Address, City = c.City,
            DateOfBirth = c.DateOfBirth, Occupation = c.Occupation, NationalId = c.NationalId, Status = c.Status,
            Source = c.Source, AssignedAgentUserId = c.AssignedAgentUserId, Notes = c.Notes
        };
        return View(await FormModelAsync(model, ct));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(CustomerFormViewModel model, CancellationToken ct = default)
    {
        if (!model.Id.HasValue || !ModelState.IsValid) return View(await FormModelAsync(model, ct));
        try
        {
            await service.UpdateAsync(model.Id.Value, ToUpsert(model), ct);
            TempData["Success"] = "Customer updated.";
            return RedirectToAction(nameof(Details), new { id = model.Id });
        }
        catch (BusinessException ex) { ModelState.AddModelError(string.Empty, ex.Message); return View(await FormModelAsync(model, ct)); }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AddNote(Guid customerId, string body, CancellationToken ct = default)
    {
        try { await service.AddNoteAsync(customerId, body, ct); TempData["Success"] = "Note added."; }
        catch (BusinessException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id = customerId });
    }

    public async Task<IActionResult> Export(string? search, CustomerStatus? status, CancellationToken ct = default)
    {
        var customers = await service.SearchAsync(search, status, null, ct);
        var sb = new StringBuilder();
        sb.AppendLine("Name,Email,Phone,Type,Status,City,AssignedAgent");
        foreach (var c in customers)
            sb.AppendLine(string.Join(",", Csv(c.DisplayName), Csv(c.Email), Csv(c.Phone), c.Type, c.Status, Csv(c.City), c.AssignedAgentUserId?.ToString() ?? string.Empty));
        return File(Encoding.UTF8.GetBytes(sb.ToString()), "text/csv", "customers.csv");
    }

    private async Task<List<ApplicationUser>> StaffUsersAsync(CancellationToken ct)
    {
        // Active staff of this tenant only (customer accounts are never assignable agents).
        var staffRoleIds = await db.Roles.AsNoTracking()
            .Where(r => RoleNames.Staff.Contains(r.Name!)).Select(r => r.Id).ToListAsync(ct);
        var staffUserIds = await db.UserRoles.AsNoTracking()
            .Where(ur => staffRoleIds.Contains(ur.RoleId)).Select(ur => ur.UserId).ToListAsync(ct);
        return await db.Users.AsNoTracking()
            .Where(u => u.TenantId == tenantContext.TenantId && u.IsActive && staffUserIds.Contains(u.Id))
            .OrderBy(u => u.FullName).ToListAsync(ct);
    }

    private async Task<CustomerFormViewModel> FormModelAsync(CustomerFormViewModel model, CancellationToken ct)
    {
        ViewData["Agents"] = new SelectList(await StaffUsersAsync(ct), "Id", "FullName", model.AssignedAgentUserId);
        return model;
    }

    private static CustomerUpsert ToUpsert(CustomerFormViewModel m) => new(
        m.Type, m.FirstName, m.LastName ?? string.Empty, m.CompanyName, m.Email, m.Phone, m.Mobile, m.Address, m.City,
        m.DateOfBirth, m.Occupation, m.NationalId, m.Status, m.Source, m.AssignedAgentUserId, m.Notes);

    /// <summary>CSV cell escaping incl. spreadsheet formula-injection guard (leading =, +, −, @, tab/CR are neutralised with a leading apostrophe).</summary>
    internal static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var v = value;
        if (v[0] is '=' or '+' or '-' or '@' or '\t' or '\r') v = "'" + v;
        v = v.Replace("\"", "\"\"");
        return value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r') ? $"\"{v}\"" : v;
    }
}

[Authorize(Policy = "StaffOnly")]
public class CarriersController(CatalogService catalog) : Controller
{
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewData["Title"] = "Insurance carriers";
        return View(await catalog.ListCarriersAsync(ct));
    }

    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        var carrier = await catalog.GetCarrierAsync(id, ct);
        ViewData["Products"] = (await catalog.ListProductsAsync(false, ct)).Where(p => p.CarrierId == id).ToList();
        ViewData["Agreements"] = await AgreementListAsync(id, ct);
        ViewData["Title"] = carrier.Name;
        return View(carrier);
    }

    public IActionResult Create() => View(new CarrierFormViewModel());
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CarrierFormViewModel model, CancellationToken ct = default)
    {
        if (!ModelState.IsValid) return View(model);
        try { var c = await catalog.CreateCarrierAsync(ToUpsert(model), ct); TempData["Success"] = "Carrier added."; return RedirectToAction(nameof(Details), new { id = c.Id }); }
        catch (BusinessException ex) { ModelState.AddModelError(string.Empty, ex.Message); return View(model); }
    }

    public async Task<IActionResult> Edit(Guid id, CancellationToken ct)
    {
        var c = await catalog.GetCarrierAsync(id, ct);
        return View(new CarrierFormViewModel { Id = c.Id, Name = c.Name, Code = c.Code, Email = c.Email, Phone = c.Phone, Website = c.Website, Address = c.Address, Status = c.Status, SupportedBusinessLines = c.SupportedBusinessLines, Notes = c.Notes });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(CarrierFormViewModel model, CancellationToken ct = default)
    {
        if (!model.Id.HasValue || !ModelState.IsValid) return View(model);
        try { await catalog.UpdateCarrierAsync(model.Id.Value, ToUpsert(model), ct); TempData["Success"] = "Carrier updated."; return RedirectToAction(nameof(Details), new { id = model.Id }); }
        catch (BusinessException ex) { ModelState.AddModelError(string.Empty, ex.Message); return View(model); }
    }

    private async Task<List<CommissionAgreement>> AgreementListAsync(Guid carrierId, CancellationToken ct) =>
        await catalog.ListAgreementsAsync(carrierId, ct);

    private static CarrierUpsert ToUpsert(CarrierFormViewModel m) => new(m.Name, m.Code, m.Email, m.Phone, m.Website, m.Address, m.Status, m.SupportedBusinessLines, m.Notes);
}

[Authorize(Policy = "StaffOnly")]
public class ProductsController(CatalogService catalog) : Controller
{
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewData["Title"] = "Insurance products";
        return View(await catalog.ListProductsAsync(false, ct));
    }

    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        ViewData["Title"] = "Product";
        return View(await catalog.GetProductAsync(id, ct));
    }

    public async Task<IActionResult> Create(CancellationToken ct)
    {
        var model = new ProductFormViewModel { Carriers = await catalog.ListCarriersAsync(ct) };
        return View(model);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(ProductFormViewModel model, CancellationToken ct = default)
    {
        model.Carriers = await catalog.ListCarriersAsync(ct);
        if (!ModelState.IsValid) return View(model);
        try { var p = await catalog.CreateProductAsync(ToUpsert(model), ct); TempData["Success"] = "Product created."; return RedirectToAction(nameof(Details), new { id = p.Id }); }
        catch (BusinessException ex) { ModelState.AddModelError(string.Empty, ex.Message); return View(model); }
    }

    public async Task<IActionResult> Edit(Guid id, CancellationToken ct)
    {
        var p = await catalog.GetProductAsync(id, ct);
        var model = new ProductFormViewModel
        {
            Id = p.Id, CarrierId = p.CarrierId, Name = p.Name, BusinessLine = p.BusinessLine, Description = p.Description,
            CoverageSummary = p.CoverageSummary, Exclusions = p.Exclusions, EligibilityNotes = p.EligibilityNotes,
            DefaultSumInsured = p.DefaultSumInsured, MinSumInsured = p.MinSumInsured, MaxSumInsured = p.MaxSumInsured,
            BasePremiumFlat = p.BasePremiumFlat, RatePerThousandOfSumInsured = p.RatePerThousandOfSumInsured,
            DeductiblePercent = p.DeductiblePercent, PolicyFee = p.PolicyFee, DefaultCommissionPercent = p.DefaultCommissionPercent,
            IsActive = p.IsActive, Carriers = await catalog.ListCarriersAsync(ct)
        };
        return View(model);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(ProductFormViewModel model, CancellationToken ct = default)
    {
        model.Carriers = await catalog.ListCarriersAsync(ct);
        if (!model.Id.HasValue || !ModelState.IsValid) return View(model);
        try { await catalog.UpdateProductAsync(model.Id.Value, ToUpsert(model), ct); TempData["Success"] = "Product updated."; return RedirectToAction(nameof(Details), new { id = model.Id }); }
        catch (BusinessException ex) { ModelState.AddModelError(string.Empty, ex.Message); return View(model); }
    }

    private static ProductUpsert ToUpsert(ProductFormViewModel m) => new(
        m.CarrierId, m.Name, m.BusinessLine, m.Description, m.CoverageSummary, m.Exclusions, m.EligibilityNotes,
        m.DefaultSumInsured, m.MinSumInsured, m.MaxSumInsured, m.BasePremiumFlat, m.RatePerThousandOfSumInsured,
        m.DeductiblePercent, m.PolicyFee, m.DefaultCommissionPercent, m.IsActive);
}
