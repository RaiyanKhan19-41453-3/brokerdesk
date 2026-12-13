using System.Net;
using System.Text.RegularExpressions;
using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BrokerDesk.IntegrationTests;

public sealed class FakeEmailSender : IEmailSender
{
    public List<(string To, string Subject)> Sent { get; } = new();
    public Task SendAsync(string toEmail, string subject, string body, CancellationToken cancellationToken = default)
    {
        Sent.Add((toEmail, subject));
        return Task.CompletedTask;
    }
}

public sealed class BrokerDeskTestFactory : WebApplicationFactory<Program>, IDisposable
{
    private readonly SqliteConnection? _connection;
    public string? PostgresConnectionString { get; }
    public string DocsPath { get; } = Path.Combine(Path.GetTempPath(), "brokerdesk-tests-" + Guid.NewGuid().ToString("N"));
    public FakeEmailSender FakeEmail { get; } = new();

    public BrokerDeskTestFactory() : this(null) { }

    internal BrokerDeskTestFactory(string? postgresConnectionString)
    {
        PostgresConnectionString = postgresConnectionString;
        if (postgresConnectionString is null)
        {
            _connection = new SqliteConnection($"Data Source=file:brokerdesk-test-{Guid.NewGuid():N}?mode=memory&cache=shared");
            _connection.Open();
        }
        Directory.CreateDirectory(DocsPath);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = "Data Source=unused.db",
            ["Seed:DemoData"] = "false",
            ["BackgroundJobs:Enabled"] = "false",
            ["DocumentStorage:RootPath"] = DocsPath,
            ["RateLimiting:AuthPermitLimit"] = "100000",
            ["Smtp:Host"] = "localhost",
            ["Smtp:Port"] = "1025"
        }));
        builder.ConfigureServices(services =>
        {
            var dbDescriptors = services.Where(d =>
                d.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                d.ServiceType == typeof(AppDbContext) ||
                d.ServiceType == typeof(IEmailSender) ||
                (d.ServiceType.FullName?.Contains("IDbContextOptionsConfiguration") ?? false) ||
                (d.ImplementationType?.FullName?.Contains("Npgsql") ?? false) ||
                (d.ServiceType.FullName?.Contains("Npgsql") ?? false)).ToList();
            foreach (var d in dbDescriptors) services.Remove(d);

            if (PostgresConnectionString is not null)
                services.AddDbContext<AppDbContext>(options => options.UseNpgsql(PostgresConnectionString));
            else
                services.AddDbContext<AppDbContext>(options => options.UseSqlite(_connection!));
            services.AddScoped<IApplicationDbContext>(sp => sp.GetRequiredService<AppDbContext>());
            services.AddSingleton<IEmailSender>(FakeEmail);
        });
    }

    public new void Dispose()
    {
        base.Dispose();
        _connection?.Dispose();
        try { Directory.Delete(DocsPath, true); } catch { /* best effort */ }
        GC.SuppressFinalize(this);
    }
}

public sealed class SeededIds
{
    public Guid TenantA { get; set; }
    public Guid TenantB { get; set; }
    public Guid AgentAUserId { get; set; }
    public Guid FinanceAUserId { get; set; }
    public Guid ClaimsAUserId { get; set; }
    public Guid FinanceBUserId { get; set; }
    public Guid AgentBUserId { get; set; }
    public Guid AdminAUserId { get; set; }
    public Guid OwnerBUserId { get; set; }
    public Guid VictimUserId { get; set; }
    public Guid DemoteAdminUserId { get; set; }
    public Guid CustomerAUserId { get; set; }
    public Guid CustomerA2UserId { get; set; }
    public Guid ClaimAId { get; set; }
    public Guid ClaimA2Id { get; set; }
    public Guid OwnerAUserId { get; set; }
    public Guid PlatformAdminUserId { get; set; }
    public Guid CustomerAId { get; set; }
    public Guid CustomerA2Id { get; set; }
    public Guid CustomerBId { get; set; }
    public Guid CarrierAId { get; set; }
    public Guid ProductAId { get; set; }
    public Guid PolicyAId { get; set; }
    public Guid PolicyA2Id { get; set; }
    public Guid PolicyBId { get; set; }
    public decimal PolicyAPremium { get; set; }
}

public static class TestSeed
{
    public static async Task<SeededIds> SeedAsync(IServiceProvider services, bool includePlatformAdmin = true)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // Seeding operates as platform context (write-side tenant validation bypass for setup only).
        var seedTenantContext = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        seedTenantContext.Set(null, null, "test-seed", isPlatformAdmin: true);
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        await db.Database.EnsureCreatedAsync();

        foreach (var role in RoleNames.All)
            if (!await roles.RoleExistsAsync(role))
                await roles.CreateAsync(new IdentityRole<Guid> { Name = role });

