using System.Net;
using BrokerDesk.Application;
using BrokerDesk.Web.Controllers;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BrokerDesk.IntegrationTests;

/// <summary>
/// Adversarial regression tests for the P0/P1 security remediation.
/// Every test asserts the exact expected denial/outcome and verifies no unauthorized
/// database change took place. Tests in this class share one seeded factory; destructive
/// scenarios use dedicated seed users (victim/demote) so order does not matter elsewhere.
/// </summary>
public class SecurityRegressionTests : IClassFixture<BrokerDeskTestFactory>
{
    private readonly BrokerDeskTestFactory _factory;
    private readonly SeededIds _ids;
    private static SeededIds? _seeded;
    private static readonly SemaphoreSlim SeedGate = new(1, 1);

    public SecurityRegressionTests(BrokerDeskTestFactory factory)
    {
        _factory = factory;
        SeedGate.Wait();
        try { _ids = _seeded ??= TestSeed.SeedAsync(factory.Services).GetAwaiter().GetResult(); }
        finally { SeedGate.Release(); }
    }

    private async Task<AppDbContext> AdminDbAsync(IServiceProvider? services = null)
    {
        var scope = (services ?? _factory.Services).CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenant.Set(null, null, "sec-assert", isPlatformAdmin: true);
        return db;
    }

    private async Task AssertNoUserAsync(string email)
    {
        await using var db = await AdminDbAsync();
        Assert.False(await db.Users.AsNoTracking().AnyAsync(u => u.Email == email), $"User {email} must not exist.");
    }

    private async Task AssertUserRolesAsync(Guid userId, params string[] expected)
    {
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(userId.ToString());
        Assert.NotNull(user);
        var roles = await users.GetRolesAsync(user!);
        Assert.Equal(expected.OrderBy(r => r), roles.OrderBy(r => r));
    }

