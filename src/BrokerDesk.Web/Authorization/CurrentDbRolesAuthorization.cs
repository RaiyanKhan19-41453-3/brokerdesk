using System.Security.Claims;
using BrokerDesk.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Web.Authorization;

/// <summary>
/// Requirement: the acting user's CURRENT database roles (not cookie claims) must intersect
/// the listed roles, and the account must be active and not locked out. Used by every
/// authorization policy, including any that include PlatformAdministrator — stale claims
/// (demoted/deactivated/locked administrators, manually constructed requests) never suffice.
/// </summary>
public sealed class CurrentDbRolesRequirement(params string[] roles) : IAuthorizationRequirement
{
    public string[] Roles { get; } = roles;
}

/// <summary>
/// Database-authoritative authorization handler. Claims identify the stable user id only;
/// current authority (active/lockout/roles) is loaded from Identity storage on every
/// evaluation, cached per-request in HttpContext.Items so multiple policies in one request
/// share one load. Fails closed when current state cannot be established.
/// </summary>
public sealed class CurrentDbRolesHandler(AppDbContext db, IHttpContextAccessor httpContextAccessor) : AuthorizationHandler<CurrentDbRolesRequirement>
{
    private sealed record CurrentAuthority(bool Eligible, string[] Roles);

    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, CurrentDbRolesRequirement requirement)
    {
        var userIdValue = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(userIdValue, out var userId)) return;

        var authority = await LoadCurrentAuthorityAsync(userId);
        if (!authority.Eligible) return;
        if (authority.Roles.Intersect(requirement.Roles).Any())
            context.Succeed(requirement);
    }

    private async Task<CurrentAuthority> LoadCurrentAuthorityAsync(Guid userId)
    {
        var httpContext = httpContextAccessor.HttpContext;
        var cacheKey = $"DbCurrentAuthority:{userId}";
        if (httpContext is not null && httpContext.Items.TryGetValue(cacheKey, out var cached) && cached is CurrentAuthority hit)
            return hit;

        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.IsActive, u.LockoutEnd })
            .FirstOrDefaultAsync();
        if (user is null || !user.IsActive || (user.LockoutEnd is not null && user.LockoutEnd > DateTimeOffset.UtcNow))
        {
            var denied = new CurrentAuthority(false, Array.Empty<string>());
            if (httpContext is not null) httpContext.Items[cacheKey] = denied;
            return denied;
        }

        var roles = await db.UserRoles.AsNoTracking()
            .Join(db.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => new { ur.UserId, r.Name })
            .Where(x => x.UserId == userId)
            .Select(x => x.Name!)
            .ToListAsync();
        var authority = new CurrentAuthority(true, roles.ToArray());
        if (httpContext is not null) httpContext.Items[cacheKey] = authority;
        return authority;
    }
}
