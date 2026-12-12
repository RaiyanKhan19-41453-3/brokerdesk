using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrokerDesk.IntegrationTests;

/// <summary>
/// PostgreSQL-only concurrency proofs (P0 §1/§3 of the final audit). Each operation runs on
/// its own DI scope/DbContext against a dedicated throwaway PostgreSQL database, released
/// simultaneously through a barrier gate (no sleeps). SQLite results are never presented as
/// evidence for row-locking behaviour — these tests are skipped (vacuous return) only when
/// BROKERDESK_TEST_POSTGRES_BASE is unset; CI always sets it.
/// </summary>
public class PostgresConcurrencyTests : IDisposable
{
    private readonly BrokerDeskTestFactory _factory;
    private readonly SeededIds _ids;
    private readonly string _databaseName;
    private readonly string _serverConnectionString;
    private static readonly string? BaseConnection = Environment.GetEnvironmentVariable("BROKERDESK_TEST_POSTGRES_BASE");

    public PostgresConcurrencyTests()
    {
        if (string.IsNullOrWhiteSpace(BaseConnection))
        {
            _factory = null!;
            _ids = null!;
            _databaseName = string.Empty;
            _serverConnectionString = string.Empty;
            return;
        }
        var builder = new NpgsqlConnectionStringBuilder(BaseConnection);
        _databaseName = "brokerdesk_conc_" + Guid.NewGuid().ToString("N")[..12];
        _serverConnectionString = new NpgsqlConnectionStringBuilder(BaseConnection) { Database = "postgres" }.ConnectionString;
        CreateDatabaseAsync().GetAwaiter().GetResult();
        builder.Database = _databaseName;
        _factory = new BrokerDeskTestFactory(builder.ConnectionString);
        // Accessing Services starts the host, which migrates the fresh DB.
        _ids = TestSeed.SeedAsync(_factory.Services).GetAwaiter().GetResult();
    }