    [Fact]
    public async Task Owner_CannotCreatePlatformAdministrator()
    {
        var owner = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var response = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/Create", new Dictionary<string, string>
        {
            ["Email"] = "evil-pa@test.local", ["FullName"] = "Evil PA", ["Role"] = RoleNames.PlatformAdministrator, ["Password"] = "Test123!"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("cannot be assigned", body);
        await AssertNoUserAsync("evil-pa@test.local");
    }

    [Fact]
    public async Task AgencyAdmin_CannotCreateAgencyOwner()
    {
        var admin = await HttpTestHelpers.LoginAsync(_factory, "admin-a@test.local", "Test123!");
        var response = await HttpTestHelpers.PostFormAsync(admin, "/UsersAdmin/Create", new Dictionary<string, string>
        {
            ["Email"] = "evil-owner@test.local", ["FullName"] = "Evil Owner", ["Role"] = RoleNames.AgencyOwner, ["Password"] = "Test123!"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("cannot be assigned", await response.Content.ReadAsStringAsync());
        await AssertNoUserAsync("evil-owner@test.local");
    }

    [Fact]
    public async Task AgencyAdmin_CannotCreatePlatformAdministrator()
    {
        var admin = await HttpTestHelpers.LoginAsync(_factory, "admin-a@test.local", "Test123!");
        var response = await HttpTestHelpers.PostFormAsync(admin, "/UsersAdmin/Create", new Dictionary<string, string>
        {
            ["Email"] = "evil-pa2@test.local", ["FullName"] = "Evil PA2", ["Role"] = RoleNames.PlatformAdministrator, ["Password"] = "Test123!"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("cannot be assigned", await response.Content.ReadAsStringAsync());
        await AssertNoUserAsync("evil-pa2@test.local");
    }

    [Fact]
    public async Task Owner_CannotCreateCustomerViaUserAdmin()
    {
        var owner = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var response = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/Create", new Dictionary<string, string>
        {
            ["Email"] = "sneaky-customer@test.local", ["FullName"] = "Sneaky", ["Role"] = RoleNames.Customer, ["Password"] = "Test123!"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("cannot be assigned", await response.Content.ReadAsStringAsync());
        await AssertNoUserAsync("sneaky-customer@test.local");
    }

    [Fact]
    public async Task Owner_CannotConvertCustomerToStaff()
    {
        var owner = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var response = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/SetRole", new Dictionary<string, string>
        {
            ["id"] = _ids.CustomerAUserId.ToString(), ["role"] = RoleNames.Agent
        }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/UsersAdmin", response.Headers.Location!.ToString());
        await AssertUserRolesAsync(_ids.CustomerAUserId, RoleNames.Customer);
    }

    [Fact]
    public async Task AgencyAdmin_CannotModifyAnotherAgenciesUser()
    {
        var admin = await HttpTestHelpers.LoginAsync(_factory, "admin-a@test.local", "Test123!");
        var setRole = await HttpTestHelpers.PostFormAsync(admin, "/UsersAdmin/SetRole", new Dictionary<string, string>
        {
            ["id"] = _ids.AgentBUserId.ToString(), ["role"] = RoleNames.FinanceOfficer
        }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, setRole.StatusCode);
        await AssertUserRolesAsync(_ids.AgentBUserId, RoleNames.Agent);

        var toggle = await HttpTestHelpers.PostFormAsync(admin, "/UsersAdmin/ToggleActive", new Dictionary<string, string>
        {
            ["id"] = _ids.AgentBUserId.ToString()
        }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, toggle.StatusCode);
        await using var db = await AdminDbAsync();
        var agentB = await db.Users.AsNoTracking().FirstAsync(u => u.Id == _ids.AgentBUserId);
        Assert.True(agentB.IsActive);
    }

    [Fact]
    public async Task LegitimateUserCreation_StillWorks()
    {
        var owner = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var byOwner = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/Create", new Dictionary<string, string>
        {
            ["Email"] = "legit-agent@test.local", ["FullName"] = "Legit Agent", ["Role"] = RoleNames.Agent, ["Password"] = "Test123!"
        });
        Assert.Equal(HttpStatusCode.Redirect, byOwner.StatusCode);
        Assert.Contains("/UsersAdmin", byOwner.Headers.Location!.ToString());

        await using var db1 = await AdminDbAsync();
        var legit = await db1.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email == "legit-agent@test.local");
        Assert.NotNull(legit);
        Assert.Equal(_ids.TenantA, legit!.TenantId);
        await AssertUserRolesAsync(legit.Id, RoleNames.Agent);

        var admin = await HttpTestHelpers.LoginAsync(_factory, "admin-a@test.local", "Test123!");
        var byAdmin = await HttpTestHelpers.PostFormAsync(admin, "/UsersAdmin/Create", new Dictionary<string, string>
        {
            ["Email"] = "legit-finance@test.local", ["FullName"] = "Legit Finance", ["Role"] = RoleNames.FinanceOfficer, ["Password"] = "Test123!"
        });
        Assert.Equal(HttpStatusCode.Redirect, byAdmin.StatusCode);
        await using var db2 = await AdminDbAsync();
        var legit2 = await db2.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email == "legit-finance@test.local");
        Assert.NotNull(legit2);
        await AssertUserRolesAsync(legit2!.Id, RoleNames.FinanceOfficer);
    }

    [Fact]
    public async Task ClaimsOfficer_CannotAssignOtherTenantUser()
    {
        var officer = await HttpTestHelpers.LoginAsync(_factory, "claims-a@test.local", "Test123!");
        var response = await HttpTestHelpers.PostFormAsync(officer, $"/Claims/Transition/{_ids.ClaimAId}", new Dictionary<string, string>
        {
            ["status"] = "SubmittedToInsurer", ["insurerReference"] = "SEC-CL-1", ["notes"] = "forged assignment",
            ["assignOfficerId"] = _ids.AgentBUserId.ToString()
        }, tokenUrl: $"/Claims/Details/{_ids.ClaimAId}");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);

        await using var db = await AdminDbAsync();
        var claim = await db.Claims.AsNoTracking().FirstAsync(c => c.Id == _ids.ClaimAId);
        Assert.Equal(ClaimStatus.Reported, claim.Status);
        Assert.Null(claim.AssignedOfficerUserId);
    }

    [Fact]
    public async Task ClaimService_RejectsCrossTenantAssigneeDirectly()
    {
        using var scope = _factory.Services.CreateScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenant.Set(_ids.TenantA, _ids.ClaimsAUserId, "sec-test");
        var claimService = scope.ServiceProvider.GetRequiredService<ClaimService>();
        var ex = await Assert.ThrowsAsync<BusinessException>(() =>
            claimService.TransitionAsync(_ids.ClaimAId, ClaimStatus.SubmittedToInsurer, "SEC-CL-2", null, null, "direct", _ids.AgentBUserId));
        Assert.Contains("same agency", ex.Message);
    }

    [Fact]
    public async Task AuditLogs_DoNotCrossTenants()
    {
        await using (var db = await AdminDbAsync())
        {
            for (var i = 0; i < 30; i++)
                db.AuditLogs.Add(new AuditLog { TenantId = _ids.TenantA, ActorName = "marker", Action = "SecAuditMarkerA", EntityType = "Test", EntityId = i.ToString(), Description = "ALPHA-MARKER" });
            db.AuditLogs.Add(new AuditLog { TenantId = _ids.TenantB, ActorName = "marker", Action = "SecAuditMarkerB", EntityType = "Test", EntityId = "b1", Description = "BETA-MARKER" });
            await db.SaveChangesAsync();
        }

        var ownerA = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var page1 = await ownerA.GetStringAsync("/Audit?page=1");
        Assert.Contains("ALPHA-MARKER", page1);
        Assert.DoesNotContain("BETA-MARKER", page1);
        var page2 = await ownerA.GetStringAsync("/Audit?page=2");
        Assert.DoesNotContain("BETA-MARKER", page2);

        var ownerB = await HttpTestHelpers.LoginAsync(_factory, "owner-b@test.local", "Test123!");
        var bPage = await ownerB.GetStringAsync("/Audit");
        Assert.Contains("BETA-MARKER", bPage);
        Assert.DoesNotContain("ALPHA-MARKER", bPage);
    }

    [Fact]
    public async Task WriteSide_TenantValidation_RejectsCrossTenantWrites()
    {
        using var scope = _factory.Services.CreateScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenant.Set(_ids.TenantA, null, "sec-write");
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        db.Customers.Add(new Customer { TenantId = _ids.TenantB, FirstName = "Forged", LastName = "Row", Email = "forged@test.local", Status = CustomerStatus.Lead });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        // TenantId tampering on a tracked existing row is also rejected.
        var customer = await db.Customers.FirstAsync(c => c.Id == _ids.CustomerAId);
        customer.TenantId = _ids.TenantB;
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Registration_RequiresEmailConfirmationAndAgencyActivation()
    {
        var anon = HttpTestHelpers.NoRedirectClient(_factory);
        var register = await HttpTestHelpers.PostFormAsync(anon, "/Account/Register", new Dictionary<string, string>
        {
            ["TenantId"] = _ids.TenantA.ToString(), ["FirstName"] = "Regina", ["LastName"] = "Pending",
            ["Email"] = "regina-pending@test.local", ["Password"] = "Test123!", ["ConfirmPassword"] = "Test123!"
        });
        Assert.Equal(HttpStatusCode.Redirect, register.StatusCode);
        Assert.Contains("/Account/Login", register.Headers.Location!.ToString());

        Guid newUserId;
        string confirmLink;
        await using (var db = await AdminDbAsync())
        {
            var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email == "regina-pending@test.local");
            Assert.NotNull(user);
            Assert.False(user!.IsActive);
            Assert.False(user.EmailConfirmed);
            newUserId = user.Id;
            var notification = await db.Notifications.AsNoTracking()
                .Where(n => n.RecipientEmail == "regina-pending@test.local" && n.Subject.Contains("Confirm"))
                .OrderByDescending(n => n.CreatedAtUtc).FirstOrDefaultAsync();
            Assert.NotNull(notification);
            confirmLink = notification!.Body;
        }

        // Cannot sign in before activation.
        var loginClient = HttpTestHelpers.NoRedirectClient(_factory);
        var login = await HttpTestHelpers.PostFormAsync(loginClient, "/Account/Login", new Dictionary<string, string>
        {
            ["Email"] = "regina-pending@test.local", ["Password"] = "Test123!", ["RememberMe"] = "false"
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        // Confirm email via link; still inactive afterwards.
        var match = System.Text.RegularExpressions.Regex.Match(confirmLink, @"token=([^&\s]+)");
        Assert.True(match.Success);
        var token = Uri.UnescapeDataString(match.Groups[1].Value);
        var confirm = await HttpTestHelpers.NoRedirectClient(_factory)
            .GetAsync($"/Account/ConfirmEmail?userId={newUserId}&token={Uri.EscapeDataString(token)}");
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        Assert.Contains("Email confirmed", await confirm.Content.ReadAsStringAsync());
        await using (var db = await AdminDbAsync())
        {
            var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == newUserId);
            Assert.True(user.EmailConfirmed);
            Assert.False(user.IsActive);
        }

        // Agency owner activates; sign-in then works.
        var owner = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var activate = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/ToggleActive", new Dictionary<string, string>
        {
            ["id"] = newUserId.ToString()
        }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, activate.StatusCode);

        var activatedClient = await HttpTestHelpers.LoginAsync(_factory, "regina-pending@test.local", "Test123!");
        var portal = await activatedClient.GetAsync("/Portal");
        Assert.Equal(HttpStatusCode.OK, portal.StatusCode);
    }

    [Fact]
    public async Task DeactivatedAccount_ExistingSessionIsRejected()
    {
        var victim = await HttpTestHelpers.LoginAsync(_factory, "victim@test.local", "Test123!");
        var ok = await victim.GetAsync("/Customers");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        var owner = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var deactivate = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/ToggleActive", new Dictionary<string, string>
        {
            ["id"] = _ids.VictimUserId.ToString()
        }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, deactivate.StatusCode);

        var after = await victim.GetAsync("/Customers");
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
        Assert.Contains("/Account/Login", after.Headers.Location!.ToString());
    }

    [Fact]
    public async Task DemotedAdministrator_LosesPrivilegesImmediately()
    {
        var demote = await HttpTestHelpers.LoginAsync(_factory, "demote-a@test.local", "Test123!");
        var before = await demote.GetAsync("/UsersAdmin");
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        var owner = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var setRole = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/SetRole", new Dictionary<string, string>
        {
            ["id"] = _ids.DemoteAdminUserId.ToString(), ["role"] = RoleNames.Agent
        }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, setRole.StatusCode);
        await AssertUserRolesAsync(_ids.DemoteAdminUserId, RoleNames.Agent);

        var after = await demote.GetAsync("/UsersAdmin");
        // Security-stamp bump invalidates the old cookie principal; the demoted user is treated as signed out.
        Assert.Equal(HttpStatusCode.Redirect, after.StatusCode);
        Assert.Contains("/Account/Login", after.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Customer_CannotDownloadOtherCustomersDocument()
    {
        // Agent uploads a document for customer A2's policy.
        var agent = await HttpTestHelpers.LoginAsync(_factory, "agent-a@test.local", "Test123!");
        var token = await HttpTestHelpers.AntiforgeryTokenAsync(agent, $"/Documents/Upload?entityType=Policy&entityId={_ids.PolicyA2Id}");
        using var form = new MultipartFormDataContent
        {
            { new StringContent("Policy"), "entityType" },
            { new StringContent(_ids.PolicyA2Id.ToString()), "entityId" },
            { new StringContent("Policy"), "category" },
            { new StringContent(token), "__RequestVerificationToken" }
        };
        var pdf = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("%PDF-1.4 sec-regression"));
        pdf.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/pdf");
        form.Add(pdf, "file", "a2-policy.pdf");
        var upload = await agent.PostAsync("/Documents/Upload", form);
        Assert.Equal(HttpStatusCode.Redirect, upload.StatusCode);

        Guid docId;
        await using (var db = await AdminDbAsync())
        {
            var doc = await db.Documents.AsNoTracking().FirstAsync(d => d.FileName == "a2-policy.pdf");
            docId = doc.Id;
        }

        var customerA = await HttpTestHelpers.LoginAsync(_factory, "customer-a@test.local", "Test123!");
        var denied = await customerA.GetAsync($"/Documents/Download/{docId}");
        // Forbid() via the cookie handler surfaces as an exact redirect to AccessDenied.
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Contains("/Account/AccessDenied", denied.Headers.Location!.ToString());

        var customerA2 = await HttpTestHelpers.LoginAsync(_factory, "customer-a2@test.local", "Test123!");
        var allowed = await customerA2.GetAsync($"/Documents/Download/{docId}");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
    }

    [Fact]
    public async Task AgencyAdmin_CannotDeactivateOrDemoteOwner()
    {
        var admin = await HttpTestHelpers.LoginAsync(_factory, "admin-a@test.local", "Test123!");

        var deactivate = await HttpTestHelpers.PostFormAsync(admin, "/UsersAdmin/ToggleActive", new Dictionary<string, string>
        {
            ["id"] = _ids.OwnerAUserId.ToString()
        }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, deactivate.StatusCode);
        await using (var db = await AdminDbAsync())
        {
            var owner = await db.Users.AsNoTracking().FirstAsync(u => u.Id == _ids.OwnerAUserId);
            Assert.True(owner.IsActive);
        }

        var demote = await HttpTestHelpers.PostFormAsync(admin, "/UsersAdmin/SetRole", new Dictionary<string, string>
        {
            ["id"] = _ids.OwnerAUserId.ToString(), ["role"] = RoleNames.Agent
        }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, demote.StatusCode);
        await AssertUserRolesAsync(_ids.OwnerAUserId, RoleNames.AgencyOwner);
    }

    [Fact]
    public async Task LastActiveOwner_CannotBeDeactivatedOrDemoted()
    {
        // Tenant A has exactly one active owner (owner-a) in the shared seed.
        var pa = await HttpTestHelpers.LoginAsync(_factory, "platform-admin@test.local", "Test123!");

        var deactivate = await HttpTestHelpers.PostFormAsync(pa, "/UsersAdmin/ToggleActive", new Dictionary<string, string>
        {
            ["id"] = _ids.OwnerAUserId.ToString()
        }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, deactivate.StatusCode);
        await using (var db = await AdminDbAsync())
        {
            var owner = await db.Users.AsNoTracking().FirstAsync(u => u.Id == _ids.OwnerAUserId);
            Assert.True(owner.IsActive);
        }

        var demote = await HttpTestHelpers.PostFormAsync(pa, "/UsersAdmin/SetRole", new Dictionary<string, string>
        {
            ["id"] = _ids.OwnerAUserId.ToString(), ["role"] = RoleNames.Agent
        }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, demote.StatusCode);
        await AssertUserRolesAsync(_ids.OwnerAUserId, RoleNames.AgencyOwner);
    }

    [Fact]
    public async Task Owner_CanReactivateStaffAccount()
    {
        var owner = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var create = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/Create", new Dictionary<string, string>
        {
            ["Email"] = "reactivate-me@test.local", ["FullName"] = "Reactivate Me", ["Role"] = RoleNames.Agent, ["Password"] = "Test123!"
        });
        Assert.Equal(HttpStatusCode.Redirect, create.StatusCode);
        Guid userId;
        await using (var db = await AdminDbAsync())
        {
            userId = (await db.Users.AsNoTracking().FirstAsync(u => u.Email == "reactivate-me@test.local")).Id;
        }
        var deactivate = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/ToggleActive", new Dictionary<string, string> { ["id"] = userId.ToString() }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, deactivate.StatusCode);
        await using (var db = await AdminDbAsync())
        {
            Assert.False((await db.Users.AsNoTracking().FirstAsync(u => u.Id == userId)).IsActive);
        }
        // Legitimate reactivation must NOT be blocked by last-owner guard (target is not an owner).
        var reactivate = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/ToggleActive", new Dictionary<string, string> { ["id"] = userId.ToString() }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, reactivate.StatusCode);
        await using (var db = await AdminDbAsync())
        {
            Assert.True((await db.Users.AsNoTracking().FirstAsync(u => u.Id == userId)).IsActive);
        }
    }

