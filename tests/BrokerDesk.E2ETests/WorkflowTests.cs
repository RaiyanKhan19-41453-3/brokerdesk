using System.Globalization;
using System.Net;
using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BrokerDesk.E2ETests;

/// <summary>
/// End-to-end workflow tests driving the real MVC HTTP pipeline (cookies, antiforgery,
/// model binding, authorization, EF persistence) via the ASP.NET Core test host.
/// </summary>
public class WorkflowTests : IClassFixture<BrokerDeskTestFactory>
{
    private readonly BrokerDeskTestFactory _factory;
    private readonly SeededIds _ids;
    private static SeededIds? _seeded;
    private static readonly SemaphoreSlim SeedGate = new(1, 1);

    public WorkflowTests(BrokerDeskTestFactory factory)
    {
        _factory = factory;
        SeedGate.Wait();
        try { _ids = _seeded ??= TestSeed.SeedAsync(factory.Services).GetAwaiter().GetResult(); }
        finally { SeedGate.Release(); }
    }

    private async Task<AppDbContext> AdminDbAsync()
    {
        var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenant.Set(_ids.TenantA, null, "e2e-assert", isPlatformAdmin: true);
        return db;
    }

    private static string IdFromLocation(HttpResponseMessage response)
    {
        var location = response.Headers.Location?.ToString() ?? string.Empty;
        var last = location.TrimEnd('/').Split('/').Last();
        Assert.True(Guid.TryParse(last, out _), $"Expected redirect to a details URL with an id, got '{location}'.");
        return last;
    }

    [Fact]
    public async Task Scenario1_NewCustomerToIssuedPolicy()
    {
        var agent = await HttpTestHelpers.LoginAsync(_factory, "agent-a@test.local", "Test123!");

        // 1) Create customer
        var createCustomer = await HttpTestHelpers.PostFormAsync(agent, "/Customers/Create", new Dictionary<string, string>
        {
            ["Type"] = "Individual", ["FirstName"] = "E2E", ["LastName"] = "Buyer",
            ["Email"] = "e2e-buyer@test.local", ["Phone"] = "+8801700000099",
            ["Status"] = "Lead", ["Source"] = "E2E test"
        });
        Assert.Equal(HttpStatusCode.Redirect, createCustomer.StatusCode);
        var customerId = IdFromLocation(createCustomer);

        // 2) Create quotation
        var createQuote = await HttpTestHelpers.PostFormAsync(agent, "/Quotations/Create", new Dictionary<string, string>
        {
            ["CustomerId"] = customerId, ["ProductId"] = _ids.ProductAId.ToString(),
            ["BusinessLine"] = "Motor", ["SumInsured"] = "1800000", ["CurrencyCode"] = "BDT",
            ["RiskSummary"] = "E2E scenario vehicle, private use.",
            ["DesiredStartDate"] = DateTime.UtcNow.AddDays(7).ToString("yyyy-MM-dd"),
            ["ValidDays"] = "14"
        });
        Assert.Equal(HttpStatusCode.Redirect, createQuote.StatusCode);
        var quotationId = IdFromLocation(createQuote);

        // 3) Add calculated carrier option
        var addOption = await HttpTestHelpers.PostFormAsync(agent, $"/Quotations/AddCalculatedOption/{quotationId}", new Dictionary<string, string>
        {
            ["CarrierId"] = _ids.CarrierAId.ToString(), ["ProductId"] = _ids.ProductAId.ToString(),
            ["SumInsured"] = "1800000", ["AddOnPremium"] = "0", ["CurrencyCode"] = "BDT"
        }, tokenUrl: $"/Quotations/Details/{quotationId}");
        Assert.Equal(HttpStatusCode.Redirect, addOption.StatusCode);

        await using var db1 = await AdminDbAsync();
        var option = await db1.QuotationOptions.AsNoTracking().FirstOrDefaultAsync(o => o.QuotationId == Guid.Parse(quotationId));
        Assert.NotNull(option);
        Assert.Equal(34200m, option!.TotalPremium); // demo rating: 8500 + 14/1000*1.8m + 500 fee

        // 4) Present + accept
        var present = await HttpTestHelpers.PostFormAsync(agent, $"/Quotations/Present/{quotationId}", new Dictionary<string, string>(), tokenUrl: $"/Quotations/Details/{quotationId}");
        Assert.Equal(HttpStatusCode.Redirect, present.StatusCode);
        var accept = await HttpTestHelpers.PostFormAsync(agent, $"/Quotations/Accept/{quotationId}", new Dictionary<string, string>
        {
            ["optionId"] = option.Id.ToString(), ["notes"] = "Accepted in E2E test"
        }, tokenUrl: $"/Quotations/Details/{quotationId}");
        Assert.Equal(HttpStatusCode.Redirect, accept.StatusCode);

        // 5) Proposal -> submit -> carrier approves -> issue policy
        var createProposal = await HttpTestHelpers.PostFormAsync(agent, $"/Quotations/CreateProposal/{quotationId}", new Dictionary<string, string>
        {
            ["checklist"] = "Licence copy; NID copy (E2E)"
        }, tokenUrl: $"/Quotations/Details/{quotationId}");
        Assert.Equal(HttpStatusCode.Redirect, createProposal.StatusCode);
        var proposalId = IdFromLocation(createProposal);
        Assert.Contains("/Proposals/Details/", createProposal.Headers.Location!.ToString());

        var submit = await HttpTestHelpers.PostFormAsync(agent, $"/Proposals/Transition/{proposalId}", new Dictionary<string, string>
        {
            ["status"] = "Submitted", ["carrierReference"] = "E2E-PROP-001", ["notes"] = "Submitted (E2E)"
        }, tokenUrl: $"/Proposals/Details/{proposalId}");
        Assert.Equal(HttpStatusCode.Redirect, submit.StatusCode);

        var approve = await HttpTestHelpers.PostFormAsync(agent, $"/Proposals/Transition/{proposalId}", new Dictionary<string, string>
        {
            ["status"] = "Approved", ["carrierReference"] = "E2E-PROP-001", ["notes"] = "Carrier approved (E2E demo record)"
        }, tokenUrl: $"/Proposals/Details/{proposalId}");
        Assert.Equal(HttpStatusCode.Redirect, approve.StatusCode);

        var issue = await HttpTestHelpers.PostFormAsync(agent, $"/Proposals/IssuePolicy/{proposalId}", new Dictionary<string, string>
        {
            ["carrierPolicyNumber"] = "E2E-POL-001",
            ["startDate"] = DateTime.UtcNow.ToString("yyyy-MM-dd"),
            ["termMonths"] = "12"
        }, tokenUrl: $"/Proposals/Details/{proposalId}");
        Assert.Equal(HttpStatusCode.Redirect, issue.StatusCode);

        await using var db2 = await AdminDbAsync();
        var policy = await db2.Policies.AsNoTracking().FirstOrDefaultAsync(p => p.CarrierPolicyNumber == "E2E-POL-001");
        Assert.NotNull(policy);
        Assert.Equal(Guid.Parse(customerId), policy!.CustomerId);
        Assert.Equal(PolicyStatus.Active, policy.Status);

        // 6) Policy appears on the customer profile
        var profile = await agent.GetStringAsync($"/Customers/Details/{customerId}");
        Assert.Contains(policy.Number, profile);
    }

