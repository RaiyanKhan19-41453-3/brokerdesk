using System.Security.Claims;
using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Web.Middleware;

/// <summary>
/// Populates the scoped tenant context from the signed-in user record on every request.
/// Deactivated (or deleted) accounts are signed out here and continue as anonymous:
/// protected routes then challenge to login, while public login/registration pages keep
/// working. Combined with zero-interval security-stamp validation in Program.cs, account
/// deactivation and role changes (which bump the stamp in AdminControllers) invalidate
/// stale privileged claims immediately. EF query filters then enforce tenant isolation.
/// </summary>
public sealed class TenantContextMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, ITenantContext tenantContext, AppDbContext db)
    {
        var userIdValue = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (context.User.Identity?.IsAuthenticated == true && Guid.TryParse(userIdValue, out var userId))
        {
            var user = await db.Users.AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => new { u.TenantId, u.CustomerId, u.IsActive, u.FullName })
                .FirstOrDefaultAsync(context.RequestAborted);
            if (user is null || !user.IsActive)
            {
                tenantContext.Clear();
                await context.SignOutAsync(IdentityConstants.ApplicationScheme);
                await next(context);
                return;
            }
            // Authority from CURRENT database roles, not stale claims: a demoted platform
            // administrator's old cookie principal must not retain filter-bypass privileges.
            var roleNames = await db.UserRoles.AsNoTracking()
                .Join(db.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => new { ur.UserId, r.Name })
                .Where(x => x.UserId == userId)
                .Select(x => x.Name)
                .ToListAsync(context.RequestAborted);
            var isPlatformAdmin = roleNames.Contains(RoleNames.PlatformAdministrator);
            var isCustomer = roleNames.Contains(RoleNames.Customer);
            tenantContext.Set(
                isPlatformAdmin ? null : user.TenantId,
                userId,
                context.User.FindFirstValue(ClaimTypes.Email) ?? context.User.Identity.Name,
                isPlatformAdmin,
                isCustomer,
                user.CustomerId);
        }
        await next(context);
    }
}
