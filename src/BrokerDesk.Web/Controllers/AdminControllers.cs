using System.Security.Claims;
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
        await WriteAuditAsync("Tenant.Create", model.Id.ToString(), model.Name, model.Id, ct);

        if (!string.IsNullOrWhiteSpace(ownerEmail) && !string.IsNullOrWhiteSpace(ownerPassword))
        {
            // Owner role is hard-coded server-side here; never taken from the request.
            var owner = new ApplicationUser { UserName = ownerEmail.Trim(), Email = ownerEmail.Trim(), EmailConfirmed = true, FullName = string.IsNullOrWhiteSpace(ownerName) ? ownerEmail : ownerName, TenantId = model.Id, IsActive = true };
            var result = await users.CreateAsync(owner, ownerPassword);
            if (!result.Succeeded)
            {
                TempData["Error"] = "Agency created, but the owner account could not be created: " + string.Join("; ", result.Errors.Select(e => e.Description));
                return RedirectToAction(nameof(Index));
            }
            var roleResult = await users.AddToRoleAsync(owner, RoleNames.AgencyOwner);
            if (!roleResult.Succeeded)
            {
                TempData["Error"] = "Agency created, but assigning the AgencyOwner role failed: " + string.Join("; ", roleResult.Errors.Select(e => e.Description));
                return RedirectToAction(nameof(Index));
            }
            await users.UpdateSecurityStampAsync(owner);
            tenantContext.Set(model.Id, tenantContext.UserId, tenantContext.UserName);
            await notifications.QueueEmailAsync(model.Id, owner.Id, null, owner.Email, "Your BrokerDesk agency owner account",
                "An agency owner account has been created for you. Sign in and change your password immediately.", "Tenant", model.Id, ct);
            tenantContext.Set(null, tenantContext.UserId, tenantContext.UserName, isPlatformAdmin: true);
            await WriteAuditAsync("User.Create", owner.Id.ToString(), $"{owner.Email} as {RoleNames.AgencyOwner} in agency {model.Slug}", model.Id, ct);
        }
        TempData["Success"] = $"Agency '{model.Name}' created.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleActive(Guid id, CancellationToken ct)
    {
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tenant is not null)
        {
            tenant.IsActive = !tenant.IsActive;
            await db.SaveChangesAsync(ct);
            await WriteAuditAsync("Tenant.ToggleActive", tenant.Id.ToString(), $"IsActive={tenant.IsActive}", tenant.Id, ct);
            TempData["Success"] = "Agency status updated.";
        }
        return RedirectToAction(nameof(Index));
    }

    private async Task WriteAuditAsync(string action, string entityId, string description, Guid? tenantId, CancellationToken ct)
    {
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId, ActorUserId = tenantContext.UserId, ActorName = tenantContext.UserName,
            Action = action, EntityType = "Tenant", EntityId = entityId, Description = description
        });
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Agency user administration with server-side role-assignment authorization
/// (<see cref="RolePolicy"/>). Agency owners/admins manage only their own tenant's
/// non-customer staff; platform administrators manage any tenant. Every privileged
/// change bumps the target's security stamp (immediate session/claims invalidation
/// via zero-interval stamp validation) and is audit-logged.
/// </summary>
[Authorize(Policy = "AgencyOwnerOrAdmin")]
public class UsersAdminController(AppDbContext db, UserManager<ApplicationUser> users, NotificationService notifications, ITenantContext tenantContext) : Controller
{
    private string? ActingRole()
    {
        if (User.IsInRole(RoleNames.PlatformAdministrator)) return RoleNames.PlatformAdministrator;
        if (User.IsInRole(RoleNames.AgencyOwner)) return RoleNames.AgencyOwner;
        if (User.IsInRole(RoleNames.AgencyAdministrator)) return RoleNames.AgencyAdministrator;
        return null;
    }

