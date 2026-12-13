using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BrokerDesk.IntegrationTests;

/// <summary>
/// Financial-integrity regression tests (P1 §5): deterministic chronological commission
/// recognition, clawback after settlement, partial carrier-payment allocations, unapplied
/// balances, currency validation, overpayment rejection, concurrency-safe numbering and
/// ledger reconciliation. Each scenario uses its own freshly-created policy (via direct
/// seeding under platform context) so tests are independent of execution order.
/// </summary>
public class FinancialRegressionTests : IClassFixture<BrokerDeskTestFactory>
{
    private readonly BrokerDeskTestFactory _factory;
    private readonly SeededIds _ids;
    private static SeededIds? _seeded;
    private static readonly SemaphoreSlim SeedGate = new(1, 1);

    public FinancialRegressionTests(BrokerDeskTestFactory factory)
    {
        _factory = factory;
        SeedGate.Wait();
        try { _ids = _seeded ??= TestSeed.SeedAsync(factory.Services).GetAwaiter().GetResult(); }
        finally { SeedGate.Release(); }
    }

    private sealed record Scoped(IServiceProvider Provider, AppDbContext Db, PaymentService Payments, CommissionService Commissions, ProposalPolicyService Policies, ClaimService Claims);

    private async Task<Scoped> TenantScopeAsync()
    {
        var scope = _factory.Services.CreateScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenant.Set(_ids.TenantA, _ids.FinanceAUserId, "fin-test");
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return new Scoped(scope.ServiceProvider,
            db,
            scope.ServiceProvider.GetRequiredService<PaymentService>(),
            scope.ServiceProvider.GetRequiredService<CommissionService>(),
            scope.ServiceProvider.GetRequiredService<ProposalPolicyService>(),
            scope.ServiceProvider.GetRequiredService<ClaimService>());
    }

    private async Task<InsuranceCarrier> FreshCarrierAsync()
    {
        var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenant.Set(null, null, "fin-seed", isPlatformAdmin: true);
        var carrier = new InsuranceCarrier
        {
            TenantId = _ids.TenantA, Name = "FinTest Carrier (Demo)", Code = "FIN" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(),
            Status = CarrierStatus.Active
        };
        db.Carriers.Add(carrier);
        await db.SaveChangesAsync();
        return carrier;
    }

    private async Task<Policy> FreshPolicyAsync(decimal premium = 100000m, Guid? carrierId = null)
    {
        var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenant.Set(null, null, "fin-seed", isPlatformAdmin: true);
        // Default: a fresh carrier per scenario so FIFO carrier-payment allocation is isolated.
        if (carrierId is null)
        {
            var freshCarrier = new InsuranceCarrier
            {
                TenantId = _ids.TenantA, Name = "FinTest Carrier (Demo)", Code = "FIN" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(),
                Status = CarrierStatus.Active
            };
            db.Carriers.Add(freshCarrier);
            await db.SaveChangesAsync();
            carrierId = freshCarrier.Id;
        }
        var number = "PO-FIN-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var policy = new Policy
        {
            TenantId = _ids.TenantA, Number = number, CarrierPolicyNumber = number,
            CustomerId = _ids.CustomerAId, CarrierId = carrierId.Value, ProductId = _ids.ProductAId,
            AgentUserId = _ids.AgentAUserId, Status = PolicyStatus.Active, SumInsured = 1800000m,
            Premium = premium, CommissionablePremium = premium, CurrencyCode = "BDT",
            StartDateUtc = DateTime.UtcNow.AddDays(-30), EndDateUtc = DateTime.UtcNow.AddDays(330), RenewalDateUtc = DateTime.UtcNow.AddDays(330)
        };
        db.Policies.Add(policy);
        await db.SaveChangesAsync();
        // Detach: return identifies the row; services reload by Id.
        return policy;
    }

