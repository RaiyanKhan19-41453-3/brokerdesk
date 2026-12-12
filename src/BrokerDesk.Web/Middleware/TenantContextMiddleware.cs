using System.Security.Claims;
using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Web.Middleware;

/// <summary>
/// Populates the scoped tenant context from the signed-in user record on every request.
/// Deactivated accounts are signed out here as a defence-in-depth check in addition to
/// Identity lockout. The EF query filters then enforce tenant isolation for all queries.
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
                await next(context);
                return;
            }
            var isPlatformAdmin = context.User.IsInRole(RoleNames.PlatformAdministrator);
            var isCustomer = context.User.IsInRole(RoleNames.Customer);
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