    [Fact]
    public async Task UnconfirmedCustomer_CannotBeActivated_OrSignInWhenForcedActive()
    {
        var anon = HttpTestHelpers.NoRedirectClient(_factory);
        var register = await HttpTestHelpers.PostFormAsync(anon, "/Account/Register", new Dictionary<string, string>
        {
            ["TenantId"] = _ids.TenantA.ToString(), ["FirstName"] = "Uma", ["LastName"] = "Unconfirmed",
            ["Email"] = "uma-unconfirmed@test.local", ["Password"] = "Test123!", ["ConfirmPassword"] = "Test123!"
        });
        Assert.Equal(HttpStatusCode.Redirect, register.StatusCode);

        Guid userId;
        await using (var db = await AdminDbAsync())
        {
            var user = await db.Users.AsNoTracking().FirstAsync(u => u.Email == "uma-unconfirmed@test.local");
            Assert.False(user.EmailConfirmed);
            Assert.False(user.IsActive);
            userId = user.Id;
        }

        // Owner activation attempt must be refused (email unconfirmed).
        var owner = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var activate = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/ToggleActive", new Dictionary<string, string>
        {
            ["id"] = userId.ToString()
        }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, activate.StatusCode);
        await using (var db = await AdminDbAsync())
        {
            Assert.False((await db.Users.AsNoTracking().FirstAsync(u => u.Id == userId)).IsActive);
        }

