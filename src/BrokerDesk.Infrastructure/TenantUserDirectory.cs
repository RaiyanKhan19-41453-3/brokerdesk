using BrokerDesk.Application;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Infrastructure;

/// <summary>
/// Tenant-scoped Identity user read model (see Application.ITenantUserDirectory).
/// Identity's UserManager is intentionally *global* (authentication, password reset,
/// email confirmation must find accounts by email across tenants); every agency-level
/// listing/lookup in BrokerDesk goes through this directory instead, which always
/// predicates on TenantId. Platform-administration flows that legitimately span
/// tenants use UserManager directly and say so in code.
/// </summary>
public sealed class TenantUserDirectory(AppDbContext db) : ITenantUserDirectory
{
    public async Task<TenantUserInfo?> GetByIdAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return null;
        var roles = await RolesForAsync(user.Id, ct);
        return new TenantUserInfo(user.Id, user.FullName, user.Email ?? string.Empty, user.TenantId, user.CustomerId, user.IsActive, roles, user.LockoutEnd is not null && user.LockoutEnd > DateTimeOffset.UtcNow);
    }

    public async Task<List<TenantUserInfo>> ListTenantUsersAsync(Guid tenantId, bool activeOnly = true, string[]? roles = null, CancellationToken ct = default)
    {
        var query = db.Users.AsNoTracking().Where(u => u.TenantId == tenantId);
        if (activeOnly) query = query.Where(u => u.IsActive);
        var users = await query.OrderBy(u => u.FullName).ToListAsync(ct);
        var result = new List<TenantUserInfo>();
        foreach (var user in users)
        {
            var userRoles = await RolesForAsync(user.Id, ct);
            if (roles is not null && roles.Length > 0 && !userRoles.Intersect(roles).Any()) continue;
            result.Add(new TenantUserInfo(user.Id, user.FullName, user.Email ?? string.Empty, user.TenantId, user.CustomerId, user.IsActive, userRoles, user.LockoutEnd is not null && user.LockoutEnd > DateTimeOffset.UtcNow));
        }
        return result;
    }

    public async Task<bool> HasAnyRoleAsync(Guid userId, params string[] roles)
    {
        var userRoles = await RolesForAsync(userId, default);
        return userRoles.Intersect(roles).Any();
    }

    private async Task<List<string>> RolesForAsync(Guid userId, CancellationToken ct)
    {
        var roleIds = await db.UserRoles.AsNoTracking()
            .Where(ur => ur.UserId == userId)
            .Select(ur => ur.RoleId)
            .ToListAsync(ct);
        if (roleIds.Count == 0) return new List<string>();
        return await db.Roles.AsNoTracking()
            .Where(r => roleIds.Contains(r.Id))
            .Select(r => r.Name!)
            .ToListAsync(ct);
    }
}
