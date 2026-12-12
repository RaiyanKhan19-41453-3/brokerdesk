using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using BrokerDesk.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Web.Controllers;

/// <summary>Platform-level agency (tenant) administration. Platform administrators only.</summary>
[Authorize(Policy = "PlatformAdminOnly")]
public class TenantsController(AppDbContext db, UserManager<ApplicationUser> users, NotificationService notifications, ITenantContext tenantContext) : Controller
{
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var tenants = await db.Tenants.AsNoTracking().OrderBy(t => t.Name).ToListAsync(ct);
        ViewData["Title"] = "Agencies";
        return View(tenants);
    }

    public IActionResult Create() => View(new Tenant());

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(Tenant model, string ownerEmail, string ownerPassword, string ownerName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(model.Name) || string.IsNullOrWhiteSpace(model.Slug))
        {
            ModelState.AddModelError(string.Empty, "Agency name and slug are required.");
            return View(model);
        }
        model.Slug = model.Slug.Trim().ToLowerInvariant();
        if (await db.Tenants.AnyAsync(t => t.Slug == model.Slug, ct))
        {
            ModelState.AddModelError(nameof(model.Slug), "This slug is already in use.");
            return View(model);
        }
        try { MoneyRules.ValidateCurrency(model.CurrencyCode); } catch (Exception ex) { ModelState.AddModelError(nameof(model.CurrencyCode), ex.Message); return View(model); }
        db.Tenants.Add(model);
        await db.SaveChangesAsync(ct);

        if (!string.IsNullOrWhiteSpace(ownerEmail) && !string.IsNullOrWhiteSpace(ownerPassword))
        {
            var owner = new ApplicationUser { UserName = ownerEmail.Trim(), Email = ownerEmail.Trim(), EmailConfirmed = true, FullName = string.IsNullOrWhiteSpace(ownerName) ? ownerEmail : ownerName, TenantId = model.Id, IsActive = true };
            var result = await users.CreateAsync(owner, ownerPassword);
            if (result.Succeeded)
            {
                await users.AddToRoleAsync(owner, RoleNames.AgencyOwner);
                tenantContext.Set(model.Id, tenantContext.UserId, tenantContext.UserName);
                await notifications.QueueEmailAsync(model.Id, owner.Id, null, owner.Email, "Your BrokerDesk agency owner account",
                    "An agency owner account has been created for you. Sign in and change your password immediately.", "Tenant", model.Id, ct);
                tenantContext.Set(null, tenantContext.UserId, tenantContext.UserName, isPlatformAdmin: true);
            }
        }
        TempData["Success"] = $"Agency '{model.Name}' created.";
        return RedirectToAction(nameof(Index));
    }

    public async Task<IActionResult> ToggleActive(Guid id, CancellationToken ct)
    {
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant is not null) { tenant.IsActive = !tenant.IsActive; await db.SaveChangesAsync(ct); TempData["Success"] = "Agency status updated."; }
        return RedirectToAction(nameof(Index));
    }
}