        // Even if an administrator forced IsActive=true in the database, sign-in is refused
        // by RequireConfirmedAccount with the confirmation-specific message.
        await using (var db = await AdminDbAsync())
        {
            var user = await db.Users.FirstAsync(u => u.Id == userId);
            user.IsActive = true;
            await db.SaveChangesAsync();
        }
        var loginClient = HttpTestHelpers.NoRedirectClient(_factory);
        var login = await HttpTestHelpers.PostFormAsync(loginClient, "/Account/Login", new Dictionary<string, string>
        {
            ["Email"] = "uma-unconfirmed@test.local", ["Password"] = "Test123!", ["RememberMe"] = "false"
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Contains("confirm your email", await login.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DemotedAdmin_StaleSession_CannotManageUsers()
    {
        // Sequential stale-session evidence (not claimed as concurrent interleaving):
        // the demoted administrator's pre-existing cookie must not authorize further actions.
        var owner = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var create = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/Create", new Dictionary<string, string>
        {
            ["Email"] = "stale-admin@test.local", ["FullName"] = "Stale Admin", ["Role"] = RoleNames.AgencyAdministrator, ["Password"] = "Test123!"
        });
        Assert.Equal(HttpStatusCode.Redirect, create.StatusCode);
        Guid adminId;
        await using (var db = await AdminDbAsync())
        {
            adminId = (await db.Users.AsNoTracking().FirstAsync(u => u.Email == "stale-admin@test.local")).Id;
        }

        var staleAdmin = await HttpTestHelpers.LoginAsync(_factory, "stale-admin@test.local", "Test123!");
        Assert.Equal(HttpStatusCode.OK, (await staleAdmin.GetAsync("/UsersAdmin")).StatusCode);
        // Capture a valid antiforgery token BEFORE demotion (after demotion even the token
        // fetch is denied, which is itself the stamp-invalidation behaviour under test).
        var staleToken = await HttpTestHelpers.AntiforgeryTokenAsync(staleAdmin, "/UsersAdmin");

        var demote = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/SetRole", new Dictionary<string, string>
        {
            ["id"] = adminId.ToString(), ["role"] = RoleNames.Agent
        }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, demote.StatusCode);
        await AssertUserRolesAsync(adminId, RoleNames.Agent);

        // Stale session attempts a privileged action: must be denied (login redirect via stamp
        // invalidation) and the target must be unchanged.
        var targetId = _ids.AgentAUserId;
        var attempt = await staleAdmin.PostAsync("/UsersAdmin/ToggleActive", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["id"] = targetId.ToString(), ["__RequestVerificationToken"] = staleToken
        }));
        Assert.Equal(HttpStatusCode.Redirect, attempt.StatusCode);
        Assert.Contains("/Account/Login", attempt.Headers.Location!.ToString());
        await using var assertDb = await AdminDbAsync();
        Assert.True((await assertDb.Users.AsNoTracking().FirstAsync(u => u.Id == targetId)).IsActive);
    }

    [Fact]
    public async Task SelfRoleChange_IsRejected()
    {
        var owner = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var response = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/SetRole", new Dictionary<string, string>
        {
            ["id"] = _ids.OwnerAUserId.ToString(), ["role"] = RoleNames.Agent
        }, tokenUrl: "/UsersAdmin");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        await AssertUserRolesAsync(_ids.OwnerAUserId, RoleNames.AgencyOwner);
    }

    private async Task DemotePlatformAdminWithoutStampBumpAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var pa = await users.FindByIdAsync(_ids.PlatformAdminUserId.ToString());
        Assert.NotNull(pa);
        await users.RemoveFromRoleAsync(pa!, RoleNames.PlatformAdministrator);
        await users.AddToRoleAsync(pa!, RoleNames.AgencyOwner);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        pa!.TenantId = _ids.TenantA;
        await db.SaveChangesAsync();
    }

    private async Task RestorePlatformAdminAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var pa = await users.FindByIdAsync(_ids.PlatformAdminUserId.ToString());
        if (pa is null) return;
        if (await users.IsInRoleAsync(pa, RoleNames.AgencyOwner)) await users.RemoveFromRoleAsync(pa, RoleNames.AgencyOwner);
        if (!await users.IsInRoleAsync(pa, RoleNames.PlatformAdministrator)) await users.AddToRoleAsync(pa, RoleNames.PlatformAdministrator);
        pa.TenantId = null;
        pa.IsActive = true;
        pa.LockoutEnd = null;
        await users.UpdateAsync(pa);
    }

    [Fact]
    public async Task DemotedPlatformAdministrator_StaleSession_CannotCrossTenant()
    {
        var paClient = await HttpTestHelpers.LoginAsync(_factory, "platform-admin@test.local", "Test123!");
        var token = await HttpTestHelpers.AntiforgeryTokenAsync(paClient, "/UsersAdmin");
        try
        {
            await DemotePlatformAdminWithoutStampBumpAsync();

            // ToggleActive on tenant B's user with the pre-demotion session.
            var toggle = await paClient.PostAsync("/UsersAdmin/ToggleActive", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["id"] = _ids.AgentBUserId.ToString(), ["__RequestVerificationToken"] = token
            }));
            Assert.Equal(HttpStatusCode.Redirect, toggle.StatusCode);
            await using (var db = await AdminDbAsync())
            {
                Assert.True((await db.Users.AsNoTracking().FirstAsync(u => u.Id == _ids.AgentBUserId)).IsActive);
                Assert.False(await db.Notifications.AnyAsync(n => n.RecipientEmail == "agent-b@test.local" && n.Subject.Contains("Reset")));
            }

            // SetRole on tenant B's user.
            var setRole = await paClient.PostAsync("/UsersAdmin/SetRole", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["id"] = _ids.AgentBUserId.ToString(), ["role"] = RoleNames.FinanceOfficer, ["__RequestVerificationToken"] = token
            }));
            Assert.Equal(HttpStatusCode.Redirect, setRole.StatusCode);
            await AssertUserRolesAsync(_ids.AgentBUserId, RoleNames.Agent);

            // Password-reset email for tenant B's user must not be queued.
            var reset = await paClient.PostAsync("/UsersAdmin/SendPasswordReset", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["id"] = _ids.AgentBUserId.ToString(), ["__RequestVerificationToken"] = token
            }));
            Assert.Equal(HttpStatusCode.Redirect, reset.StatusCode);
            await using var assertDb = await AdminDbAsync();
            Assert.False(await assertDb.Notifications.AnyAsync(n => n.RecipientEmail == "agent-b@test.local" && n.Subject.Contains("Reset")));
        }
        finally { await RestorePlatformAdminAsync(); }
    }

    [Fact]
    public async Task AgencyOwner_CannotCreateAccountInForeignTenant()
    {
        var owner = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var response = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/Create", new Dictionary<string, string>
        {
            ["Email"] = "foreign-tenant@test.local", ["FullName"] = "Foreign", ["Role"] = RoleNames.Agent,
            ["Password"] = "Test123!", ["TenantId"] = _ids.TenantB.ToString()
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("own agency", await response.Content.ReadAsStringAsync());
        await AssertNoUserAsync("foreign-tenant@test.local");
    }

    [Fact]
    public async Task InactiveOrLockedPlatformAdministrator_StaleSession_Denied()
    {
        var paClient = await HttpTestHelpers.LoginAsync(_factory, "platform-admin@test.local", "Test123!");
        var token = await HttpTestHelpers.AntiforgeryTokenAsync(paClient, "/UsersAdmin");
        try
        {
            // Locked-out platform administrator: existing session must not manage accounts.
            await using (var db = await AdminDbAsync())
            {
                var pa = await db.Users.FirstAsync(u => u.Id == _ids.PlatformAdminUserId);
                pa.LockoutEnd = DateTimeOffset.UtcNow.AddHours(1);
                await db.SaveChangesAsync();
            }
            var lockedAttempt = await paClient.PostAsync("/UsersAdmin/ToggleActive", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["id"] = _ids.AgentBUserId.ToString(), ["__RequestVerificationToken"] = token
            }));
            Assert.Equal(HttpStatusCode.Redirect, lockedAttempt.StatusCode);
            await using (var db = await AdminDbAsync())
            {
                Assert.True((await db.Users.AsNoTracking().FirstAsync(u => u.Id == _ids.AgentBUserId)).IsActive);
            }
        }
        finally { await RestorePlatformAdminAsync(); }
    }

    [Fact]
    public async Task FailedAccountCreation_LeavesNoOrphanOrPartialRoles()
    {
        var owner = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var response = await HttpTestHelpers.PostFormAsync(owner, "/UsersAdmin/Create", new Dictionary<string, string>
        {
            ["Email"] = "agent-a@test.local", ["FullName"] = "Duplicate", ["Role"] = RoleNames.FinanceOfficer, ["Password"] = "Test123!"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = await AdminDbAsync();
        Assert.Equal(1, await db.Users.CountAsync(u => u.Email == "agent-a@test.local"));
        await AssertUserRolesAsync(_ids.AgentAUserId, RoleNames.Agent);
    }

    [Fact]
    public async Task PlatformAdmin_ValidDatabaseRole_Allowed()
    {
        var pa = await HttpTestHelpers.LoginAsync(_factory, "platform-admin@test.local", "Test123!");
        var response = await pa.GetAsync("/Tenants");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task DemotedPlatformAdministrator_StaleSession_DeniedTenants()
    {
        var paClient = await HttpTestHelpers.LoginAsync(_factory, "platform-admin@test.local", "Test123!");
        var token = await HttpTestHelpers.AntiforgeryTokenAsync(paClient, "/Tenants/Create");
        try
        {
            await DemotePlatformAdminWithoutStampBumpAsync();

            var list = await paClient.GetAsync("/Tenants");
            Assert.Equal(HttpStatusCode.Redirect, list.StatusCode);
            Assert.Contains("/Account/AccessDenied", list.Headers.Location!.ToString());

            var create = await paClient.PostAsync("/Tenants/Create", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Name"] = "Forged Agency", ["Slug"] = "forged-agency-" + Guid.NewGuid().ToString("N")[..6],
                ["CurrencyCode"] = "BDT", ["TimeZoneId"] = "Asia/Dhaka", ["DefaultTaxRatePercent"] = "0",
                ["RenewalReminderDays"] = "30,15,7,0", ["__RequestVerificationToken"] = token
            }));
            Assert.Equal(HttpStatusCode.Redirect, create.StatusCode);
            Assert.Contains("/Account/AccessDenied", create.Headers.Location!.ToString());
            await using var db = await AdminDbAsync();
            Assert.False(await db.Tenants.AnyAsync(t => t.Name == "Forged Agency"));

            var toggleToken = token;
            var toggle = await paClient.PostAsync($"/Tenants/ToggleActive/{_ids.TenantB}", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = toggleToken
            }));
            Assert.Equal(HttpStatusCode.Redirect, toggle.StatusCode);
            Assert.Contains("/Account/AccessDenied", toggle.Headers.Location!.ToString());
            Assert.True((await db.Tenants.AsNoTracking().FirstAsync(t => t.Id == _ids.TenantB)).IsActive);
        }
        finally { await RestorePlatformAdminAsync(); }
    }

    [Fact]
    public async Task DeactivatedOrLockedPlatformAdministrator_StaleSession_Denied()
    {
        var paClient = await HttpTestHelpers.LoginAsync(_factory, "platform-admin@test.local", "Test123!");
        try
        {
            await using (var db = await AdminDbAsync())
            {
                var pa = await db.Users.FirstAsync(u => u.Id == _ids.PlatformAdminUserId);
                pa.LockoutEnd = DateTimeOffset.UtcNow.AddHours(2);
                await db.SaveChangesAsync();
            }
            var lockedList = await paClient.GetAsync("/Tenants");
            Assert.Equal(HttpStatusCode.Redirect, lockedList.StatusCode);
            Assert.Contains("/Account/AccessDenied", lockedList.Headers.Location!.ToString());

            await using (var db = await AdminDbAsync())
            {
                var pa = await db.Users.FirstAsync(u => u.Id == _ids.PlatformAdminUserId);
                pa.LockoutEnd = null;
                pa.IsActive = false;
                await db.SaveChangesAsync();
            }
            var inactiveList = await paClient.GetAsync("/Tenants");
            Assert.Equal(HttpStatusCode.Redirect, inactiveList.StatusCode);
            // Denied either way: the DB-authoritative handler fails the still-present principal
            // on this request (AccessDenied), and the middleware's sign-out clears the cookie so
            // subsequent requests challenge to Login.
            var inactiveLocation = inactiveList.Headers.Location!.ToString();
            Assert.True(inactiveLocation.Contains("/Account/Login") || inactiveLocation.Contains("/Account/AccessDenied"),
                $"Expected denial redirect, got {inactiveLocation}");
        }
        finally { await RestorePlatformAdminAsync(); }
    }

    [Fact]
    public async Task AgencyUsers_CannotAccessTenantManagement()
    {
        var owner = await HttpTestHelpers.LoginAsync(_factory, "owner-a@test.local", "Test123!");
        var list = await owner.GetAsync("/Tenants");
        Assert.Equal(HttpStatusCode.Redirect, list.StatusCode);
        Assert.Contains("/Account/AccessDenied", list.Headers.Location!.ToString());

        var token = await HttpTestHelpers.AntiforgeryTokenAsync(owner, "/Account/Profile");
        var create = await owner.PostAsync("/Tenants/Create", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Name"] = "Owner Forged Agency", ["Slug"] = "owner-forged-" + Guid.NewGuid().ToString("N")[..6],
            ["CurrencyCode"] = "BDT", ["TimeZoneId"] = "Asia/Dhaka", ["DefaultTaxRatePercent"] = "0",
            ["RenewalReminderDays"] = "30,15,7,0", ["__RequestVerificationToken"] = token
        }));
        Assert.Equal(HttpStatusCode.Redirect, create.StatusCode);
        Assert.Contains("/Account/AccessDenied", create.Headers.Location!.ToString());
        await using (var db = await AdminDbAsync())
        {
            Assert.False(await db.Tenants.AnyAsync(t => t.Name == "Owner Forged Agency"));
        }

        var admin = await HttpTestHelpers.LoginAsync(_factory, "admin-a@test.local", "Test123!");
        var adminToken = await HttpTestHelpers.AntiforgeryTokenAsync(admin, "/UsersAdmin");
        var toggle = await admin.PostAsync($"/Tenants/ToggleActive/{_ids.TenantA}", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = adminToken
        }));
        Assert.Equal(HttpStatusCode.Redirect, toggle.StatusCode);
        Assert.Contains("/Account/AccessDenied", toggle.Headers.Location!.ToString());
        await using var assertDb = await AdminDbAsync();
        Assert.True((await assertDb.Tenants.AsNoTracking().FirstAsync(t => t.Id == _ids.TenantA)).IsActive);
    }

    [Fact]
    public async Task DemotedPlatformAdministrator_StaleSession_DeniedAcrossAllPolicies()
    {
        // Session authenticated as PlatformAdministrator; tokens captured pre-demotion.
        var paClient = await HttpTestHelpers.LoginAsync(_factory, "platform-admin@test.local", "Test123!");
        var tenantsToken = await HttpTestHelpers.AntiforgeryTokenAsync(paClient, "/Tenants/Create");
        var usersToken = await HttpTestHelpers.AntiforgeryTokenAsync(paClient, "/UsersAdmin");
        var paymentsToken = await HttpTestHelpers.AntiforgeryTokenAsync(paClient, "/Payments/Create");

        // A tenant-B claim for cross-tenant read probes.
        Guid foreignClaimId;
        await using (var db = await AdminDbAsync())
        {
            var claim = new Claim
            {
                TenantId = _ids.TenantB, Number = "CL-TB-STALE", PolicyId = _ids.PolicyBId, CustomerId = _ids.CustomerBId,
                IncidentDateUtc = DateTime.UtcNow.AddDays(-1), Description = "foreign probe", EstimatedAmount = 1000m,
                CurrencyCode = "BDT", Status = ClaimStatus.Reported
            };
            db.Claims.Add(claim);
            await db.SaveChangesAsync();
            foreignClaimId = claim.Id;
        }

        try
        {
            await DemotePlatformAdminWithoutStampBumpAsync();

            // PlatformAdminOnly: list + create + toggle all denied (database handler), nothing changes.
            var slug = "stale-pa-" + Guid.NewGuid().ToString("N")[..6];
            var list = await paClient.GetAsync("/Tenants");
            Assert.Equal(HttpStatusCode.Redirect, list.StatusCode);
            Assert.Contains("/Account/AccessDenied", list.Headers.Location!.ToString());

            var create = await paClient.PostAsync("/Tenants/Create", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Name"] = "Stale PA Agency", ["Slug"] = slug, ["CurrencyCode"] = "BDT", ["TimeZoneId"] = "Asia/Dhaka",
                ["DefaultTaxRatePercent"] = "0", ["RenewalReminderDays"] = "30,15,7,0", ["__RequestVerificationToken"] = tenantsToken
            }));
            Assert.Equal(HttpStatusCode.Redirect, create.StatusCode);
            Assert.Contains("/Account/AccessDenied", create.Headers.Location!.ToString());
            await using (var db = await AdminDbAsync())
            {
                Assert.False(await db.Tenants.AnyAsync(t => t.Slug == slug));
            }

            var toggle = await paClient.PostAsync($"/Tenants/ToggleActive/{_ids.TenantB}", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = tenantsToken
            }));
            Assert.Equal(HttpStatusCode.Redirect, toggle.StatusCode);
            Assert.Contains("/Account/AccessDenied", toggle.Headers.Location!.ToString());
            await using (var db2 = await AdminDbAsync())
            {
                Assert.True((await db2.Tenants.AsNoTracking().FirstAsync(t => t.Id == _ids.TenantB)).IsActive);
            }

            // AgencyOwnerOrAdmin: legitimate own-tenant access retained, cross-tenant write denied.
            var usersPage = await paClient.GetAsync("/UsersAdmin");
            Assert.Equal(HttpStatusCode.OK, usersPage.StatusCode);
            var usersBody = await usersPage.Content.ReadAsStringAsync();
            Assert.Contains("agent-a@test.local", usersBody);
            Assert.DoesNotContain("agent-b@test.local", usersBody);

            var setRole = await paClient.PostAsync("/UsersAdmin/SetRole", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["id"] = _ids.AgentBUserId.ToString(), ["role"] = RoleNames.FinanceOfficer, ["__RequestVerificationToken"] = usersToken
            }));
            Assert.Equal(HttpStatusCode.Redirect, setRole.StatusCode);
            await AssertUserRolesAsync(_ids.AgentBUserId, RoleNames.Agent);

            // FinanceAccess: retained as AgencyOwner for own tenant; foreign customer rejected, no payment.
            var payment = await paClient.PostAsync("/Payments/Create", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["CustomerId"] = _ids.CustomerBId.ToString(), ["PolicyId"] = _ids.PolicyBId.ToString(),
                ["Amount"] = "1000", ["CurrencyCode"] = "BDT", ["Method"] = "BankTransfer",
                ["PaymentDate"] = DateTime.UtcNow.ToString("yyyy-MM-dd"), ["IdempotencyKey"] = "stale-pa-pay-1",
                ["__RequestVerificationToken"] = paymentsToken
            }));
            Assert.Equal(HttpStatusCode.OK, payment.StatusCode);
            await using (var db3 = await AdminDbAsync())
            {
                Assert.False(await db3.Payments.AnyAsync(p => p.Reference == null && p.TenantId == _ids.TenantB && p.Amount == 1000m && p.IdempotencyKey == "stale-pa-pay-1"));
                Assert.Equal(0, await db3.Payments.CountAsync(p => p.TenantId == _ids.TenantB));
            }

            // ClaimsAccess: foreign claim detail is not accessible.
            var claimPage = await paClient.GetAsync($"/Claims/Details/{foreignClaimId}");
            Assert.Equal(HttpStatusCode.Redirect, claimPage.StatusCode);
            Assert.Contains("/Claims", claimPage.Headers.Location!.ToString());

            // ReportsAccess: retained as AgencyOwner but strictly tenant-scoped data.
            var reports = await paClient.GetAsync("/Reports/PremiumProduction");
            Assert.Equal(HttpStatusCode.OK, reports.StatusCode);
            Assert.DoesNotContain("PO-TB-001", await reports.Content.ReadAsStringAsync());
        }
        finally { await RestorePlatformAdminAsync(); }
    }

    [Fact]
    public async Task AgencyAdministrator_CannotAccessTenants()
    {
        var admin = await HttpTestHelpers.LoginAsync(_factory, "admin-a@test.local", "Test123!");
        var response = await admin.GetAsync("/Tenants");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/Account/AccessDenied", response.Headers.Location!.ToString());
    }

    private async Task<Guid> CreateDbUserAsync(string email, string role, Guid? tenantId, Guid? customerId)
    {
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true, FullName = email, TenantId = tenantId, CustomerId = customerId, IsActive = true };
        var result = await users.CreateAsync(user, "Test123!");
        Assert.True(result.Succeeded, string.Join(";", result.Errors.Select(e => e.Description)));
        await users.AddToRoleAsync(user, role);
        return user.Id;
    }

    private async Task SwapRoleWithoutStampBumpAsync(Guid userId, string fromRole, string toRole)
    {
        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await users.FindByIdAsync(userId.ToString());
        Assert.NotNull(user);
        await users.RemoveFromRoleAsync(user!, fromRole);
        await users.AddToRoleAsync(user!, toRole);
        // Deliberately no UpdateSecurityStampAsync: simulates a role change whose cookie
        // still carries the old claims (round-8 stale-claim scenario).
    }

    [Fact]
    public async Task PolicyMatrix_ValidAndUnauthorizedUsers()
    {
        var agent = await HttpTestHelpers.LoginAsync(_factory, "agent-a@test.local", "Test123!");
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/Quotations")).StatusCode);   // SalesAccess
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/Claims")).StatusCode);       // ClaimsAccess includes Agent
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/Customers")).StatusCode);   // StaffOnly

        var finance = await HttpTestHelpers.LoginAsync(_factory, "finance-a@test.local", "Test123!");
        Assert.Equal(HttpStatusCode.OK, (await finance.GetAsync("/Payments")).StatusCode);   // FinanceAccess
        Assert.Equal(HttpStatusCode.OK, (await finance.GetAsync("/Reports")).StatusCode);   // ReportsAccess
        var financeSales = await finance.GetAsync("/Quotations");                            // not SalesAccess
        Assert.Equal(HttpStatusCode.Redirect, financeSales.StatusCode);
        Assert.Contains("/Account/AccessDenied", financeSales.Headers.Location!.ToString());
        var financeClaims = await finance.GetAsync("/Claims");                              // not ClaimsAccess
        Assert.Equal(HttpStatusCode.Redirect, financeClaims.StatusCode);
        Assert.Contains("/Account/AccessDenied", financeClaims.Headers.Location!.ToString());

        var claims = await HttpTestHelpers.LoginAsync(_factory, "claims-a@test.local", "Test123!");
        Assert.Equal(HttpStatusCode.OK, (await claims.GetAsync("/Claims")).StatusCode);
        var claimsPayments = await claims.GetAsync("/Payments");                            // not FinanceAccess
        Assert.Equal(HttpStatusCode.Redirect, claimsPayments.StatusCode);
        Assert.Contains("/Account/AccessDenied", claimsPayments.Headers.Location!.ToString());
        var claimsReports = await claims.GetAsync("/Reports");                              // not ReportsAccess
        Assert.Equal(HttpStatusCode.Redirect, claimsReports.StatusCode);
        Assert.Contains("/Account/AccessDenied", claimsReports.Headers.Location!.ToString());

        var agentReports = await agent.GetAsync("/Reports");                                // not ReportsAccess
        Assert.Equal(HttpStatusCode.Redirect, agentReports.StatusCode);
        Assert.Contains("/Account/AccessDenied", agentReports.Headers.Location!.ToString());

        var customer = await HttpTestHelpers.LoginAsync(_factory, "customer-a@test.local", "Test123!");
        Assert.Equal(HttpStatusCode.OK, (await customer.GetAsync("/Portal")).StatusCode);   // CustomerOnly
    }

    [Fact]
    public async Task DemotedFinanceOfficer_StaleSession_FinancialPostDeniedNoMutation()
    {
        var userId = await CreateDbUserAsync("finance2@test.local", RoleNames.FinanceOfficer, _ids.TenantA, null);
        var client = await HttpTestHelpers.LoginAsync(_factory, "finance2@test.local", "Test123!");
        var token = await HttpTestHelpers.AntiforgeryTokenAsync(client, "/Payments/Create");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/Payments")).StatusCode);

        await SwapRoleWithoutStampBumpAsync(userId, RoleNames.FinanceOfficer, RoleNames.Agent);

        var attempt = await client.PostAsync("/Payments/Create", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["CustomerId"] = _ids.CustomerAId.ToString(), ["PolicyId"] = _ids.PolicyAId.ToString(),
            ["Amount"] = "1000", ["CurrencyCode"] = "BDT", ["Method"] = "BankTransfer",
            ["Reference"] = "STALE-FIN-1", ["PaymentDate"] = DateTime.UtcNow.ToString("yyyy-MM-dd"),
            ["IdempotencyKey"] = "stale-fin-1", ["__RequestVerificationToken"] = token
        }));
        Assert.Equal(HttpStatusCode.Redirect, attempt.StatusCode);
        Assert.Contains("/Account/AccessDenied", attempt.Headers.Location!.ToString());
        await using var db = await AdminDbAsync();
        Assert.Equal(0, await db.Payments.CountAsync(p => p.Reference == "STALE-FIN-1"));
        Assert.Equal(0, await db.LedgerEntries.CountAsync(l => (l.Description ?? "").Contains("STALE-FIN-1")));
    }

    [Fact]
    public async Task DemotedCustomer_StaleSession_PortalDenied()
    {
        var userId = await CreateDbUserAsync("portal-demote@test.local", RoleNames.Customer, _ids.TenantA, _ids.CustomerA2Id);
        var client = await HttpTestHelpers.LoginAsync(_factory, "portal-demote@test.local", "Test123!");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/Portal")).StatusCode);
        try
        {
            await SwapRoleWithoutStampBumpAsync(userId, RoleNames.Customer, RoleNames.Agent);
            var portal = await client.GetAsync("/Portal");
            Assert.Equal(HttpStatusCode.Redirect, portal.StatusCode);
            Assert.Contains("/Account/AccessDenied", portal.Headers.Location!.ToString());
        }
        finally
        {
            await SwapRoleWithoutStampBumpAsync(userId, RoleNames.Agent, RoleNames.Customer);
        }
    }

    [Fact]
    public async Task LockedAgent_SalesAccessDenied()
    {
        var userId = await CreateDbUserAsync("locked-agent@test.local", RoleNames.Agent, _ids.TenantA, null);
        var client = await HttpTestHelpers.LoginAsync(_factory, "locked-agent@test.local", "Test123!");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/Quotations")).StatusCode);
        await using (var db = await AdminDbAsync())
        {
            var user = await db.Users.FirstAsync(u => u.Id == userId);
            user.LockoutEnd = DateTimeOffset.UtcNow.AddHours(1);
            await db.SaveChangesAsync();
        }
        var denied = await client.GetAsync("/Quotations");
        Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
        Assert.Contains("/Account/AccessDenied", denied.Headers.Location!.ToString());
    }

    [Fact]
    public async Task DemotedFinanceOfficer_StaleSession_CannotCreateAgreement()
    {
        var userId = await CreateDbUserAsync("finance-agree@test.local", RoleNames.FinanceOfficer, _ids.TenantA, null);
        var client = await HttpTestHelpers.LoginAsync(_factory, "finance-agree@test.local", "Test123!");
        var token = await HttpTestHelpers.AntiforgeryTokenAsync(client, "/Commissions/Agreements");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/Commissions/Agreements")).StatusCode);

        await SwapRoleWithoutStampBumpAsync(userId, RoleNames.FinanceOfficer, RoleNames.Agent);

        var attempt = await client.PostAsync("/Commissions/CreateAgreement", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["carrierId"] = _ids.CarrierAId.ToString(), ["type"] = "Percentage", ["percent"] = "13.33",
            ["fixedAmount"] = "0", ["currencyCode"] = "BDT", ["__RequestVerificationToken"] = token
        }));
        Assert.Equal(HttpStatusCode.Redirect, attempt.StatusCode);
        Assert.Contains("/Account/AccessDenied", attempt.Headers.Location!.ToString());
        await using var db = await AdminDbAsync();
        Assert.False(await db.CommissionAgreements.AnyAsync(a => a.CarrierId == _ids.CarrierAId && a.Percent == 13.33m));
    }

    [Fact]
    public async Task PolicyMatrix_RemainingGaps()
    {
        // CustomerOnly: staff user denied portal.
        var agent = await HttpTestHelpers.LoginAsync(_factory, "agent-a@test.local", "Test123!");
        var agentPortal = await agent.GetAsync("/Portal");
        Assert.Equal(HttpStatusCode.Redirect, agentPortal.StatusCode);
        Assert.Contains("/Account/AccessDenied", agentPortal.Headers.Location!.ToString());

        // StaffOnly: finance user demoted to Customer in DB (no stamp bump) loses staff pages.
        var financeUserId = await CreateDbUserAsync("finance-staff@test.local", RoleNames.FinanceOfficer, _ids.TenantA, null);
        var financeClient = await HttpTestHelpers.LoginAsync(_factory, "finance-staff@test.local", "Test123!");
        Assert.Equal(HttpStatusCode.OK, (await financeClient.GetAsync("/Customers")).StatusCode);
        await SwapRoleWithoutStampBumpAsync(financeUserId, RoleNames.FinanceOfficer, RoleNames.Customer);
        var demotedStaff = await financeClient.GetAsync("/Customers");
        Assert.Equal(HttpStatusCode.Redirect, demotedStaff.StatusCode);
        Assert.Contains("/Account/AccessDenied", demotedStaff.Headers.Location!.ToString());

        // CustomerOnly inactivity: deactivated customer session denied everywhere.
        var customerId = await CreateDbUserAsync("inactive-customer@test.local", RoleNames.Customer, _ids.TenantA, _ids.CustomerA2Id);
        var customerClient = await HttpTestHelpers.LoginAsync(_factory, "inactive-customer@test.local", "Test123!");
        Assert.Equal(HttpStatusCode.OK, (await customerClient.GetAsync("/Portal")).StatusCode);
        await using (var db = await AdminDbAsync())
        {
            var user = await db.Users.FirstAsync(u => u.Id == customerId);
            user.IsActive = false;
            await db.SaveChangesAsync();
        }
        var inactivePortal = await customerClient.GetAsync("/Portal");
        Assert.Equal(HttpStatusCode.Redirect, inactivePortal.StatusCode);
        var loc = inactivePortal.Headers.Location!.ToString();
        Assert.True(loc.Contains("/Account/Login") || loc.Contains("/Account/AccessDenied"), loc);
    }

    private (IServiceProvider Provider, ITenantContext Tenant) ActorScope(Guid userId, bool isCustomer = false, Guid? customerId = null)
    {
        var scope = _factory.Services.CreateScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenant.Set(_ids.TenantA, userId, "direct-service", isCustomer: isCustomer, customerId: customerId);
        return (scope.ServiceProvider, tenant);
    }

    [Fact]
    public async Task CustomerActor_CannotTransitionClaimDirectService()
    {
        var (provider, _) = ActorScope(_ids.CustomerAUserId, isCustomer: true, customerId: _ids.CustomerAId);
        var claims = provider.GetRequiredService<ClaimService>();
        var ex = await Assert.ThrowsAsync<BusinessException>(() =>
            claims.TransitionAsync(_ids.ClaimAId, ClaimStatus.SubmittedToInsurer, "DIRECT-1", null, null, "customer attempt", null));
        Assert.Contains("no longer authorized", ex.Message);
        await using var db = await AdminDbAsync();
        Assert.Equal(ClaimStatus.Reported, (await db.Claims.AsNoTracking().FirstAsync(c => c.Id == _ids.ClaimAId)).Status);
        Assert.Equal(0, await db.ClaimHistories.CountAsync(h => h.ClaimId == _ids.ClaimAId));
    }

    [Fact]
    public async Task ForeignTenantFinanceActor_PaymentRejectedNoMutation()
    {
        var (provider, _) = ActorScope(_ids.FinanceBUserId);
        var payments = provider.GetRequiredService<PaymentService>();
        var before = 0;
        await using (var db = await AdminDbAsync()) before = await db.Payments.CountAsync(p => p.TenantId == _ids.TenantA);
        var ex = await Assert.ThrowsAsync<BusinessException>(() => payments.RecordAsync(new PaymentRecordInput(
            _ids.CustomerAId, _ids.PolicyAId, 1000m, "BDT", PaymentMethod.BankTransfer, "FOREIGN-ACTOR-1", DateTime.UtcNow, null, Guid.NewGuid().ToString("N"))));
        Assert.Contains("does not belong to the active agency", ex.Message);
        await using var assertDb = await AdminDbAsync();
        Assert.Equal(before, await assertDb.Payments.CountAsync(p => p.TenantId == _ids.TenantA));
    }

    [Fact]
    public async Task ProposalLifecycle_DuplicateCreationAndUnapprovedIssuanceRejected()
    {
        var (provider, _) = ActorScope(_ids.AgentAUserId);
        var quotations = provider.GetRequiredService<QuotationService>();
        var proposals = provider.GetRequiredService<ProposalPolicyService>();

        var quotation = await quotations.CreateAsync(new QuotationCreate(
            _ids.CustomerAId, _ids.ProductAId, BusinessLine.Motor, 1800000m, "BDT", "direct service lifecycle", DateTime.UtcNow.AddDays(7), 14));
        var option = await quotations.AddManualOptionAsync(quotation.Id, new OptionManualInput(
            _ids.CarrierAId, "DIRECT-QUOTE-1", 10000m, 0m, 500m, 0m, 1000m, 1800000m, "cover", "excl", DateTime.UtcNow.AddDays(14)));
        await quotations.MarkPresentedAsync(quotation.Id);
        await quotations.AcceptAsync(quotation.Id, option.Id, "accepted");

        var proposal = await proposals.CreateFromQuotationAsync(quotation.Id, "checklist");
        // Second creation from the same quotation must fail (status Converted + DB unique index).
        await Assert.ThrowsAsync<BusinessException>(() => proposals.CreateFromQuotationAsync(quotation.Id, "again"));

        // Issuance without carrier approval must fail and create nothing.
        await Assert.ThrowsAsync<BusinessException>(() =>
            proposals.IssuePolicyAsync(proposal.Id, "DIRECT-POL-1", DateTime.UtcNow, 12));

        await using var db = await AdminDbAsync();
        Assert.Equal(1, await db.Proposals.CountAsync(p => p.QuotationId == quotation.Id));
        Assert.Equal(0, await db.Policies.CountAsync(p => p.ProposalId == proposal.Id));
    }

    [Fact]
    public async Task FinanceGuard_TenantOwnershipMatrix()
    {
        await using var db = await AdminDbAsync();
        System.Security.Claims.ClaimsPrincipal Principal(Guid userId) =>
            new(new System.Security.Claims.ClaimsIdentity(
                new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, userId.ToString()) }, "test"));

        // Valid finance user in the correct tenant.
        Assert.True(await FinanceActorGuard.IsCurrentlyAuthorizedAsync(db, Principal(_ids.FinanceAUserId), _ids.TenantA, default));
        // Same actor against a foreign tenant context: rejected.
        Assert.False(await FinanceActorGuard.IsCurrentlyAuthorizedAsync(db, Principal(_ids.FinanceAUserId), _ids.TenantB, default));
        // Finance user of tenant B against tenant A context: rejected.
        Assert.False(await FinanceActorGuard.IsCurrentlyAuthorizedAsync(db, Principal(_ids.FinanceBUserId), _ids.TenantA, default));
        // Platform administrator exempt from tenant match (current DB role).
        Assert.True(await FinanceActorGuard.IsCurrentlyAuthorizedAsync(db, Principal(_ids.PlatformAdminUserId), _ids.TenantA, default));
        // Unknown user id fails closed.
        Assert.False(await FinanceActorGuard.IsCurrentlyAuthorizedAsync(db, Principal(Guid.NewGuid()), _ids.TenantA, default));
        // Demoted finance user (stale claim says FinanceOfficer, DB says Agent): rejected.
        var demotedId = await CreateDbUserAsync("guard-demoted@test.local", RoleNames.FinanceOfficer, _ids.TenantA, null);
        await SwapRoleWithoutStampBumpAsync(demotedId, RoleNames.FinanceOfficer, RoleNames.Agent);
        Assert.False(await FinanceActorGuard.IsCurrentlyAuthorizedAsync(db, Principal(demotedId), _ids.TenantA, default));
        // Deactivated and locked finance users: rejected.
        var inactiveId = await CreateDbUserAsync("guard-inactive@test.local", RoleNames.FinanceOfficer, _ids.TenantA, null);
        var lockedId = await CreateDbUserAsync("guard-locked@test.local", RoleNames.FinanceOfficer, _ids.TenantA, null);
        await using (var mutDb = await AdminDbAsync())
        {
            var inactive = await mutDb.Users.FirstAsync(u => u.Id == inactiveId);
            inactive.IsActive = false;
            var locked = await mutDb.Users.FirstAsync(u => u.Id == lockedId);
            locked.LockoutEnd = DateTimeOffset.UtcNow.AddHours(1);
            await mutDb.SaveChangesAsync();
        }
        Assert.False(await FinanceActorGuard.IsCurrentlyAuthorizedAsync(db, Principal(inactiveId), _ids.TenantA, default));
        Assert.False(await FinanceActorGuard.IsCurrentlyAuthorizedAsync(db, Principal(lockedId), _ids.TenantA, default));
    }

    [Fact]
    public async Task CatalogService_DirectAuthorizationEnforced()
    {
        // Authorized staff (agent) can create carrier + product through the service directly.
        var (provider, _) = ActorScope(_ids.AgentAUserId);
        var catalog = provider.GetRequiredService<CatalogService>();
        var carrier = await catalog.CreateCarrierAsync(new CarrierUpsert(
            "Direct Carrier " + Guid.NewGuid().ToString("N")[..6], "DIR" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant(),
            null, null, null, null, CarrierStatus.Active, "Motor", null));
        var product = await catalog.CreateProductAsync(new ProductUpsert(
            carrier.Id, "Direct Product", BusinessLine.Motor, null, null, null, null,
            1000000m, 100000m, 5000000m, 5000m, 10m, 1m, 250m, 15m, true));
        Assert.Equal(_ids.TenantA, carrier.TenantId);
        Assert.Equal(_ids.TenantA, product.TenantId);

        // Demoted actor (DB role now Customer, stale claims irrelevant at the service layer).
        var demotedId = await CreateDbUserAsync("catalog-demoted@test.local", RoleNames.Agent, _ids.TenantA, null);
        await SwapRoleWithoutStampBumpAsync(demotedId, RoleNames.Agent, RoleNames.Customer);
        var (demotedProvider, _) = ActorScope(demotedId);
        var demotedCatalog = demotedProvider.GetRequiredService<CatalogService>();
        var carrierName = "Demoted Carrier " + Guid.NewGuid().ToString("N")[..6];
        var demoteEx = await Assert.ThrowsAsync<BusinessException>(() => demotedCatalog.CreateCarrierAsync(new CarrierUpsert(
            carrierName, "DEM" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant(), null, null, null, null, CarrierStatus.Active, null, null)));
        Assert.Contains("no longer authorized", demoteEx.Message);
        await using (var db = await AdminDbAsync())
        {
            Assert.False(await db.Carriers.AnyAsync(c => c.Name == carrierName));
        }

        // Foreign-tenant actor (tenant B finance user operating in tenant A context).
        var (foreignProvider, _) = ActorScope(_ids.FinanceBUserId);
        var foreignCatalog = foreignProvider.GetRequiredService<CatalogService>();
        var foreignEx = await Assert.ThrowsAsync<BusinessException>(() => foreignCatalog.CreateProductAsync(new ProductUpsert(
            carrier.Id, "Foreign Product", BusinessLine.Motor, null, null, null, null,
            1000000m, 100000m, 5000000m, 5000m, 10m, 1m, 250m, 15m, true)));
        Assert.Contains("does not belong to the active agency", foreignEx.Message);

        // Cross-tenant carrier reference rejected (carrier lookup is tenant-scoped).
        Guid foreignCarrierId;
        await using (var db = await AdminDbAsync())
        {
            foreignCarrierId = (await db.Carriers.AsNoTracking().FirstAsync(c => c.TenantId == _ids.TenantB)).Id;
        }
        var crossEx = await Assert.ThrowsAsync<BusinessException>(() => catalog.CreateProductAsync(new ProductUpsert(
            foreignCarrierId, "Cross Product", BusinessLine.Motor, null, null, null, null,
            1000000m, 100000m, 5000000m, 5000m, 10m, 1m, 250m, 15m, true)));
        Assert.Contains("not found", crossEx.Message.ToLowerInvariant());
        await using var assertDb = await AdminDbAsync();
        Assert.False(await assertDb.Products.AnyAsync(p => p.Name == "Cross Product" || p.Name == "Foreign Product"));

        // Update path: moving an own-tenant product to a foreign carrier is likewise rejected
        // (tenant-filtered carrier lookup), leaving the product unchanged.
        var originalCarrierId = carrier.Id;
        var updateEx = await Assert.ThrowsAsync<BusinessException>(() => catalog.UpdateProductAsync(product.Id, new ProductUpsert(
            foreignCarrierId, "Direct Product", BusinessLine.Motor, null, null, null, null,
            1000000m, 100000m, 5000000m, 5000m, 10m, 1m, 250m, 15m, true)));
        Assert.Contains("not found", updateEx.Message.ToLowerInvariant());
        await using var assertDb2 = await AdminDbAsync();
        Assert.Equal(originalCarrierId, (await assertDb2.Products.AsNoTracking().FirstAsync(p => p.Id == product.Id)).CarrierId);
    }

    [Fact]
    public void IssuanceUniqueViolationClassifier_OnlyExpectedConstraintMatches()
    {
        const string constraint = "IX_Policies_TenantId_ProposalId";
        Assert.True(ProposalPolicyService.IsExpectedUniqueViolation("PostgresException", "23505", constraint, constraint));
        Assert.False(ProposalPolicyService.IsExpectedUniqueViolation("PostgresException", "23503", constraint, constraint)); // FK violation
        Assert.False(ProposalPolicyService.IsExpectedUniqueViolation("PostgresException", "23505", "IX_Other", constraint));
        Assert.False(ProposalPolicyService.IsExpectedUniqueViolation("SqliteException", "23505", constraint, constraint));
        Assert.False(ProposalPolicyService.IsExpectedUniqueViolation(null, null, null, constraint));
        Assert.False(ProposalPolicyService.IsExpectedUniqueViolation("PostgresException", "08006", constraint, constraint)); // connection failure
    }

    [Fact]
    public async Task ProductionProvisioning_OneTimeOnlyAndNoDefaultPassword()
    {
        using var factory = new BrokerDeskTestFactory();
        var seeded = await TestSeed.SeedAsync(factory.Services, includePlatformAdmin: false);

        await using var scope = factory.Services.CreateAsyncScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenant.Set(null, null, "provision-cli", isPlatformAdmin: true);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();

        // Weak password is rejected by Identity policy; no account created.
        var weak = await ProvisioningService.ProvisionPlatformAdminAsync(db, users, roles, "pa@test.local", "weak", "PA");
        Assert.False(weak.Success);
        Assert.False(await db.Users.AsNoTracking().AnyAsync(u => u.Email == "pa@test.local"));

        // Proper provisioning succeeds exactly once.
        var ok = await ProvisioningService.ProvisionPlatformAdminAsync(db, users, roles, "pa@test.local", "Provision123!", "Platform Admin");
        Assert.True(ok.Success, ok.Error);
        var created = await db.Users.AsNoTracking().FirstAsync(u => u.Id == ok.UserId);
        Assert.Null(created.TenantId);
        Assert.Equal(new[] { RoleNames.PlatformAdministrator }, (await users.GetRolesAsync(created)).ToArray());

        var second = await ProvisioningService.ProvisionPlatformAdminAsync(db, users, roles, "pa2@test.local", "Provision123!", "Second");
        Assert.False(second.Success);
        Assert.Contains("already exists", second.Error!);
        Assert.False(await db.Users.AsNoTracking().AnyAsync(u => u.Email == "pa2@test.local"));

        // The provisioned platform administrator functions through HTTP and can create an agency owner legitimately.
        var paClient = await HttpTestHelpers.LoginAsync(factory, "pa@test.local", "Provision123!");
        Assert.NotNull(seeded);
        var createOwner = await HttpTestHelpers.PostFormAsync(paClient, "/UsersAdmin/Create", new Dictionary<string, string>
        {
            ["Email"] = "pa-created-owner@test.local", ["FullName"] = "PA Created", ["Role"] = RoleNames.AgencyOwner,
            ["Password"] = "Test123!", ["TenantId"] = seeded.TenantA.ToString()
        });
        Assert.Equal(HttpStatusCode.Redirect, createOwner.StatusCode);
        var paCreated = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email == "pa-created-owner@test.local");
        Assert.NotNull(paCreated);
    }

    [Fact]
    public async Task ForgotPassword_TenantUser_QueuesResetNotificationWithout500()
    {
        // Round-26 regression: anonymous password-reset queuing threw
        // "Cannot create a tenant record without an agency context" (500) because no tenant
        // context was established before the notification write.
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        var response = await HttpTestHelpers.PostFormAsync(client, "/Account/ForgotPassword", new Dictionary<string, string>
        {
            ["Email"] = "owner-a@test.local"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("password reset link has been queued", body);
        await using var db = await AdminDbAsync();
        var note = await db.Notifications.AsNoTracking()
            .Where(n => n.RecipientEmail == "owner-a@test.local" && n.Subject.Contains("password"))
            .OrderByDescending(n => n.CreatedAtUtc).FirstOrDefaultAsync();
        Assert.NotNull(note);
        Assert.Equal(_ids.TenantA, note!.TenantId);
        Assert.Contains("/Account/ResetPassword", note.Body);
    }

    [Fact]
    public async Task ForgotPassword_PlatformAdmin_QueuesResetNotificationWithout500()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        var response = await HttpTestHelpers.PostFormAsync(client, "/Account/ForgotPassword", new Dictionary<string, string>
        {
            ["Email"] = "platform-admin@test.local"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = await AdminDbAsync();
        Assert.True(await db.Notifications.AsNoTracking()
            .AnyAsync(n => n.RecipientEmail == "platform-admin@test.local" && n.Subject.Contains("password")));
    }

    [Fact]
    public async Task ForgotPassword_UnknownEmail_SameConfirmationAndNoNotification()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        var before = await (await AdminDbAsync()).Notifications.CountAsync(n => n.Subject.Contains("password"));
        var response = await HttpTestHelpers.PostFormAsync(client, "/Account/ForgotPassword", new Dictionary<string, string>
        {
            ["Email"] = "definitely-not-registered@nowhere.local"
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("password reset link has been queued", body); // anti-enumeration: unchanged
        var after = await (await AdminDbAsync()).Notifications.CountAsync(n => n.Subject.Contains("password"));
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task PasswordReset_EndToEnd_NewPasswordWorksOldRejected()
    {
        // Full credential-rotation round-trip (Round 26): queue -> token from the notification
        // -> reset POST -> sign-in with the new password; old password rejected.
        var email = $"reset-e2e-{Guid.NewGuid():N}"[..26] + "@test.local";
        using (var scope = _factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser
            {
                UserName = email, Email = email, EmailConfirmed = true, FullName = "Reset E2E",
                TenantId = _ids.TenantA, IsActive = true
            };
            Assert.True((await users.CreateAsync(user, "Start123!")).Succeeded);
        }

        var anon = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        var forgot = await HttpTestHelpers.PostFormAsync(anon, "/Account/ForgotPassword",
            new Dictionary<string, string> { ["Email"] = email });
        Assert.Equal(HttpStatusCode.OK, forgot.StatusCode);

        await using var db = await AdminDbAsync();
        var note = await db.Notifications.AsNoTracking()
            .Where(n => n.RecipientEmail == email && n.Subject.Contains("password"))
            .OrderByDescending(n => n.CreatedAtUtc).FirstAsync();
        var tokenRaw = note.Body[(note.Body.IndexOf("token=", StringComparison.Ordinal) + 6)..].Trim();
        var token = Uri.UnescapeDataString(tokenRaw.Split([' ', '\n', '\r'])[0]);

        var reset = await HttpTestHelpers.PostFormAsync(anon, "/Account/ResetPassword", new Dictionary<string, string>
        {
            ["Email"] = email, ["Token"] = token, ["NewPassword"] = "Rotated123!"
        });
        Assert.Equal(HttpStatusCode.Redirect, reset.StatusCode);
        Assert.Contains("/Account/Login", reset.Headers.Location?.ToString() ?? "");

        var loginNew = await HttpTestHelpers.PostFormAsync(
            _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true }),
            "/Account/Login", new Dictionary<string, string>
            { ["Email"] = email, ["Password"] = "Rotated123!", ["RememberMe"] = "false" });
        Assert.Equal(HttpStatusCode.Redirect, loginNew.StatusCode);
        Assert.DoesNotContain("/Account/Login", loginNew.Headers.Location?.ToString() ?? "/Account/Login");

        var loginOld = await HttpTestHelpers.PostFormAsync(
            _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true }),
            "/Account/Login", new Dictionary<string, string>
            { ["Email"] = email, ["Password"] = "Start123!", ["RememberMe"] = "false" });
        Assert.Equal(HttpStatusCode.OK, loginOld.StatusCode); // back to login form with error
    }

    [Fact]
    public async Task TenantsToggleActive_Get_DoesNotMutate()
    {
        // Round-33: ToggleActive had no [HttpPost] restriction, so a plain GET (e.g. a link a
        // platform admin is tricked into following) deactivated/reactivated an agency.
        var client = await HttpTestHelpers.LoginAsync(_factory, "platform-admin@test.local", "Test123!");
        await using var db = await AdminDbAsync();
        var before = (await db.Tenants.AsNoTracking().FirstAsync(t => t.Id == _ids.TenantA)).IsActive;
        var response = await client.GetAsync($"/Tenants/ToggleActive/{_ids.TenantA}");
        // No GET action exists after the fix (404 from routing; 405 acceptable too) — crucially
        // the mutating action must not execute (asserted via IsActive below).
        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed,
            $"expected 404/405, got {(int)response.StatusCode}");
        var after = (await db.Tenants.AsNoTracking().FirstAsync(t => t.Id == _ids.TenantA)).IsActive;
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task CarriersCreate_Get_DoesNotCreateCarrier()
    {
        // Round-33: the Carrier POST overload lacked [HttpPost], so a GET with query-string
        // model binding could create a carrier without any antiforgery token.
        var client = await HttpTestHelpers.LoginAsync(_factory, "agent-a@test.local", "Test123!");
        var code = "GETPWN" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();
        var response = await client.GetAsync($"/Carriers/Create?Name=GetPwned&Code={code}&Status=Active");
        // GET must land on the parameterless form action (200) — never the mutating overload
        // (which pre-fix executed and produced a 500/creation attempt). The no-carrier assert
        // below is the security-critical one.
        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.MethodNotAllowed,
            $"expected 200 (form) or 405, got {(int)response.StatusCode}");
        await using var db = await AdminDbAsync();
        Assert.False(await db.Carriers.AsNoTracking().AnyAsync(c => c.Code == code));
    }
}
