using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrokerDesk.IntegrationTests;

/// <summary>
/// Round-3 PostgreSQL hardening proofs: xmin concurrency tokens actually detect stale writes,
/// carrier-payment allocation cannot over-allocate under concurrency, payment voiding is
/// single-winner, allocation reversal races stay consistent, and authorization revalidates
/// roles after acquiring the tenant lock. Gated on BROKERDESK_TEST_POSTGRES_BASE — when unset
/// the tests FAIL loudly (CI always sets it; a missing config must never look green).
/// </summary>
public class PostgresHardeningTests : IDisposable
{
    private readonly BrokerDeskTestFactory? _factory;
    private readonly SeededIds? _ids;
    private readonly string _databaseName = string.Empty;
    private readonly string _serverConnectionString = string.Empty;
    private static readonly string? BaseConnection = Environment.GetEnvironmentVariable("BROKERDESK_TEST_POSTGRES_BASE");

    public PostgresHardeningTests()
    {
        if (string.IsNullOrWhiteSpace(BaseConnection)) return;
        var builder = new NpgsqlConnectionStringBuilder(BaseConnection);
        _databaseName = "brokerdesk_hard_" + Guid.NewGuid().ToString("N")[..12];
        _serverConnectionString = new NpgsqlConnectionStringBuilder(BaseConnection) { Database = "postgres" }.ConnectionString;
        CreateDatabaseAsync().GetAwaiter().GetResult();
        builder.Database = _databaseName;
        _factory = new BrokerDeskTestFactory(builder.ConnectionString);
        _ids = TestSeed.SeedAsync(_factory.Services).GetAwaiter().GetResult();
    }

    private void RequirePostgres()
    {
        Assert.True(_factory is not null && _ids is not null,
            "BROKERDESK_TEST_POSTGRES_BASE is not set: PostgreSQL hardening tests require a real PostgreSQL database (CI supplies it).");
    }

    private BrokerDeskTestFactory Factory => _factory!;
    private SeededIds Ids => _ids!;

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
        try { _factory?.Dispose(); } catch { /* best effort */ }
        if (string.IsNullOrEmpty(_databaseName)) return;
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

    private sealed record Scoped(IServiceProvider Provider, AppDbContext Db, PaymentService Payments, CommissionService Commissions);

    private Scoped TenantScope()
    {
        var scope = Factory.Services.CreateScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenant.Set(Ids.TenantA, Ids.AgentAUserId, "pg-hard");
        return new Scoped(scope.ServiceProvider,
            scope.ServiceProvider.GetRequiredService<AppDbContext>(),
            scope.ServiceProvider.GetRequiredService<PaymentService>(),
            scope.ServiceProvider.GetRequiredService<CommissionService>());
    }

    private async Task<AppDbContext> AdminDbAsync()
    {
        var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().Set(null, null, "pg-hard-assert", isPlatformAdmin: true);
        return db;
    }

    private async Task<Policy> FreshPolicyAsync(decimal premium)
    {
        var scope = Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().Set(null, null, "pg-hard-seed", isPlatformAdmin: true);
        var carrier = new InsuranceCarrier { TenantId = Ids.TenantA, Name = "Hard Carrier", Code = "HARD" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(), Status = CarrierStatus.Active };
        db.Carriers.Add(carrier);
        await db.SaveChangesAsync();
        var number = "PO-HARD-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var policy = new Policy
        {
            TenantId = Ids.TenantA, Number = number, CarrierPolicyNumber = number,
            CustomerId = Ids.CustomerAId, CarrierId = carrier.Id, ProductId = Ids.ProductAId,
            AgentUserId = Ids.AgentAUserId, Status = PolicyStatus.Active, SumInsured = 1800000m,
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
        var tasks = Enumerable.Range(0, count).Select(i => Task.Run(async () =>
        {
            gate.Wait();
            return await work(i);
        })).ToList();
        gate.Set();
        return await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task Xmin_StaleUpdateIsDetected_AndTokenChangesOnSave()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);

        var s1 = TenantScope();
        var s2 = TenantScope();
        var p1 = await s1.Db.Policies.FirstAsync(p => p.Id == policy.Id);
        var p2 = await s2.Db.Policies.FirstAsync(p => p.Id == policy.Id);
        var xmin1 = s1.Db.Entry(p1).Property("xmin").CurrentValue;
        var xmin2 = s2.Db.Entry(p2).Property("xmin").CurrentValue;
        Assert.Equal(xmin1, xmin2);

        p1.Premium += 1000m;
        await s1.Db.SaveChangesAsync();
        var xminAfter = s1.Db.Entry(p1).Property("xmin").CurrentValue;
        Assert.NotEqual(xmin1, xminAfter); // system xmin changed automatically

        p2.Premium += 2000m;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => s2.Db.SaveChangesAsync());

