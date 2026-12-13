using System.Security.Claims;
using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using BrokerDesk.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Web.Controllers;

/// <summary>
/// Service-level actor revalidation for high-risk financial POSTs (round 8): the authorization
/// handler evaluated database roles at request start; financial writes re-check current DB
/// authority immediately before mutating money, closing the demotion-during-request window
/// for the operations that move money. Read-only GETs rely on the policy handler.
/// </summary>
public static class FinanceActorGuard
{
    public static readonly string[] FinanceRoles =
        [RoleNames.PlatformAdministrator, RoleNames.AgencyOwner, RoleNames.AgencyAdministrator, RoleNames.FinanceOfficer];

    public static async Task<bool> IsCurrentlyAuthorizedAsync(AppDbContext db, System.Security.Claims.ClaimsPrincipal user, Guid? currentTenantId, CancellationToken ct)
    {
        var userIdValue = user.FindFirstValue(System.Security.Claims.ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(userIdValue, out var userId)) return false;
        var account = await db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new { u.IsActive, u.LockoutEnd, u.TenantId }).FirstOrDefaultAsync(ct);
        if (account is null || !account.IsActive || (account.LockoutEnd is not null && account.LockoutEnd > DateTimeOffset.UtcNow))
            return false;
        var roles = await db.UserRoles.AsNoTracking()
            .Join(db.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => new { ur.UserId, r.Name })
            .Where(x => x.UserId == userId).Select(x => x.Name!).ToListAsync(ct);
        if (roles.Contains(RoleNames.PlatformAdministrator)) return true;
        // Ordinary agency actors must belong to the active tenant (fail closed otherwise).
        if (!account.TenantId.HasValue || !currentTenantId.HasValue || account.TenantId.Value != currentTenantId.Value)
            return false;
        return roles.Intersect(FinanceRoles).Any();
    }
}

[Authorize(Policy = "FinanceAccess")]
public class PaymentsController(PaymentService service, CommissionService commissions, AppDbContext db, ITenantContext tenantContext) : Controller
{
    public async Task<IActionResult> Index(string? search, int page = 1, CancellationToken ct = default)
    {
        ViewData["Outstanding"] = await service.GetOutstandingByCurrencyAsync(ct);
        ViewData["Ledger"] = await service.GetLedgerAsync(25, ct);
        ViewData["Title"] = "Payments & ledger";
        return View(Paging.Paginate(await service.SearchAsync(search, null, null, ct), page));
    }

