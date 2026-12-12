using System.Net;
using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BrokerDesk.IntegrationTests;

public class IntegrationTests : IClassFixture<BrokerDeskTestFactory>
{
    private readonly BrokerDeskTestFactory _factory;
    private readonly SeededIds _ids;

    private static SeededIds? _seeded;
    private static readonly SemaphoreSlim SeedGate = new(1, 1);

    public IntegrationTests(BrokerDeskTestFactory factory)
    {
        _factory = factory;
        SeedGate.Wait();
        try { _ids = _seeded ??= TestSeed.SeedAsync(factory.Services).GetAwaiter().GetResult(); }
        finally { SeedGate.Release(); }
    }

    [Fact]
    public async Task LoginPage_Renders()
    {
        var client = _factory.CreateClient();
        var html = await client.GetStringAsync("/Account/Login");
        Assert.Contains("Sign in", html);
    }

    [Fact]
    public async Task Unauthenticated_StaffPage_RedirectsToLogin()
    {
        var client = HttpTestHelpers.NoRedirectClient(_factory);
        var response = await client.GetAsync("/Customers");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("/Account/Login", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task Agent_CanSeeOwnTenantCustomers_ButNotOtherTenant()
    {
        var client = await HttpTestHelpers.LoginAsync(_factory, "agent-a@test.local", "Test123!");
        var html = await client.GetStringAsync("/Customers");
        Assert.Contains("Alpha", html);
        Assert.DoesNotContain("Beta", html);
    }

    [Fact]
    public async Task CrossTenant_CustomerDetails_IsDenied()
    {
        var client = await HttpTestHelpers.LoginAsync(_factory, "agent-a@test.local", "Test123!");
        var response = await client.GetAsync($"/Customers/Details/{_ids.CustomerBId}");
        // Controller catches the (filtered-out) not-found and redirects to the index.
        Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.NotFound,
            $"Expected denial, got {(int)response.StatusCode}.");
        if (response.StatusCode == HttpStatusCode.Redirect)
        {
            var followed = await client.GetAsync($"/Customers/Details/{_ids.CustomerBId}");
            Assert.DoesNotContain("beta@test.local", await followed.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task TenantQueryFilter_IsolatesDataAtDbLayer()
    {
        using var scope = _factory.Services.CreateScope();
        var tenantContext = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        tenantContext.Set(_ids.TenantA, null, "test");
        var aCustomers = await db.Customers.AsNoTracking().Select(c => c.Email).ToListAsync();
        Assert.Contains("alpha@test.local", aCustomers);
        Assert.DoesNotContain("beta@test.local", aCustomers);

        tenantContext.Set(_ids.TenantB, null, "test");
        var bCustomers = await db.Customers.AsNoTracking().Select(c => c.Email).ToListAsync();
        Assert.Equal(new[] { "beta@test.local" }, bCustomers);
    }

    [Fact]
    public async Task Customer_CannotAccessStaffPages()
    {
        var client = await HttpTestHelpers.LoginAsync(_factory, "customer-a@test.local", "Test123!");
        var response = await client.GetAsync("/Customers");
        Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Forbidden,
            $"Expected denial, got {(int)response.StatusCode}.");
    }

    [Fact]
    public async Task Customer_Portal_OwnershipIsolation()
    {
        var client = await HttpTestHelpers.LoginAsync(_factory, "customer-a@test.local", "Test123!");

        var own = await client.GetAsync($"/Portal/PolicyDetails/{_ids.PolicyAId}");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);

        // Another customer in the SAME tenant, and a customer in ANOTHER tenant:
        var otherSameTenant = await client.GetAsync($"/Portal/PolicyDetails/{_ids.PolicyA2Id}");
        Assert.Equal(HttpStatusCode.NotFound, otherSameTenant.StatusCode);

        var otherTenant = await client.GetAsync($"/Portal/PolicyDetails/{_ids.PolicyBId}");
        Assert.Equal(HttpStatusCode.NotFound, otherTenant.StatusCode);
    }

    [Fact]
    public async Task Finance_RecordPayment_CreatesLedgerAndCommission()
    {
        var client = await HttpTestHelpers.LoginAsync(_factory, "finance-a@test.local", "Test123!");
        var response = await HttpTestHelpers.PostFormAsync(client, "/Payments/Create", new Dictionary<string, string>
        {
            ["CustomerId"] = _ids.CustomerAId.ToString(),
            ["PolicyId"] = _ids.PolicyAId.ToString(),
            ["Amount"] = _ids.PolicyAPremium.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
            ["CurrencyCode"] = "BDT",
            ["Method"] = "BankTransfer",
            ["Reference"] = "INT-TEST-001",
            ["PaymentDate"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss"),
            ["Notes"] = "integration test"
        });
        Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Created or HttpStatusCode.OK,
            $"Payment failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");

        await using var assertScope = _factory.Services.CreateAsyncScope();
        var db = assertScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenantContext = assertScope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenantContext.Set(_ids.TenantA, null, "assert", isPlatformAdmin: true);

        var payment = await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Reference == "INT-TEST-001");
        Assert.NotNull(payment);
        Assert.Equal(_ids.PolicyAPremium, payment!.Amount);

        var ledger = await db.LedgerEntries.AsNoTracking().Where(l => l.ReferenceId == payment.Id).ToListAsync();
        Assert.Contains(ledger, l => l.Type == LedgerEntryType.PremiumReceipt);

        var commission = await db.CommissionEntries.AsNoTracking().FirstOrDefaultAsync(c => c.PaymentId == payment.Id);
        Assert.NotNull(commission);
        Assert.Equal(15m, commission!.RatePercent);
        Assert.Equal(MoneyRules.Round(_ids.PolicyAPremium * 15m / 100m), commission.Amount);
        Assert.Equal(CommissionStatus.Recognized, commission.Status);
    }

    [Fact]
    public async Task Agent_CannotAccessPayments()
    {
        var client = await HttpTestHelpers.LoginAsync(_factory, "agent-a@test.local", "Test123!");
        var response = await client.GetAsync("/Payments");
        Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Forbidden,
            $"Expected denial, got {(int)response.StatusCode}.");
    }

