using BrokerDesk.Infrastructure;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace BrokerDesk.Web.Health;

/// <summary>Readiness probe for the document volume: the configured root must exist and be writable,
/// otherwise uploads will fail (or silently land on an ephemeral layer). Reports only Healthy/Unhealthy.</summary>
public sealed class DocumentStorageHealthCheck(IOptions<DocumentStorageOptions> options, ILogger<DocumentStorageHealthCheck> logger) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var root = options.Value.RootPath;
            Directory.CreateDirectory(root);
            var probe = Path.Combine(root, ".health-" + Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(probe, "ok", cancellationToken);
            File.Delete(probe);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            // Path + error type only (no contents/secrets); the JSON response intentionally
            // omits exception text, so this log line is the operator's diagnostic.
            logger.LogWarning(ex, "Document storage health check failed for root {RootPath}", options.Value.RootPath);
            return HealthCheckResult.Unhealthy(ex.Message);
        }
    }
}
