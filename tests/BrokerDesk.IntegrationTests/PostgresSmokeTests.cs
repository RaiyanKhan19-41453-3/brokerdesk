using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BrokerDesk.IntegrationTests;

/// <summary>
/// Real-PostgreSQL smoke tests (migration application, persistence round-trip, decimal
/// precision, financial flow). Gated on BROKERDESK_TEST_POSTGRES_BASE; skipped when unset
/// so the SQLite suite stays hermetic. CI runs this against the compose PostgreSQL.
/// Uses a dedicated throwaway database created/dropped by the test.
/// </summary>
public class PostgresSmokeTests
{
    private static string? BaseConnectionString =>
        Environment.GetEnvironmentVariable("BROKERDESK_TEST_POSTGRES_BASE");

    [Fact]
    public async Task Postgres_MigrationsAndFinancialRoundTrip()
    {
        var baseConnection = BaseConnectionString;
        if (string.IsNullOrWhiteSpace(baseConnection))
        {
            // Fail loudly: a missing PostgreSQL target must never look like a pass.
            // CI and scripts/run-tests.sh always supply BROKERDESK_TEST_POSTGRES_BASE.
            Assert.Fail("BROKERDESK_TEST_POSTGRES_BASE is not set: PostgreSQL smoke tests require a real PostgreSQL database.");
            return;
        }

        var builder = new NpgsqlConnectionStringBuilder(baseConnection);
        var databaseName = "brokerdesk_smoke_" + Guid.NewGuid().ToString("N")[..12];
        var serverBuilder = new NpgsqlConnectionStringBuilder(baseConnection) { Database = "postgres" };
        await using (var conn = new NpgsqlConnection(serverBuilder.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"CREATE DATABASE \"{databaseName}\"";
            await cmd.ExecuteNonQueryAsync();
        }

        builder.Database = databaseName;
        var connectionString = builder.ConnectionString;
        try
        {
            using var factory = new BrokerDeskTestFactory(connectionString);
            // App startup applies EF migrations against PostgreSQL (provider check in Program).
            var client = factory.CreateClient();
            var health = await client.GetAsync("/health");
            Assert.Equal(System.Net.HttpStatusCode.OK, health.StatusCode);

            var ids = await TestSeed.SeedAsync(factory.Services);

            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
            tenant.Set(ids.TenantA, ids.FinanceAUserId, "pg-smoke");

            // Migrations applied: history table exists with our migrations.
            var applied = await db.Database.SqlQueryRaw<string>($"SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY \"MigrationId\"")
                .ToListAsync();
            Assert.Contains(applied, m => m.Contains("InitialCreate"));
            Assert.Contains(applied, m => m.Contains("SecurityAndFinancialRemediation"));

            // Precision: configured rating factors with >2dp persist exactly on PostgreSQL.
            var product = await db.Products.FirstAsync(p => p.Id == ids.ProductAId);
            product.RatePerThousandOfSumInsured = 12.3456m;
            product.DeductiblePercent = 1.2345m;
            product.DefaultCommissionPercent = 12.3456m;
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var reloaded = await db.Products.AsNoTracking().FirstAsync(p => p.Id == ids.ProductAId);
            Assert.Equal(12.3456m, reloaded.RatePerThousandOfSumInsured);
            Assert.Equal(1.2345m, reloaded.DeductiblePercent);
            Assert.Equal(12.3456m, reloaded.DefaultCommissionPercent);

            // Financial round-trip on PostgreSQL: restore demo rating, pay, recognise.
            product = await db.Products.FirstAsync(p => p.Id == ids.ProductAId);
            product.RatePerThousandOfSumInsured = 14m; product.DeductiblePercent = 1m; product.DefaultCommissionPercent = 15m;
            await db.SaveChangesAsync();
            var payments = scope.ServiceProvider.GetRequiredService<PaymentService>();
            var commissions = scope.ServiceProvider.GetRequiredService<CommissionService>();
            var payment = await payments.RecordAsync(new PaymentRecordInput(
                ids.CustomerAId, ids.PolicyAId, ids.PolicyAPremium, "BDT", PaymentMethod.BankTransfer, "PG-SMOKE-1", DateTime.UtcNow, null, Guid.NewGuid().ToString("N")));
            var commission = await commissions.RecognizeForPaymentAsync(payment);
            Assert.NotNull(commission);
            Assert.Equal(MoneyRules.Round(ids.PolicyAPremium * 15m / 100m), commission!.Amount);

            // Sequence allocation persists on PostgreSQL.
            var numbers = scope.ServiceProvider.GetRequiredService<NumberService>();
            var n1 = await numbers.NextAsync(NumberService.Payment, "RC", () => numbers.MaxPaymentSuffixAsync());
            Assert.Matches(@"^RC-\d{5}$", n1);
        }
        finally
        {
            await using var conn = new NpgsqlConnection(serverBuilder.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{databaseName}'";
            await cmd.ExecuteNonQueryAsync();
            cmd.CommandText = $"DROP DATABASE IF EXISTS \"{databaseName}\"";
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