    private async Task CreateDatabaseAsync()
    {
        await using var conn = new NpgsqlConnection(_serverConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"CREATE DATABASE \"{_databaseName}\"";
        await cmd.ExecuteNonQueryAsync();
    }

    public void Dispose()
    {
        if (_factory is null) return;
        try { _factory.Dispose(); } catch { /* best effort */ }
        try
        {
            using var conn = new NpgsqlConnection(_serverConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{_databaseName}'";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"DROP DATABASE IF EXISTS \"{_databaseName}\"";
            cmd.ExecuteNonQuery();
        }
        catch { /* best effort cleanup */ }
        GC.SuppressFinalize(this);
    }

    private bool Enabled => !string.IsNullOrWhiteSpace(BaseConnection);

    private sealed record Scoped(IServiceProvider Provider, AppDbContext Db, PaymentService Payments, CommissionService Commissions);

    private Scoped TenantScope()
    {
        var scope = _factory.Services.CreateScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenant.Set(_ids.TenantA, _ids.AgentAUserId, "pg-conc");
        return new Scoped(scope.ServiceProvider,
            scope.ServiceProvider.GetRequiredService<AppDbContext>(),
            scope.ServiceProvider.GetRequiredService<PaymentService>(),
            scope.ServiceProvider.GetRequiredService<CommissionService>());
    }

    private async Task<AppDbContext> AdminDbAsync()
    {
        var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().Set(null, null, "pg-conc-assert", isPlatformAdmin: true);
        return db;
    }

    private async Task<Policy> FreshPolicyAsync(decimal premium)
    {
        var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().Set(null, null, "pg-conc-seed", isPlatformAdmin: true);
        var carrier = new InsuranceCarrier { TenantId = _ids.TenantA, Name = "Conc Carrier", Code = "CONC" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(), Status = CarrierStatus.Active };
        db.Carriers.Add(carrier);
        await db.SaveChangesAsync();
        var number = "PO-CONC-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var policy = new Policy
        {
            TenantId = _ids.TenantA, Number = number, CarrierPolicyNumber = number,
            CustomerId = _ids.CustomerAId, CarrierId = carrier.Id, ProductId = _ids.ProductAId,
            AgentUserId = _ids.AgentAUserId, Status = PolicyStatus.Active, SumInsured = 1800000m,
            Premium = premium, CommissionablePremium = premium, CurrencyCode = "BDT",
            StartDateUtc = DateTime.UtcNow.AddDays(-30), EndDateUtc = DateTime.UtcNow.AddDays(330), RenewalDateUtc = DateTime.UtcNow.AddDays(330)
        };
        db.Policies.Add(policy);
        await db.SaveChangesAsync();
        return policy;
    }

    private static async Task<T[]> RunConcurrent<T>(int count, Func<int, Task<T>> work)
    {
        using var gate = new ManualResetEventSlim(false);
        // Task.Run is essential: a bare async lambda would block the enumerating thread on gate.Wait().
        var tasks = Enumerable.Range(0, count).Select(i => Task.Run(async () =>
        {
            gate.Wait();
            return await work(i);
        })).ToList();
        gate.Set();
        return await Task.WhenAll(tasks);
    }

    private async Task<decimal> EarnedNetAsync(Guid policyId)
    {
        var db = await AdminDbAsync();
        return await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policyId).SumAsync(c => c.Amount);
    }

    [Fact]
    public async Task ConcurrentExactFitPayments_BothSucceed()
    {
        if (!Enabled) return;
        var policy = await FreshPolicyAsync(100000m);
        var amounts = new[] { 60000m, 40000m };
        var results = await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            return await s.Payments.RecordAsync(new PaymentRecordInput(
                policy.CustomerId, policy.Id, amounts[i], "BDT", PaymentMethod.BankTransfer,
                $"PG-EXACT-{i}", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
        });
        Assert.Equal(2, results.Select(r => r.Id).Distinct().Count());
        var db = await AdminDbAsync();
        Assert.Equal(100000m, await db.Payments.AsNoTracking().Where(p => p.PolicyId == policy.Id && p.Status == PaymentStatus.Recorded).SumAsync(p => p.Amount));
        Assert.Equal(2, await db.LedgerEntries.CountAsync(l => l.ReferenceType == nameof(Payment) && l.Type == LedgerEntryType.PremiumReceipt && l.Amount > 0 && db.Payments.Any(p => p.Id == l.ReferenceId && p.PolicyId == policy.Id)));
    }

    [Fact]
    public async Task ConcurrentOverpayments_ExactlyOneSucceeds_NoNegativeOutstandingNoOrphans()
    {
        if (!Enabled) return;
        var policy = await FreshPolicyAsync(100000m);
        var outcomes = await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            try
            {
                var payment = await s.Payments.RecordAsync(new PaymentRecordInput(
                    policy.CustomerId, policy.Id, 60000m, "BDT", PaymentMethod.BankTransfer,
                    $"PG-OVER-{i}", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
                return (Ok: true, Payment: (Payment?)payment, Error: (string?)null);
            }
            catch (BusinessException ex)
            {
                return (Ok: false, Payment: (Payment?)null, Error: ex.Message);
            }
        });
        Assert.Single(outcomes.Where(o => o.Ok));
        Assert.Single(outcomes.Where(o => !o.Ok));
        Assert.Contains("exceeds the outstanding", outcomes.First(o => !o.Ok).Error!);

        var db = await AdminDbAsync();
        var recorded = await db.Payments.AsNoTracking().Where(p => p.PolicyId == policy.Id && p.Status == PaymentStatus.Recorded).ToListAsync();
        Assert.Single(recorded);
        Assert.Equal(60000m, recorded[0].Amount);
        // No orphan ledger entries from the loser.
        Assert.Equal(1, await db.LedgerEntries.CountAsync(l => l.ReferenceType == nameof(Payment) && l.ReferenceId == recorded[0].Id && l.Type == LedgerEntryType.PremiumReceipt));
        Assert.Equal(0, await db.LedgerEntries.CountAsync(l => l.ReferenceType == nameof(Payment) && l.Type == LedgerEntryType.PremiumReceipt && !db.Payments.Any(p => p.Id == l.ReferenceId)));
        // Outstanding never negative.
        Assert.Equal(40000m, policy.Premium - recorded.Sum(p => p.Amount));
    }

    [Fact]
    public async Task ConcurrentPaymentsDifferentPolicies_BothSucceed()
    {
        if (!Enabled) return;
        var policyA = await FreshPolicyAsync(100000m);
        var policyB = await FreshPolicyAsync(100000m);
        var policies = new[] { policyA, policyB };
        var outcomes = await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            try
            {
                await s.Payments.RecordAsync(new PaymentRecordInput(
                    policies[i].CustomerId, policies[i].Id, 60000m, "BDT", PaymentMethod.BankTransfer,
                    $"PG-DIFF-{i}", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
                return true;
            }
            catch { return false; }
        });
        Assert.All(outcomes, ok => Assert.True(ok));
    }

    [Fact]
    public async Task ConcurrentSameIdempotencyKey_OneReceiptOnly()
    {
        if (!Enabled) return;
        var policy = await FreshPolicyAsync(100000m);
        var key = "pg-idem-" + Guid.NewGuid().ToString("N");
        var date = DateTime.UtcNow;
        var results = await RunConcurrent(2, async _ =>
        {
            var s = TenantScope();
            return await s.Payments.RecordAsync(new PaymentRecordInput(
                policy.CustomerId, policy.Id, 25000m, "BDT", PaymentMethod.BankTransfer,
                "PG-IDEM-1", date, null, key));
        });
        Assert.Equal(results[0].Id, results[1].Id);
        var db = await AdminDbAsync();
        Assert.Equal(1, await db.Payments.CountAsync(p => p.IdempotencyKey == key));
        Assert.Equal(1, await db.LedgerEntries.CountAsync(l => l.ReferenceId == results[0].Id && l.Type == LedgerEntryType.PremiumReceipt));
    }

    [Fact]
    public async Task ConcurrentRecognition_TwoPayments_TotalEntitlementExactlyOnce()
    {
        if (!Enabled) return;
        var policy = await FreshPolicyAsync(100000m); // F = 15,000
        var s0 = TenantScope();
        var p1 = await s0.Payments.RecordAsync(new PaymentRecordInput(policy.CustomerId, policy.Id, 40000m, "BDT", PaymentMethod.BankTransfer, "PG-REC-1", DateTime.UtcNow.AddDays(-2), null, Guid.NewGuid().ToString("N")));
        var p2 = await s0.Payments.RecordAsync(new PaymentRecordInput(policy.CustomerId, policy.Id, 60000m, "BDT", PaymentMethod.BankTransfer, "PG-REC-2", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));

        var payments = new[] { p1, p2 };
        await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            // Re-load the payment inside this task's own context.
            var payment = await s.Db.Payments.FirstAsync(p => p.Id == payments[i].Id);
            return await s.Commissions.RecognizeForPaymentAsync(payment);
        });