        // Deployed schema: no physical RowVersion bytea column remains.
        var db = await AdminDbAsync();
        var rowVersionColumns = await db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*)::int AS \"Value\" FROM information_schema.columns WHERE table_name IN ('Policies','Payments','CommissionEntries') AND column_name = 'RowVersion'")
            .FirstAsync();
        Assert.Equal(0, rowVersionColumns);
    }

    [Fact]
    public async Task ConcurrentCarrierPayments_NeverOverAllocate()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m); // entitlement 15,000
        var s0 = TenantScope();
        var payment = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 100000m, "BDT", PaymentMethod.BankTransfer, "PG-ALLOC-1", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
        await s0.Commissions.RecognizeForPaymentAsync(payment);

        // Two concurrent 12,000 carrier payments against 15,000 owed: BOTH must be recorded
        // (carrier-row lock serialises them; the second allocates only the remaining 3,000).
        var carrierPayments = await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            return await s.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 12000m, "BDT", DateTime.UtcNow, $"PG-CARR-{i}", null);
        });

        // Exact expected persisted totals (no tolerance for either payment failing):
        Assert.Equal(2, carrierPayments.Select(c => c.Id).Distinct().Count());
        var db = await AdminDbAsync();
        var entry = await db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payment.Id && c.ReversesEntryId == null);
        var allocatedNet = await db.CommissionPaymentAllocations.AsNoTracking()
            .Where(a => a.CommissionEntryId == entry.Id && a.ReversedAtUtc == null).SumAsync(a => a.Amount);
        var received = await db.CommissionPayments.AsNoTracking().Where(p => p.CarrierId == policy.CarrierId).SumAsync(p => p.Amount);
        var unapplied = await db.CommissionPayments.AsNoTracking()
            .Where(p => p.CarrierId == policy.CarrierId)
            .Select(p => p.Amount - p.Allocations.Where(a => a.ReversedAtUtc == null).Sum(a => a.Amount))
            .SumAsync();
        Assert.Equal(24000m, received);       // total cash received
        Assert.Equal(15000m, allocatedNet);   // net allocated == entitlement exactly
        Assert.Equal(9000m, unapplied);       // surplus remains unapplied
        Assert.Equal(0m, allocatedNet - 15000m); // over-allocation
        Assert.Equal(CommissionStatus.Paid, entry.Status);
    }

    [Fact]
    public async Task ConcurrentCarrierPayments_ExactFitBothAllocateFully()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var payment = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 100000m, "BDT", PaymentMethod.BankTransfer, "PG-FIT-1", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
        await s0.Commissions.RecognizeForPaymentAsync(payment);

        await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            return await s.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 7500m, "BDT", DateTime.UtcNow, $"PG-FIT-C{i}", null);
        });

        var db = await AdminDbAsync();
        var entry = await db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payment.Id && c.ReversesEntryId == null);
        Assert.Equal(15000m, await db.CommissionPaymentAllocations.AsNoTracking()
            .Where(a => a.CommissionEntryId == entry.Id && a.ReversedAtUtc == null).SumAsync(a => a.Amount));
        Assert.Equal(CommissionStatus.Paid, entry.Status);
        Assert.Equal(0m, await db.CommissionPayments.AsNoTracking().Where(p => p.CarrierId == policy.CarrierId)
            .Select(p => p.Amount - p.Allocations.Where(a => a.ReversedAtUtc == null).Sum(a => a.Amount)).SumAsync());
    }

    [Fact]
    public async Task ConcurrentVoids_SamePayment_ExactlyOneReversal()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var payment = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 100000m, "BDT", PaymentMethod.BankTransfer, "PG-VOID-1", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
        await s0.Commissions.RecognizeForPaymentAsync(payment);

        var outcomes = await RunConcurrent(2, async _ =>
        {
            var s = TenantScope();
            try { await s.Payments.VoidAsync(payment.Id, "pg concurrent void"); return true; }
            catch (BusinessException) { return false; }
            catch (DbUpdateConcurrencyException) { return false; }
        });
        Assert.Single(outcomes, o => o);

        var db = await AdminDbAsync();
        Assert.Equal(1, await db.LedgerEntries.CountAsync(l => l.ReferenceId == payment.Id && l.Type == LedgerEntryType.PremiumReversal));
        Assert.Equal(0m, await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).SumAsync(c => c.Amount));
        Assert.Equal(PaymentStatus.Voided, (await db.Payments.AsNoTracking().FirstAsync(p => p.Id == payment.Id)).Status);
    }

    [Fact]
    public async Task ConcurrentVoidAndNewReceipt_TotalsConsistentEitherOrder()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var p1 = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 50000m, "BDT", PaymentMethod.BankTransfer, "PG-VR-1", DateTime.UtcNow.AddDays(-1), null, Guid.NewGuid().ToString("N")));
        await s0.Commissions.RecognizeForPaymentAsync(p1);

        await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            if (i == 0)
            {
                await s.Payments.VoidAsync(p1.Id, "pg void vs receipt");
                return true;
            }
            var payment = await s.Payments.RecordAsync(new PaymentRecordInput(
                policy.CustomerId, policy.Id, 30000m, "BDT", PaymentMethod.BankTransfer, "PG-VR-2", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
            await s.Commissions.RecognizeForPaymentAsync(payment);
            return true;
        });

        var db = await AdminDbAsync();
        var recordedSum = await db.Payments.AsNoTracking().Where(p => p.PolicyId == policy.Id && p.Status == PaymentStatus.Recorded).SumAsync(p => p.Amount);
        Assert.Equal(30000m, recordedSum);
        Assert.Equal(4500m, await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).SumAsync(c => c.Amount));
        Assert.Equal(1, await db.LedgerEntries.CountAsync(l => l.ReferenceId == p1.Id && l.Type == LedgerEntryType.PremiumReversal));
    }

    [Fact]
    public async Task AllocationReversalRacingNewAllocation_InvariantHolds()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var payment = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 100000m, "BDT", PaymentMethod.BankTransfer, "PG-ARR-1", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
        await s0.Commissions.RecognizeForPaymentAsync(payment);
        var firstCarrierPayment = await s0.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 15000m, "BDT", DateTime.UtcNow, "PG-ARR-C1", null);
        var allocationId = (await s0.Db.CommissionPaymentAllocations.AsNoTracking().FirstAsync(a => a.CommissionPaymentId == firstCarrierPayment.Id)).Id;

        await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            try
            {
                if (i == 0) await s.Commissions.ReverseAllocationAsync(allocationId, "pg race reversal");
                else await s.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 15000m, "BDT", DateTime.UtcNow, "PG-ARR-C2", null);
                return true;
            }
            catch (Exception ex) when (ex is BusinessException or DbUpdateConcurrencyException)
            {
                return false; // explicit safe rejection is acceptable; invariants below must still hold
            }
        });

        var db = await AdminDbAsync();
        var entry = await db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payment.Id && c.ReversesEntryId == null);
        var netAllocated = await db.CommissionPaymentAllocations.AsNoTracking()
            .Where(a => a.CommissionEntryId == entry.Id && a.ReversedAtUtc == null).SumAsync(a => a.Amount);
        var received = await db.CommissionPayments.AsNoTracking().Where(p => p.CarrierId == policy.CarrierId).SumAsync(p => p.Amount);
        var unapplied = received - netAllocated;
        var alloc1 = await db.CommissionPaymentAllocations.AsNoTracking().FirstAsync(a => a.CommissionPaymentId == firstCarrierPayment.Id);
        Assert.NotNull(alloc1.ReversedAtUtc); // the original allocation was reversed in every legal outcome

        // Exactly one of three fully-specified outcomes (no broad "either is fine" hiding):
        var settled = await db.CommissionEntries.AsNoTracking().FirstAsync(c => c.Id == entry.Id);
        if (received == 30000m && netAllocated == 15000m)
        {
            // Reversal won the entry lock first; the new payment then re-allocated in full.
            Assert.Equal(15000m, unapplied);
            Assert.Equal(CommissionStatus.Paid, settled.Status);
            Assert.Equal(2, await db.CommissionPaymentAllocations.CountAsync(a => a.CommissionEntryId == entry.Id));
        }
        else if (received == 30000m && netAllocated == 0m)
        {
            // Allocation won first (recorded 15,000 unapplied), then reversal reversed alloc1.
            Assert.Equal(30000m, unapplied);
            Assert.Equal(CommissionStatus.Recognized, settled.Status);
            Assert.Equal(1, await db.CommissionPaymentAllocations.CountAsync(a => a.CommissionEntryId == entry.Id));
        }
        else if (received == 15000m && netAllocated == 0m)
        {
            // New carrier payment was explicitly rejected on xmin conflict; reversal still applied.
            Assert.Equal(15000m, unapplied);
            Assert.Equal(CommissionStatus.Recognized, settled.Status);
        }
        else
        {
            Assert.Fail($"Inconsistent race outcome: received={received} netAllocated={netAllocated} unapplied={unapplied} status={settled.Status}");
        }
    }

    [Fact]
    public async Task AdminDeactivation_AfterConcurrentPromotion_RevalidatesOwnerRole()
    {
        RequirePostgres();
        // Fresh agent target created directly.
        Guid targetId;
        using (var scope = Factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var email = "promote-target-" + Guid.NewGuid().ToString("N")[..6] + "@test.local";
            var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true, FullName = "Promote Target", TenantId = Ids.TenantA, IsActive = true };
            Assert.True((await users.CreateAsync(user, "Test123!")).Succeeded);
            await users.AddToRoleAsync(user, RoleNames.Agent);
            targetId = user.Id;
        }

        // Promotion to AgencyOwner is a platform-administrator operation under the role matrix
        // (agency owners cannot assign AgencyOwner). Use the seeded platform administrator.
        var owner = await HttpTestHelpers.LoginAsync(Factory, "platform-admin@test.local", "Test123!");
        var admin = await HttpTestHelpers.LoginAsync(Factory, "admin-a@test.local", "Test123!");
        var ownerToken = await HttpTestHelpers.AntiforgeryTokenAsync(owner, "/UsersAdmin");
        var adminToken = await HttpTestHelpers.AntiforgeryTokenAsync(admin, "/UsersAdmin");

        // Platform administrator promotes target to AgencyOwner; wait until the promotion is
        // committed/visible (coordination by polling database state, not a fixed delay), then
        // the administrator — whose session predates the promotion — attempts deactivation.
        // The controller must reload roles after acquiring the tenant lock and refuse.
        var promote = await owner.PostAsync("/UsersAdmin/SetRole", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["id"] = targetId.ToString(), ["role"] = RoleNames.AgencyOwner, ["__RequestVerificationToken"] = ownerToken
        }));
        Assert.Equal(System.Net.HttpStatusCode.Redirect, promote.StatusCode);

        using (var scope = Factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var user = await users.FindByIdAsync(targetId.ToString());
            while (user is not null && !(await users.GetRolesAsync(user)).Contains(RoleNames.AgencyOwner) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
                user = await users.FindByIdAsync(targetId.ToString());
            }
            Assert.Contains(RoleNames.AgencyOwner, await users.GetRolesAsync(user!));
        }

        var deactivate = await admin.PostAsync("/UsersAdmin/ToggleActive", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["id"] = targetId.ToString(), ["__RequestVerificationToken"] = adminToken
        }));
        Assert.Equal(System.Net.HttpStatusCode.Redirect, deactivate.StatusCode);

        var db = await AdminDbAsync();
        var target = await db.Users.AsNoTracking().FirstAsync(u => u.Id == targetId);
        Assert.True(target.IsActive, "Administrator deactivated a user who had just been promoted to AgencyOwner (stale-role TOCTOU).");
    }

    [Fact]
    public async Task AllocationVsRebalance_VoidRacingCarrierPayment_ExactFinalState()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var payment = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 50000m, "BDT", PaymentMethod.BankTransfer, "PG-AVR-1", DateTime.UtcNow.AddDays(-2), null, Guid.NewGuid().ToString("N")));
        await s0.Commissions.RecognizeForPaymentAsync(payment); // 7,500 attributed
        var firstCarrier = await s0.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 7500m, "BDT", DateTime.UtcNow, "PG-AVR-C1", null);
        Assert.NotNull(firstCarrier);

        var outcomes = await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            try
            {
                if (i == 0) await s.Payments.VoidAsync(payment.Id, "pg alloc-vs-rebalance void");
                else await s.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 7500m, "BDT", DateTime.UtcNow, "PG-AVR-C2", null);
                return true;
            }
            catch (Exception ex) when (ex is BusinessException or DbUpdateConcurrencyException)
            {
                return false;
            }
        });

        // If the void lost an xmin race it must be retryable to the same converged state.
        if (!outcomes[0])
        {
            var sRetry = TenantScope();
            await sRetry.Payments.VoidAsync(payment.Id, "pg alloc-vs-rebalance void retry");
        }

        var db = await AdminDbAsync();
        // Exact final state regardless of interleaving:
        Assert.Equal(0m, await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).SumAsync(c => c.Amount));
        Assert.Equal(0m, await db.CommissionPaymentAllocations.AsNoTracking()
            .Where(a => a.CommissionEntry!.PolicyId == policy.Id && a.ReversedAtUtc == null).SumAsync(a => a.Amount));
        Assert.Equal(1, await db.CommissionPaymentAllocations.CountAsync(a => a.CommissionEntry!.PolicyId == policy.Id && a.ReversedAtUtc != null));
        var received = await db.CommissionPayments.AsNoTracking().Where(p => p.CarrierId == policy.CarrierId).SumAsync(p => p.Amount);
        Assert.Equal(15000m, received); // both carrier payments recorded (allocation never refuses cash)
        Assert.Equal(1, await db.CommissionEntries.CountAsync(c => c.PolicyId == policy.Id && c.ReversesEntryId != null && c.Amount == -7500m));
        Assert.Equal(1, await db.LedgerEntries.CountAsync(l => l.ReferenceType == nameof(Payment) && l.ReferenceId == payment.Id && l.Type == LedgerEntryType.PremiumReversal));
    }

    [Fact]
    public async Task RecognitionRacingEndorsement_ConvergesToCurrentAttribution()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m); // F=15,000 initially
        var s0 = TenantScope();
        var p1 = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 50000m, "BDT", PaymentMethod.BankTransfer, "PG-RYE-1", DateTime.UtcNow.AddDays(-1), null, Guid.NewGuid().ToString("N")));

        await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            if (i == 0)
            {
                var payment = await s.Db.Payments.FirstAsync(p => p.Id == p1.Id);
                return await s.Commissions.RecognizeForPaymentAsync(payment);
            }
            var svc = s.Provider.GetRequiredService<ProposalPolicyService>();
            await svc.AddEndorsementAsync(policy.Id, "Limit increase", "pg race endorsement", 100000m, "BDT", DateTime.UtcNow);
            return null;
        });

        // Complete the premium under the endorsed terms; recognition of p2 rebalances everything
        // to the CURRENT premium/commissionable terms (F = 30,000 on 200,000).
        var s2 = TenantScope();
        var p2 = await s2.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 150000m, "BDT", PaymentMethod.BankTransfer, "PG-RYE-2", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
        await s2.Commissions.RecognizeForPaymentAsync(p2);

        var db = await AdminDbAsync();
        Assert.Equal(30000m, await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).SumAsync(c => c.Amount));
        decimal NetFor(Guid pid) => db.CommissionEntries.AsNoTracking().Where(c => c.PaymentId == pid).ToList().Sum(c => c.Amount);
        Assert.Equal(7500m, NetFor(p1.Id));   // 30,000 × 50k/200k
        Assert.Equal(22500m, NetFor(p2.Id));  // remainder to cap
        Assert.Equal(200000m, (await db.Policies.AsNoTracking().FirstAsync(p => p.Id == policy.Id)).Premium);
    }

    [Fact]
    public async Task RecognitionRacingVoid_SamePayment_ConvergesToZero()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var p1 = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 50000m, "BDT", PaymentMethod.BankTransfer, "PG-RYV-1", DateTime.UtcNow.AddDays(-1), null, Guid.NewGuid().ToString("N")));

        await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            if (i == 0)
            {
                var payment = await s.Db.Payments.FirstAsync(p => p.Id == p1.Id);
                return await s.Commissions.RecognizeForPaymentAsync(payment);
            }
            await s.Payments.VoidAsync(p1.Id, "pg recognition-vs-void");
            return null;
        });

        var db = await AdminDbAsync();
        Assert.Equal(0m, await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).SumAsync(c => c.Amount));
        Assert.Equal(PaymentStatus.Voided, (await db.Payments.AsNoTracking().FirstAsync(p => p.Id == p1.Id)).Status);
        var entryIds = await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).Select(c => c.Id).ToListAsync();
        var ledgerNet = await db.LedgerEntries.AsNoTracking()
            .Where(l => entryIds.Contains(l.ReferenceId) && (l.Type == LedgerEntryType.CommissionEarned || l.Type == LedgerEntryType.CommissionReversal))
            .SumAsync(l => l.Amount);
        Assert.Equal(0m, ledgerNet);
        Assert.Equal(1, await db.LedgerEntries.CountAsync(l => l.ReferenceId == p1.Id && l.Type == LedgerEntryType.PremiumReversal));
    }
}