    [Fact]
    public async Task Scenario2_RenewalScanIsIdempotent()
    {
        var agent = await HttpTestHelpers.LoginAsync(_factory, "agent-a@test.local", "Test123!");

        for (var run = 0; run < 2; run++)
        {
            var response = await HttpTestHelpers.PostFormAsync(agent, "/Renewals/RunScan", new Dictionary<string, string>(), tokenUrl: "/Renewals");
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        }

        await using var db = await AdminDbAsync();
        var renewals = await db.PolicyRenewals.AsNoTracking().Where(r => r.PolicyId == _ids.PolicyA2Id).ToListAsync();
        Assert.Single(renewals);

        var queue = await agent.GetStringAsync("/Renewals");
        Assert.Contains("PO-TA-002", queue);
    }

    [Fact]
    public async Task Scenario3_PaymentCommissionAndReconciliation()
    {
        var finance = await HttpTestHelpers.LoginAsync(_factory, "finance-a@test.local", "Test123!");
        var amount = _ids.PolicyAPremium.ToString("0.00", CultureInfo.InvariantCulture);

        var pay = await HttpTestHelpers.PostFormAsync(finance, "/Payments/Create", new Dictionary<string, string>
        {
            ["CustomerId"] = _ids.CustomerAId.ToString(), ["PolicyId"] = _ids.PolicyAId.ToString(),
            ["Amount"] = amount, ["CurrencyCode"] = "BDT", ["Method"] = "BankTransfer",
            ["Reference"] = "E2E-PAY-001", ["PaymentDate"] = DateTime.UtcNow.ToString("yyyy-MM-dd"),
            ["Notes"] = "E2E payment"
        });
        Assert.Equal(HttpStatusCode.Redirect, pay.StatusCode);

        await using var db1 = await AdminDbAsync();
        var payment = await db1.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Reference == "E2E-PAY-001");
        Assert.NotNull(payment);
        var commission = await db1.CommissionEntries.AsNoTracking().FirstOrDefaultAsync(c => c.PaymentId == payment!.Id);
        Assert.NotNull(commission);
        Assert.Equal(CommissionStatus.Recognized, commission!.Status);
        var expected = MoneyRules.Round(_ids.PolicyAPremium * 15m / 100m);
        Assert.Equal(expected, commission.Amount);

        // Re-running recognition for the same payment must not duplicate commission.
        using (var scope = _factory.Services.CreateScope())
        {
            var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
            tenant.Set(_ids.TenantA, null, "e2e");
            var commissionService = scope.ServiceProvider.GetRequiredService<CommissionService>();
            var trackedPayment = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Payments.FirstAsync(p => p.Id == payment.Id);
            var again = await commissionService.RecognizeForPaymentAsync(trackedPayment);
            Assert.NotNull(again);
            Assert.Equal(commission.Id, again!.Id);
        }

