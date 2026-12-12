using System.Security.Claims;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Web.Authorization;

/// <summary>Marker requirement: the acting user must CURRENTLY be an active, unlocked platform administrator in the database.</summary>
public sealed class CurrentPlatformAdministratorRequirement : IAuthorizationRequirement;

/// <summary>
/// Database-authoritative platform-admin authorization (round 6). Role claims in the cookie
/// are never trusted as the final authority for platform operations: the handler reloads the
/// user and their roles from Identity storage on every evaluation. A demoted, deactivated or
/// locked-out administrator fails even if their session cookie still carries stale claims or
/// the security stamp has not changed. Registered scoped so it can use the request's
/// AppDbContext; it performs read-only queries (no tenant filter applies to Identity tables).
/// </summary>
public sealed class CurrentPlatformAdministratorHandler(AppDbContext db) : AuthorizationHandler<CurrentPlatformAdministratorRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, CurrentPlatformAdministratorRequirement requirement)
    {
        var userIdValue = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(userIdValue, out var userId)) return;

        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.IsActive, u.LockoutEnd })
            .FirstOrDefaultAsync();
        if (user is null || !user.IsActive || (user.LockoutEnd is not null && user.LockoutEnd > DateTimeOffset.UtcNow))
            return;

        var isPlatformAdmin = await db.UserRoles.AsNoTracking()
            .Join(db.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => new { ur.UserId, r.Name })
            .AnyAsync(x => x.UserId == userId && x.Name == RoleNames.PlatformAdministrator);
        if (isPlatformAdmin)
            context.Succeed(requirement);
    }
}
