using BrokerDesk.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace BrokerDesk.Web.Health;

/// <summary>
/// Database readiness probe with bounded, single-flight lifecycle (Round 30).
///
/// Guarantees:
/// - At most ONE underlying database probe runs at any moment. Concurrent callers share the
///   in-flight probe task; a result younger than <see cref="CacheTtl"/> is reused. Repeated
///   health requests during an outage therefore cannot accumulate probes or exhaust the pool.
/// - The shared probe owns its service scope for its whole lifetime and disposes it exactly
///   once in its own `finally`, whether it finishes, faults, or is cancelled. Callers never
///   dispose shared state, and a caller cancelling/being abandoned cannot dispose a context
///   still in use (the Round-29 per-request Task.Run design could).
/// - Cancellation is linked: probe token = caller-independent CTS bounded by
///   <see cref="ProbeTimeout"/> and host shutdown (`IHostApplicationLifetime`). Callers also
///   stop waiting after <see cref="ProbeTimeout"/> even if the driver ignores cancellation
///   (observed with Npgsql against a paused PostgreSQL in Round 29) — they return Unhealthy
///   while the single shared probe settles in the background. The next caller joins that same
///   probe rather than starting another, so abandoned work is bounded at one operation.
/// - A pre-cancelled caller token returns Unhealthy immediately without starting a probe or
///   creating a scope.
/// Shutdown: ApplicationStopping cancels the probe token; in-flight probes settle promptly
/// (driver permitting) instead of outliving the host.
/// </summary>
public sealed class DatabaseHealthCheck(
    IServiceScopeFactory scopeFactory,
    ILogger<DatabaseHealthCheck> logger,
    IHostApplicationLifetime lifetime) : IHealthCheck
{
    internal TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(3);
    internal TimeSpan CacheTtl { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Test seam: replaces the raw DB operation (scope lifecycle and single-flight
    /// behaviour under test remain the production code path).</summary>
    internal Func<CancellationToken, Task<bool>>? ProbeOverride { get; set; }

    private readonly object _gate = new();
    private Task<HealthCheckResult>? _inflight;
    private HealthCheckResult _lastResult = HealthCheckResult.Unhealthy("not probed yet");
    private DateTimeOffset _completedAt = DateTimeOffset.MinValue;

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return HealthCheckResult.Unhealthy("health check cancelled before probe start");

        Task<HealthCheckResult> probe;
        lock (_gate)
        {
            if (_inflight is null && DateTimeOffset.UtcNow - _completedAt < CacheTtl)
                return _lastResult;
            _inflight ??= ProbeAndRememberAsync();
            probe = _inflight;
        }

        // Per-caller wait bound: if the shared probe disregards cancellation (driver stall),
        // this caller returns Unhealthy at the deadline while the single shared probe settles.
        var completed = await Task.WhenAny(probe, Task.Delay(ProbeTimeout, cancellationToken));
        if (completed != probe)
        {
            if (cancellationToken.IsCancellationRequested)
                return HealthCheckResult.Unhealthy("health check cancelled");
            logger.LogWarning("Database health probe exceeded {TimeoutSeconds}s budget; returning Unhealthy while the single shared probe settles", ProbeTimeout.TotalSeconds);
            return HealthCheckResult.Unhealthy("database probe timeout");
        }
        return await probe;
    }

    private async Task<HealthCheckResult> ProbeAndRememberAsync()
    {
        var result = await ProbeAsync();
        lock (_gate)
        {
            _lastResult = result;
            _completedAt = DateTimeOffset.UtcNow;
            _inflight = null;
        }
        return result;
    }

    private async Task<HealthCheckResult> ProbeAsync()
    {
        using var scope = scopeFactory.CreateScope();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        cts.CancelAfter(ProbeTimeout);
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            bool connected;
            if (ProbeOverride is not null)
            {
                connected = await ProbeOverride(cts.Token);
            }
            else
            {
                await db.Database.OpenConnectionAsync(cts.Token);
                await db.Database.ExecuteSqlRawAsync("SELECT 1", cts.Token);
                connected = true;
            }
            return connected ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("database connection failed");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            logger.LogWarning("Database health probe cancelled (timeout or shutdown)");
            return HealthCheckResult.Unhealthy("database probe timeout");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Database health check failed");
            return HealthCheckResult.Unhealthy(ex.Message);
        }
    }
}