    public async Task<IActionResult> Create(Guid? customerId, Guid? policyId, CancellationToken ct = default)
    {
        var model = new PaymentFormViewModel
        {
            IdempotencyKey = Guid.NewGuid().ToString("N"),
            CustomerId = customerId ?? Guid.Empty, PolicyId = policyId,
            Customers = await db.Customers.AsNoTracking().OrderBy(c => c.FirstName).ToListAsync(ct),
            Policies = await db.Policies.AsNoTracking().OrderByDescending(p => p.CreatedAtUtc).ToListAsync(ct)
        };
        if (policyId.HasValue)
        {
            var policy = model.Policies.FirstOrDefault(p => p.Id == policyId);
            if (policy is not null) { model.CustomerId = policy.CustomerId; model.CurrencyCode = policy.CurrencyCode; model.Amount = policy.Premium; }
        }
        return View(model);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(PaymentFormViewModel model, CancellationToken ct = default)
    {
        model.Customers = await db.Customers.AsNoTracking().OrderBy(c => c.FirstName).ToListAsync(ct);
        model.Policies = await db.Policies.AsNoTracking().OrderByDescending(p => p.CreatedAtUtc).ToListAsync(ct);
        if (!ModelState.IsValid || model.CustomerId == Guid.Empty) return View(model);
        if (!await FinanceActorGuard.IsCurrentlyAuthorizedAsync(db, User, tenantContext.TenantId, ct)) return Forbid();
        try
        {
            var payment = await service.RecordAsync(new PaymentRecordInput(
                model.CustomerId, model.PolicyId, model.Amount, model.CurrencyCode, model.Method,
                model.Reference, model.PaymentDate, model.Notes,
                string.IsNullOrWhiteSpace(model.IdempotencyKey) ? Guid.NewGuid().ToString("N") : model.IdempotencyKey), ct);
            // Commission is recognised (idempotently) when premium is received.
            var commission = await commissions.RecognizeForPaymentAsync(payment, ct);
            TempData["Success"] = commission is null
                ? $"Receipt {payment.ReceiptNumber} recorded. No commission recognised (no linked policy or already fully recognised)."
                : $"Receipt {payment.ReceiptNumber} recorded. Commission recognised: {Fmt.Money(commission.Amount, commission.CurrencyCode)}.";
            return RedirectToAction(nameof(Receipt), new { id = payment.Id });
        }
        catch (Exception ex) when (ex is BusinessException or ArgumentException) { ModelState.AddModelError(string.Empty, ex.Message); return View(model); }
    }

    public async Task<IActionResult> Receipt(Guid id, CancellationToken ct)
    {
        try { ViewData["Title"] = "Receipt"; return View(await service.GetAsync(id, ct)); }
        catch (BusinessException ex) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Index)); }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Void(Guid id, string reason, CancellationToken ct = default)
    {
        if (!await FinanceActorGuard.IsCurrentlyAuthorizedAsync(db, User, tenantContext.TenantId, ct)) return Forbid();
        try { await service.VoidAsync(id, reason, ct); TempData["Success"] = "Payment voided with a reversing ledger entry. The original record is retained."; }
        catch (BusinessException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Ledger(int page = 1, CancellationToken ct = default)
    {
        var all = await service.GetLedgerAsync(500, ct);
        ViewData["Title"] = "Financial ledger";
        return View(Paging.Paginate(all, page));
    }
}

[Authorize(Policy = "FinanceAccess")]
public class CommissionsController(CommissionService service, CatalogService catalog, AppDbContext db, ITenantContext tenantContext) : Controller
{
    public async Task<IActionResult> Index(CommissionStatus? status, Guid? carrierId, int page = 1, CancellationToken ct = default)
    {
        ViewData["Summary"] = await service.GetSummaryByCurrencyAsync(ct);
        ViewData["Carriers"] = await catalog.ListCarriersAsync(ct);
        ViewData["Payments"] = await db.CommissionPayments.AsNoTracking().OrderByDescending(p => p.PaymentDateUtc).Take(20).ToListAsync(ct);
        ViewData["Title"] = "Commissions";
        return View(Paging.Paginate(await service.SearchAsync(status, carrierId, ct), page));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RecordCarrierPayment(Guid carrierId, decimal amount, string currencyCode, DateTime paymentDate, string? reference, string? notes, CancellationToken ct = default)
    {
        if (!await FinanceActorGuard.IsCurrentlyAuthorizedAsync(db, User, tenantContext.TenantId, ct)) return Forbid();
        try
        {
            await service.RecordCarrierPaymentAsync(carrierId, amount, currencyCode, paymentDate, reference, notes, ct);
            TempData["Success"] = "Carrier commission payment recorded and allocated FIFO to recognised entries.";
        }
        catch (Exception ex) when (ex is BusinessException or ArgumentException) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> Agreements(CancellationToken ct)
    {
        ViewData["Carriers"] = await catalog.ListCarriersAsync(ct);
        ViewData["Products"] = await catalog.ListProductsAsync(false, ct);
        ViewData["Title"] = "Commission agreements";
        return View(await catalog.ListAgreementsAsync(null, ct));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateAgreement(Guid carrierId, Guid? productId, CommissionType type, decimal percent, decimal fixedAmount, string currencyCode, CancellationToken ct = default)
    {
        // Financial-configuration mutation: revalidate the actor from current DB state INSIDE
        // a transaction holding the tenant-row lock (the same lock role changes take), so a
        // demotion/deactivation cannot race committed agreement changes past the check.
        using var tx = db.BeginTransaction();
        var tenantId = Guard.RequireTenant(tenantContext);
        await db.LockTenantRowAsync(tenantId, ct);
        if (!await FinanceActorGuard.IsCurrentlyAuthorizedAsync(db, User, tenantContext.TenantId, ct)) return Forbid();
        try
        {
            var agreement = await catalog.CreateAgreementAsync(new CommissionAgreement
            {
                CarrierId = carrierId, ProductId = productId, Type = type, Percent = percent,
                FixedAmount = fixedAmount, CurrencyCode = currencyCode, IsActive = true, EffectiveFromUtc = DateTime.UtcNow
            }, ct);
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId, ActorUserId = tenantContext.UserId, ActorName = tenantContext.UserName,
                Action = "Commission.AgreementCreate", EntityType = nameof(CommissionAgreement), EntityId = agreement.Id.ToString(),
                Description = $"Carrier {carrierId}: {type} {percent}% / fixed {fixedAmount} {currencyCode}"
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            TempData["Success"] = "Commission agreement saved.";
        }
        catch (Exception ex) when (ex is BusinessException or ArgumentException) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Agreements));
    }

    public async Task<IActionResult> Statement(Guid carrierId, CancellationToken ct)
    {
        var carrier = await catalog.GetCarrierAsync(carrierId, ct);
        ViewData["Carrier"] = carrier;
        ViewData["Entries"] = await service.SearchAsync(null, carrierId, ct);
        ViewData["Payments"] = await db.CommissionPayments.AsNoTracking().Where(p => p.CarrierId == carrierId).OrderByDescending(p => p.PaymentDateUtc).ToListAsync(ct);
        ViewData["Allocations"] = await db.CommissionPaymentAllocations.AsNoTracking()
            .Where(a => a.CommissionPayment!.CarrierId == carrierId)
            .OrderByDescending(a => a.CreatedAtUtc).ToListAsync(ct);
        ViewData["Reversals"] = await db.CommissionAllocationReversals.AsNoTracking()
            .Where(r => r.Allocation!.CommissionPayment!.CarrierId == carrierId)
            .OrderByDescending(r => r.CreatedAtUtc).ToListAsync(ct);
        ViewData["Title"] = $"Commission statement — {carrier.Name}";
        return View();
    }
}

[Authorize(Policy = "StaffOnly")]
public class RenewalsController(RenewalService renewals, NotificationService notifications) : Controller
{
    public async Task<IActionResult> Index(RenewalStatus? status, CancellationToken ct = default)
    {
        ViewData["Title"] = "Renewal work queue";
        return View(await renewals.GetQueueAsync(status, ct));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> RunScan(CancellationToken ct = default)
    {
        try
        {
            var created = await renewals.RunScanAsync(ct);
            var (sent, failed) = await notifications.DispatchPendingAsync(null, ct);
            TempData["Success"] = $"Renewal scan complete: {created} new renewal(s) created (idempotent — re-running creates no duplicates). Notifications dispatched: {sent} sent, {failed} failed.";
        }
        catch (BusinessException ex) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateStatus(Guid id, RenewalStatus status, string? notes, CancellationToken ct = default)
    {
        await renewals.UpdateStatusAsync(id, status, notes, ct);
        TempData["Success"] = "Renewal updated.";
        return RedirectToAction(nameof(Index));
    }
}

[Authorize(Policy = "ClaimsAccess")]
public class ClaimsController(ClaimService service, AppDbContext db, NotificationService notifications, ITenantUserDirectory userDirectory, ITenantContext tenantContext) : Controller
{
    public async Task<IActionResult> Index(ClaimStatus? status, int page = 1, CancellationToken ct = default)
    {
        ViewData["SlaClaims"] = await db.Claims.AsNoTracking()
            .Where(c => c.Status == ClaimStatus.Reported && c.ReportedDateUtc <= DateTime.UtcNow.AddDays(-2)).CountAsync(ct);
        ViewData["Title"] = "Claims";
        return View(Paging.Paginate(await service.SearchAsync(null, status, null, ct), page));
    }

    public async Task<IActionResult> Report(Guid? policyId, CancellationToken ct = default)
    {
        var model = new ClaimReportViewModel
        {
            PolicyId = policyId ?? Guid.Empty,
            Policies = await db.Policies.AsNoTracking().Where(p => p.Status == PolicyStatus.Active || p.Status == PolicyStatus.Expired).OrderByDescending(p => p.CreatedAtUtc).ToListAsync(ct)
        };
        if (policyId.HasValue)
        {
            var policy = model.Policies.FirstOrDefault(p => p.Id == policyId);
            if (policy is not null) model.CurrencyCode = policy.CurrencyCode;
        }
        return View(model);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Report(ClaimReportViewModel model, CancellationToken ct = default)
    {
        model.Policies = await db.Policies.AsNoTracking().ToListAsync(ct);
        if (!ModelState.IsValid) return View(model);
        try
        {
            var claim = await service.ReportAsync(new ClaimCreate(model.PolicyId, model.IncidentDate, model.Description, model.EstimatedAmount, model.CurrencyCode), null, ct);
            TempData["Success"] = $"Claim {claim.Number} reported (FNOL).";
            return RedirectToAction(nameof(Details), new { id = claim.Id });
        }
        catch (Exception ex) when (ex is BusinessException or ArgumentException) { ModelState.AddModelError(string.Empty, ex.Message); return View(model); }
    }

    public async Task<IActionResult> Details(Guid id, CancellationToken ct)
    {
        try
        {
            var claim = await service.GetAsync(id, ct);
            ViewData["Documents"] = await db.Documents.AsNoTracking().Where(d => d.EntityType == "Claim" && d.EntityId == id).OrderByDescending(d => d.CreatedAtUtc).ToListAsync(ct);
            // Tenant-scoped, role-appropriate assignees only (service re-validates on assignment).
            var tenantIdForOfficers = tenantContext.TenantId ?? Guid.Empty;
            ViewData["Officers"] = await userDirectory.ListTenantUsersAsync(tenantIdForOfficers, activeOnly: true, roles: RolePolicy.ClaimsAssignableRoles, ct);
            ViewData["Title"] = $"Claim {claim.Number}";
            return View(claim);
        }
        catch (BusinessException ex) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Index)); }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Transition(Guid id, ClaimStatus status, string? insurerReference, decimal? approvedAmount, decimal? paidAmount, string? notes, Guid? assignOfficerId, CancellationToken ct = default)
    {
        try
        {
            await service.TransitionAsync(id, status, insurerReference, approvedAmount, paidAmount, notes, assignOfficerId, ct);
            var claim = await service.GetAsync(id, ct);
            // Notify the customer of the insurer-recorded update.
            var customer = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == claim.CustomerId, ct);
            if (customer is not null)
            {
                await notifications.QueueEmailIdempotentAsync(claim.TenantId, customer.Email,
                    $"Claim {claim.Number} update: {status}",
                    $"Your claim {claim.Number} has been updated to '{status}'. Insurer reference: {claim.InsurerReference ?? "pending"}. Approved amount: {(claim.ApprovedAmount.HasValue ? Fmt.Money(claim.ApprovedAmount.Value, claim.CurrencyCode) : "not yet decided by insurer")}. Paid amount: {Fmt.Money(claim.PaidAmount, claim.CurrencyCode)}.",
                    $"CLAIM-{claim.Id:N}-{status}-{DateTime.UtcNow:yyyyMMddHHmmss}", nameof(BrokerDesk.Domain.Claim), claim.Id, ct);
            }
            TempData["Success"] = $"Claim moved to {status}. This records the insurer's decision; the agency does not decide claims.";
        }
        catch (Exception ex) when (ex is BusinessException or InvalidOperationException or ArgumentException) { TempData["Error"] = ex.Message; }
        return RedirectToAction(nameof(Details), new { id });
    }
}