    private async Task<Payment> PayAsync(Scoped s, Policy policy, decimal amount, DateTime paymentDateUtc, string reference)
    {
        var payment = await s.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, amount, "BDT", PaymentMethod.BankTransfer, reference, paymentDateUtc, "fin-test", Guid.NewGuid().ToString("N")));
        await s.Commissions.RecognizeForPaymentAsync(payment);
        return payment;
    }

    private async Task<decimal> EarnedNetAsync(Guid policyId)
    {
        await using var db = await AdminDbAsync();
        return await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policyId).SumAsync(c => c.Amount);
    }

    private async Task<AppDbContext> AdminDbAsync()
    {
        var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().Set(null, null, "fin-assert", isPlatformAdmin: true);
        return db;
    }

    [Fact]
    public async Task TwoPaymentsReverseGuidOrder_RecogniseChronologically_ExactEntitlement()
    {
        var policy = await FreshPolicyAsync(100000m); // 15% of 100,000 = 15,000 entitlement
        var s = await TenantScopeAsync();
        // Record the LATER-dated payment first, then the earlier-dated one.
        // GUID ordering (the old defect) would misattribute cumulative amounts.
        var later = await PayAsync(s, policy, 50000m, DateTime.UtcNow.AddDays(10), "FIN-CHRON-LATE");
        var earlier = await PayAsync(s, policy, 50000m, DateTime.UtcNow.AddDays(1), "FIN-CHRON-EARLY");
        Assert.NotNull(later); Assert.NotNull(earlier);
        Assert.Equal(15000m, await EarnedNetAsync(policy.Id));
        await using var db = await AdminDbAsync();
        var entries = await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id && c.ReversesEntryId == null).ToListAsync();
        Assert.Equal(2, entries.Count);
        Assert.Equal(15000m, entries.Sum(e => e.Amount));
        Assert.All(entries, e => Assert.True(e.Amount > 0));
    }

    [Fact]
    public async Task RepeatedRecognition_IsIdempotent_AndCappedAtEntitlement()
    {
        var policy = await FreshPolicyAsync(80000m);
        var s = await TenantScopeAsync();
        var payment = await PayAsync(s, policy, 80000m, DateTime.UtcNow, "FIN-IDEMP-1");
        var again = await s.Commissions.RecognizeForPaymentAsync(payment);
        var third = await s.Commissions.RecognizeForPaymentAsync(payment);
        Assert.NotNull(again); Assert.NotNull(third);
        Assert.Equal(again!.Id, third!.Id);
        Assert.Equal(12000m, await EarnedNetAsync(policy.Id)); // 15% of 80,000, never more
        await using var db = await AdminDbAsync();
        Assert.Equal(1, await db.CommissionEntries.CountAsync(c => c.PaymentId == payment.Id));
    }

    [Fact]
    public async Task PartialPayments_ProRateCommission()
    {
        var policy = await FreshPolicyAsync(100000m);
        var s = await TenantScopeAsync();
        await PayAsync(s, policy, 25000m, DateTime.UtcNow.AddDays(-3), "FIN-PART-1");
        Assert.Equal(3750m, await EarnedNetAsync(policy.Id)); // 25% received -> 25% of 15,000
        await PayAsync(s, policy, 75000m, DateTime.UtcNow, "FIN-PART-2");
        Assert.Equal(15000m, await EarnedNetAsync(policy.Id));
    }

    [Fact]
    public async Task Overpayment_IsRejected_ExactRemainderAccepted()
    {
        var policy = await FreshPolicyAsync(100000m);
        var s = await TenantScopeAsync();
        await PayAsync(s, policy, 60000m, DateTime.UtcNow, "FIN-OVER-1");
        var ex = await Assert.ThrowsAsync<BusinessException>(() => s.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 40000.01m, "BDT", PaymentMethod.BankTransfer, "FIN-OVER-2", DateTime.UtcNow, null, Guid.NewGuid().ToString("N"))));
        Assert.Contains("exceeds the outstanding", ex.Message);
        // Exact remainder succeeds.
        await PayAsync(s, policy, 40000m, DateTime.UtcNow, "FIN-OVER-3");
        Assert.Equal(15000m, await EarnedNetAsync(policy.Id));
    }

    [Fact]
    public async Task VoidBeforeSettlement_ReversesEarnedLedgerAndEntry()
    {
        var policy = await FreshPolicyAsync(50000m);
        var s = await TenantScopeAsync();
        var payment = await PayAsync(s, policy, 50000m, DateTime.UtcNow, "FIN-VOID-1");
        Assert.Equal(7500m, await EarnedNetAsync(policy.Id));

        await s.Payments.VoidAsync(payment.Id, "fin void-before-settle");
        Assert.Equal(0m, await EarnedNetAsync(policy.Id));

        await using var db = await AdminDbAsync();
        Assert.True(await db.LedgerEntries.AnyAsync(l => l.Type == LedgerEntryType.CommissionReversal && l.Amount == -7500m && l.ReferenceType == nameof(CommissionEntry)));
        Assert.True(await db.LedgerEntries.AnyAsync(l => l.Type == LedgerEntryType.PremiumReversal && l.Amount == -50000m));
        var adjustment = await db.CommissionEntries.AsNoTracking().FirstOrDefaultAsync(c => c.PolicyId == policy.Id && c.ReversesEntryId != null);
        Assert.NotNull(adjustment);
        Assert.Equal(-7500m, adjustment!.Amount);

        // Second void is rejected (no double reversal).
        var ex = await Assert.ThrowsAsync<BusinessException>(() => s.Payments.VoidAsync(payment.Id, "again"));
        Assert.Contains("Only a recorded payment", ex.Message);
        Assert.Equal(0m, await EarnedNetAsync(policy.Id));
    }

    [Fact]
    public async Task VoidAfterSettlement_ClawsBackAndReversesAllocations()
    {
        var policy = await FreshPolicyAsync(50000m);
        var s = await TenantScopeAsync();
        var payment = await PayAsync(s, policy, 50000m, DateTime.UtcNow, "FIN-VOIDPAID-1");
        var carrierPayment = await s.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 7500m, "BDT", DateTime.UtcNow, "FIN-COMM-PAID", null);

        await using (var db = await AdminDbAsync())
        {
            var entry = await db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payment.Id && c.ReversesEntryId == null);
            Assert.Equal(CommissionStatus.Paid, entry.Status);
        }

        await s.Payments.VoidAsync(payment.Id, "fin void-after-settle");

        await using var assertDb = await AdminDbAsync();
        var original = await assertDb.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payment.Id && c.ReversesEntryId == null);
        var adjustment = await assertDb.CommissionEntries.AsNoTracking().FirstAsync(c => c.ReversesEntryId == original.Id);
        Assert.Equal(-7500m, adjustment.Amount);
        var allocations = await assertDb.CommissionPaymentAllocations.AsNoTracking().Where(a => a.CommissionEntryId == original.Id).ToListAsync();
        Assert.Single(allocations);
        Assert.NotNull(allocations[0].ReversedAtUtc);

        var summary = (await s.Commissions.GetSummaryByCurrencyAsync())["BDT"];
        Assert.True(summary.ClawbackRecoverable >= 7500m);
        Assert.Equal(0m, await s.Commissions.GetEntryOutstandingAsync(original));
        var unapplied = await s.Commissions.GetUnappliedAsync(carrierPayment);
        Assert.Equal(7500m, unapplied); // cash is now unapplied on that carrier payment (recoverable)
    }

    [Fact]
    public async Task PartialCarrierPayment_AllocatesPartiallyAcrossEntries()
    {
        var carrier = await FreshCarrierAsync();
        var policyA = await FreshPolicyAsync(40000m, carrier.Id); // commission 6,000
        var policyB = await FreshPolicyAsync(40000m, carrier.Id); // commission 6,000
        var s = await TenantScopeAsync();
        var payA = await PayAsync(s, policyA, 40000m, DateTime.UtcNow.AddDays(-2), "FIN-ALLOC-A");
        var payB = await PayAsync(s, policyB, 40000m, DateTime.UtcNow.AddDays(-1), "FIN-ALLOC-B");

        // Carrier pays 9,000 against two 6,000 entries: first fully Paid (6,000), second 3,000 allocated / 3,000 outstanding.
        await s.Commissions.RecordCarrierPaymentAsync(carrier.Id, 9000m, "BDT", DateTime.UtcNow, "FIN-COMM-PART", null);

        await using var db = await AdminDbAsync();
        var entryA = await db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payA.Id && c.ReversesEntryId == null);
        var entryB = await db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payB.Id && c.ReversesEntryId == null);
        Assert.Equal(CommissionStatus.Paid, entryA.Status);
        Assert.Equal(CommissionStatus.Recognized, entryB.Status);
        Assert.Equal(6000m, await s.Commissions.GetAllocatedNetAsync(entryA.Id));
        Assert.Equal(3000m, await s.Commissions.GetAllocatedNetAsync(entryB.Id));
        Assert.Equal(3000m, await s.Commissions.GetEntryOutstandingAsync(entryB));
    }

    [Fact]
    public async Task MultipleCarrierPayments_SettleOneEntry_AndOverpaymentStaysUnapplied()
    {
        var policy = await FreshPolicyAsync(40000m); // commission 6,000
        var s = await TenantScopeAsync();
        var payment = await PayAsync(s, policy, 40000m, DateTime.UtcNow, "FIN-MULTI-1");

        var first = await s.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 2000m, "BDT", DateTime.UtcNow, "FIN-COMM-1", null);
        await using (var db = await AdminDbAsync())
        {
            var entry = await db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payment.Id && c.ReversesEntryId == null);
            Assert.Equal(CommissionStatus.Recognized, entry.Status);
            Assert.Equal(2000m, await s.Commissions.GetAllocatedNetAsync(entry.Id));
        }
        Assert.Equal(0m, await s.Commissions.GetUnappliedAsync(first));

        var second = await s.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 5000m, "BDT", DateTime.UtcNow, "FIN-COMM-2", null);
        await using var assertDb = await AdminDbAsync();
        var settled = await assertDb.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payment.Id && c.ReversesEntryId == null);
        Assert.Equal(CommissionStatus.Paid, settled.Status);
        Assert.Equal(6000m, await s.Commissions.GetAllocatedNetAsync(settled.Id));
        Assert.Equal(1000m, await s.Commissions.GetUnappliedAsync(second)); // carrier overpaid by 1,000: unapplied, not lost
    }

    [Fact]
    public async Task CurrencyMismatch_EndorsementAndClaimRejected()
    {
        var policy = await FreshPolicyAsync(50000m);
        var s = await TenantScopeAsync();

        var endorsementEx = await Assert.ThrowsAsync<BusinessException>(() =>
            s.Policies.AddEndorsementAsync(policy.Id, "USD offence", "test", 100m, "USD", DateTime.UtcNow));
        Assert.Contains("must match the policy currency", endorsementEx.Message);

        // Claim reporting requires a claims-authorized actor at the service layer.
        s.Provider.GetRequiredService<ITenantContext>().Set(_ids.TenantA, _ids.ClaimsAUserId, "fin-test-claims");
        var claimEx = await Assert.ThrowsAsync<BusinessException>(() =>
            s.Claims.ReportAsync(new ClaimCreate(policy.Id, DateTime.UtcNow, "test", 1000m, "USD"), null));
        Assert.Contains("must match the policy currency", claimEx.Message);

        await using var db = await AdminDbAsync();
        Assert.False(await db.PolicyEndorsements.AnyAsync(e => e.PolicyId == policy.Id));
        Assert.False(await db.Claims.AnyAsync(c => c.PolicyId == policy.Id && c.Description == "test"));
        var unchanged = await db.Policies.AsNoTracking().FirstAsync(p => p.Id == policy.Id);
        Assert.Equal(50000m, unchanged.Premium);
    }

    [Fact]
    public async Task Ledger_ReconcilesAfterCorrections()
    {
        var policy = await FreshPolicyAsync(60000m);
        var s = await TenantScopeAsync();
        var p1 = await PayAsync(s, policy, 40000m, DateTime.UtcNow.AddDays(-5), "FIN-LED-1");
        var p2 = await PayAsync(s, policy, 20000m, DateTime.UtcNow, "FIN-LED-2");
        await s.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 9000m, "BDT", DateTime.UtcNow, "FIN-LED-COMM", null);
        await s.Payments.VoidAsync(p2.Id, "fin ledger correction");

        await using var db = await AdminDbAsync();
        var premiumNet = await db.LedgerEntries.AsNoTracking()
            .Where(l => l.TenantId == _ids.TenantA && l.ReferenceType == nameof(Payment) && (l.Type == LedgerEntryType.PremiumReceipt || l.Type == LedgerEntryType.PremiumReversal))
            .SumAsync(l => l.Amount);
        // Only this scenario's payments are counted via reference ids below.
        var ids = new[] { p1.Id, p2.Id };
        var scenarioPremium = await db.LedgerEntries.AsNoTracking()
            .Where(l => ids.Contains(l.ReferenceId) && (l.Type == LedgerEntryType.PremiumReceipt || l.Type == LedgerEntryType.PremiumReversal))
            .SumAsync(l => l.Amount);
        Assert.Equal(40000m, scenarioPremium);
        Assert.True(premiumNet >= 40000m); // global tenant ledger is net of all scenario activity

        var earnedNet = await EarnedNetAsync(policy.Id);
        Assert.Equal(6000m, earnedNet); // 40,000 received of 60,000 premium -> 15% x 40,000 pro-rata = 6,000
    }

    [Fact]
    public async Task ConcurrentNumberAllocation_ProducesUniqueReceiptNumbers()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), "brokerdesk-numtest-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            // Seed tenant + customer in a dedicated file database.
            var tenantId = Guid.NewGuid();
            await WithFileDbAsync(dbPath, tenantId, async db =>
            {
                db.Tenants.Add(new Tenant { Id = tenantId, Name = "NumTest", Slug = "numtest-" + Guid.NewGuid().ToString("N")[..6], CurrencyCode = "BDT" });
                await db.SaveChangesAsync();
            });

            var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
            {
                using var scope = _factory.Services.CreateScope();
                // Replace the scoped DbContext dependency by constructing services over a file-backed context.
                var options = new DbContextOptionsBuilder<AppDbContext>()
                    .UseSqlite($"Data Source={dbPath};Default Timeout=30")
                    .Options;
                var tenantContext = new TenantContext();
                tenantContext.Set(tenantId, null, "numtest", isPlatformAdmin: true);
                var fileDb = new AppDbContext(options, tenantContext);
                var dbContextAsApp = (IApplicationDbContext)fileDb;
                var numberService = new NumberService(dbContextAsApp, tenantContext);
                return await numberService.NextAsync(NumberService.Payment, "RC", () => numberService.MaxPaymentSuffixAsync());
            }));
            var results = await Task.WhenAll(tasks);
            Assert.Equal(16, results.Distinct().Count());
            Assert.All(results, r => Assert.Matches(@"^RC-\d{5}$", r));
        }
        finally
        {
            try { File.Delete(dbPath); } catch { /* best effort */ }
        }
    }

    private static async Task WithFileDbAsync(string dbPath, Guid tenantId, Func<AppDbContext, Task> action)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options;
        var tenantContext = new TenantContext();
        tenantContext.Set(null, null, "seed", isPlatformAdmin: true);
        var db = new AppDbContext(options, tenantContext);
        await db.Database.EnsureCreatedAsync();
        await action(db);
        await db.DisposeAsync();
    }

    [Fact]
    public async Task PaymentIdempotency_SequentialRetryAndPayloadMismatch()
    {
        var policy = await FreshPolicyAsync(50000m);
        var s = await TenantScopeAsync();
        var date = DateTime.UtcNow;
        var input = new PaymentRecordInput(policy.CustomerId, policy.Id, 20000m, "BDT", PaymentMethod.BankTransfer, "FIN-IDEM-SEQ", date, null, "idem-key-seq-1");

        var first = await s.Payments.RecordAsync(input);
        var replay = await s.Payments.RecordAsync(input);
        Assert.Equal(first.Id, replay.Id);
        await using (var db = await AdminDbAsync())
        {
            Assert.Equal(1, await db.Payments.CountAsync(p => p.IdempotencyKey == "idem-key-seq-1"));
        }

        // Same key, different amount -> rejected clearly, original untouched.
        var ex = await Assert.ThrowsAsync<BusinessException>(() => s.Payments.RecordAsync(
            input with { Amount = 21000m }));
        Assert.Contains("different payment", ex.Message);
        await using (var db = await AdminDbAsync())
        {
            Assert.Equal(1, await db.Payments.CountAsync(p => p.IdempotencyKey == "idem-key-seq-1"));
            Assert.Equal(20000m, (await db.Payments.AsNoTracking().FirstAsync(p => p.IdempotencyKey == "idem-key-seq-1")).Amount);
            Assert.Equal(1, await db.LedgerEntries.CountAsync(l => l.ReferenceId == first.Id && l.Type == LedgerEntryType.PremiumReceipt));
        }
    }

    [Fact]
    public async Task PaymentIdempotency_CrossTenantKeyIsolation()
    {
        var policy = await FreshPolicyAsync(50000m);
        var s = await TenantScopeAsync();
        var first = await s.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 10000m, "BDT", PaymentMethod.BankTransfer, "FIN-XTN-A", DateTime.UtcNow, null, "shared-key-xtenant"));
        Assert.NotNull(first);

        // Tenant B reusing the same key string creates its OWN payment (tenant-scoped uniqueness).
        using var scopeB = _factory.Services.CreateScope();
        var tenantB = scopeB.ServiceProvider.GetRequiredService<ITenantContext>();
        tenantB.Set(_ids.TenantB, _ids.FinanceBUserId, "fin-xtenant");
        var paymentsB = scopeB.ServiceProvider.GetRequiredService<PaymentService>();
        var second = await paymentsB.RecordAsync(new PaymentRecordInput(
            _ids.CustomerBId, null, 10000m, "BDT", PaymentMethod.BankTransfer, "FIN-XTN-B", DateTime.UtcNow, null, "shared-key-xtenant"));
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(_ids.TenantB, second.TenantId);
    }

    [Fact]
    public async Task ReorderedReceiptsAndVoid_RebalancesAttributionExactly()
    {
        var policy = await FreshPolicyAsync(100000m); // F = 15,000
        var s = await TenantScopeAsync();

        // Later-dated receipt (70k) recorded AND recognised first.
        var late = await PayAsync(s, policy, 70000m, DateTime.UtcNow.AddDays(10), "FIN-REORD-LATE");
        Assert.Equal(10500m, await EarnedNetAsync(policy.Id));

        // Earlier-dated receipt (30k) recorded afterwards: attribution splits 4,500 / 10,500, total 15,000.
        var early = await PayAsync(s, policy, 30000m, DateTime.UtcNow.AddDays(1), "FIN-REORD-EARLY");
        Assert.Equal(15000m, await EarnedNetAsync(policy.Id));

        // Void the earlier receipt: remaining valid receipt attribution stays 10,500; total drops to 10,500.
        await s.Payments.VoidAsync(early.Id, "fin reorder void");
        Assert.Equal(10500m, await EarnedNetAsync(policy.Id));

        await using var db = await AdminDbAsync();
        decimal NetFor(Guid paymentId) => db.CommissionEntries.AsNoTracking().Where(c => c.PaymentId == paymentId).ToList().Sum(c => c.Amount);
        Assert.Equal(10500m, NetFor(late.Id));
        Assert.Equal(0m, NetFor(early.Id));
        // Ledger commission lines for this policy reconcile to the same net.
        var entryIds = await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).Select(c => c.Id).ToListAsync();
        var ledgerNet = await db.LedgerEntries.AsNoTracking()
            .Where(l => entryIds.Contains(l.ReferenceId) && (l.Type == LedgerEntryType.CommissionEarned || l.Type == LedgerEntryType.CommissionReversal))
            .SumAsync(l => l.Amount);
        Assert.Equal(10500m, ledgerNet);
    }

    [Fact]
    public async Task PartialReversals_AgreementChanges_ExactAccounting()
    {
        var policy = await FreshPolicyAsync(100000m); // product default 15% -> F=15,000, fresh carrier (no agreement yet)
        var s = await TenantScopeAsync();
        var catalog = s.Provider.GetRequiredService<CatalogService>();
        var payment = await PayAsync(s, policy, 100000m, DateTime.UtcNow, "FIN-PARTREV-1");
        Assert.Equal(15000m, await EarnedNetAsync(policy.Id));
        var carrierPayment = await s.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 15000m, "BDT", DateTime.UtcNow, "FIN-PARTREV-C1", null);
        var allocation = await s.Db.CommissionPaymentAllocations.AsNoTracking()
            .FirstAsync(a => a.CommissionPaymentId == carrierPayment.Id);
        Assert.Equal(15000m, allocation.Amount);

        async Task SetAgreementPercent(decimal percent)
        {
            await catalog.CreateAgreementAsync(new CommissionAgreement
            {
                TenantId = _ids.TenantA, CarrierId = policy.CarrierId, Type = CommissionType.Percentage,
                Percent = percent, CurrencyCode = "BDT", IsActive = true, EffectiveFromUtc = DateTime.UtcNow
            });
            // Re-recognition triggers the rebalance under the new agreement terms.
            var scopePayment = await s.Db.Payments.FirstAsync(p => p.Id == payment.Id);
            await s.Commissions.RecognizeForPaymentAsync(scopePayment);
        }

        // Entitlement 15,000 -> 10,000: partial reversal of exactly 5,000 (original allocation preserved).
        await SetAgreementPercent(10m);
        Assert.Equal(10000m, await EarnedNetAsync(policy.Id));
        Assert.Equal(10000m, await s.Commissions.GetAllocatedNetAsync(allocation.CommissionEntryId));
        Assert.Equal(5000m, await s.Db.CommissionAllocationReversals.AsNoTracking().Where(r => r.AllocationId == allocation.Id).SumAsync(r => r.Amount));
        Assert.Equal(15000m, (await s.Db.CommissionPaymentAllocations.AsNoTracking().FirstAsync(a => a.Id == allocation.Id)).Amount);
        Assert.Equal(5000m, await s.Commissions.GetUnappliedAsync(carrierPayment));
        Assert.Equal(CommissionStatus.Paid, (await s.Db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payment.Id && c.ReversesEntryId == null)).Status);
        Assert.True((await s.Db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payment.Id && c.ReversesEntryId == null)).Amount == 15000m);

        // Attribution is stale only until a rebalance runs; verification reflects committed state.
        await SetAgreementPercent(6m);
        Assert.Equal(6000m, await EarnedNetAsync(policy.Id));
        Assert.Equal(6000m, await s.Commissions.GetAllocatedNetAsync(allocation.CommissionEntryId));
        Assert.Equal(9000m, await s.Db.CommissionAllocationReversals.AsNoTracking().Where(r => r.AllocationId == allocation.Id).SumAsync(r => r.Amount));
        Assert.Equal(9000m, await s.Commissions.GetUnappliedAsync(carrierPayment));

        // Entitlement rises again: previously reversed cash stays reversed/unapplied until a NEW
        // carrier payment allocates it — no automatic resurrection.
        await SetAgreementPercent(12m);
        Assert.Equal(12000m, await EarnedNetAsync(policy.Id));
        Assert.Equal(6000m, await s.Commissions.GetAllocatedNetAsync(allocation.CommissionEntryId));
        Assert.Equal(9000m, await s.Db.CommissionAllocationReversals.AsNoTracking().Where(r => r.AllocationId == allocation.Id).SumAsync(r => r.Amount));
        Assert.Equal(6000m, (await s.Db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payment.Id && c.ReversesEntryId == null)).Status == CommissionStatus.Paid
            ? 0m : await s.Commissions.GetEntryOutstandingAsync(await s.Db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payment.Id && c.ReversesEntryId == null)));
        Assert.True(await s.Commissions.VerifyAttributionAsync(policy.Id, payment.Id));

        await using var db = await AdminDbAsync();
        var summary = (await s.Commissions.GetSummaryByCurrencyAsync())["BDT"];
        Assert.True(summary.ClawbackRecoverable >= 9000m);
        Assert.Equal(summary.Received - summary.Paid, summary.Unapplied);
    }

    [Fact]
    public async Task VerifyAttribution_DetectsStaleAfterAgreementChange()
    {
        var policy = await FreshPolicyAsync(100000m);
        var s = await TenantScopeAsync();
        var catalog = s.Provider.GetRequiredService<CatalogService>();
        var payment = await PayAsync(s, policy, 100000m, DateTime.UtcNow, "FIN-VERIFY-1");
        Assert.True(await s.Commissions.VerifyAttributionAsync(policy.Id, payment.Id));

        await catalog.CreateAgreementAsync(new CommissionAgreement
        {
            TenantId = _ids.TenantA, CarrierId = policy.CarrierId, Type = CommissionType.Percentage,
            Percent = 10m, CurrencyCode = "BDT", IsActive = true, EffectiveFromUtc = DateTime.UtcNow
        });
        // Attribution is now stale (10,000 expected vs 15,000 recognised) until a rebalance runs.
        Assert.False(await s.Commissions.VerifyAttributionAsync(policy.Id, payment.Id));

        var scopePayment = await s.Db.Payments.FirstAsync(p => p.Id == payment.Id);
        await s.Commissions.RecognizeForPaymentAsync(scopePayment);
        Assert.True(await s.Commissions.VerifyAttributionAsync(policy.Id, payment.Id));
        Assert.Equal(10000m, await EarnedNetAsync(policy.Id));
    }

    [Fact]
    public async Task DecimalPrecision_RatesKeptToFourPlacesInModel()
    {
        await using var db = await AdminDbAsync();
        var rateProperty = db.Model.FindEntityType(typeof(InsuranceProduct))!
            .FindProperty(nameof(InsuranceProduct.RatePerThousandOfSumInsured))!;
        Assert.Equal("numeric(9,4)", rateProperty.GetColumnType());
        var percentProperty = db.Model.FindEntityType(typeof(InsuranceProduct))!
            .FindProperty(nameof(InsuranceProduct.DeductiblePercent))!;
        Assert.Equal("numeric(9,4)", percentProperty.GetColumnType());
        var moneyProperty = db.Model.FindEntityType(typeof(InsuranceProduct))!
            .FindProperty(nameof(InsuranceProduct.BasePremiumFlat))!;
        Assert.Equal("numeric(18,2)", moneyProperty.GetColumnType());
    }
}