        Assert.Equal(15000m, await EarnedNetAsync(policy.Id));
        var db = await AdminDbAsync();
        var entryIds = await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).Select(c => c.Id).ToListAsync();
        var ledgerNet = await db.LedgerEntries.AsNoTracking()
            .Where(l => entryIds.Contains(l.ReferenceId) && (l.Type == LedgerEntryType.CommissionEarned || l.Type == LedgerEntryType.CommissionReversal))
            .SumAsync(l => l.Amount);
        Assert.Equal(15000m, ledgerNet);
    }

    [Fact]
    public async Task ConcurrentRecognitionAndVoid_ConvergesToRemainingEntitlement()
    {
        if (!Enabled) return;
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var p1 = await s0.Payments.RecordAsync(new PaymentRecordInput(policy.CustomerId, policy.Id, 50000m, "BDT", PaymentMethod.BankTransfer, "PG-CV-1", DateTime.UtcNow.AddDays(-2), null, Guid.NewGuid().ToString("N")));
        var p2 = await s0.Payments.RecordAsync(new PaymentRecordInput(policy.CustomerId, policy.Id, 50000m, "BDT", PaymentMethod.BankTransfer, "PG-CV-2", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
        await s0.Commissions.RecognizeForPaymentAsync(p1);

        await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            if (i == 0)
            {
                var payment = await s.Db.Payments.FirstAsync(p => p.Id == p2.Id);
                return await s.Commissions.RecognizeForPaymentAsync(payment);
            }
            await s.Payments.VoidAsync(p1.Id, "pg concurrent void");
            return null;
        });

        // Only p2 remains valid (50% of premium) -> net entitlement 7,500 regardless of interleaving.
        Assert.Equal(7500m, await EarnedNetAsync(policy.Id));
        var db = await AdminDbAsync();
        decimal NetFor(Guid pid) => db.CommissionEntries.AsNoTracking().Where(c => c.PaymentId == pid).ToList().Sum(c => c.Amount);
        Assert.Equal(0m, NetFor(p1.Id));
        Assert.Equal(7500m, NetFor(p2.Id));
        var entryIds = await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).Select(c => c.Id).ToListAsync();
        var ledgerNet = await db.LedgerEntries.AsNoTracking()
            .Where(l => entryIds.Contains(l.ReferenceId) && (l.Type == LedgerEntryType.CommissionEarned || l.Type == LedgerEntryType.CommissionReversal))
            .SumAsync(l => l.Amount);
        Assert.Equal(7500m, ledgerNet);
    }

    [Fact]
    public async Task ConcurrentOwnerDeactivation_ExactlyOneSucceeds()
    {
        if (!Enabled) return;
        // Second owner in tenant A.
        Guid owner2Id;
        using (var scope = _factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var email = "owner2-" + Guid.NewGuid().ToString("N")[..6] + "@test.local";
            var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true, FullName = "Owner Two", TenantId = _ids.TenantA, IsActive = true };
            var created = await users.CreateAsync(user, "Test123!");
            Assert.True(created.Succeeded, string.Join(";", created.Errors.Select(e => e.Description)));
            await users.AddToRoleAsync(user, RoleNames.AgencyOwner);
            owner2Id = user.Id;
        }

        var ownerAId = _ids.OwnerAUserId;
        var emailById = new Dictionary<Guid, string> { [ownerAId] = "owner-a@test.local" };
        // owner2 email unknown here (generated above) — fetch it.
        using (var scope = _factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            emailById[owner2Id] = (await users.FindByIdAsync(owner2Id.ToString()))!.Email!;
        }

        var clientA = await HttpTestHelpers.LoginAsync(_factory, emailById[ownerAId], "Test123!");
        var clientB = await HttpTestHelpers.LoginAsync(_factory, emailById[owner2Id], "Test123!");
        var tokenA = await HttpTestHelpers.AntiforgeryTokenAsync(clientA, "/UsersAdmin");
        var tokenB = await HttpTestHelpers.AntiforgeryTokenAsync(clientB, "/UsersAdmin");
        var targets = new[] { owner2Id, ownerAId };
        var clients = new[] { clientA, clientB };
        var tokens = new[] { tokenA, tokenB };

        await RunConcurrent(2, async i =>
        {
            var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["id"] = targets[i].ToString(),
                ["__RequestVerificationToken"] = tokens[i]
            });
            var response = await clients[i].PostAsync("/UsersAdmin/ToggleActive", content);
            return (int)response.StatusCode;
        });

        var db = await AdminDbAsync();
        var owners = await db.Users.AsNoTracking()
            .Where(u => u.Id == ownerAId || u.Id == owner2Id)
            .Select(u => new { u.Id, u.IsActive })
            .ToListAsync();
        Assert.Equal(2, owners.Count);
        Assert.Single(owners.Where(o => !o.IsActive)); // exactly one deactivation won; the last-owner guard held for the other
        Assert.Single(owners.Where(o => o.IsActive));
    }
}
