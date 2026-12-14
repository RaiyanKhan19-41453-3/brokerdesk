using BrokerDesk.Infrastructure;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace BrokerDesk.Web.Health;

/// <summary>Database readiness: opens a scope and probes connectivity. Abandons the probe after
/// ~3s regardless of driver cancellation behaviour (Round-29 finding: a paused PostgreSQL left
/// the framework health check hanging >40s despite a registered 5s timeout, because Npgsql only
/// honoured its own long read/connect timeouts). The abandoned attempt keeps its scope alive
/// until it settles in the background; the probe result is already decided by then.</summary>
public sealed class DatabaseHealthCheck(IServiceScopeFactory scopeFactory, ILogger<DatabaseHealthCheck> logger) : IHealthCheck
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var scope = scopeFactory.CreateScope();
        var attempt = Task.Run(async () =>
        {
            try
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                return await db.Database.CanConnectAsync(cancellationToken);
            }
            finally
            {
                scope.Dispose();
            }
        }, cancellationToken);

        var completed = await Task.WhenAny(attempt, Task.Delay(ProbeTimeout, cancellationToken));
        if (completed != attempt)
        {
            logger.LogWarning("Database health check timed out after {TimeoutSeconds}s (probe abandoned; probe continues in background)", ProbeTimeout.TotalSeconds);
            return HealthCheckResult.Unhealthy("database probe timeout");
        }

        try
        {
            return await attempt
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy("database connection failed");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Database health check failed");
            return HealthCheckResult.Unhealthy(ex.Message);
        }
    }
}