        // Carrier pays the commission; entry becomes Paid.
        var carrierPay = await HttpTestHelpers.PostFormAsync(finance, "/Commissions/RecordCarrierPayment", new Dictionary<string, string>
        {
            ["carrierId"] = _ids.CarrierAId.ToString(),
            ["amount"] = expected.ToString("0.00", CultureInfo.InvariantCulture),
            ["currencyCode"] = "BDT",
            ["paymentDate"] = DateTime.UtcNow.ToString("yyyy-MM-dd"),
            ["reference"] = "E2E-COMM-001", ["notes"] = "E2E reconciliation"
        }, tokenUrl: "/Commissions");
        Assert.Equal(HttpStatusCode.Redirect, carrierPay.StatusCode);

        await using var db2 = await AdminDbAsync();
        var settled = await db2.CommissionEntries.AsNoTracking().FirstAsync(c => c.Id == commission.Id);
        Assert.Equal(CommissionStatus.Paid, settled.Status);
        Assert.NotNull(settled.PaidAtUtc);
    }

    [Fact]
    public async Task Scenario4_CustomerClaimToInsurerDecision()
    {
        // Customer reports FNOL and uploads evidence.
        var customer = await HttpTestHelpers.LoginAsync(_factory, "customer-a@test.local", "Test123!");
        var report = await HttpTestHelpers.PostFormAsync(customer, "/Portal/ReportClaim", new Dictionary<string, string>
        {
            ["PolicyId"] = _ids.PolicyAId.ToString(),
            ["IncidentDate"] = DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd"),
            ["Description"] = "E2E: rear bumper damage in car park.",
            ["EstimatedAmount"] = "50000", ["CurrencyCode"] = "BDT"
        });
        Assert.Equal(HttpStatusCode.Redirect, report.StatusCode);
        var claimId = IdFromLocation(report);

        var token = await HttpTestHelpers.AntiforgeryTokenAsync(customer, $"/Portal/UploadClaimDocument?claimId={claimId}");
        using var form = new MultipartFormDataContent
        {
            { new StringContent(claimId), "claimId" },
            { new StringContent(token), "__RequestVerificationToken" }
        };
        var file = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("photo evidence placeholder"));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
        form.Add(file, "file", "damage.txt");
        var upload = await customer.PostAsync("/Portal/UploadClaimDocument", form);
        Assert.True(upload.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.OK, $"Upload failed {(int)upload.StatusCode}");

        // Claims officer progresses the claim through the insurer's process.
        var officer = await HttpTestHelpers.LoginAsync(_factory, "claims-a@test.local", "Test123!");
        foreach (var (status, notes, approved) in new[]
        {
            ("SubmittedToInsurer", "Submitted to insurer (E2E)", ""),
            ("UnderReview", "Insurer reviewing (E2E)", ""),
            ("Approved", "Insurer approved (E2E demo decision)", "45000.00")
        })
        {
            var transition = await HttpTestHelpers.PostFormAsync(officer, $"/Claims/Transition/{claimId}", new Dictionary<string, string>
            {
                ["status"] = status, ["insurerReference"] = "E2E-CL-001", ["notes"] = notes,
                ["approvedAmount"] = approved
            }, tokenUrl: $"/Claims/Details/{claimId}");
            Assert.Equal(HttpStatusCode.Redirect, transition.StatusCode);
        }

        // Customer sees the insurer-recorded outcome.
        var customerAgain = await HttpTestHelpers.LoginAsync(_factory, "customer-a@test.local", "Test123!");
        var details = await customerAgain.GetStringAsync($"/Portal/ClaimDetails/{claimId}");
        Assert.Contains("Approved", details);
        Assert.Contains("45,000", details);
        Assert.Contains("damage.txt", details);
    }

    [Fact]
    public async Task Scenario5_CrossTenantAndCrossCustomerAccessDenied()
    {
        // Customer A cannot see Customer A2's policy (same tenant).
        var customerA = await HttpTestHelpers.LoginAsync(_factory, "customer-a@test.local", "Test123!");
        var sameTenant = await customerA.GetAsync($"/Portal/PolicyDetails/{_ids.PolicyA2Id}");
        Assert.Equal(HttpStatusCode.NotFound, sameTenant.StatusCode);

        // Customer A cannot see Tenant B's policy.
        var otherTenant = await customerA.GetAsync($"/Portal/PolicyDetails/{_ids.PolicyBId}");
        Assert.Equal(HttpStatusCode.NotFound, otherTenant.StatusCode);

        // Agent B sees Beta, never Alpha.
        var agentB = await HttpTestHelpers.LoginAsync(_factory, "agent-b@test.local", "Test123!");
        var list = await agentB.GetStringAsync("/Customers");
        Assert.Contains("Beta", list);
        Assert.DoesNotContain("Alpha", list);

        // Agent A cannot open Tenant B's customer via a guessed GUID.
        var agentA = await HttpTestHelpers.LoginAsync(_factory, "agent-a@test.local", "Test123!");
        var response = await agentA.GetAsync($"/Customers/Details/{_ids.CustomerBId}");
        Assert.True(response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.NotFound);
    }
}
