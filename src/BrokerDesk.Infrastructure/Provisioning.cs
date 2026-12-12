using BrokerDesk.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Infrastructure;

public sealed record ProvisionResult(bool Success, string? Error, Guid? UserId);

/// <summary>
/// One-time production bootstrap: ensures Identity roles exist and creates the FIRST
/// platform administrator from operator-supplied credentials (environment secrets).
/// Refuses to run when a platform administrator already exists, so it can never be
/// used as a repeatable privilege-escalation path. No default password is ever created.
/// The CLI host lives in BrokerDesk.Provisioning and ships inside the production image.
/// </summary>
public static class ProvisioningService
{
    public static async Task<ProvisionResult> ProvisionPlatformAdminAsync(
        AppDbContext db,
        UserManager<ApplicationUser> users,
        RoleManager<IdentityRole<Guid>> roles,
        string email, string password, string? fullName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@'))
            return new ProvisionResult(false, "A valid administrator email is required (PROVISION_ADMIN_EMAIL).", null);
        if (string.IsNullOrWhiteSpace(password))
            return new ProvisionResult(false, "An administrator password is required (PROVISION_ADMIN_PASSWORD). Supply it via a secret; there is no default.", null);

        foreach (var role in RoleNames.All)
            if (!await roles.RoleExistsAsync(role))
                await roles.CreateAsync(new IdentityRole<Guid> { Name = role });

        var platformRoleIds = await db.Roles.AsNoTracking()
            .Where(r => r.Name == RoleNames.PlatformAdministrator).Select(r => r.Id).ToListAsync(ct);
        var alreadyProvisioned = await db.UserRoles.AsNoTracking()
            .AnyAsync(ur => platformRoleIds.Contains(ur.RoleId), ct);
        if (alreadyProvisioned)
            return new ProvisionResult(false, "A platform administrator already exists. Bootstrap is one-time and has been refused.", null);

        if (await users.FindByEmailAsync(email.Trim()) is not null)
            return new ProvisionResult(false, "An account with this email already exists; bootstrap refused.", null);

        var user = new ApplicationUser
        {
            UserName = email.Trim(), Email = email.Trim(), EmailConfirmed = true,
            FullName = string.IsNullOrWhiteSpace(fullName) ? email.Trim() : fullName.Trim(),
            TenantId = null, CustomerId = null, IsActive = true
        };
        var created = await users.CreateAsync(user, password);
        if (!created.Succeeded)
            return new ProvisionResult(false, "Administrator creation failed: " + string.Join("; ", created.Errors.Select(e => e.Description)), null);

        var roleResult = await users.AddToRoleAsync(user, RoleNames.PlatformAdministrator);
        if (!roleResult.Succeeded)
        {
            await users.DeleteAsync(user);
            return new ProvisionResult(false, "Administrator role assignment failed: " + string.Join("; ", roleResult.Errors.Select(e => e.Description)), null);
        }
        await users.UpdateSecurityStampAsync(user);

        db.AuditLogs.Add(new AuditLog
        {
            TenantId = null, ActorName = "provisioning-cli", Action = "Auth.ProvisionPlatformAdmin",
            EntityType = "ApplicationUser", EntityId = user.Id.ToString(),
            Description = $"First platform administrator provisioned for {user.Email}"
        });
        await db.SaveChangesAsync(ct);
        return new ProvisionResult(true, null, user.Id);
    }
}
