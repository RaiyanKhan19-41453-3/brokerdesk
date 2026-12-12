using BrokerDesk.Domain;

namespace BrokerDesk.Application;

/// <summary>
/// Server-side role-assignment authorization matrix (P0 remediation).
/// Client-submitted role names are never trusted: every create/set-role request is
/// validated against this matrix for the *acting* user.
///
/// Matrix:
/// - PlatformAdministrator: may assign any known role (platform administration only).
/// - AgencyOwner: AgencyAdministrator, Agent, OperationsOfficer, FinanceOfficer, ClaimsOfficer.
/// - AgencyAdministrator: Agent, OperationsOfficer, FinanceOfficer, ClaimsOfficer.
/// - Everyone else (including Customer): may not administer users at all.
///
/// Customer accounts are never created or converted through user administration;
/// they come from the registration/activation workflow only.
/// </summary>
public static class RolePolicy
{
    private static readonly string[] OwnerAssignable =
        [RoleNames.AgencyAdministrator, RoleNames.Agent, RoleNames.OperationsOfficer, RoleNames.FinanceOfficer, RoleNames.ClaimsOfficer];
    private static readonly string[] AdminAssignable =
        [RoleNames.Agent, RoleNames.OperationsOfficer, RoleNames.FinanceOfficer, RoleNames.ClaimsOfficer];

    public static bool IsKnownRole(string? role) => role is not null && RoleNames.All.Contains(role);

    public static IReadOnlyList<string> AssignableRolesFor(string? actingRole)
    {
        return actingRole switch
        {
            // Even platform administrators do not create/convert customer accounts here; that is the registration workflow.
            RoleNames.PlatformAdministrator => RoleNames.All.Where(r => r != RoleNames.Customer).ToArray(),
            RoleNames.AgencyOwner => OwnerAssignable,
            RoleNames.AgencyAdministrator => AdminAssignable,
            _ => Array.Empty<string>()
        };
    }

    /// <summary>Throws <see cref="BusinessException"/> with a safe message when the assignment is not permitted.</summary>
    public static void EnsureCanAssign(string? actingRole, string? requestedRole)
    {
        if (!IsKnownRole(requestedRole))
            throw new BusinessException("Unknown role requested.");
        if (!AssignableRolesFor(actingRole).Contains(requestedRole!))
            throw new BusinessException($"Role '{requestedRole}' cannot be assigned by a user with role '{actingRole ?? "none"}'.");
    }

    /// <summary>Only a platform administrator may modify an account that currently holds the PlatformAdministrator role.</summary>
    public static void EnsureCanModifyTarget(string? actingRole, IEnumerable<string> currentRoles)
    {
        if (currentRoles.Contains(RoleNames.PlatformAdministrator) && actingRole != RoleNames.PlatformAdministrator)
            throw new BusinessException("Platform administrator accounts can only be managed by a platform administrator.");
        // Customer accounts are managed via the registration/activation workflow, never converted to staff here.
        if (currentRoles.Contains(RoleNames.Customer) && actingRole != RoleNames.PlatformAdministrator)
            throw new BusinessException("Customer accounts cannot be converted or modified through staff user administration.");
        if (currentRoles.Contains(RoleNames.Customer) && actingRole == RoleNames.PlatformAdministrator)
            throw new BusinessException("Customer accounts are activated/deactivated only; staff conversion requires the customer registration workflow.");
    }

    /// <summary>Roles that are appropriate assignees for claims work (used for claims-officer assignment checks).</summary>
    public static readonly string[] ClaimsAssignableRoles =
        [RoleNames.ClaimsOfficer, RoleNames.AgencyOwner, RoleNames.AgencyAdministrator];
}
