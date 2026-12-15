using BrokerDesk.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BrokerDesk.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<SmtpOptions>(config.GetSection("Smtp"));
        services.Configure<DocumentStorageOptions>(config.GetSection("DocumentStorage"));
        services.Configure<DocumentScannerOptions>(config.GetSection("DocumentScanner"));
        services.Configure<SeedData.DemoPasswords>(config.GetSection("Seed:DemoPasswords"));

        services.AddScoped<ITenantContext, TenantContext>();
        services.AddScoped<ITenantUserDirectory, TenantUserDirectory>();
        services.AddScoped<IApplicationDbContext>(sp => sp.GetRequiredService<AppDbContext>());
        services.AddScoped<IEmailSender, SmtpEmailSender>();
        services.AddScoped<IDocumentStorage, LocalDocumentStorage>();
        services.AddScoped<IDocumentScanner, ExternalCommandDocumentScanner>();
        if (!string.Equals(config["BackgroundJobs:Enabled"], "false", StringComparison.OrdinalIgnoreCase))
            services.AddHostedService<BrokerDeskBackgroundService>();
        return services;
    }

    public static IServiceCollection AddApplicationServices(this IServiceCollection services)
    {
        services.AddScoped<CustomerService>();
        services.AddScoped<CatalogService>();
        services.AddScoped<QuotationService>();
        services.AddScoped<ProposalPolicyService>();
        services.AddScoped<PaymentService>();
        services.AddScoped<CommissionService>();
        services.AddScoped<ClaimService>();
        services.AddScoped<RenewalService>();
        services.AddScoped<NotificationService>();
        services.AddScoped<DocumentService>();
        services.AddScoped<DashboardService>();
        services.AddScoped<NumberService>();
        return services;
    }
}

/// <summary>
/// Periodic background processing: idempotent renewal scans per tenant and notification
/// dispatch. Deliberately simple (single-process modular monolith) — jobs are safe to
/// re-run because renewal CycleKey and notification IdempotencyKey are unique in the database.
/// </summary>
public sealed class BrokerDeskBackgroundService(IServiceProvider services, ILogger<BrokerDeskBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Brief startup delay so migrations/seed complete first.
        try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (Exception ex) { logger.LogError(ex, "Background job cycle failed."); }
            try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }

    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenantContext = (TenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
        var renewals = scope.ServiceProvider.GetRequiredService<RenewalService>();
        var documents = scope.ServiceProvider.GetRequiredService<DocumentService>();
        var notifications = scope.ServiceProvider.GetRequiredService<NotificationService>();

        var tenantIds = await db.Tenants.AsNoTracking().Where(t => t.IsActive).Select(t => t.Id).ToListAsync(ct);
        foreach (var tenantId in tenantIds)
        {
            tenantContext.Set(tenantId, null, "background-job");
            try
            {
                var created = await renewals.RunScanAsync(ct);
                if (created > 0) logger.LogInformation("Renewal scan created {Count} renewal(s) for tenant {TenantId}", created, tenantId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogError(ex, "Renewal scan failed for tenant {TenantId}", tenantId); }
            try
            {
                var sweepStarted = DateTime.UtcNow;
                var summary = await documents.ReconcileAsync(ct);
                var sweepMs = (long)(DateTime.UtcNow - sweepStarted).TotalMilliseconds;
                var noteworthy = summary.DeletedTempFiles + summary.DeletedOrphanFiles + summary.FailedDeletions + summary.SuspiciousSkipped + summary.UnknownFilesKept + summary.InspectionFailures + summary.DirectoriesRetained + summary.SymlinksRetained + summary.SpecialFilesRetained + summary.CandidatesFound > 0
                    || summary.MissingReferencedFiles > 0 || summary.SweepIncomplete;
                const string completionTemplate = "Document reconciliation for tenant {TenantId} completed in {DurationMs}ms: enumerated={Enumerated} batches={Batches} incomplete={Incomplete} candidates={Candidates} deletedTemp={DeletedTemp} deletedOrphans={DeletedOrphans} failedDeletions={Failed} suspiciousSkipped={Suspicious} inspectionFailures={InspectionFailures} missingReferenced={Missing} unknownKept={Unknown} directoriesRetained={Directories} symlinksRetained={Symlinks} specialRetained={Special}";
                if (noteworthy)
                    logger.LogWarning(completionTemplate,
                        tenantId, sweepMs, summary.FilesEnumerated, summary.BatchesProcessed, summary.SweepIncomplete, summary.CandidatesFound, summary.DeletedTempFiles, summary.DeletedOrphanFiles, summary.FailedDeletions, summary.SuspiciousSkipped, summary.InspectionFailures, summary.MissingReferencedFiles, summary.UnknownFilesKept, summary.DirectoriesRetained, summary.SymlinksRetained, summary.SpecialFilesRetained);
                else
                    logger.LogInformation(completionTemplate,
                        tenantId, sweepMs, summary.FilesEnumerated, summary.BatchesProcessed, summary.SweepIncomplete, summary.CandidatesFound, summary.DeletedTempFiles, summary.DeletedOrphanFiles, summary.FailedDeletions, summary.SuspiciousSkipped, summary.InspectionFailures, summary.MissingReferencedFiles, summary.UnknownFilesKept, summary.DirectoriesRetained, summary.SymlinksRetained, summary.SpecialFilesRetained);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogError(ex, "Document reconciliation failed for tenant {TenantId}", tenantId); }
        }

        tenantContext.Set(null, null, "background-job", isPlatformAdmin: true);
        var (sent, failed) = await notifications.DispatchPendingAsync(null, ct);
        if (sent > 0 || failed > 0) logger.LogInformation("Notification dispatch: {Sent} sent, {Failed} failed.", sent, failed);
        tenantContext.Clear();
    }
}
