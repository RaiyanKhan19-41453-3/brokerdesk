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
        tenant.Set(Ids.TenantA, Ids.FinanceAUserId, "pg-hard");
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
            try { await s.Payments.VoidAsync(payment.Id, "pg concurrent void"); return (true, (string?)null); }
            catch (BusinessException ex) { return (false, ex.Message); }
        });
        Assert.Single(outcomes, o => o.Item1);
        var loser = Assert.Single(outcomes, o => !o.Item1);
        Assert.Contains("Only a recorded payment can be voided", loser.Item2!);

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

        // Both operations must SUCCEED: the entry lock serialises them, after which the loser
        // legitimately sees the new state (reversal frees the entry for re-allocation, or the
        // allocation finds the entry already Paid and records the cash as unapplied).
        var raceOutcomes = await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            if (i == 0) { await s.Commissions.ReverseAllocationAsync(allocationId, "pg race reversal"); return true; }
            await s.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 15000m, "BDT", DateTime.UtcNow, "PG-ARR-C2", null);
            return true;
        });
        Assert.All(raceOutcomes, o => Assert.True(o));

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

        // Both original operations must succeed: void takes policy->payment->entry locks,
        // carrier settlement takes carrier->entry locks; neither waits on the other's first
        // lock while holding the second, so no deadlock or xmin-loss is expected either order.
        var outcomes = await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            if (i == 0) await s.Payments.VoidAsync(payment.Id, "pg alloc-vs-rebalance void");
            else await s.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 7500m, "BDT", DateTime.UtcNow, "PG-AVR-C2", null);
            return true;
        });
        Assert.All(outcomes, o => Assert.True(o));

        var db = await AdminDbAsync();
        // Exact final state regardless of interleaving:
        Assert.Equal(0m, await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).SumAsync(c => c.Amount));
        Assert.Equal(0m, await db.CommissionPaymentAllocations.AsNoTracking()
            .Where(a => a.CommissionEntry!.PolicyId == policy.Id && a.ReversedAtUtc == null).SumAsync(a => a.Amount));
        Assert.Equal(1, await db.CommissionPaymentAllocations.CountAsync(a => a.CommissionEntry!.PolicyId == policy.Id && a.ReversedAtUtc != null));
        var received = await db.CommissionPayments.AsNoTracking().Where(p => p.CarrierId == policy.CarrierId).SumAsync(p => p.Amount);
        Assert.Equal(15000m, received); // both carrier payments recorded (allocation never refuses cash)
        Assert.Equal(7500m, await db.CommissionAllocationReversals.AsNoTracking()
            .Where(r => r.Allocation!.CommissionEntry!.PolicyId == policy.Id).SumAsync(r => r.Amount));
        Assert.Equal(1, await db.CommissionEntries.CountAsync(c => c.PolicyId == policy.Id && c.ReversesEntryId != null && c.Amount == -7500m));
        Assert.Equal(1, await db.LedgerEntries.CountAsync(l => l.ReferenceType == nameof(Payment) && l.ReferenceId == payment.Id && l.Type == LedgerEntryType.PremiumReversal));
    }

    /// <summary>
    /// Deterministic endorsement-first interleaving: a test transaction holds the policy row
    /// lock and applies the endorsement uncommitted; recognition (separate scope) is started
    /// and MUST block on the policy lock (verified via pg_locks); the endorsement then commits,
    /// releasing recognition to read the NEW policy state. Assertions run immediately after the
    /// race with NO further recognition — a stale-read implementation would store the old
    /// commissionable premium (100,000 vs the endorsed 200,000) on the principal entry.
    /// </summary>
    [Fact]
    public async Task RecognitionAfterEndorsementCommit_UsesPostEndorsementPolicyState()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var p1 = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 50000m, "BDT", PaymentMethod.BankTransfer, "PG-RYE-1", DateTime.UtcNow.AddDays(-1), null, Guid.NewGuid().ToString("N")));

        // Test transaction: lock policy row, apply endorsement (uncommitted).
        var endorseScope = TenantScope();
        await using var endorseTx = endorseScope.Db.BeginTransaction();
        await endorseScope.Db.LockPolicyRowAsync(policy.Id);
        var tracked = await endorseScope.Db.Policies.Include(p => p.Endorsements).FirstAsync(p => p.Id == policy.Id);
        tracked.Premium += 100000m;
        tracked.CommissionablePremium += 100000m;
        tracked.UpdatedAtUtc = DateTime.UtcNow;
        endorseScope.Db.PolicyEndorsements.Add(new PolicyEndorsement
        {
            TenantId = policy.TenantId, PolicyId = policy.Id, Type = "Limit increase",
            Description = "pg deterministic endorsement", AdditionalPremium = 100000m, CurrencyCode = "BDT",
            EffectiveDateUtc = DateTime.UtcNow, CreatedByUserId = Ids.AgentAUserId
        });
        await endorseScope.Db.SaveChangesAsync();
        var holderPid = await endorseScope.Db.Database.SqlQuery<int>(
            $"SELECT pg_backend_pid() AS \"Value\"").FirstAsync();

        // Recognition on a dedicated thread (no sync-context capture): must block on the policy lock.
        // The worker pins its connection (opened and held on its scoped context) so recognition runs
        // on that exact backend; workerPid is captured from the held-open connection.
        using var recognitionDone = new ManualResetEventSlim(false);
        using var recognitionPidCaptured = new ManualResetEventSlim(false);
        int? workerPid = null;
        CommissionEntry? principal = null;
        Exception? recognitionError = null;
        var recognitionThread = new Thread(() =>
        {
            AppDbContext? workerDb = null;
            try
            {
                var s = TenantScope();
                workerDb = s.Db;
                workerDb.Database.OpenConnectionAsync().GetAwaiter().GetResult();
                workerPid = workerDb.Database.SqlQuery<int>(
                    $"SELECT pg_backend_pid() AS \"Value\"").FirstAsync().GetAwaiter().GetResult();
                recognitionPidCaptured.Set();
                var payment = s.Db.Payments.FirstAsync(p => p.Id == p1.Id).GetAwaiter().GetResult();
                principal = s.Commissions.RecognizeForPaymentAsync(payment).GetAwaiter().GetResult();
            }
            catch (Exception ex) { recognitionError = ex; }
            finally
            {
                try { workerDb?.Database.CloseConnectionAsync().GetAwaiter().GetResult(); }
                catch { /* best-effort connection cleanup */ }
                recognitionPidCaptured.Set();
                recognitionDone.Set();
            }
        });
        recognitionThread.IsBackground = true;
        recognitionThread.Start();
        Assert.True(recognitionPidCaptured.Wait(TimeSpan.FromSeconds(10)),
            $"Recognition worker never pinned/captured its backend PID (error={recognitionError?.Message}).");

        // Exact proof for THAT worker backend: executing the Policies FOR UPDATE, blocked by the
        // endorsement holder, holding an ungranted policy/transactionid lock.
        await using var assertDb = await AdminDbAsync();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var waiting = 0;
        string? diagnostic = null;
        while (workerPid.HasValue && DateTime.UtcNow < deadline && !recognitionDone.IsSet)
        {
            waiting = await assertDb.Database.SqlQuery<int>(
                $"SELECT COUNT(*)::int AS \"Value\" FROM pg_stat_activity a JOIN pg_locks l ON l.pid = a.pid WHERE a.pid = {workerPid.Value} AND a.datname = {_databaseName} AND a.query LIKE '%\"Policies\"%' AND a.query LIKE '%FOR UPDATE%' AND {holderPid} = ANY(pg_blocking_pids(a.pid)) AND NOT l.granted AND (l.locktype = 'transactionid' OR l.relation = '\"Policies\"'::regclass)")
                .FirstAsync();
            if (waiting >= 1) break;
            await Task.Delay(50);
        }
        if (waiting < 1 && workerPid.HasValue)
        {
            var activity = await assertDb.Database.SqlQuery<string>(
                $"SELECT COALESCE(a.state,'') || '|' || COALESCE(a.wait_event_type,'') || '|' || COALESCE(a.wait_event,'') || '|' || left(a.query, 100) AS \"Value\" FROM pg_stat_activity a WHERE a.pid = {workerPid.Value}")
                .FirstOrDefaultAsync();
            var blocking = await assertDb.Database.SqlQuery<string>(
                $"SELECT pg_blocking_pids({workerPid.Value})::text AS \"Value\"").FirstOrDefaultAsync();
            diagnostic = $"holderPid={holderPid}, workerPid={workerPid.Value}, workerActivity=[{activity}], pg_blocking_pids(worker)=[{blocking}]";
        }
        Assert.True(waiting >= 1,
            $"Exact recognition worker was not proven blocked by the endorsement holder (waiting={waiting}, workerPid={workerPid}, done={recognitionDone.IsSet}, error={recognitionError?.Message}, {diagnostic}).");

        await endorseTx.CommitAsync(); // endorsement commits first; recognition now reads new state
        Assert.True(recognitionDone.Wait(TimeSpan.FromSeconds(30)), "Recognition did not complete after endorsement commit.");
        Assert.Null(recognitionError);

        var fresh = await AdminDbAsync();
        var storedPrincipal = await fresh.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == p1.Id && c.ReversesEntryId == null);
        Assert.Equal(200000m, storedPrincipal.CommissionablePremium); // <- fails on stale pre-lock reads (100,000)
        Assert.Equal(200000m, (await fresh.Policies.AsNoTracking().FirstAsync(p => p.Id == policy.Id)).Premium);
        Assert.Equal(7500m, storedPrincipal.Amount); // 30,000 x 50k/200k under endorsed terms (product default 15% of 200k)
        Assert.Equal(7500m, await fresh.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).SumAsync(c => c.Amount));
        Assert.NotNull(principal);
        Assert.Equal(storedPrincipal.Id, principal!.Id);
    }

    /// <summary>Inverse ordering (recognition fully completes before endorsement starts): attribution snapshot uses pre-endorsement terms.</summary>
    [Fact]
    public async Task RecognitionBeforeEndorsement_UsesPreEndorsementSnapshot()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var p1 = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 50000m, "BDT", PaymentMethod.BankTransfer, "PG-RYE-INV-1", DateTime.UtcNow.AddDays(-1), null, Guid.NewGuid().ToString("N")));
        await s0.Commissions.RecognizeForPaymentAsync(p1);

        var svc = s0.Provider.GetRequiredService<ProposalPolicyService>();
        await svc.AddEndorsementAsync(policy.Id, "Limit increase", "pg inverse endorsement", 100000m, "BDT", DateTime.UtcNow);

        var db = await AdminDbAsync();
        var principal = await db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == p1.Id && c.ReversesEntryId == null);
        Assert.Equal(100000m, principal.CommissionablePremium); // snapshot at recognition time
        Assert.Equal(7500m, principal.Amount);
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

    [Fact]
    public async Task AllocationReversalConstraints_ReversedByDatabase()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var payment = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 100000m, "BDT", PaymentMethod.BankTransfer, "PG-CONSTRAINT-1", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
        await s0.Commissions.RecognizeForPaymentAsync(payment);
        var carrierPayment = await s0.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 15000m, "BDT", DateTime.UtcNow, "PG-CONSTRAINT-C1", null);
        var allocation = await s0.Db.CommissionPaymentAllocations.AsNoTracking().FirstAsync(a => a.CommissionPaymentId == carrierPayment.Id);

        async Task AssertRejectedAsync(string label, CommissionAllocationReversal bad)
        {
            var scope = TenantScope();
            scope.Db.CommissionAllocationReversals.Add(bad);
            var rejected = false;
            try { await scope.Db.SaveChangesAsync(); }
            // Database FK/check violations surface as DbUpdateException; the cross-tenant case is
            // additionally stopped earlier by write-side tenant validation. Either layer rejecting
            // is correct — but the row must not persist (asserted by the caller).
            catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException) { rejected = true; }
            Assert.True(rejected, $"{label}: reversal was not rejected");
            scope.Db.ChangeTracker.Clear();
        }

        CommissionAllocationReversal Bad(Guid allocationId, Guid entryId, Guid paymentId, Guid tenantId, decimal amount) => new()
        {
            TenantId = tenantId, AllocationId = allocationId, CommissionEntryId = entryId,
            CommissionPaymentId = paymentId, Amount = amount, CurrencyCode = "BDT", Reason = "constraint probe"
        };

        await AssertRejectedAsync("nonexistent allocation", Bad(Guid.NewGuid(), allocation.CommissionEntryId, allocation.CommissionPaymentId, Ids.TenantA, 100m));
        await AssertRejectedAsync("entry mismatch", Bad(allocation.Id, Guid.NewGuid(), allocation.CommissionPaymentId, Ids.TenantA, 100m));
        await AssertRejectedAsync("payment mismatch", Bad(allocation.Id, allocation.CommissionEntryId, Guid.NewGuid(), Ids.TenantA, 100m));
        await AssertRejectedAsync("cross-tenant", Bad(allocation.Id, allocation.CommissionEntryId, allocation.CommissionPaymentId, Ids.TenantB, 100m));
        await AssertRejectedAsync("zero amount", Bad(allocation.Id, allocation.CommissionEntryId, allocation.CommissionPaymentId, Ids.TenantA, 0m));
        await AssertRejectedAsync("negative amount", Bad(allocation.Id, allocation.CommissionEntryId, allocation.CommissionPaymentId, Ids.TenantA, -500m));

        var db = await AdminDbAsync();
        Assert.Equal(0, await db.CommissionAllocationReversals.CountAsync(r => r.AllocationId == allocation.Id));
        // And a valid reversal is accepted by the same schema.
        var okScope = TenantScope();
        okScope.Db.CommissionAllocationReversals.Add(Bad(allocation.Id, allocation.CommissionEntryId, allocation.CommissionPaymentId, Ids.TenantA, 100m));
        await okScope.Db.SaveChangesAsync();
        Assert.Equal(100m, await okScope.Db.CommissionAllocationReversals.AsNoTracking().Where(r => r.AllocationId == allocation.Id).SumAsync(r => r.Amount));
    }

    [Fact]
    public async Task PartialClawbackRacingCarrierAllocation_ExactTotalsEitherOrder()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var payment = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 100000m, "BDT", PaymentMethod.BankTransfer, "PG-PCRA-1", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
        await s0.Commissions.RecognizeForPaymentAsync(payment);
        var firstCarrier = await s0.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 15000m, "BDT", DateTime.UtcNow, "PG-PCRA-C1", null);
        var catalog = s0.Provider.GetRequiredService<CatalogService>();
        await catalog.CreateAgreementAsync(new CommissionAgreement
        {
            TenantId = Ids.TenantA, CarrierId = policy.CarrierId, Type = CommissionType.Percentage,
            Percent = 10m, CurrencyCode = "BDT", IsActive = true, EffectiveFromUtc = DateTime.UtcNow
        });

        await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            if (i == 0)
            {
                var pmt = await s.Db.Payments.FirstAsync(p => p.Id == payment.Id);
                await s.Commissions.RecognizeForPaymentAsync(pmt);
                return "rebalanced";
            }
            await s.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 5000m, "BDT", DateTime.UtcNow, "PG-PCRA-C2", null);
            return "allocated";
        });

        var db = await AdminDbAsync();
        var entry = await db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payment.Id && c.ReversesEntryId == null);
        var scope = TenantScope();
        Assert.Equal(10000m, await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).SumAsync(c => c.Amount));
        Assert.Equal(10000m, await scope.Commissions.GetAllocatedNetAsync(entry.Id));
        Assert.Equal(5000m, await db.CommissionAllocationReversals.AsNoTracking().Where(r => r.CommissionEntryId == entry.Id).SumAsync(r => r.Amount));
        Assert.Equal(20000m, await db.CommissionPayments.AsNoTracking().Where(p => p.CarrierId == policy.CarrierId).SumAsync(p => p.Amount));
        Assert.Equal(10000m, await scope.Commissions.GetUnappliedAsync(firstCarrier) + await scope.Commissions.GetUnappliedAsync(
            await db.CommissionPayments.AsNoTracking().FirstAsync(p => p.CarrierId == policy.CarrierId && p.Id != firstCarrier.Id)));
        _ = firstCarrier;
    }

    /// <summary>
    /// Partial entitlement reduction (agreement 15% -> 10%) races a manual allocation reversal.
    /// Both serial orders converge to the SAME exact totals (reversals = 15,000 in sum across
    /// 1-2 records, net allocated = 0, earned = 10,000), so assertions are exact with NO
    /// post-race repair recognition: rebalance-first writes a 5,000 partial reversal then the
    /// manual reversal takes the remaining 10,000; manual-first reverses 15,000 and the
    /// rebalance then finds no excess. Both operations must succeed (entry lock serialises).
    /// </summary>
    [Fact]
    public async Task PartialReversalRacingRebalance_TotalReversalExact()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var payment = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 100000m, "BDT", PaymentMethod.BankTransfer, "PG-PRRB-1", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
        await s0.Commissions.RecognizeForPaymentAsync(payment);
        var carrierPayment = await s0.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 15000m, "BDT", DateTime.UtcNow, "PG-PRRB-C1", null);
        var allocation = await s0.Db.CommissionPaymentAllocations.AsNoTracking().FirstAsync(a => a.CommissionPaymentId == carrierPayment.Id);
        var catalog = s0.Provider.GetRequiredService<CatalogService>();
        await catalog.CreateAgreementAsync(new CommissionAgreement
        {
            TenantId = Ids.TenantA, CarrierId = policy.CarrierId, Type = CommissionType.Percentage,
            Percent = 10m, CurrencyCode = "BDT", IsActive = true, EffectiveFromUtc = DateTime.UtcNow
        });

        var outcomes = await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            if (i == 0)
            {
                var pmt = await s.Db.Payments.FirstAsync(p => p.Id == payment.Id);
                await s.Commissions.RecognizeForPaymentAsync(pmt);
                return "rebalanced";
            }
            await s.Commissions.ReverseAllocationAsync(allocation.Id, "pg partial race manual reversal");
            return "reversed";
        });
        Assert.Equal(new[] { "rebalanced", "reversed" }.OrderBy(x => x), outcomes.OrderBy(x => x));

        // Primary assertions on persisted state via a FRESH context — no repair recognition first.
        var db = await AdminDbAsync();
        var entry = await db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payment.Id && c.ReversesEntryId == null);
        var totalReversed = await db.CommissionAllocationReversals.AsNoTracking().Where(r => r.AllocationId == allocation.Id).SumAsync(r => r.Amount);
        var netAllocated = await TenantScope().Commissions.GetAllocatedNetAsync(entry.Id);
        Assert.Equal(15000m, totalReversed);
        Assert.Equal(0m, netAllocated);
        Assert.Equal(10000m, await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).SumAsync(c => c.Amount));
        Assert.Equal(15000m, await TenantScope().Commissions.GetUnappliedAsync(carrierPayment));
        Assert.Equal(CommissionStatus.Recognized, entry.Status);
        Assert.Equal(15000m, allocation.Amount); // original allocation row preserved verbatim
        var entryIds = await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).Select(c => c.Id).ToListAsync();
        var ledgerNet = await db.LedgerEntries.AsNoTracking()
            .Where(l => entryIds.Contains(l.ReferenceId) && (l.Type == LedgerEntryType.CommissionEarned || l.Type == LedgerEntryType.CommissionReversal))
            .SumAsync(l => l.Amount);
        Assert.Equal(10000m, ledgerNet);
    }

    [Fact]
    public async Task PartialThenFullAndIncrease_SequentialExactAccountingOnPostgres()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s = TenantScope();
        var catalog = s.Provider.GetRequiredService<CatalogService>();
        var payment = await s.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 100000m, "BDT", PaymentMethod.BankTransfer, "PG-PTF-1", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
        await s.Commissions.RecognizeForPaymentAsync(payment);
        var carrierPayment = await s.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 15000m, "BDT", DateTime.UtcNow, "PG-PTF-C1", null);
        var allocation = await s.Db.CommissionPaymentAllocations.AsNoTracking().FirstAsync(a => a.CommissionPaymentId == carrierPayment.Id);

        async Task SetPercent(decimal percent)
        {
            await catalog.CreateAgreementAsync(new CommissionAgreement
            {
                TenantId = Ids.TenantA, CarrierId = policy.CarrierId, Type = CommissionType.Percentage,
                Percent = percent, CurrencyCode = "BDT", IsActive = true, EffectiveFromUtc = DateTime.UtcNow
            });
            var pmt = await s.Db.Payments.FirstAsync(p => p.Id == payment.Id);
            await s.Commissions.RecognizeForPaymentAsync(pmt);
        }

        await SetPercent(10m);
        Assert.Equal(5000m, await s.Db.CommissionAllocationReversals.AsNoTracking().Where(r => r.AllocationId == allocation.Id).SumAsync(r => r.Amount));
        Assert.Equal(10000m, await s.Commissions.GetAllocatedNetAsync(allocation.CommissionEntryId));

        // Manual reversal of the remaining net (full-remainder), then try again: second must fail.
        await s.Commissions.ReverseAllocationAsync(allocation.Id, "pg partial-then-full manual");
        Assert.Equal(15000m, await s.Db.CommissionAllocationReversals.AsNoTracking().Where(r => r.AllocationId == allocation.Id).SumAsync(r => r.Amount));
        Assert.Equal(0m, await s.Commissions.GetAllocatedNetAsync(allocation.CommissionEntryId));
        var ex = await Assert.ThrowsAsync<BusinessException>(() => s.Commissions.ReverseAllocationAsync(allocation.Id, "again"));
        Assert.Contains("fully reversed", ex.Message);

        // Entitlement increase does not resurrect reversed cash.
        await SetPercent(12m);
        Assert.Equal(12000m, await s.Db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).SumAsync(c => c.Amount));
        Assert.Equal(0m, await s.Commissions.GetAllocatedNetAsync(allocation.CommissionEntryId));
        Assert.Equal(15000m, await s.Db.CommissionAllocationReversals.AsNoTracking().Where(r => r.AllocationId == allocation.Id).SumAsync(r => r.Amount));
        Assert.Equal(15000m, await s.Commissions.GetUnappliedAsync(carrierPayment));
    }

    [Fact]
    public async Task ConcurrentDoubleReversal_OnlyOneFullReversalRecorded()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var payment = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 100000m, "BDT", PaymentMethod.BankTransfer, "PG-DREV-1", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
        await s0.Commissions.RecognizeForPaymentAsync(payment);
        var carrierPayment = await s0.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 15000m, "BDT", DateTime.UtcNow, "PG-DREV-C1", null);
        var allocation = await s0.Db.CommissionPaymentAllocations.AsNoTracking().FirstAsync(a => a.CommissionPaymentId == carrierPayment.Id);

        // Original outcomes captured with types: tenant+entry locks serialise the two reversals,
        // so the loser deterministically sees remaining net 0 and gets the business rejection.
        // A DbUpdateConcurrencyException here would be a defect (locks should prevent it).
        var outcomes = await RunConcurrent(2, async _ =>
        {
            var s = TenantScope();
            try { await s.Commissions.ReverseAllocationAsync(allocation.Id, "pg double reversal race"); return (true, (string?)null, (string?)null); }
            catch (BusinessException ex) { return (false, nameof(BusinessException), ex.Message); }
            catch (DbUpdateConcurrencyException ex) { return (false, nameof(DbUpdateConcurrencyException), ex.Message); }
        });
        Assert.Single(outcomes, o => o.Item1);
        var loser = Assert.Single(outcomes, o => !o.Item1);
        Assert.Equal(nameof(BusinessException), loser.Item2);
        Assert.Contains("fully reversed", loser.Item3!);

        var db = await AdminDbAsync();
        var reversals = await db.CommissionAllocationReversals.AsNoTracking().Where(r => r.AllocationId == allocation.Id).ToListAsync();
        Assert.Equal(15000m, reversals.Sum(r => r.Amount)); // exactly one full reversal, never twice
        Assert.Equal(15000m, (await db.CommissionPaymentAllocations.AsNoTracking().FirstAsync(a => a.Id == allocation.Id)).Amount); // original preserved
        Assert.Equal(0m, await TenantScope().Commissions.GetAllocatedNetAsync(allocation.CommissionEntryId));
        Assert.Equal(15000m, await TenantScope().Commissions.GetUnappliedAsync(carrierPayment));
    }

    [Fact]
    public async Task PartialReversalRacingRebalance_VoidConvergesExactlyOnce()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var payment = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 100000m, "BDT", PaymentMethod.BankTransfer, "PG-PRR-1", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
        await s0.Commissions.RecognizeForPaymentAsync(payment);
        var carrierPayment = await s0.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 15000m, "BDT", DateTime.UtcNow, "PG-PRR-C1", null);
        var allocation = await s0.Db.CommissionPaymentAllocations.AsNoTracking().FirstAsync(a => a.CommissionPaymentId == carrierPayment.Id);

        // Manual full reversal races the void-triggered rebalance. Lock protocol: void takes
        // tenant->policy->payment, then rebalance takes tenant(same tx)->entries; manual reversal
        // takes tenant->entry. Tenant lock serialises the two transactions entirely, and BOTH
        // operations must succeed in either order:
        //  - manual first: reverses 15,000; void's rebalance then finds no excess to reverse.
        //  - void first: rebalance reverses 15,000; manual then sees remaining net 0.
        // The second branch is the ONLY acceptable manual outcome other than success, and it is
        // asserted explicitly below — no retry is performed before the primary assertions.
        var outcomes = await RunConcurrent(2, async i =>
        {
            var s = TenantScope();
            try
            {
                if (i == 0) await s.Commissions.ReverseAllocationAsync(allocation.Id, "pg manual reversal race");
                else await s.Payments.VoidAsync(payment.Id, "pg void race");
                return (true, (string?)null, (string?)null);
            }
            catch (BusinessException ex) { return (false, nameof(BusinessException), ex.Message); }
            catch (DbUpdateConcurrencyException ex) { return (false, nameof(DbUpdateConcurrencyException), ex.Message); }
        });
        Assert.True(outcomes[1].Item1, $"Void must succeed in either serial order (got {outcomes[1].Item2}: {outcomes[1].Item3})");
        if (!outcomes[0].Item1)
        {
            Assert.Equal(nameof(BusinessException), outcomes[0].Item2);
            Assert.Contains("fully reversed", outcomes[0].Item3!);
        }

        var db = await AdminDbAsync();
        var reversals = await db.CommissionAllocationReversals.AsNoTracking().Where(r => r.AllocationId == allocation.Id).ToListAsync();
        Assert.Equal(15000m, reversals.Sum(r => r.Amount));
        Assert.Equal(0m, await TenantScope().Commissions.GetAllocatedNetAsync(allocation.CommissionEntryId));
        Assert.Equal(0m, await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).SumAsync(c => c.Amount));
        Assert.Equal(15000m, await TenantScope().Commissions.GetUnappliedAsync(carrierPayment));
        Assert.Equal(1, await db.LedgerEntries.CountAsync(l => l.ReferenceId == payment.Id && l.Type == LedgerEntryType.PremiumReversal));
    }

    [Fact]
    public async Task ConcurrentDoubleRebalance_PartialReversalExactlyOnce()
    {
        RequirePostgres();
        var policy = await FreshPolicyAsync(100000m);
        var s0 = TenantScope();
        var payment = await s0.Payments.RecordAsync(new PaymentRecordInput(
            policy.CustomerId, policy.Id, 100000m, "BDT", PaymentMethod.BankTransfer, "PG-CDR-1", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
        await s0.Commissions.RecognizeForPaymentAsync(payment);
        var carrierPayment = await s0.Commissions.RecordCarrierPaymentAsync(policy.CarrierId, 15000m, "BDT", DateTime.UtcNow, "PG-CDR-C1", null);
        var allocation = await s0.Db.CommissionPaymentAllocations.AsNoTracking().FirstAsync(a => a.CommissionPaymentId == carrierPayment.Id);
        var catalog = s0.Provider.GetRequiredService<CatalogService>();
        await catalog.CreateAgreementAsync(new CommissionAgreement
        {
            TenantId = Ids.TenantA, CarrierId = policy.CarrierId, Type = CommissionType.Percentage,
            Percent = 10m, CurrencyCode = "BDT", IsActive = true, EffectiveFromUtc = DateTime.UtcNow
        });

        // Two concurrent recognitions both rebalance 15,000 -> 10,000. Policy+entry locks serialise
        // them; the second must observe the first's adjustment and create nothing.
        await RunConcurrent(2, async _ =>
        {
            var s = TenantScope();
            var pmt = await s.Db.Payments.FirstAsync(p => p.Id == payment.Id);
            return await s.Commissions.RecognizeForPaymentAsync(pmt);
        });

        var db = await AdminDbAsync();
        var entry = await db.CommissionEntries.AsNoTracking().FirstAsync(c => c.PaymentId == payment.Id && c.ReversesEntryId == null);
        Assert.Equal(5000m, await db.CommissionAllocationReversals.AsNoTracking().Where(r => r.AllocationId == allocation.Id).SumAsync(r => r.Amount));
        Assert.Equal(1, await db.CommissionAllocationReversals.CountAsync(r => r.AllocationId == allocation.Id));
        Assert.Equal(10000m, await TenantScope().Commissions.GetAllocatedNetAsync(entry.Id));
        Assert.Equal(10000m, await db.CommissionEntries.AsNoTracking().Where(c => c.PolicyId == policy.Id).SumAsync(c => c.Amount));
        Assert.Equal(1, await db.CommissionEntries.CountAsync(c => c.PolicyId == policy.Id && c.ReversesEntryId != null));
    }

    [Fact]
    public async Task ConcurrentIssuance_ExactlyOnePolicyAndHistory()
    {
        RequirePostgres();
        // Setup through services: quotation -> manual offer -> present -> accept -> proposal -> approved.
        var s0 = TenantScope();
        var quotations = s0.Provider.GetRequiredService<QuotationService>();
        var proposals = s0.Provider.GetRequiredService<ProposalPolicyService>();
        var quotation = await quotations.CreateAsync(new QuotationCreate(
            Ids.CustomerAId, Ids.ProductAId, BusinessLine.Motor, 1800000m, "BDT", "pg issuance setup", DateTime.UtcNow.AddDays(7), 14));
        var option = await quotations.AddManualOptionAsync(quotation.Id, new OptionManualInput(
            Ids.CarrierAId, "PG-ISS-QUOTE", 10000m, 0m, 500m, 0m, 1000m, 1800000m, "cover", "excl", DateTime.UtcNow.AddDays(14)));
        await quotations.MarkPresentedAsync(quotation.Id);
        await quotations.AcceptAsync(quotation.Id, option.Id, "pg issuance accept");
        var proposal = await proposals.CreateFromQuotationAsync(quotation.Id, "checklist");
        await proposals.TransitionAsync(proposal.Id, ProposalStatus.Submitted, "PG-ISS-PROP", "submitted");
        await proposals.TransitionAsync(proposal.Id, ProposalStatus.Approved, "PG-ISS-PROP", "carrier approved (pg test)");

        var policies = await RunConcurrent(2, async _ =>
        {
            var s = TenantScope();
            var svc = s.Provider.GetRequiredService<ProposalPolicyService>();
            return await svc.IssuePolicyAsync(proposal.Id, "PG-ISS-POL-1", DateTime.UtcNow, 12);
        });
        Assert.Equal(policies[0].Id, policies[1].Id);

        var db = await AdminDbAsync();
        var stored = await db.Policies.AsNoTracking().Where(p => p.ProposalId == proposal.Id).ToListAsync();
        Assert.Single(stored);
        Assert.Equal(10500m, stored[0].Premium);
        Assert.Equal(quotation.Id, stored[0].QuotationId);
        Assert.Equal(1, await db.PolicyHistories.CountAsync(h => h.PolicyId == stored[0].Id && h.Action == "Issued"));
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.Action == "Policy.Issue" && a.EntityId == stored[0].Id.ToString()));
    }

    [Fact]
    public async Task DemotionRacingClaimTransition_RevalidatesAfterTenantLock()
    {
        RequirePostgres();
        // Dedicated claims officer whose session predates the demotion.
        Guid officerId;
        var officerEmail = "race-claims-" + Guid.NewGuid().ToString("N")[..6] + "@test.local";
        using (var scope = Factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser { UserName = officerEmail, Email = officerEmail, EmailConfirmed = true, FullName = "Race Claims", TenantId = Ids.TenantA, IsActive = true };
            Assert.True((await users.CreateAsync(user, "Test123!")).Succeeded);
            await users.AddToRoleAsync(user, RoleNames.ClaimsOfficer);
            officerId = user.Id;
        }
        var officerClient = await HttpTestHelpers.LoginAsync(Factory, officerEmail, "Test123!");
        var token = await HttpTestHelpers.AntiforgeryTokenAsync(officerClient, $"/Claims/Details/{Ids.ClaimAId}");
        Assert.Equal(System.Net.HttpStatusCode.OK, (await officerClient.GetAsync($"/Claims/Details/{Ids.ClaimAId}")).StatusCode);

        // Hold the tenant lock in a test transaction; the transition request must block on it.
        var lockScope = TenantScope();
        await using var lockTx = lockScope.Db.BeginTransaction();
        await lockScope.Db.LockTenantRowAsync(Ids.TenantA);
        var holderPid = await lockScope.Db.Database.SqlQuery<int>(
            $"SELECT pg_backend_pid() AS \"Value\"").FirstAsync();

        using var transitionDone = new ManualResetEventSlim(false);
        System.Net.HttpStatusCode? transitionStatus = null;
        Exception? transitionError = null;
        var thread = new Thread(() =>
        {
            try
            {
                var content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["status"] = "SubmittedToInsurer", ["insurerReference"] = "PG-RACE-CL", ["notes"] = "racing transition",
                    ["__RequestVerificationToken"] = token
                });
                var response = officerClient.PostAsync($"/Claims/Transition/{Ids.ClaimAId}", content).GetAwaiter().GetResult();
                transitionStatus = response.StatusCode;
            }
            catch (Exception ex) { transitionError = ex; }
            finally { transitionDone.Set(); }
        });
        thread.IsBackground = true;
        thread.Start();

        // The transition runs inside the test server, so its backend cannot be pinned from here
        // (and no production test hook will be added for this). Proof is by exact exclusion in this
        // test's isolated database: poll until there is EXACTLY ONE session — excluding holder and
        // poller backends — that PostgreSQL reports as blocked by holderPid while executing the
        // Tenants FOR UPDATE with an ungranted lock. No other operation is started in the window
        // (login/details completed before the lock; demotion happens only after this proof), so
        // that unique candidate can only be the transition request's backend.
        await using var assertDb = await AdminDbAsync();
        // Pin the poller connection so assertPid stays the excluded backend for every poll query.
        await assertDb.Database.OpenConnectionAsync();
        var assertPid = await assertDb.Database.SqlQuery<int>(
            $"SELECT pg_backend_pid() AS \"Value\"").FirstAsync();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var candidates = 0;
        string? diagnostic = null;
        while (DateTime.UtcNow < deadline && !transitionDone.IsSet)
        {
            // Candidate = session executing the Tenants FOR UPDATE with an ungranted lock that is
            // either (a) a transactionid wait PostgreSQL reports as blocked by holderPid
            // (pg_blocking_pids — the operative branch; an instrumented run dumped the waiter's
            // ungranted transactionid lock with xid = holder backend_xid and
            // pg_blocking_pids(waiter) = {holderPid}), or (b) an ungranted tuple lock on Tenants
            // whose exact lock identity (relation, page, tuple) matches a GRANTED tuple lock held
            // by holderPid — same lock object, not merely any granted holder lock. Branch (b) is
            // retained for the tuple-wait form observed once under load, where pg_blocking_pids
            // does not surface the blocker; it never counts without the identity match.
            candidates = await assertDb.Database.SqlQuery<int>(
                $"SELECT COUNT(DISTINCT a.pid)::int AS \"Value\" FROM pg_stat_activity a JOIN pg_locks l ON l.pid = a.pid WHERE a.datname = {_databaseName} AND a.pid <> {holderPid} AND a.pid <> {assertPid} AND a.query LIKE '%\"Tenants\"%' AND a.query LIKE '%FOR UPDATE%' AND NOT l.granted AND ((l.locktype = 'transactionid' AND {holderPid} = ANY(pg_blocking_pids(a.pid))) OR (l.locktype = 'tuple' AND l.relation = '\"Tenants\"'::regclass AND EXISTS (SELECT 1 FROM pg_locks h WHERE h.pid = {holderPid} AND h.granted AND h.locktype = 'tuple' AND h.relation = l.relation AND h.page = l.page AND h.tuple = l.tuple)))")
                .FirstAsync();
            if (candidates == 1) break;
            await Task.Delay(50);
        }
        if (candidates != 1)
        {
            var rows = await assertDb.Database.SqlQuery<string>(
                $"SELECT a.pid || '|' || COALESCE(a.state,'') || '|' || COALESCE(a.wait_event_type,'') || '|' || COALESCE(a.wait_event,'') || '|' || pg_blocking_pids(a.pid)::text || '|' || left(a.query, 100) AS \"Value\" FROM pg_stat_activity a WHERE a.datname = {_databaseName} AND a.pid <> {assertPid}")
                .ToListAsync();
            diagnostic = $"holderPid={holderPid}, assertPid={assertPid}, activity=[{string.Join(" ;; ", rows)}]";
        }
        Assert.True(candidates == 1,
            $"Transition was not proven as the unique session blocked by the held tenant lock (candidates={candidates}, done={transitionDone.IsSet}, error={transitionError?.Message}, {diagnostic}).");

        // Demote the officer in the database (commits independently; role rows are not tenant-locked).
        using (var scope = Factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var officer = await users.FindByIdAsync(officerId.ToString());
            Assert.NotNull(officer);
            await users.RemoveFromRoleAsync(officer!, RoleNames.ClaimsOfficer);
            await users.AddToRoleAsync(officer!, RoleNames.FinanceOfficer);
        }

        await lockTx.CommitAsync(); // release: transition revalidates actor roles NOW and must refuse
        Assert.True(transitionDone.Wait(TimeSpan.FromSeconds(30)), "Transition did not complete after lock release.");
        Assert.Null(transitionError);
        Assert.Equal(System.Net.HttpStatusCode.Redirect, transitionStatus);

        var db = await AdminDbAsync();
        var claim = await db.Claims.AsNoTracking().FirstAsync(c => c.Id == Ids.ClaimAId);
        Assert.Equal(ClaimStatus.Reported, claim.Status);
        Assert.Equal(0, await db.ClaimHistories.CountAsync(h => h.ClaimId == Ids.ClaimAId));
        Assert.Equal(0, await db.AuditLogs.CountAsync(a => a.Action == "Claim.Transition" && a.EntityId == Ids.ClaimAId.ToString()));
    }

    /// <summary>
    /// Held-tenant-lock interleaving with exact worker identification. The holder transaction binds
    /// the tenant row lock on its own connection (holderPid captured there). The worker thread opens
    /// ITS scoped DbContext connection explicitly and holds it open, so EF Core must run the catalog
    /// service transaction on that same physical connection; workerPid is captured from that held-open
    /// connection (pg_backend_pid), never from a pooled connection that is returned and reselected.
    /// Proof requires, for that exact workerPid: pg_stat_activity shows it executing the Tenants
    /// FOR UPDATE statement, pg_blocking_pids(workerPid) contains holderPid, and pg_locks shows an
    /// ungranted lock for workerPid (transactionid wait, or tuple lock on Tenants). Only then is the
    /// actor mutated (whileBlocked) and the holder released. Bounded polling (20s) with diagnostics
    /// on timeout. The worker is a background thread and the holder transaction is disposed on every
    /// exit path, so a failed assertion releases the lock instead of hanging the test host; the
    /// worker's explicitly opened connection is closed in its finally block.
    /// </summary>
    private async Task<(bool Completed, Exception? Error)> RunCatalogWhileTenantLockedAsync(
        Guid actorUserId, Func<CatalogService, Task> work, Func<CancellationToken, Task> whileBlocked)
    {
        var holdScope = TenantScope();
        await using var holdTx = holdScope.Db.BeginTransaction();
        await holdScope.Db.LockTenantRowAsync(Ids.TenantA);
        var holderPid = await holdScope.Db.Database.SqlQuery<int>(
            $"SELECT pg_backend_pid() AS \"Value\"").FirstAsync();

        using var done = new ManualResetEventSlim(false);
        using var workerPidCaptured = new ManualResetEventSlim(false);
        int? workerPid = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            AppDbContext? workerDb = null;
            try
            {
                using var scope = Factory.Services.CreateScope();
                var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
                tenant.Set(Ids.TenantA, actorUserId, "pg-catalog-race");
                workerDb = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                // Pin the physical connection: an already-open connection is reused by EF Core for
                // this scoped context (including its transaction) instead of being returned to the
                // pool where the service transaction could silently select a different backend.
                workerDb.Database.OpenConnectionAsync().GetAwaiter().GetResult();
                workerPid = workerDb.Database.SqlQuery<int>(
                    $"SELECT pg_backend_pid() AS \"Value\"").FirstAsync().GetAwaiter().GetResult();
                workerPidCaptured.Set();
                var catalog = scope.ServiceProvider.GetRequiredService<CatalogService>();
                work(catalog).GetAwaiter().GetResult();
            }
            catch (Exception ex) { error = ex; }
            finally
            {
                try { workerDb?.Database.CloseConnectionAsync().GetAwaiter().GetResult(); }
                catch { /* best-effort connection cleanup; scope disposal follows */ }
                workerPidCaptured.Set();
                done.Set();
            }
        });
        thread.IsBackground = true;
        thread.Start();
        Assert.True(workerPidCaptured.Wait(TimeSpan.FromSeconds(10)),
            $"Catalog worker never pinned/captured its backend PID (error={error?.Message}).");

        await using var assertDb = await AdminDbAsync();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        var proven = 0;
        string? diagnostic = null;
        while (workerPid.HasValue && DateTime.UtcNow < deadline && !done.IsSet)
        {
            proven = await assertDb.Database.SqlQuery<int>(
                $"SELECT COUNT(*)::int AS \"Value\" FROM pg_stat_activity a JOIN pg_locks l ON l.pid = a.pid WHERE a.pid = {workerPid.Value} AND a.datname = {_databaseName} AND a.query LIKE '%\"Tenants\"%' AND a.query LIKE '%FOR UPDATE%' AND {holderPid} = ANY(pg_blocking_pids(a.pid)) AND NOT l.granted AND (l.locktype = 'transactionid' OR l.relation = '\"Tenants\"'::regclass)")
                .FirstAsync();
            if (proven >= 1) break;
            await Task.Delay(50);
        }
        if (proven < 1 && workerPid.HasValue)
        {
            var activity = await assertDb.Database.SqlQuery<string>(
                $"SELECT COALESCE(a.state,'') || '|' || COALESCE(a.wait_event_type,'') || '|' || COALESCE(a.wait_event,'') || '|' || left(a.query, 100) AS \"Value\" FROM pg_stat_activity a WHERE a.pid = {workerPid.Value}")
                .FirstOrDefaultAsync();
            var blocking = await assertDb.Database.SqlQuery<string>(
                $"SELECT pg_blocking_pids({workerPid.Value})::text AS \"Value\"")
                .FirstOrDefaultAsync();
            diagnostic = $"holderPid={holderPid}, workerPid={workerPid.Value}, workerActivity=[{activity}], pg_blocking_pids(worker)=[{blocking}]";
        }
        Assert.True(proven >= 1,
            $"Exact catalog worker was not proven blocked by the holder's tenant lock (proven={proven}, workerPid={workerPid}, done={done.IsSet}, error={error?.Message}, {diagnostic}).");

        await whileBlocked(default);
        await holdTx.CommitAsync();
        Assert.True(done.Wait(TimeSpan.FromSeconds(30)), "Catalog operation did not complete after lock release.");
        return (error is null, error);
    }

    private async Task<Guid> CreateActorUserAsync(string email, string role)
    {
        using var scope = Factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var user = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true, FullName = email, TenantId = Ids.TenantA, IsActive = true };
        Assert.True((await users.CreateAsync(user, "Test123!")).Succeeded);
        await users.AddToRoleAsync(user, role);
        return user.Id;
    }

    [Fact]
    public async Task CatalogCreateCarrier_DemotedWhileWaitingForTenantLock_RejectedNoRow()
    {
        RequirePostgres();
        var actorId = await CreateActorUserAsync("cat-race-demote@test.local", RoleNames.Agent);
        var carrierName = "Race Carrier " + Guid.NewGuid().ToString("N")[..6];
        var (ok, error) = await RunCatalogWhileTenantLockedAsync(actorId,
            catalog => catalog.CreateCarrierAsync(new CarrierUpsert(carrierName, "RACE" + Guid.NewGuid().ToString("N")[..4].ToUpperInvariant(), null, null, null, null, CarrierStatus.Active, null, null)),
            async _ =>
            {
                using var scope = Factory.Services.CreateScope();
                var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var user = await users.FindByIdAsync(actorId.ToString());
                await users.RemoveFromRoleAsync(user!, RoleNames.Agent);
                await users.AddToRoleAsync(user!, RoleNames.Customer);
            });
        Assert.False(ok);
        Assert.IsType<BusinessException>(error);
        Assert.Contains("no longer authorized", error!.Message);
        var db = await AdminDbAsync();
        Assert.False(await db.Carriers.AnyAsync(c => c.Name == carrierName));
        Assert.Equal(0, await db.AuditLogs.CountAsync(a => a.Action == "Carrier.Create" && a.Description == carrierName));
    }

    [Fact]
    public async Task CatalogUpdateProduct_DeactivatedWhileWaiting_RejectedUnchanged()
    {
        RequirePostgres();
        var actorId = await CreateActorUserAsync("cat-race-deact@test.local", RoleNames.Agent);
        var originalName = (await (await AdminDbAsync()).Products.AsNoTracking().FirstAsync(p => p.Id == Ids.ProductAId)).Name;
        Guid productId;
        await using (var db = await AdminDbAsync()) productId = (await db.Products.AsNoTracking().FirstAsync(p => p.Id == Ids.ProductAId)).Id;

        var (ok, error) = await RunCatalogWhileTenantLockedAsync(actorId,
            catalog => catalog.UpdateProductAsync(productId, new ProductUpsert(
                Ids.CarrierAId, "Should Not Persist", BusinessLine.Motor, null, null, null, null,
                1800000m, 100000m, 10000000m, 8500m, 14m, 1m, 500m, 15m, true)),
            async _ =>
            {
                var db = await AdminDbAsync();
                var user = await db.Users.FirstAsync(u => u.Id == actorId);
                user.IsActive = false;
                await db.SaveChangesAsync();
            });
        Assert.False(ok);
        Assert.IsType<BusinessException>(error);
        var db2 = await AdminDbAsync();
        Assert.Equal(originalName, (await db2.Products.AsNoTracking().FirstAsync(p => p.Id == productId)).Name);
        Assert.Equal(0, await db2.AuditLogs.CountAsync(a => a.Action == "Product.Update" && a.EntityId == productId.ToString()));
    }

    [Fact]
    public async Task CatalogCreateProduct_LockedWhileWaiting_RejectedNoRow()
    {
        RequirePostgres();
        var actorId = await CreateActorUserAsync("cat-race-lock@test.local", RoleNames.Agent);
        var productName = "Race Product " + Guid.NewGuid().ToString("N")[..6];
        var (ok, error) = await RunCatalogWhileTenantLockedAsync(actorId,
            catalog => catalog.CreateProductAsync(new ProductUpsert(
                Ids.CarrierAId, productName, BusinessLine.Motor, null, null, null, null,
                1000000m, 100000m, 5000000m, 5000m, 10m, 1m, 250m, 15m, true)),
            async _ =>
            {
                var db = await AdminDbAsync();
                var user = await db.Users.FirstAsync(u => u.Id == actorId);
                user.LockoutEnd = DateTimeOffset.UtcNow.AddHours(1);
                await db.SaveChangesAsync();
            });
        Assert.False(ok);
        Assert.IsType<BusinessException>(error);
        var db = await AdminDbAsync();
        Assert.False(await db.Products.AnyAsync(p => p.Name == productName));
    }

    [Fact]
    public async Task CatalogUpdateCarrier_DemotedWhileWaitingForTenantLock_RejectedUnchanged()
    {
        RequirePostgres();
        var actorId = await CreateActorUserAsync("cat-race-upd@test.local", RoleNames.Agent);
        var originalName = (await (await AdminDbAsync()).Carriers.AsNoTracking().FirstAsync(c => c.Id == Ids.CarrierAId)).Name;

        var (ok, error) = await RunCatalogWhileTenantLockedAsync(actorId,
            catalog => catalog.UpdateCarrierAsync(Ids.CarrierAId, new CarrierUpsert(
                "Should Not Persist", "SHOULDNOT", null, null, null, null, CarrierStatus.Inactive, null, null)),
            async _ =>
            {
                using var scope = Factory.Services.CreateScope();
                var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var user = await users.FindByIdAsync(actorId.ToString());
                await users.RemoveFromRoleAsync(user!, RoleNames.Agent);
                await users.AddToRoleAsync(user!, RoleNames.Customer);
            });
        Assert.False(ok);
        Assert.IsType<BusinessException>(error);
        Assert.Contains("no longer authorized", error!.Message);
        var db = await AdminDbAsync();
        var carrier = await db.Carriers.AsNoTracking().FirstAsync(c => c.Id == Ids.CarrierAId);
        Assert.Equal(originalName, carrier.Name);
        Assert.Equal(0, await db.AuditLogs.CountAsync(a => a.Action == "Carrier.Update" && a.EntityId == Ids.CarrierAId.ToString()));
    }

    [Fact]
    public async Task IssuanceUnrelatedUniqueViolation_PropagatesAndCreatesNothing()
    {
        RequirePostgres();
        // Build an approved proposal through the service lifecycle.
        var s0 = TenantScope();
        var quotations = s0.Provider.GetRequiredService<QuotationService>();
        var proposals = s0.Provider.GetRequiredService<ProposalPolicyService>();
        var quotation = await quotations.CreateAsync(new QuotationCreate(
            Ids.CustomerAId, Ids.ProductAId, BusinessLine.Motor, 1800000m, "BDT", "pg issuance failure setup", DateTime.UtcNow.AddDays(7), 14));
        var option = await quotations.AddManualOptionAsync(quotation.Id, new OptionManualInput(
            Ids.CarrierAId, "PG-ISSF-QUOTE", 10000m, 0m, 500m, 0m, 1000m, 1800000m, "cover", "excl", DateTime.UtcNow.AddDays(14)));
        await quotations.MarkPresentedAsync(quotation.Id);
        await quotations.AcceptAsync(quotation.Id, option.Id, "accepted");
        var proposal = await proposals.CreateFromQuotationAsync(quotation.Id, "checklist");
        await proposals.TransitionAsync(proposal.Id, ProposalStatus.Submitted, "PG-ISSF-PROP", "submitted");
        await proposals.TransitionAsync(proposal.Id, ProposalStatus.Approved, "PG-ISSF-PROP", "carrier approved (pg test)");

        // Reset the policy sequence so the next issuance collides on NUMBER (a different
        // unique constraint than the expected (TenantId, ProposalId) race).
        var first = await proposals.IssuePolicyAsync(proposal.Id, "PG-ISSF-POL-1", DateTime.UtcNow, 12);
        var suffix = int.Parse(first.Number.Split('-').Last());
        await using (var db = await AdminDbAsync())
        {
            var seq = await db.TenantSequences.FirstAsync(s => s.TenantId == Ids.TenantA && s.SequenceName == NumberService.Policy);
            seq.NextValue = suffix - 1;
            await db.SaveChangesAsync();
        }

        // Second proposal (same quotation flow) whose issuance will hit the number collision.
        var quotation2 = await quotations.CreateAsync(new QuotationCreate(
            Ids.CustomerAId, Ids.ProductAId, BusinessLine.Motor, 1800000m, "BDT", "pg issuance failure setup 2", DateTime.UtcNow.AddDays(7), 14));
        var option2 = await quotations.AddManualOptionAsync(quotation2.Id, new OptionManualInput(
            Ids.CarrierAId, "PG-ISSF-QUOTE-2", 10000m, 0m, 500m, 0m, 1000m, 1800000m, "cover", "excl", DateTime.UtcNow.AddDays(14)));
        await quotations.MarkPresentedAsync(quotation2.Id);
        await quotations.AcceptAsync(quotation2.Id, option2.Id, "accepted 2");
        var proposal2 = await proposals.CreateFromQuotationAsync(quotation2.Id, "checklist");
        await proposals.TransitionAsync(proposal2.Id, ProposalStatus.Submitted, "PG-ISSF-PROP-2", "submitted");
        await proposals.TransitionAsync(proposal2.Id, ProposalStatus.Approved, "PG-ISSF-PROP-2", "carrier approved (pg test)");

        var s2 = TenantScope();
        var proposals2 = s2.Provider.GetRequiredService<ProposalPolicyService>();
        await Assert.ThrowsAsync<DbUpdateException>(() =>
            proposals2.IssuePolicyAsync(proposal2.Id, "PG-ISSF-POL-2", DateTime.UtcNow, 12));

        var verifyDb = await AdminDbAsync();
        Assert.Equal(0, await verifyDb.Policies.CountAsync(p => p.ProposalId == proposal2.Id));
        Assert.Equal(0, await verifyDb.AuditLogs.CountAsync(a => a.Action == "Policy.Issue" && a.EntityType == "Policy" && a.Description != null && a.Description.Contains(proposal2.Id.ToString())));
        Assert.Equal(1, await verifyDb.Policies.CountAsync(p => p.ProposalId == proposal.Id));
    }

    [Fact]
    public async Task SchemaIntegrity_NoDuplicateUniquesAndConstraintsEnforced()
    {
        RequirePostgres();
        var db = await AdminDbAsync();

        async Task<int> ConstraintCountAsync(string table, string def) => await db.Database.SqlQuery<int>(
            $"SELECT COUNT(*)::int AS \"Value\" FROM pg_constraint c JOIN pg_class rel ON rel.oid = c.conrelid WHERE rel.relname = {table} AND pg_get_constraintdef(c.oid) = {def}")
            .FirstAsync();

        // Exact alternate-key constraints retained (they back the composite FK principal keys).
        Assert.Equal(1, await ConstraintCountAsync("Carriers", "UNIQUE (\"Id\", \"TenantId\")"));
        Assert.Equal(1, await ConstraintCountAsync("CommissionPayments", "UNIQUE (\"Id\", \"TenantId\")"));
        Assert.Equal(1, await ConstraintCountAsync("CommissionEntries", "UNIQUE (\"Id\", \"TenantId\")"));
        Assert.Equal(1, await ConstraintCountAsync("CommissionPaymentAllocations",
            "UNIQUE (\"Id\", \"CommissionEntryId\", \"CommissionPaymentId\", \"TenantId\")"));

        // The four redundant explicit unique indexes are absent (exact names; allocations truncated at 63 bytes).
        var redundant = await db.Database.SqlQuery<int>(
            $"SELECT COUNT(*)::int AS \"Value\" FROM pg_indexes WHERE indexname IN ('IX_Carriers_Id_TenantId','IX_CommissionPayments_Id_TenantId','IX_CommissionEntries_Id_TenantId') OR indexname LIKE 'IX_CommissionPaymentAllocations_Id%' AND indexdef LIKE '%UNIQUE%'")
            .FirstAsync();
        Assert.Equal(0, redundant);

        // Composite foreign keys still defined exactly as required.
        Assert.Equal(1, await ConstraintCountAsync("Products",
            "FOREIGN KEY (\"CarrierId\", \"TenantId\") REFERENCES \"Carriers\"(\"Id\", \"TenantId\") ON DELETE RESTRICT"));
        Assert.Equal(1, await ConstraintCountAsync("CommissionPaymentAllocations",
            "FOREIGN KEY (\"CommissionEntryId\", \"TenantId\") REFERENCES \"CommissionEntries\"(\"Id\", \"TenantId\") ON DELETE RESTRICT"));
        Assert.Equal(1, await ConstraintCountAsync("CommissionPaymentAllocations",
            "FOREIGN KEY (\"CommissionPaymentId\", \"TenantId\") REFERENCES \"CommissionPayments\"(\"Id\", \"TenantId\") ON DELETE RESTRICT"));
        Assert.Equal(1, await ConstraintCountAsync("CommissionAllocationReversals",
            "FOREIGN KEY (\"AllocationId\", \"CommissionEntryId\", \"CommissionPaymentId\", \"TenantId\") REFERENCES \"CommissionPaymentAllocations\"(\"Id\", \"CommissionEntryId\", \"CommissionPaymentId\", \"TenantId\") ON DELETE RESTRICT"));

        // Reversal-by-payment index added in round 15/16 is present.
        Assert.Equal(1, await db.Database.SqlQuery<int>(
            $"SELECT COUNT(*)::int AS \"Value\" FROM pg_indexes WHERE tablename = 'CommissionAllocationReversals' AND indexdef LIKE '%(\"CommissionPaymentId\")%'")
            .FirstAsync());

        // Positive-amount check constraints present on all four money tables.
        foreach (var (table, name) in new[]
        {
            ("Payments", "CK_Payments_Amount_Positive"),
            ("CommissionPayments", "CK_CommissionPayments_Amount_Positive"),
            ("CommissionPaymentAllocations", "CK_Allocations_Amount_Positive"),
            ("CommissionAllocationReversals", "CK_Reversals_Amount_Positive")
        })
        {
            Assert.Equal(1, await db.Database.SqlQuery<int>(
                $"SELECT COUNT(*)::int AS \"Value\" FROM pg_constraint c JOIN pg_class rel ON rel.oid = c.conrelid WHERE rel.relname = {table} AND c.conname = {name} AND c.contype = 'c'")
                .FirstAsync());
        }

        // Composite FK tenant consistency at the database level: a product referencing another
        // tenant's carrier is rejected by PostgreSQL itself, bypassing service validation.
        var foreignCarrierId = (await db.Carriers.AsNoTracking().FirstAsync(c => c.TenantId == Ids.TenantB)).Id;
        var badScope = TenantScope();
        badScope.Db.Products.Add(new InsuranceProduct
        {
            TenantId = Ids.TenantA, CarrierId = foreignCarrierId, Name = "FK Probe", BusinessLine = BusinessLine.Motor,
            DefaultSumInsured = 1000m, BasePremiumFlat = 100m, RatePerThousandOfSumInsured = 1m
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => badScope.Db.SaveChangesAsync());

        // Positive-amount check constraints enforced at the database level.
        var negScope = TenantScope();
        negScope.Db.Payments.Add(new Payment
        {
            TenantId = Ids.TenantA, ReceiptNumber = "RC-NEG-PROBE", CustomerId = Ids.CustomerAId,
            Amount = -5m, CurrencyCode = "BDT", Method = PaymentMethod.Cash, Status = PaymentStatus.Recorded
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => negScope.Db.SaveChangesAsync());

        var negScope2 = TenantScope();
        negScope2.Db.CommissionPayments.Add(new CommissionPayment
        {
            TenantId = Ids.TenantA, CarrierId = Ids.CarrierAId, Amount = -1m, CurrencyCode = "BDT"
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => negScope2.Db.SaveChangesAsync());

        // Allocation composite FKs: a valid same-tenant allocation persists (positive control),
        // while a raw cross-tenant tuple (TenantB allocation over TenantA entry/payment) and a
        // negative allocation are rejected by PostgreSQL itself (raw SQL bypasses EF validation).
        var probeEntry = new CommissionEntry
        {
            TenantId = Ids.TenantA, CarrierId = Ids.CarrierAId, Amount = 100m, RatePercent = 15m,
            CurrencyCode = "BDT", Status = CommissionStatus.Pending,
            IdempotencyKey = "schema-probe-" + Guid.NewGuid().ToString("N")
        };
        var probePayment = new CommissionPayment
        {
            TenantId = Ids.TenantA, CarrierId = Ids.CarrierAId, Amount = 1000m, CurrencyCode = "BDT"
        };
        db.CommissionEntries.Add(probeEntry);
        db.CommissionPayments.Add(probePayment);
        await db.SaveChangesAsync();
        var probeAllocation = new CommissionPaymentAllocation
        {
            TenantId = Ids.TenantA, CommissionEntryId = probeEntry.Id, CommissionPaymentId = probePayment.Id,
            Amount = 100m, CurrencyCode = "BDT"
        };
        db.CommissionPaymentAllocations.Add(probeAllocation);
        await db.SaveChangesAsync();
        Assert.True(await db.CommissionPaymentAllocations.AsNoTracking().AnyAsync(a => a.Id == probeAllocation.Id));

        var fkError = await Assert.ThrowsAsync<PostgresException>(async () =>
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO \"CommissionPaymentAllocations\" (\"Id\", \"TenantId\", \"CommissionEntryId\", \"CommissionPaymentId\", \"Amount\", \"CurrencyCode\", \"CreatedAtUtc\") VALUES ({Guid.NewGuid()}, {Ids.TenantB}, {probeEntry.Id}, {probePayment.Id}, {10m}, {"BDT"}, {DateTime.UtcNow})"));
        Assert.Equal("23503", fkError.SqlState); // foreign_key_violation: composite FK rejects the cross-tenant tuple
        var ckError = await Assert.ThrowsAsync<PostgresException>(async () =>
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO \"CommissionPaymentAllocations\" (\"Id\", \"TenantId\", \"CommissionEntryId\", \"CommissionPaymentId\", \"Amount\", \"CurrencyCode\", \"CreatedAtUtc\") VALUES ({Guid.NewGuid()}, {Ids.TenantA}, {probeEntry.Id}, {probePayment.Id}, {-1m}, {"BDT"}, {DateTime.UtcNow})"));
        Assert.Equal("23514", ckError.SqlState); // check_violation: positive-amount constraint

        db.CommissionPaymentAllocations.Remove(probeAllocation);
        db.CommissionEntries.Remove(probeEntry);
        db.CommissionPayments.Remove(probePayment);
        await db.SaveChangesAsync();
    }

    // ---- Round-39 tenant-locked reconciliation concurrency proofs (real PostgreSQL) ----

    private sealed class GatedStorage(IDocumentStorage inner) : IDocumentStorage
    {
        public Func<Task>? OnDeleteAsync;
        public Func<Task>? AfterSaveAsync;
        public async Task<string> SaveAsync(Guid tenantId, Stream content, string fileName, CancellationToken cancellationToken = default)
        {
            var path = await inner.SaveAsync(tenantId, content, fileName, cancellationToken);
            if (AfterSaveAsync is not null) await AfterSaveAsync();
            return path;
        }
        public Task<Stream> OpenReadAsync(string storagePath, CancellationToken cancellationToken = default) => inner.OpenReadAsync(storagePath, cancellationToken);
        public async Task DeleteAsync(string storagePath, CancellationToken cancellationToken = default)
        {
            if (OnDeleteAsync is not null) await OnDeleteAsync();
            await inner.DeleteAsync(storagePath, cancellationToken);
        }
        public Task<bool> ExistsAsync(string storagePath, CancellationToken cancellationToken = default) => inner.ExistsAsync(storagePath, cancellationToken);
        public async Task<DocumentDeleteOutcome> DeleteRegularFileAsync(string storagePath, CancellationToken cancellationToken = default)
        {
            if (OnDeleteAsync is not null) await OnDeleteAsync();
            return await inner.DeleteRegularFileAsync(storagePath, cancellationToken);
        }
        public Task<TenantFileListing> ListTenantFilesAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
            inner.ListTenantFilesAsync(tenantId, cancellationToken);
    }

    private sealed class GatedReadStreamPg(byte[] data, TaskCompletionSource started, TaskCompletionSource release) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        private bool _signalled;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_signalled) { _signalled = true; started.TrySetResult(); }
            await release.Task.WaitAsync(cancellationToken);
            return await _inner.ReadAsync(buffer, cancellationToken);
        }
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            await ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken);
    }

    private sealed class FailingReadStreamPg(byte[] firstChunk) : Stream
    {
        private int _step;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_step++ == 0)
            {
                var n = Math.Min(firstChunk.Length, buffer.Length);
                firstChunk.AsSpan(0, n).CopyTo(buffer.Span);
                return ValueTask.FromResult(n);
            }
            throw new IOException("simulated source failure (test)");
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(new Memory<byte>(buffer, offset, count), cancellationToken).AsTask();
    }

    private (IServiceProvider Provider, AppDbContext Db, ITenantContext Tenant) ScopeFor(Guid tenantId, Guid userId)
    {
        var scope = Factory.Services.CreateScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenant.Set(tenantId, userId, "pg-recon");
        return (scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<AppDbContext>(), tenant);
    }

    private DocumentService DocServiceFor(IServiceProvider provider, AppDbContext db, ITenantContext tenant, IDocumentStorage? storage = null) =>
        new((IApplicationDbContext)db, tenant,
            storage ?? provider.GetRequiredService<IDocumentStorage>(),
            provider.GetRequiredService<ITenantUserDirectory>(),
            provider.GetRequiredService<IDocumentScanner>());

    private string PlantAgedFile(Guid tenantId, string name, TimeSpan age)
    {
        var dir = Path.Combine(Factory.DocsPath, tenantId.ToString("D"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, "planted");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }

    private static async Task AwaitWithTimeout(Task task, string what)
    {
        var done = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30)));
        Assert.True(done == task, $"{what} did not complete within 30s");
        await task;
    }

    private static async Task<T> AwaitWithTimeout<T>(Task<T> task, string what)
    {
        var done = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30)));
        Assert.True(done == task, $"{what} did not complete within 30s");
        return await task;
    }

    [Fact]
    public async Task Reconcile_WaitsForUploadHoldingTenantLock_PublishedFileSurvives()
    {
        RequirePostgres();
        var orphanPath = PlantAgedFile(Ids.TenantA, Guid.NewGuid().ToString("N"), TimeSpan.FromDays(30));
        var (provider, db, tenant) = ScopeFor(Ids.TenantA, Ids.FinanceAUserId);
        var inner = provider.GetRequiredService<IDocumentStorage>();
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gated = new GatedStorage(inner) { AfterSaveAsync = async () => { published.TrySetResult(); await release.Task; } };
        var uploader = DocServiceFor(provider, db, tenant, gated);
        var upload = uploader.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 held")),
            "held.pdf", "application/pdf", DocumentCategory.Other, "Customer", Ids.CustomerAId);
        await AwaitWithTimeout(published.Task, "upload published file (lock held, metadata uncommitted)");

        var (provider2, db2, tenant2) = ScopeFor(Ids.TenantA, Ids.FinanceAUserId);
        var reconciler = DocServiceFor(provider2, db2, tenant2);
        var reconcile = reconciler.ReconcileAsync();
        Assert.False(reconcile.IsCompleted); // blocked on the tenant lock held by the upload tx
        release.SetResult();
        var doc = await AwaitWithTimeout(upload, "gated upload");
        var summary = await AwaitWithTimeout(reconcile, "queued reconciliation");
        Assert.Equal(1, summary.DeletedOrphanFiles);
        Assert.False(File.Exists(orphanPath));
        await using var stream = await uploader.OpenReadAsync(doc.Id);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        Assert.Equal("%PDF-1.7 held", System.Text.Encoding.UTF8.GetString(ms.ToArray()));
    }

    [Fact]
    public async Task ReconcileHoldingLock_UploadWaitsThenSucceeds()
    {
        RequirePostgres();
        var orphanPath = PlantAgedFile(Ids.TenantA, Guid.NewGuid().ToString("N"), TimeSpan.FromDays(30));
        var (provider, db, tenant) = ScopeFor(Ids.TenantA, Ids.FinanceAUserId);
        var inner = provider.GetRequiredService<IDocumentStorage>();
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gated = new GatedStorage(inner) { OnDeleteAsync = async () => { listing.TrySetResult(); await release.Task; } };
        var reconciler = DocServiceFor(provider, db, tenant, gated);
        var reconcile = reconciler.ReconcileAsync();
        await AwaitWithTimeout(listing.Task, "reconciliation holding lock in batch deletion");

        var (provider2, db2, tenant2) = ScopeFor(Ids.TenantA, Ids.FinanceAUserId);
        var uploader = DocServiceFor(provider2, db2, tenant2);
        var upload = uploader.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 later")),
            "later.pdf", "application/pdf", DocumentCategory.Other, "Customer", Ids.CustomerAId);
        Assert.False(upload.IsCompleted); // blocked on tenant lock held by reconciliation
        release.SetResult();
        var summary = await AwaitWithTimeout(reconcile, "gated reconciliation");
        Assert.Equal(1, summary.DeletedOrphanFiles);
        Assert.False(File.Exists(orphanPath));
        var doc = await AwaitWithTimeout(upload, "queued upload");
        await using var stream = await uploader.OpenReadAsync(doc.Id);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        Assert.Equal("%PDF-1.7 later", System.Text.Encoding.UTF8.GetString(ms.ToArray()));
    }

    [Fact]
    public async Task ConcurrentReconciliations_SameTenant_SerializedExactlyOneDeletesOrphan()
    {
        RequirePostgres();
        var orphanPath = PlantAgedFile(Ids.TenantA, Guid.NewGuid().ToString("N"), TimeSpan.FromDays(30));
        var (provider, db, tenant) = ScopeFor(Ids.TenantA, Ids.FinanceAUserId);
        var inner = provider.GetRequiredService<IDocumentStorage>();
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gated = new GatedStorage(inner) { OnDeleteAsync = async () => { listing.TrySetResult(); await release.Task; } };
        var first = DocServiceFor(provider, db, tenant, gated).ReconcileAsync();
        await AwaitWithTimeout(listing.Task, "first reconciliation in listing");
        var (provider2, db2, tenant2) = ScopeFor(Ids.TenantA, Ids.FinanceAUserId);
        var second = DocServiceFor(provider2, db2, tenant2).ReconcileAsync();
        Assert.False(second.IsCompleted); // serialized behind the first by the tenant lock
        release.SetResult();
        var summaries = await AwaitWithTimeout(Task.WhenAll(first, second), "both reconciliations");
        Assert.Equal(1, summaries.Sum(s => s.DeletedOrphanFiles));
        Assert.False(File.Exists(orphanPath));
    }

    [Fact]
    public async Task ReconcileCancelWhileWaitingForTenantLock_DeletesNothing()
    {
        RequirePostgres();
        var orphanPath = PlantAgedFile(Ids.TenantA, Guid.NewGuid().ToString("N"), TimeSpan.FromDays(30));
        var (provider, db, tenant) = ScopeFor(Ids.TenantA, Ids.FinanceAUserId);
        var inner = provider.GetRequiredService<IDocumentStorage>();
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gated = new GatedStorage(inner) { AfterSaveAsync = async () => { published.TrySetResult(); await release.Task; } };
        var upload = DocServiceFor(provider, db, tenant, gated).UploadAsync(
            new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 held2")),
            "held2.pdf", "application/pdf", DocumentCategory.Other, "Customer", Ids.CustomerAId);
        await AwaitWithTimeout(published.Task, "upload holding lock");
        var (provider2, db2, tenant2) = ScopeFor(Ids.TenantA, Ids.FinanceAUserId);
        var reconciler = DocServiceFor(provider2, db2, tenant2);
        using var cts = new CancellationTokenSource();
        var reconcile = reconciler.ReconcileAsync(cts.Token);
        Assert.False(reconcile.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await AwaitWithTimeout(reconcile, "cancelled reconciliation"));
        Assert.True(File.Exists(orphanPath)); // nothing deleted while merely waiting for the lock
        release.SetResult();
        var doc = await AwaitWithTimeout(upload, "held upload completion");
        Assert.True(await DocServiceFor(provider, db, tenant).OpenReadAsync(doc.Id) is not null);
    }

    [Fact]
    public async Task FailedUploadRollback_ThenReconcileSeesNoPhantomReference()
    {
        RequirePostgres();
        var orphanPath = PlantAgedFile(Ids.TenantA, Guid.NewGuid().ToString("N"), TimeSpan.FromDays(30));
        var (provider, db, tenant) = ScopeFor(Ids.TenantA, Ids.FinanceAUserId);
        var uploader = DocServiceFor(provider, db, tenant);
        await Assert.ThrowsAsync<IOException>(() => uploader.UploadAsync(
            new FailingReadStreamPg(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 partial")),
            "failedupload.pdf", "application/pdf", DocumentCategory.Other, "Customer", Ids.CustomerAId));
        Assert.False(await db.Documents.AsNoTracking().AnyAsync(d => d.FileName == "failedupload.pdf"));
        var (provider2, db2, tenant2) = ScopeFor(Ids.TenantA, Ids.FinanceAUserId);
        var summary = await DocServiceFor(provider2, db2, tenant2).ReconcileAsync();
        Assert.Equal(0, summary.MissingReferencedFiles); // rollback left no phantom metadata
        Assert.Equal(1, summary.DeletedOrphanFiles);          // only the planted stale orphan
        Assert.False(File.Exists(orphanPath));
    }

    [Fact]
    public async Task Reconcile_OtherTenantNotBlockedByTenantALock()
    {
        RequirePostgres();
        var orphanB = PlantAgedFile(Ids.TenantB, Guid.NewGuid().ToString("N"), TimeSpan.FromDays(30));
        var (provider, db, tenant) = ScopeFor(Ids.TenantA, Ids.FinanceAUserId);
        var inner = provider.GetRequiredService<IDocumentStorage>();
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gated = new GatedStorage(inner) { AfterSaveAsync = async () => { published.TrySetResult(); await release.Task; } };
        var uploadA = DocServiceFor(provider, db, tenant, gated).UploadAsync(
            new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 tenant-a")),
            "a-held.pdf", "application/pdf", DocumentCategory.Other, "Customer", Ids.CustomerAId);
        await AwaitWithTimeout(published.Task, "tenant A upload holding its lock");
        try
        {
            var (providerB, dbB, tenantB) = ScopeFor(Ids.TenantB, Ids.FinanceBUserId);
            var summaryB = await AwaitWithTimeout(DocServiceFor(providerB, dbB, tenantB).ReconcileAsync(), "tenant B reconciliation");
            Assert.Equal(1, summaryB.DeletedOrphanFiles);
            Assert.False(File.Exists(orphanB));
            Assert.False(uploadA.IsCompleted); // A still gated, unaffected
        }
        finally
        {
            release.TrySetResult();
        }
        var docA = await AwaitWithTimeout(uploadA, "tenant A upload completion");
        Assert.Equal(Ids.TenantA, docA.TenantId);
    }

    [Fact]
    public async Task BackgroundCycle_TenantFailureDoesNotStopOtherTenants()
    {
        RequirePostgres();
        var ids = Ids; // seeded by the fixture constructor
        // Break tenant A's documents dir: replace it with a regular FILE at the directory path,
        // so A's reconciliation listing fails (ENOTDIR) while B's orphan remains deletable.
        var dirA = Path.Combine(Factory.DocsPath, ids.TenantA.ToString("D"));
        var dirB = Path.Combine(Factory.DocsPath, ids.TenantB.ToString("D"));
        Directory.CreateDirectory(dirB);
        var orphanB = Path.Combine(dirB, Guid.NewGuid().ToString("N"));
        File.WriteAllText(orphanB, "b-orphan");
        File.SetLastWriteTimeUtc(orphanB, DateTime.UtcNow.AddDays(-30));
        if (Directory.Exists(dirA)) Directory.Delete(dirA, true);
        File.WriteAllText(dirA, "not a directory");
        try
        {
            var bg = new BrokerDesk.Infrastructure.BrokerDeskBackgroundService(
                Factory.Services, Microsoft.Extensions.Logging.Abstractions.NullLogger<BrokerDesk.Infrastructure.BrokerDeskBackgroundService>.Instance);
            await AwaitWithTimeout(bg.RunOnceAsync(), "background cycle with broken tenant A");
            await AwaitWithTimeout(bg.RunOnceAsync(), "background cycle retry after tenant A failure");
            Assert.False(File.Exists(orphanB)); // tenant B still reconciled despite A's failure
            Assert.True(File.Exists(dirA));     // A's blocking file untouched
        }
        finally
        {
            File.Delete(dirA);
        }
    }
}