    [Fact]
    public async Task HealthEndpoint_IsHealthy()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task DocumentUpload_StoresOutsideWebAndRequiresAuth()
    {
        var client = await HttpTestHelpers.LoginAsync(_factory, "agent-a@test.local", "Test123!");
        var token = await HttpTestHelpers.AntiforgeryTokenAsync(client, $"/Documents/Upload?entityType=Customer&entityId={_ids.CustomerAId}");
        using var form = new MultipartFormDataContent
        {
            { new StringContent("Customer"), "entityType" },
            { new StringContent(_ids.CustomerAId.ToString()), "entityId" },
            { new StringContent("Identification"), "category" },
            { new StringContent(token), "__RequestVerificationToken" }
        };
        var file = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("demo id document"));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
        form.Add(file, "file", "id.txt");

        var response = await client.PostAsync("/Documents/Upload", form);
        Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.OK,
            $"Upload failed: {(int)response.StatusCode}");

        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenantContext = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenantContext.Set(_ids.TenantA, null, "assert", isPlatformAdmin: true);
        var doc = await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.FileName == "id.txt");
        Assert.NotNull(doc);
        Assert.False(doc!.StoragePath.StartsWith("wwwroot"), "Documents must not be stored under wwwroot.");
        Assert.True(File.Exists(Path.Combine(_factory.DocsPath, doc.StoragePath)), "Stored file should exist in the private storage root.");

        // Unauthenticated download is denied.
        var anon = HttpTestHelpers.NoRedirectClient(_factory);
        var download = await anon.GetAsync($"/Documents/Download/{doc.Id}");
        Assert.True(download.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"Anonymous download should be denied, got {(int)download.StatusCode}.");
    }
}