/// <summary>Agency user administration. Owners/admins manage their own agency's users; platform admins manage any.</summary>
[Authorize(Policy = "AgencyOwnerOrAdmin")]
public class UsersAdminController(AppDbContext db, UserManager<ApplicationUser> users, NotificationService notifications, ITenantContext tenantContext) : Controller
{
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var tenantId = tenantContext.TenantId;
        var list = await db.Users.AsNoTracking()
            .Where(u => tenantContext.IsPlatformAdmin || u.TenantId == tenantId)
            .OrderBy(u => u.FullName).ToListAsync(ct);
        var withRoles = new List<(ApplicationUser User, string Roles)>();
        foreach (var u in list) withRoles.Add((u, string.Join(", ", await users.GetRolesAsync(u))));
        ViewData["Title"] = "Team members";
        return View(withRoles);
    }

    public async Task<IActionResult> Create(CancellationToken ct)
    {
        var model = new UserCreateViewModel
        {
            Tenants = await db.Tenants.AsNoTracking().Where(t => t.IsActive).OrderBy(t => t.Name).ToListAsync(ct),
            Roles = RoleNames.All.Where(r => r != RoleNames.PlatformAdministrator).ToList()
        };
        return View(model);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(UserCreateViewModel model, CancellationToken ct = default)
    {
        model.Tenants = await db.Tenants.AsNoTracking().Where(t => t.IsActive).OrderBy(t => t.Name).ToListAsync(ct);
        model.Roles = RoleNames.All.Where(r => r != RoleNames.PlatformAdministrator).ToList();
        if (!ModelState.IsValid) return View(model);
        var tenantId = tenantContext.IsPlatformAdmin ? (model.TenantId ?? throw new BusinessException("Select an agency for the new user.")) : Guard.RequireTenant(tenantContext);
        if (await users.FindByEmailAsync(model.Email.Trim()) is not null)
        {
            ModelState.AddModelError(nameof(model.Email), "A user with this email already exists.");
            return View(model);
        }
        var user = new ApplicationUser
        {
            UserName = model.Email.Trim(), Email = model.Email.Trim(), EmailConfirmed = true,
            FullName = model.FullName.Trim(), TenantId = tenantId, IsActive = true
        };
        var result = await users.CreateAsync(user, model.Password);
        if (!result.Succeeded)
        {
            foreach (var e in result.Errors) ModelState.AddModelError(string.Empty, e.Description);
            return View(model);
        }
        await users.AddToRoleAsync(user, model.Role);
        await notifications.QueueEmailAsync(tenantId, user.Id, null, user.Email, "Your BrokerDesk account",
            $"A BrokerDesk account was created for you with the role '{model.Role}'. Sign in with the credentials provided by your administrator and change your password.", "ApplicationUser", user.Id, ct);
        TempData["Success"] = "Team member created and invitation email queued.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleActive(Guid id, CancellationToken ct = default)
    {
        var user = await users.FindByIdAsync(id.ToString());
        if (user is not null && (tenantContext.IsPlatformAdmin || user.TenantId == tenantContext.TenantId) && user.Id != tenantContext.UserId)
        {
            user.IsActive = !user.IsActive;
            if (!user.IsActive) user.LockoutEnd = DateTimeOffset.UtcNow.AddYears(10);
            else user.LockoutEnd = null;
            await users.UpdateAsync(user);
            TempData["Success"] = user.IsActive ? "Account activated." : "Account deactivated. Existing sessions are rejected by middleware on the next request.";
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetRole(Guid id, string role, CancellationToken ct = default)
    {
        var user = await users.FindByIdAsync(id.ToString());
        if (user is not null && RoleNames.All.Contains(role) && role != RoleNames.PlatformAdministrator
            && (tenantContext.IsPlatformAdmin || user.TenantId == tenantContext.TenantId))
        {
            await users.RemoveFromRolesAsync(user, await users.GetRolesAsync(user));
            await users.AddToRoleAsync(user, role);
            TempData["Success"] = "Role updated.";
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SendPasswordReset(Guid id, CancellationToken ct = default)
    {
        var user = await users.FindByIdAsync(id.ToString());
        if (user is not null && (tenantContext.IsPlatformAdmin || user.TenantId == tenantContext.TenantId))
        {
            var token = await users.GeneratePasswordResetTokenAsync(user);
            var link = Url.Action("ResetPassword", "Account", new { email = user.Email, token }, Request.Scheme);
            var tenantId = user.TenantId ?? Guid.Empty;
            await notifications.QueueEmailAsync(tenantId, user.Id, user.CustomerId, user.Email, "Reset your BrokerDesk password", $"Reset link: {link}", "ApplicationUser", user.Id, ct);
            TempData["Success"] = "Password reset email queued.";
        }
        return RedirectToAction(nameof(Index));
    }
}

/// <summary>Append-only audit trail viewer (agency owners/admins and platform admins).</summary>
[Authorize(Policy = "AgencyOwnerOrAdmin")]
public class AuditController(AppDbContext db) : Controller
{
    public async Task<IActionResult> Index(int page = 1, CancellationToken ct = default)
    {
        var logs = await db.AuditLogs.AsNoTracking().OrderByDescending(a => a.CreatedAtUtc).Take(500).ToListAsync(ct);
        ViewData["Title"] = "Audit trail";
        ViewData["Model"] = Paging.Paginate(logs, page, 25);
        return View();
    }
}