        var tenantA = new Tenant { Name = "Test Agency A", Slug = "test-a-" + Guid.NewGuid().ToString("N")[..8], CurrencyCode = "BDT", TimeZoneId = "Asia/Dhaka", DefaultTaxRatePercent = 0m };
        var tenantB = new Tenant { Name = "Test Agency B", Slug = "test-b-" + Guid.NewGuid().ToString("N")[..8], CurrencyCode = "BDT", TimeZoneId = "Asia/Dhaka", DefaultTaxRatePercent = 0m };
        db.Tenants.AddRange(tenantA, tenantB);
        await db.SaveChangesAsync();

        async Task<ApplicationUser> MkUser(string email, string name, Guid? tenantId, Guid? customerId, string role)
        {
            var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true, FullName = name, TenantId = tenantId, CustomerId = customerId, IsActive = true };
            var result = await users.CreateAsync(user, "Test123!");
            Assert.True(result.Succeeded, string.Join(";", result.Errors.Select(e => e.Description)));
            await users.AddToRoleAsync(user, role);
            return user;
        }

        var platformAdmin = includePlatformAdmin
            ? await MkUser("platform-admin@test.local", "Test Platform Admin", null, null, RoleNames.PlatformAdministrator)
            : null;
        var agentA = await MkUser("agent-a@test.local", "Test Agent A", tenantA.Id, null, RoleNames.Agent);
        var financeA = await MkUser("finance-a@test.local", "Test Finance A", tenantA.Id, null, RoleNames.FinanceOfficer);
        var claimsA = await MkUser("claims-a@test.local", "Test Claims A", tenantA.Id, null, RoleNames.ClaimsOfficer);
        var ownerA = await MkUser("owner-a@test.local", "Test Owner A", tenantA.Id, null, RoleNames.AgencyOwner);
        var adminA = await MkUser("admin-a@test.local", "Test Admin A", tenantA.Id, null, RoleNames.AgencyAdministrator);
        var victim = await MkUser("victim@test.local", "Test Victim", tenantA.Id, null, RoleNames.Agent);
        var demoteAdmin = await MkUser("demote-a@test.local", "Test Demote Admin", tenantA.Id, null, RoleNames.AgencyAdministrator);
        var agentB = await MkUser("agent-b@test.local", "Test Agent B", tenantB.Id, null, RoleNames.Agent);
        var ownerB = await MkUser("owner-b@test.local", "Test Owner B", tenantB.Id, null, RoleNames.AgencyOwner);
        var financeB = await MkUser("finance-b@test.local", "Test Finance B", tenantB.Id, null, RoleNames.FinanceOfficer);

        var customerA = new Customer { TenantId = tenantA.Id, Type = CustomerType.Individual, FirstName = "Alpha", LastName = "Customer", Email = "alpha@test.local", Status = CustomerStatus.Active, AssignedAgentUserId = agentA.Id };
        var customerA2 = new Customer { TenantId = tenantA.Id, Type = CustomerType.Individual, FirstName = "Second", LastName = "Customer", Email = "second@test.local", Status = CustomerStatus.Active, AssignedAgentUserId = agentA.Id };
        var customerB = new Customer { TenantId = tenantB.Id, Type = CustomerType.Individual, FirstName = "Beta", LastName = "Customer", Email = "beta@test.local", Status = CustomerStatus.Active };
        db.Customers.AddRange(customerA, customerA2, customerB);
        await db.SaveChangesAsync();

        var customerAUser = await MkUser("customer-a@test.local", "Alpha Customer", tenantA.Id, customerA.Id, RoleNames.Customer);
        var customerA2User = await MkUser("customer-a2@test.local", "Second Customer", tenantA.Id, customerA2.Id, RoleNames.Customer);
        await MkUser("customer-b@test.local", "Beta Customer", tenantB.Id, customerB.Id, RoleNames.Customer);

        var carrierA = new InsuranceCarrier { TenantId = tenantA.Id, Name = "Test Carrier A (Demo)", Code = "TESTA", Status = CarrierStatus.Active };
        var carrierB = new InsuranceCarrier { TenantId = tenantB.Id, Name = "Test Carrier B (Demo)", Code = "TESTB", Status = CarrierStatus.Active };
        db.Carriers.AddRange(carrierA, carrierB);
        var productA = new InsuranceProduct
        {
            TenantId = tenantA.Id, CarrierId = carrierA.Id, Name = "Test Motor (Demo)", BusinessLine = BusinessLine.Motor, IsActive = true,
            DefaultSumInsured = 1800000m, MinSumInsured = 100000m, MaxSumInsured = 10000000m,
            BasePremiumFlat = 8500m, RatePerThousandOfSumInsured = 14m, DeductiblePercent = 1m, PolicyFee = 500m, DefaultCommissionPercent = 15m
        };
        db.Products.Add(productA);
        db.CommissionAgreements.Add(new CommissionAgreement { TenantId = tenantA.Id, CarrierId = carrierA.Id, Type = CommissionType.Percentage, Percent = 15m, CurrencyCode = "BDT", IsActive = true });
        await db.SaveChangesAsync();

        var breakdown = PremiumCalculator.Calculate(new PremiumInput(1800000m, 8500m, 14m, 0m, 500m, 0m, 1m), "BDT");
        var now = DateTime.UtcNow;
        Policy MkPolicy(Guid tenantId, Customer customer, Guid carrierId, string number, DateTime end)
        {
            return new Policy
            {
                TenantId = tenantId, Number = number, CarrierPolicyNumber = number + "-CARRIER",
                CustomerId = customer.Id, CarrierId = carrierId, ProductId = tenantId == tenantA.Id ? productA.Id : null,
                AgentUserId = agentA.Id, Status = PolicyStatus.Active, SumInsured = 1800000m,
                Premium = breakdown.TotalPremium, CommissionablePremium = breakdown.CommissionablePremium,
                CurrencyCode = "BDT", DeductibleAmount = breakdown.DeductibleAmount,
                StartDateUtc = end.AddYears(-1), EndDateUtc = end, RenewalDateUtc = end
            };
        }
        var policyA = MkPolicy(tenantA.Id, customerA, carrierA.Id, "PO-TA-001", now.AddDays(200));
        var policyA2 = MkPolicy(tenantA.Id, customerA2, carrierA.Id, "PO-TA-002", now.AddDays(200));
        var policyB = MkPolicy(tenantB.Id, customerB, carrierB.Id, "PO-TB-001", now.AddDays(200));
        db.Policies.AddRange(policyA, policyA2, policyB);
        await db.SaveChangesAsync();

        var claimA = new Claim { TenantId = tenantA.Id, Number = "CL-TA-001", PolicyId = policyA.Id, CustomerId = customerA.Id, IncidentDateUtc = now.AddDays(-2), Description = "Seed claim A", EstimatedAmount = 10000m, CurrencyCode = "BDT", Status = ClaimStatus.Reported };
        var claimA2 = new Claim { TenantId = tenantA.Id, Number = "CL-TA-002", PolicyId = policyA2.Id, CustomerId = customerA2.Id, IncidentDateUtc = now.AddDays(-1), Description = "Seed claim A2", EstimatedAmount = 20000m, CurrencyCode = "BDT", Status = ClaimStatus.Reported };
        db.Claims.AddRange(claimA, claimA2);
        await db.SaveChangesAsync();

        return new SeededIds
        {
            TenantA = tenantA.Id, TenantB = tenantB.Id, AgentAUserId = agentA.Id, FinanceAUserId = financeA.Id, ClaimsAUserId = claimsA.Id,
            AgentBUserId = agentB.Id, AdminAUserId = adminA.Id, OwnerBUserId = ownerB.Id,
            VictimUserId = victim.Id, DemoteAdminUserId = demoteAdmin.Id,
            CustomerAUserId = customerAUser.Id, CustomerA2UserId = customerA2User.Id,
            ClaimAId = claimA.Id, ClaimA2Id = claimA2.Id,
            OwnerAUserId = ownerA.Id, FinanceBUserId = financeB.Id, PlatformAdminUserId = platformAdmin?.Id ?? Guid.Empty,
            CustomerAId = customerA.Id, CustomerA2Id = customerA2.Id, CustomerBId = customerB.Id,
            CarrierAId = carrierA.Id, ProductAId = productA.Id,
            PolicyAId = policyA.Id, PolicyA2Id = policyA2.Id, PolicyBId = policyB.Id,
            PolicyAPremium = policyA.Premium
        };
    }
}