    /// <summary>
    /// Cross-tenant target rule from CURRENT database state: only a (database-verified)
    /// platform administrator may act across tenants; everyone else only within the
    /// acting user's own tenant. Never use tenantContext.IsPlatformAdmin (claims-derived)
    /// as an authorization decision here.
    /// </summary>
    private bool CanAccessTenantUser(ApplicationUser target, ApplicationUser acting, string? actingRoleDb) =>
        actingRoleDb == RoleNames.PlatformAdministrator
        || (acting.TenantId.HasValue && target.TenantId.HasValue && target.TenantId == acting.TenantId);

    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var tenantId = tenantContext.TenantId;
        var list = await db.Users.AsNoTracking()
            .Where(u => tenantContext.IsPlatformAdmin || u.TenantId == tenantId)
            .OrderBy(u => u.FullName).ToListAsync(ct);
        var withRoles = new List<(ApplicationUser User, string Roles)>();
        foreach (var u in list) withRoles.Add((u, string.Join(", ", await users.GetRolesAsync(u))));
        ViewData["AssignableRoles"] = RolePolicy.AssignableRolesFor(ActingRole()).ToList();
        ViewData["Title"] = "Team members";
        return View(withRoles);
    }

    public async Task<IActionResult> Create(CancellationToken ct)
    {
        var model = new UserCreateViewModel
        {
            Tenants = await db.Tenants.AsNoTracking().Where(t => t.IsActive).OrderBy(t => t.Name).ToListAsync(ct),
            Roles = RolePolicy.AssignableRolesFor(ActingRole()).ToList()
        };
        return View(model);
    }

    /// <summary>
    /// Reload the acting user + roles from Identity storage (never trust stale claims for
    /// privileged operations). Returns null role when the acting account is missing, inactive
    /// or locked out. Callers invoke this AFTER acquiring the tenant/user locks.
    /// </summary>
    private async Task<(ApplicationUser? Acting, string? ActingRole)> ReloadActingAsync(CancellationToken ct)
    {
        var actingId = tenantContext.UserId;
        if (actingId is null) return (null, null);
        var acting = await users.FindByIdAsync(actingId.Value.ToString());
        if (acting is null || !acting.IsActive || (acting.LockoutEnd is not null && acting.LockoutEnd > DateTimeOffset.UtcNow))
            return (null, null);
        var roles = await users.GetRolesAsync(acting);
        var role = roles.Contains(RoleNames.PlatformAdministrator) ? RoleNames.PlatformAdministrator
            : roles.Contains(RoleNames.AgencyOwner) ? RoleNames.AgencyOwner
            : roles.Contains(RoleNames.AgencyAdministrator) ? RoleNames.AgencyAdministrator
            : null;
        return (acting, role);
    }

    /// <summary>Lock acting/target user rows in ascending-ID order (deadlock-free vs other admin operations using the same protocol).</summary>
    private async Task LockUserRowsAsync(CancellationToken ct, params Guid?[] userIds)
    {
        foreach (var userId in userIds.Where(id => id.HasValue && id.Value != Guid.Empty).Select(id => id!.Value).Distinct().OrderBy(id => id))
            await db.LockUserRowAsync(userId, ct);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(UserCreateViewModel model, CancellationToken ct = default)
    {
        model.Tenants = await db.Tenants.AsNoTracking().Where(t => t.IsActive).OrderBy(t => t.Name).ToListAsync(ct);
        model.Roles = RolePolicy.AssignableRolesFor(ActingRole()).ToList();
        if (!ModelState.IsValid) return View(model);

        // Lock-key tenant from claims context is only a preliminary hint; authoritative
        // destination-tenant validation happens after the acting user is reloaded below.
        var candidateTenantId = tenantContext.IsPlatformAdmin ? model.TenantId : tenantContext.TenantId;
        if (candidateTenantId is null)
        {
            ModelState.AddModelError(nameof(model.TenantId), "Select an agency for the new user.");
            return View(model);
        }

        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(candidateTenantId.Value, ct);
        await LockUserRowsAsync(ct, tenantContext.UserId);
        var (acting, actingRoleDb) = await ReloadActingAsync(ct);
        if (acting is null)
        {
            ModelState.AddModelError(string.Empty, "Your account is inactive, locked, or no longer authorised for user administration.");
            return View(model);
        }
        Guid tenantId;
        if (actingRoleDb == RoleNames.PlatformAdministrator)
        {
            tenantId = model.TenantId ?? acting.TenantId
                ?? throw new BusinessException("Select an agency for the new user.");
        }
        else
        {
            if (model.TenantId.HasValue && acting.TenantId.HasValue && model.TenantId.Value != acting.TenantId.Value)
            {
                ModelState.AddModelError(string.Empty, "You can only create accounts within your own agency.");
                return View(model);
            }
            tenantId = acting.TenantId ?? throw new BusinessException("Your account is not associated with an agency.");
        }
        var actingRole = actingRoleDb;
        // Server-side matrix enforcement against DATABASE roles — forged values/claims never reach Identity.
        try { RolePolicy.EnsureCanAssign(actingRole, model.Role); }
        catch (BusinessException ex) { ModelState.AddModelError(nameof(model.Role), ex.Message); return View(model); }

        if (await users.FindByEmailAsync(model.Email.Trim()) is not null)
        {
            ModelState.AddModelError(string.Empty, "Registration could not be completed with these details. If this email is already registered, sign in or use password reset.");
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
        var roleResult = await users.AddToRoleAsync(user, model.Role);
        if (!roleResult.Succeeded)
        {
            await users.DeleteAsync(user);
            foreach (var e in roleResult.Errors) ModelState.AddModelError(string.Empty, e.Description);
            return View(model);
        }
        await users.UpdateSecurityStampAsync(user);
        await notifications.QueueEmailAsync(tenantId, user.Id, null, user.Email, "Your BrokerDesk account",
            $"A BrokerDesk account was created for you with the role '{model.Role}'. Sign in with the credentials provided by your administrator and change your password.", "ApplicationUser", user.Id, ct);
        await WriteAuditAsync("User.Create", user.Id.ToString(), $"{user.Email} as {model.Role} in tenant {tenantId}", tenantId, ct);
        await tx.CommitAsync(ct);
        TempData["Success"] = "Team member created and invitation email queued.";
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Peek only for the lock key: existence + tenant id, read before the transaction. All authorization data is (re)loaded after the tenant row lock is held.</summary>
    private async Task<Guid?> PeekTenantIdAsync(Guid userId, CancellationToken ct)
    {
        var peek = await db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new { u.TenantId }).FirstOrDefaultAsync(ct);
        return peek?.TenantId;
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleActive(Guid id, CancellationToken ct = default)
    {
        var peekTenantId = await PeekTenantIdAsync(id, ct);
        if (peekTenantId is null && await db.Users.AsNoTracking().AnyAsync(u => u.Id == id, ct) == false)
        {
            TempData["Error"] = "Account not found or not accessible.";
            return RedirectToAction(nameof(Index));
        }
        using var tx = db.BeginTransaction();
        if (peekTenantId.HasValue) await db.LockTenantRowAsync(peekTenantId.Value, ct);
        await LockUserRowsAsync(ct, tenantContext.UserId, id);
        // Reload acting user/roles AND target after locks: neither stale claims nor stale target data are trusted.
        var (actingToggle, actingRoleDb) = await ReloadActingAsync(ct);
        if (actingToggle is null)
        {
            TempData["Error"] = "Your account is inactive, locked, or no longer authorised for user administration.";
            return RedirectToAction(nameof(Index));
        }
        var user = await users.FindByIdAsync(id.ToString());
        if (user is null || !CanAccessTenantUser(user, actingToggle, actingRoleDb) || user.Id == tenantContext.UserId)
        {
            TempData["Error"] = "Account not found or not accessible.";
            return RedirectToAction(nameof(Index));
        }
        var currentRoles = await users.GetRolesAsync(user);
        try { RolePolicy.EnsureCanToggleTarget(actingRoleDb, currentRoles); }
        catch (BusinessException ex) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Index)); }

        var activating = !user.IsActive;
        // A customer whose email is unconfirmed must never become sign-in eligible via activation.
        if (activating && currentRoles.Contains(RoleNames.Customer) && !user.EmailConfirmed)
        {
            TempData["Error"] = "This customer has not confirmed their email address yet; activation is refused until they do.";
            return RedirectToAction(nameof(Index));
        }

        if (!activating && currentRoles.Contains(RoleNames.AgencyOwner)
            && await CountActiveOwnersAsync(user.TenantId, ct) <= 1)
        {
            TempData["Error"] = "The last active agency owner cannot be deactivated.";
            return RedirectToAction(nameof(Index)); // tx disposed without commit = rollback
        }
        user.IsActive = activating;
        if (!user.IsActive) user.LockoutEnd = DateTimeOffset.UtcNow.AddYears(10);
        else user.LockoutEnd = null;
        var update = await users.UpdateAsync(user);
        if (!update.Succeeded)
        {
            TempData["Error"] = "Update failed: " + string.Join("; ", update.Errors.Select(e => e.Description));
            return RedirectToAction(nameof(Index));
        }
        await users.UpdateSecurityStampAsync(user);
        await WriteAuditAsync(user.IsActive ? "User.Activate" : "User.Deactivate", user.Id.ToString(), user.Email ?? string.Empty, user.TenantId, ct);
        await tx.CommitAsync(ct);
        TempData["Success"] = user.IsActive
            ? "Account activated."
            : "Account deactivated. Existing sessions are invalidated on the next request (security stamp).";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetRole(Guid id, string role, CancellationToken ct = default)
    {
        var peekTenantId = await PeekTenantIdAsync(id, ct);
        if (peekTenantId is null && await db.Users.AsNoTracking().AnyAsync(u => u.Id == id, ct) == false)
        {
            TempData["Error"] = "Account not found or not accessible.";
            return RedirectToAction(nameof(Index));
        }
        using var tx = db.BeginTransaction();
        if (peekTenantId.HasValue) await db.LockTenantRowAsync(peekTenantId.Value, ct);
        await LockUserRowsAsync(ct, tenantContext.UserId, id);
        var (actingSetRole, actingRoleDbSet) = await ReloadActingAsync(ct);
        if (actingSetRole is null)
        {
            TempData["Error"] = "Your account is inactive, locked, or no longer authorised for user administration.";
            return RedirectToAction(nameof(Index));
        }
        // Reload target after the locks (TOCTOU-safe): roles may have changed concurrently.
        var user = await users.FindByIdAsync(id.ToString());
        if (user is null || !CanAccessTenantUser(user, actingSetRole, actingRoleDbSet))
        {
            TempData["Error"] = "Account not found or not accessible.";
            return RedirectToAction(nameof(Index));
        }
        if (user.Id == actingSetRole.Id)
        {
            TempData["Error"] = "You cannot change your own role. Ask another administrator or a platform administrator.";
            return RedirectToAction(nameof(Index));
        }
        var currentRoles = await users.GetRolesAsync(user);
        try
        {
            RolePolicy.EnsureCanModifyTarget(actingRoleDbSet, currentRoles);
            RolePolicy.EnsureCanAssign(actingRoleDbSet, role);
        }
        catch (BusinessException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToAction(nameof(Index));
        }
        if (currentRoles.Contains(RoleNames.AgencyOwner) && role != RoleNames.AgencyOwner && user.IsActive
            && await CountActiveOwnersAsync(user.TenantId, ct) <= 1)
        {
            TempData["Error"] = "The last active agency owner cannot be demoted.";
            return RedirectToAction(nameof(Index));
        }
        var remove = await users.RemoveFromRolesAsync(user, currentRoles);
        if (!remove.Succeeded)
        {
            TempData["Error"] = "Role change failed: " + string.Join("; ", remove.Errors.Select(e => e.Description));
            return RedirectToAction(nameof(Index));
        }
        var add = await users.AddToRoleAsync(user, role);
        if (!add.Succeeded)
        {
            TempData["Error"] = "Role change failed: " + string.Join("; ", add.Errors.Select(e => e.Description));
            return RedirectToAction(nameof(Index));
        }
        await users.UpdateSecurityStampAsync(user);
        await WriteAuditAsync("User.SetRole", user.Id.ToString(), $"{user.Email}: {string.Join(",", currentRoles)} -> {role}", user.TenantId, ct);
        await tx.CommitAsync(ct);
        TempData["Success"] = "Role updated. The user's existing sessions no longer carry the old privileges.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SendPasswordReset(Guid id, CancellationToken ct = default)
    {
        var peekTenantId = await PeekTenantIdAsync(id, ct);
        if (peekTenantId is null && await db.Users.AsNoTracking().AnyAsync(u => u.Id == id, ct) == false)
        {
            TempData["Error"] = "Account not found or not accessible.";
            return RedirectToAction(nameof(Index));
        }
        using var tx = db.BeginTransaction();
        if (peekTenantId.HasValue) await db.LockTenantRowAsync(peekTenantId.Value, ct);
        await LockUserRowsAsync(ct, tenantContext.UserId, id);
        var (actingReset, actingRoleDbReset) = await ReloadActingAsync(ct);
        if (actingReset is null)
        {
            TempData["Error"] = "Your account is inactive, locked, or no longer authorised for user administration.";
            return RedirectToAction(nameof(Index));
        }
        var user = await users.FindByIdAsync(id.ToString());
        if (user is null || !CanAccessTenantUser(user, actingReset, actingRoleDbReset))
        {
            TempData["Error"] = "Account not found or not accessible.";
            return RedirectToAction(nameof(Index));
        }
        var currentRoles = await users.GetRolesAsync(user);
        try { RolePolicy.EnsureCanToggleTarget(actingRoleDbReset, currentRoles); }
        catch (BusinessException ex) { TempData["Error"] = ex.Message; return RedirectToAction(nameof(Index)); }
        var token = await users.GeneratePasswordResetTokenAsync(user);
        var link = Url.Action("ResetPassword", "Account", new { email = user.Email, token }, Request.Scheme);
        var tenantId = user.TenantId ?? Guid.Empty;
        await notifications.QueueEmailAsync(tenantId, user.Id, user.CustomerId, user.Email, "Reset your BrokerDesk password", $"Reset link: {link}", "ApplicationUser", user.Id, ct);
        await WriteAuditAsync("User.PasswordResetSent", user.Id.ToString(), user.Email ?? string.Empty, user.TenantId, ct);
        await tx.CommitAsync(ct);
        TempData["Success"] = "Password reset email queued.";
        return RedirectToAction(nameof(Index));
    }

    private async Task<int> CountActiveOwnersAsync(Guid? tenantId, CancellationToken ct)
    {
        if (!tenantId.HasValue) return 0;
        var ownerRoleIds = await db.Roles.AsNoTracking()
            .Where(r => r.Name == RoleNames.AgencyOwner).Select(r => r.Id).ToListAsync(ct);
        var ownerUserIds = await db.UserRoles.AsNoTracking()
            .Where(ur => ownerRoleIds.Contains(ur.RoleId)).Select(ur => ur.UserId).ToListAsync(ct);
        return await db.Users.AsNoTracking()
            .CountAsync(u => u.TenantId == tenantId && u.IsActive && ownerUserIds.Contains(u.Id), ct);
    }

    private async Task WriteAuditAsync(string action, string entityId, string description, Guid? tenantId, CancellationToken ct)
    {
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId, ActorUserId = tenantContext.UserId, ActorName = tenantContext.UserName,
            Action = action, EntityType = "ApplicationUser", EntityId = entityId, Description = description
        });
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Append-only audit trail viewer. Agency users see only their own tenant's events
/// (EF query filter + explicit predicate, defence in depth); platform administrators
/// see platform-wide events for platform administration.
/// </summary>
[Authorize(Policy = "AgencyOwnerOrAdmin")]
public class AuditController(AppDbContext db, ITenantContext tenantContext) : Controller
{
    public async Task<IActionResult> Index(int page = 1, CancellationToken ct = default)
    {
        var query = db.AuditLogs.AsNoTracking()
            .Where(a => tenantContext.IsPlatformAdmin || a.TenantId == tenantContext.TenantId)
            .OrderByDescending(a => a.CreatedAtUtc);
        var total = await query.CountAsync(ct);
        var pageSize = 25;
        page = Math.Clamp(page, 1, Math.Max(1, (int)Math.Ceiling(total / (double)pageSize)));
        var items = await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        ViewData["Title"] = "Audit trail";
        return View(new PagedResult<AuditLog> { Items = items, Page = page, PageSize = pageSize, TotalCount = total });
    }
}
