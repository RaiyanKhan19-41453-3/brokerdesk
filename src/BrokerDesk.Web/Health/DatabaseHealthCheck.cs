using BrokerDesk.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace BrokerDesk.Web.Health;

/// <summary>
/// Database readiness probe with bounded, single-flight lifecycle (Rounds 30–31).
///
/// Publication protocol (race-safe under synchronous completion):
/// the in-flight holder is a <see cref="TaskCompletionSource{T}"/> whose task is assigned to
/// <c>_inflight</c> under the lock BEFORE the probe starts. The probe runner clears
/// <c>_inflight</c> (identity-checked) and records the cached result under the lock, and only
/// then completes the TCS. A probe that completes synchronously therefore cannot leave a stale
/// completed task published (the Round-30 `??=` assignment race), and a probe that faults in
/// scope creation/resolution is funnelled through the same cleanup path — a failed probe can
/// never poison later checks.
///
/// Guarantees:
/// - At most ONE underlying database probe runs at any moment. Concurrent callers share the
///   published task; a result younger than <see cref="CacheTtl"/> is reused. Repeated health
///   requests during an outage cannot accumulate probes or exhaust the connection pool.
/// - The shared probe owns its service scope for its whole lifetime and disposes it exactly
///   once in its own `finally`, including when scope creation or DbContext resolution fails
///   (scope created inside the try; null-safe dispose). Callers never dispose shared state.
/// - Cancellation is linked: probe token = host ApplicationStopping + <see cref="ProbeTimeout"/>
///   budget. Callers additionally stop waiting at the budget even if the driver ignores
///   cancellation (observed with Npgsql against a paused PostgreSQL) — they return Unhealthy
///   while the single shared probe settles; the next caller joins that same probe. Cancellation
///   is never claimed to forcibly terminate a driver operation that ignores its token.
/// - A pre-cancelled caller returns Unhealthy immediately without starting a probe or scope.
/// </summary>
public sealed class DatabaseHealthCheck(
    IServiceScopeFactory scopeFactory,
    ILogger<DatabaseHealthCheck> logger,
    IHostApplicationLifetime lifetime) : IHealthCheck
{
    internal TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(3);
    internal TimeSpan CacheTtl { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Test seam: replaces the raw DB operation (scope lifecycle, publication, and
    /// single-flight behaviour under test remain the production code path).</summary>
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
        TaskCompletionSource<HealthCheckResult>? toStart = null;
        lock (_gate)
        {
            if (_inflight is null && DateTimeOffset.UtcNow - _completedAt < CacheTtl)
                return _lastResult;
            if (_inflight is null)
            {
                // Publish FIRST (under lock), start AFTER releasing it (Round 32 refinement):
                // the probe's synchronous prefix (scope creation, connect attempt) must not run
                // while holding _gate. Publication is already visible, so concurrent callers
                // join the TCS task even before the runner starts; synchronous completion on
                // start identity-clears _inflight and sets the cache — no stale task can be
                // resurrected because assignment happened before start.
                var tcs = new TaskCompletionSource<HealthCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                _inflight = tcs.Task;
                toStart = tcs;
            }
            probe = _inflight;
        }
        if (toStart is not null)
            _ = RunProbeAsync(toStart);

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

    /// <summary>Runs the probe to completion, records the cache, clears the published holder
    /// (identity-checked), and only then releases waiters. Never faults: every failure mode is
    /// funnelled to an Unhealthy result, so the discarded task cannot lose an exception.</summary>
    private async Task RunProbeAsync(TaskCompletionSource<HealthCheckResult> tcs)
    {
        HealthCheckResult result;
        try
        {
            result = await ProbeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Database health probe failed unexpectedly");
            result = HealthCheckResult.Unhealthy(ex.Message);
        }
        lock (_gate)
        {
            _lastResult = result;
            _completedAt = DateTimeOffset.UtcNow;
            if (ReferenceEquals(_inflight, tcs.Task))
                _inflight = null;
        }
        tcs.TrySetResult(result);
    }

    private async Task<HealthCheckResult> ProbeAsync()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        cts.CancelAfter(ProbeTimeout);
        IServiceScope? scope = null;
        try
        {
            scope = scopeFactory.CreateScope();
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
        finally
        {
            scope?.Dispose();
        }
    }
}