public static class HttpTestHelpers
{
    private static readonly Regex TokenRegex = new(@"__RequestVerificationToken""[^>]*value=""([^""]+)""", RegexOptions.Compiled);

    public static async Task<string> AntiforgeryTokenAsync(HttpClient client, string url)
    {
        var html = await client.GetStringAsync(url);
        var match = TokenRegex.Match(html);
        Assert.True(match.Success, $"No antiforgery token found at {url}");
        return match.Groups[1].Value;
    }

    public static async Task<HttpResponseMessage> PostFormAsync(HttpClient client, string url, Dictionary<string, string> fields, string? tokenUrl = null)
    {
        var token = await AntiforgeryTokenAsync(client, tokenUrl ?? url);
        fields["__RequestVerificationToken"] = token;
        return await client.PostAsync(url, new FormUrlEncodedContent(fields));
    }

    public static async Task<HttpClient> LoginAsync(WebApplicationFactory<Program> factory, string email, string password)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        var response = await PostFormAsync(client, "/Account/Login", new Dictionary<string, string>
        {
            ["Email"] = email, ["Password"] = password, ["RememberMe"] = "false"
        });
        Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.OK, $"Login failed for {email}: {(int)response.StatusCode}");
        if (response.StatusCode == HttpStatusCode.Redirect)
        {
            var location = response.Headers.Location?.ToString() ?? string.Empty;
            Assert.False(location.Contains("/Account/Login", StringComparison.OrdinalIgnoreCase),
                $"Login appears to have failed for {email} (redirected back to login).");
        }
        return client;
    }

    public static HttpClient NoRedirectClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
}
