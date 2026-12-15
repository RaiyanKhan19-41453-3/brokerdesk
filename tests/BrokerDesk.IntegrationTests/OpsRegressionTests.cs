using BrokerDesk.Application;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Net.Sockets;
using Xunit.Abstractions;

namespace BrokerDesk.IntegrationTests;

/// <summary>Notification-dispatch durability and document-storage hardening regressions (P1 §6, P2 §9).</summary>
public class OpsRegressionTests : IClassFixture<BrokerDeskTestFactory>
{
    private readonly BrokerDeskTestFactory _factory;
    private readonly ITestOutputHelper _output;
    private readonly SeededIds _ids;
    private static SeededIds? _seeded;
    private static readonly SemaphoreSlim SeedGate = new(1, 1);

    public OpsRegressionTests(BrokerDeskTestFactory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _output = output;
        SeedGate.Wait();
        try { _ids = _seeded ??= TestSeed.SeedAsync(factory.Services).GetAwaiter().GetResult(); }
        finally { SeedGate.Release(); }
    }

    private sealed class DelegateEmailSender(Func<Task> behaviour) : IEmailSender
    {
        public int Calls;
        public List<string> Recipients { get; } = new();
        public async Task SendAsync(string toEmail, string subject, string body, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            lock (Recipients) Recipients.Add(toEmail);
            await behaviour();
        }
        public int CallsFor(string email) { lock (Recipients) return Recipients.Count(r => r == email); }
    }

    private async Task<(AppDbContext Db, ITenantContext Tenant)> TenantDbAsync()
    {
        var scope = _factory.Services.CreateScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenant.Set(_ids.TenantA, _ids.AgentAUserId, "ops-test");
        return (scope.ServiceProvider.GetRequiredService<AppDbContext>(), tenant);
    }

    private async Task<Notification> QueueAsync(AppDbContext db, string email, string key)
    {
        var n = new Notification
        {
            TenantId = _ids.TenantA, Channel = "Email", RecipientEmail = email,
            Subject = "ops-test", Body = "body", IdempotencyKey = key + Guid.NewGuid().ToString("N"),
            Status = NotificationStatus.Queued
        };
        db.Notifications.Add(n);
        await db.SaveChangesAsync();
        return n;
    }

    private NotificationService ServiceWith(AppDbContext db, IEmailSender sender) => new((IApplicationDbContext)db, sender);

    [Fact]
    public async Task Dispatch_SmtpFailure_RetriesWithBackoff_NotSent()
    {
        var (db, _) = await TenantDbAsync();
        var n = await QueueAsync(db, "retry@test.local", "NOTIF-FAIL-");
        var sender = new DelegateEmailSender(() => throw new InvalidOperationException("SMTP connection refused"));
        var service = ServiceWith(db, sender);

        var (_, _) = await service.DispatchPendingAsync(_ids.TenantA);
        Assert.Equal(1, sender.CallsFor("retry@test.local"));

        var after = await db.Notifications.AsNoTracking().FirstAsync(x => x.Id == n.Id);
        Assert.Equal(NotificationStatus.Failed, after.Status);
        Assert.Equal(1, after.AttemptCount);
        Assert.NotNull(after.NextAttemptAtUtc);
        Assert.True(after.NextAttemptAtUtc > DateTime.UtcNow);
        Assert.Contains("refused", after.FailureReason);
    }

    [Fact]
    public async Task Dispatch_Success_MarksSentAfterAcceptance()
    {
        var (db, _) = await TenantDbAsync();
        var n = await QueueAsync(db, "ok@test.local", "NOTIF-OK-");
        var sender = new DelegateEmailSender(() => Task.CompletedTask);
        await ServiceWith(db, sender).DispatchPendingAsync(_ids.TenantA);
        var after = await db.Notifications.AsNoTracking().FirstAsync(x => x.Id == n.Id);
        Assert.Equal(NotificationStatus.Sent, after.Status);
        Assert.NotNull(after.SentAtUtc);
        Assert.Equal(1, sender.CallsFor("ok@test.local"));
    }

    [Fact]
    public async Task Dispatch_InvalidRecipient_DeadLetteredImmediately()
    {
        var (db, _) = await TenantDbAsync();
        var n = await QueueAsync(db, "not-an-email", "NOTIF-BADRCPT-");
        var sender = new DelegateEmailSender(() => Task.CompletedTask);
        await ServiceWith(db, sender).DispatchPendingAsync(_ids.TenantA);
        Assert.Equal(0, sender.CallsFor("not-an-email"));
        var after = await db.Notifications.AsNoTracking().FirstAsync(x => x.Id == n.Id);
        Assert.Equal(NotificationStatus.DeadLettered, after.Status);
    }

    [Fact]
    public async Task Dispatch_ExhaustedRetries_DeadLettered()
    {
        var (db, _) = await TenantDbAsync();
        var n = await QueueAsync(db, "always-fail@test.local", "NOTIF-EXHAUST-");
        var sender = new DelegateEmailSender(() => throw new InvalidOperationException("down"));
        var service = ServiceWith(db, sender);
        for (var attempt = 1; attempt <= NotificationService.MaxAttempts; attempt++)
        {
            await service.DispatchPendingAsync(_ids.TenantA);
            // Simulate time passing for the next retry window.
            await db.Notifications.Where(x => x.Id == n.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.NextAttemptAtUtc, (DateTime?)DateTime.UtcNow.AddMinutes(-1)));
            db.ChangeTracker.Clear();
        }
        var after = await db.Notifications.AsNoTracking().FirstAsync(x => x.Id == n.Id);
        Assert.Equal(NotificationStatus.DeadLettered, after.Status);
        Assert.Equal(NotificationService.MaxAttempts, after.AttemptCount);
        Assert.Equal(NotificationService.MaxAttempts, sender.CallsFor("always-fail@test.local"));
    }

    [Fact]
    public async Task Dispatch_ClaimToken_PreventsConcurrentWorkersAndRecoversExpiredLease()
    {
        var (db, _) = await TenantDbAsync();
        var n = await QueueAsync(db, "lease@test.local", "NOTIF-LEASE-");
        var sender = new DelegateEmailSender(() => Task.CompletedTask);
        var service = ServiceWith(db, sender);

        var token1 = Guid.NewGuid();
        Assert.True(await service.TryClaimAsync(n.Id, token1, DateTime.UtcNow.AddMinutes(5)));
        // Second worker cannot claim while the lease is held.
        var token2 = Guid.NewGuid();
        Assert.False(await service.TryClaimAsync(n.Id, token2, DateTime.UtcNow.AddMinutes(5)));

        // Dispatch skips it while leased.
        await service.DispatchPendingAsync(_ids.TenantA);
        Assert.Equal(0, sender.CallsFor("lease@test.local"));
        var leased = await db.Notifications.AsNoTracking().FirstAsync(x => x.Id == n.Id);
        Assert.Equal(NotificationStatus.Processing, leased.Status);

        // Expire the lease (crashed worker) -> reclaimable and dispatchable.
        await db.Notifications.Where(x => x.Id == n.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseExpiresAtUtc, (DateTime?)DateTime.UtcNow.AddMinutes(-1)));
        db.ChangeTracker.Clear();
        await service.DispatchPendingAsync(_ids.TenantA);
        Assert.Equal(1, sender.CallsFor("lease@test.local"));
        var after = await db.Notifications.AsNoTracking().FirstAsync(x => x.Id == n.Id);
        Assert.Equal(NotificationStatus.Sent, after.Status);
    }

    [Fact]
    public async Task Dispatch_CrashAfterSmtpAccept_RedeliversAtLeastOnce()
    {
        var (db, _) = await TenantDbAsync();
        var n = await QueueAsync(db, "crash@test.local", "NOTIF-CRASH-");
        var sender = new DelegateEmailSender(() => Task.CompletedTask);
        var service = ServiceWith(db, sender);

        // Worker 1 claims and the SMTP server accepts, then the process "crashes" before completing.
        var token = Guid.NewGuid();
        Assert.True(await service.TryClaimAsync(n.Id, token, DateTime.UtcNow.AddMinutes(5)));
        await sender.SendAsync(n.RecipientEmail!, n.Subject, n.Body);
        // (no completion update — crash window)

        await db.Notifications.Where(x => x.Id == n.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseExpiresAtUtc, (DateTime?)DateTime.UtcNow.AddMinutes(-1)));
        db.ChangeTracker.Clear();

        await service.DispatchPendingAsync(_ids.TenantA);
        // Documented at-least-once semantics: the recovery send is a second SMTP acceptance.
        Assert.Equal(2, sender.CallsFor("crash@test.local"));
        var after = await db.Notifications.AsNoTracking().FirstAsync(x => x.Id == n.Id);
        Assert.Equal(NotificationStatus.Sent, after.Status);
    }

    [Fact]
    public async Task RenewalReminders_AreIdempotentAcrossScans()
    {
        var (db, _) = await TenantDbAsync();
        // Fresh expiring policy in its own right (seed policies end +200d in this suite).
        string policyNumber;
        using (var seedScope = _factory.Services.CreateScope())
        {
            var seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            seedScope.ServiceProvider.GetRequiredService<ITenantContext>().Set(null, null, "ops-seed", isPlatformAdmin: true);
            policyNumber = "PO-OPS-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
            seedDb.Policies.Add(new Policy
            {
                TenantId = _ids.TenantA, Number = policyNumber, CarrierPolicyNumber = policyNumber,
                CustomerId = _ids.CustomerAId, CarrierId = _ids.CarrierAId, Status = PolicyStatus.Active,
                SumInsured = 1000000m, Premium = 10000m, CommissionablePremium = 10000m, CurrencyCode = "BDT",
                StartDateUtc = DateTime.UtcNow.AddDays(-355), EndDateUtc = DateTime.UtcNow.AddDays(10), RenewalDateUtc = DateTime.UtcNow.AddDays(10)
            });
            await seedDb.SaveChangesAsync();
        }

        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().Set(_ids.TenantA, null, "ops-renewal");
        var scopedRenewals = scope.ServiceProvider.GetRequiredService<RenewalService>();
        await scopedRenewals.RunScanAsync();
        var afterFirst = await db.Notifications.AsNoTracking()
            .CountAsync(x => x.Subject == $"Renewal reminder: policy {policyNumber}");
        await scopedRenewals.RunScanAsync();
        var afterSecond = await db.Notifications.AsNoTracking()
            .CountAsync(x => x.Subject == $"Renewal reminder: policy {policyNumber}");
        Assert.Equal(1, afterFirst);
        Assert.Equal(afterFirst, afterSecond);
    }

    // ---------- Documents ----------

    private sealed class FakeScanner(DocumentScanVerdict verdict) : IDocumentScanner
    {
        public Task<DocumentScanResult> ScanAsync(string fileName, byte[] content, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DocumentScanResult(verdict, "fake"));
    }

    private DocumentService DocService(AppDbContext db, ITenantContext tenant, IDocumentScanner? scanner = null, IDocumentStorage? storage = null) =>
        new((IApplicationDbContext)db, tenant, storage ?? new LocalDocumentStorage(Options.Create(new DocumentStorageOptions { RootPath = _factory.DocsPath })),
            _factory.Services.GetRequiredService<ITenantUserDirectory>(),
            scanner ?? new ExternalCommandDocumentScanner(Options.Create(new DocumentScannerOptions()), Microsoft.Extensions.Logging.Abstractions.NullLogger<ExternalCommandDocumentScanner>.Instance));

    [Fact]
    public async Task Upload_SpoofedContentRejected_NoRowNoFile()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        var before = Directory.Exists(_factory.DocsPath) ? Directory.GetFiles(_factory.DocsPath, "*", SearchOption.AllDirectories).Length : 0;

        // Text bytes named .png with an image MIME type: signature wins, upload rejected.
        var ex = await Assert.ThrowsAsync<BusinessException>(() =>
            service.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("this is plain text not a png")),
                "fake.png", "image/png", DocumentCategory.Other, "Customer", _ids.CustomerAId));
        Assert.Contains("does not match", ex.Message);
        Assert.False(await db.Documents.AsNoTracking().AnyAsync(d => d.FileName == "fake.png"));
        var after = Directory.Exists(_factory.DocsPath) ? Directory.GetFiles(_factory.DocsPath, "*", SearchOption.AllDirectories).Length : 0;
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Upload_ValidPdfSignatureAccepted_AndDownloadRoundTrips()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        var pdfBytes = System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 regression content");
        var doc = await service.UploadAsync(new MemoryStream(pdfBytes), "evidence.pdf", "text/plain", DocumentCategory.ClaimEvidence, "Customer", _ids.CustomerAId);
        Assert.Equal("application/pdf", doc.ContentType); // canonical type derived from signature, not client MIME
        Assert.Equal(pdfBytes.LongLength, doc.SizeBytes);
        await using var stream = await service.OpenReadAsync(doc.Id);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        Assert.Equal(pdfBytes, ms.ToArray());
    }

    [Fact]
    public async Task Upload_OversizedStreamRejected()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        var huge = new MemoryStream();
        await huge.WriteAsync(System.Text.Encoding.UTF8.GetBytes("%PDF-"));
        var chunk = new byte[1024 * 1024];
        for (var i = 0; i < 11; i++) await huge.WriteAsync(chunk);
        huge.Position = 0;
        var ex = await Assert.ThrowsAsync<BusinessException>(() =>
            service.UploadAsync(huge, "huge.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerAId));
        Assert.Contains("10 MB", ex.Message);
    }

    [Fact]
    public async Task Upload_CrossTenantEntityRejected()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        var ex = await Assert.ThrowsAsync<BusinessException>(() =>
            service.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.4 x")),
                "x.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerBId));
        Assert.Contains("not found in your agency", ex.Message);
    }

    [Fact]
    public async Task Upload_CustomerCannotUploadToOtherCustomersEntity()
    {
        using var scope = _factory.Services.CreateScope();
        var tenant = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        tenant.Set(_ids.TenantA, _ids.CustomerAUserId, "cust", isCustomer: true, customerId: _ids.CustomerAId);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var service = DocService(db, tenant);
        var ex = await Assert.ThrowsAsync<BusinessException>(() =>
            service.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.4 x")),
                "x.pdf", "application/pdf", DocumentCategory.Policy, "Policy", _ids.PolicyA2Id));
        Assert.Contains("not found in your agency", ex.Message);
    }

    [Fact]
    public async Task Storage_PathTraversalRejected()
    {
        var root = Path.Combine(Path.GetTempPath(), "brokerdesk-docroot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var storage = new LocalDocumentStorage(Options.Create(new DocumentStorageOptions { RootPath = root }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.OpenReadAsync("../secret.txt"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.OpenReadAsync("a/../../secret.txt"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.OpenReadAsync("../" + Path.GetFileName(root) + "-evil/file.txt"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.DeleteAsync("../../etc/passwd"));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Upload_MetadataFailure_LeavesNoOrphanFile()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        var before = Directory.Exists(_factory.DocsPath) ? Directory.GetFiles(_factory.DocsPath, "*", SearchOption.AllDirectories).Length : 0;

        // Poison the change tracker with a duplicate-email customer so the metadata SaveChanges fails after the blob is stored.
        db.Customers.Add(new Customer { TenantId = _ids.TenantA, FirstName = "Dup", LastName = "Row", Email = "alpha@test.local", Status = CustomerStatus.Lead });
        await Assert.ThrowsAsync<DbUpdateException>(() =>
            service.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.4 orphan-check")),
                "orphan.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerAId));

        var after = Directory.Exists(_factory.DocsPath) ? Directory.GetFiles(_factory.DocsPath, "*", SearchOption.AllDirectories).Length : 0;
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task Upload_ScannerInfected_RejectedNoRowNoFile()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant, new FakeScanner(DocumentScanVerdict.Infected));
        var before = Directory.Exists(_factory.DocsPath) ? Directory.GetFiles(_factory.DocsPath, "*", SearchOption.AllDirectories).Length : 0;
        var ex = await Assert.ThrowsAsync<BusinessException>(() =>
            service.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 evil")),
                "evil.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerAId));
        Assert.Contains("malware", ex.Message);
        Assert.False(await db.Documents.AsNoTracking().AnyAsync(d => d.FileName == "evil.pdf"));
        var after = Directory.Exists(_factory.DocsPath) ? Directory.GetFiles(_factory.DocsPath, "*", SearchOption.AllDirectories).Length : 0;
        Assert.Equal(before, after); // unscanned/infected bytes never reach storage
    }

    [Fact]
    public async Task Upload_ScannerUnavailable_FailsClosedNoRowNoFile()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant, new FakeScanner(DocumentScanVerdict.Unavailable));
        var ex = await Assert.ThrowsAsync<BusinessException>(() =>
            service.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 maybe")),
                "maybe.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerAId));
        Assert.Contains("scanning is unavailable", ex.Message);
        Assert.False(await db.Documents.AsNoTracking().AnyAsync(d => d.FileName == "maybe.pdf"));
    }

    [Fact]
    public async Task Upload_ScannerClean_Accepted()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant, new FakeScanner(DocumentScanVerdict.Clean));
        var doc = await service.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 clean")),
            "clean.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerAId);
        Assert.True(await db.Documents.AsNoTracking().AnyAsync(d => d.Id == doc.Id));
    }

    private static ExternalCommandDocumentScanner CommandScanner(string scriptBody, int timeoutSeconds = 30)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-scan-" + Guid.NewGuid().ToString("N")));
        var path = Path.Combine(dir.FullName, "scanner.sh");
        File.WriteAllText(path, "#!/bin/sh" + Environment.NewLine + scriptBody + Environment.NewLine);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return new ExternalCommandDocumentScanner(
            Options.Create(new DocumentScannerOptions { Enabled = true, Command = path, TimeoutSeconds = timeoutSeconds }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ExternalCommandDocumentScanner>.Instance);
    }

    [Fact]
    public async Task ExternalScanner_ExitCodeMappingAndTimeoutKill()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 x");
        Assert.Equal(DocumentScanVerdict.Clean, (await CommandScanner("cat >/dev/null").ScanAsync("a.pdf", bytes)).Verdict);
        Assert.Equal(DocumentScanVerdict.Infected, (await CommandScanner("cat >/dev/null; exit 1").ScanAsync("a.pdf", bytes)).Verdict);
        Assert.Equal(DocumentScanVerdict.Unavailable, (await CommandScanner("cat >/dev/null; exit 2").ScanAsync("a.pdf", bytes)).Verdict);
        var missing = new ExternalCommandDocumentScanner(
            Options.Create(new DocumentScannerOptions { Enabled = true, Command = "/nonexistent/scanner-xyz" }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ExternalCommandDocumentScanner>.Instance);
        Assert.Equal(DocumentScanVerdict.Unavailable, (await missing.ScanAsync("a.pdf", bytes)).Verdict);
        var hang = CommandScanner("sleep 10", timeoutSeconds: 1);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var timed = await hang.ScanAsync("a.pdf", bytes);
        sw.Stop();
        Assert.Equal(DocumentScanVerdict.Unavailable, timed.Verdict);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"hanging scanner was not killed promptly ({sw.Elapsed})");
        var disabled = new ExternalCommandDocumentScanner(
            Options.Create(new DocumentScannerOptions { Enabled = false }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ExternalCommandDocumentScanner>.Instance);
        Assert.Equal(DocumentScanVerdict.Clean, (await disabled.ScanAsync("a.pdf", bytes)).Verdict);
    }

    // ---- Round-35 scanner process lifecycle + storage containment ----

    private sealed class DelegateScanner(Func<CancellationToken, Task<bool>> scan) : IDocumentScanner
    {
        public async Task<DocumentScanResult> ScanAsync(string fileName, byte[] content, CancellationToken cancellationToken = default) =>
            new(await scan(cancellationToken) ? DocumentScanVerdict.Clean : DocumentScanVerdict.Infected, null);
    }

    private static bool ProcessAlive(int pid)
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); p.Refresh(); return !p.HasExited; }
        catch { return false; }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Yield();
        Assert.True(condition(), $"timed out waiting for: {what}");
    }

    [Fact]
    public async Task ExternalScanner_LargeStdoutAndStderr_DrainedWithoutDeadlock()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 x");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var clean = await CommandScanner("head -c 2000000 /dev/zero | tr '\\0' 'A'; cat >/dev/null; exit 0").ScanAsync("a.pdf", bytes);
        sw.Stop();
        Assert.Equal(DocumentScanVerdict.Clean, clean.Verdict);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"large-stdout scan took {sw.Elapsed} (pipe deadlock?)");

        var err = await CommandScanner("head -c 2000000 /dev/zero | tr '\\0' 'B' >&2; cat >/dev/null; exit 2").ScanAsync("a.pdf", bytes);
        Assert.Equal(DocumentScanVerdict.Unavailable, err.Verdict);

        var both = await CommandScanner("i=0; while [ $i -lt 200 ]; do head -c 4096 /dev/zero | tr '\\0' 'C'; head -c 4096 /dev/zero | tr '\\0' 'D' >&2; i=$((i+1)); done; cat >/dev/null; exit 1").ScanAsync("a.pdf", bytes);
        Assert.Equal(DocumentScanVerdict.Infected, both.Verdict);
    }

    [Fact]
    public async Task ExternalScanner_CallerCancellation_PropagatesAndKillsProcess()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-scan-" + Guid.NewGuid().ToString("N")));
        var pidFile = Path.Combine(dir.FullName, "pid");
        var script = Path.Combine(dir.FullName, "scanner.sh");
        File.WriteAllText(script, "#!/bin/sh" + Environment.NewLine + $"echo $$ > {pidFile}" + Environment.NewLine + "cat >/dev/null" + Environment.NewLine + "sleep 30" + Environment.NewLine);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var scanner = new ExternalCommandDocumentScanner(
            Options.Create(new DocumentScannerOptions { Enabled = true, Command = script, TimeoutSeconds = 60 }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ExternalCommandDocumentScanner>.Instance);
        using var cts = new CancellationTokenSource();
        var call = scanner.ScanAsync("a.pdf", System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 x"), cts.Token);
        await WaitUntilAsync(() => File.Exists(pidFile), "scanner process start");
        var pid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim());
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await call);
        await WaitUntilAsync(() => !ProcessAlive(pid), "scanner process termination after caller cancellation");
    }

    [Fact]
    public async Task ExternalScanner_Timeout_KillsProcessAndReturnsUnavailable()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-scan-" + Guid.NewGuid().ToString("N")));
        var pidFile = Path.Combine(dir.FullName, "pid");
        var script = Path.Combine(dir.FullName, "scanner.sh");
        File.WriteAllText(script, "#!/bin/sh" + Environment.NewLine + $"echo $$ > {pidFile}" + Environment.NewLine + "sleep 30" + Environment.NewLine);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var scanner = new ExternalCommandDocumentScanner(
            Options.Create(new DocumentScannerOptions { Enabled = true, Command = script, TimeoutSeconds = 1 }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ExternalCommandDocumentScanner>.Instance);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await scanner.ScanAsync("a.pdf", System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 x"));
        sw.Stop();
        Assert.Equal(DocumentScanVerdict.Unavailable, result.Verdict);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"timeout kill took {sw.Elapsed}");
        var pid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim());
        await WaitUntilAsync(() => !ProcessAlive(pid), "scanner process termination after timeout");
    }

    [Fact]
    public async Task Upload_CallerCancellationDuringScan_PropagatesAndStoresNothing()
    {
        var (db, tenant) = await TenantDbAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanner = new DelegateScanner(async ct =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return true;
        });
        var service = DocService(db, tenant, scanner);
        using var cts = new CancellationTokenSource();
        var upload = service.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 cancel")),
            "cancel.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerAId, cts.Token);
        await WaitUntilAsync(() => started.Task.IsCompleted, "scan start");
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await upload);
        Assert.False(await db.Documents.AsNoTracking().AnyAsync(d => d.FileName == "cancel.pdf"));
        var files = Directory.Exists(_factory.DocsPath) ? Directory.GetFiles(_factory.DocsPath, "*", SearchOption.AllDirectories) : [];
        Assert.DoesNotContain(files, f => f.Contains("cancel.pdf", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Storage_SymlinkEscape_RejectedForReadAndSave()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-store-" + Guid.NewGuid().ToString("N"))).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-outside-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var secret = Path.Combine(outside, "secret.txt");
            await File.WriteAllTextAsync(secret, "outside-secret");
            File.CreateSymbolicLink(Path.Combine(root, "link.txt"), secret);
            var storage = new LocalDocumentStorage(Options.Create(new DocumentStorageOptions { RootPath = root }));
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => storage.OpenReadAsync("link.txt"));
            Assert.Contains("Invalid storage path", ex.Message);

            var tenantId = Guid.NewGuid();
            Directory.CreateSymbolicLink(Path.Combine(root, tenantId.ToString("D")), outside);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                storage.SaveAsync(tenantId, new MemoryStream("x"u8.ToArray()), "evil.txt"));
            Assert.Empty(Directory.GetFiles(outside, "evil.txt", SearchOption.AllDirectories));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* best effort */ }
            try { Directory.Delete(outside, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Storage_IntermediateAndNestedSymlinks_Rejected_NormalOpsUnaffected()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-store-" + Guid.NewGuid().ToString("N"))).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-out-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(outside, "secret.txt"), "outside-secret");
            // Intermediate symlink: root/a -> outside; file beneath it must be rejected.
            Directory.CreateSymbolicLink(Path.Combine(root, "a"), outside);
            // Nested: root/b -> root/a (chain) also rejected.
            Directory.CreateSymbolicLink(Path.Combine(root, "b"), Path.Combine(root, "a"));
            var storage = new LocalDocumentStorage(Options.Create(new DocumentStorageOptions { RootPath = root }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.OpenReadAsync("a/secret.txt"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.OpenReadAsync("b/secret.txt"));
            // Save beneath symlinked dir rejected, nothing written outside.
            var linkedTenant = Guid.NewGuid();
            Directory.CreateSymbolicLink(Path.Combine(root, linkedTenant.ToString("D")), outside);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                storage.SaveAsync(linkedTenant, new MemoryStream("x"u8.ToArray()), "evil.txt"));
            Assert.Empty(Directory.GetFiles(outside, "evil.txt"));
            // Delete through symlinked dir rejected; outside file intact.
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.DeleteAsync("a/secret.txt"));
            Assert.Equal("outside-secret", await File.ReadAllTextAsync(Path.Combine(outside, "secret.txt")));
            // Dangling symlink read rejected (no-symlinks policy), missing plain file -> FileNotFound.
            File.CreateSymbolicLink(Path.Combine(root, "dangling.txt"), Path.Combine(outside, "missing.txt"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.OpenReadAsync("dangling.txt"));
            await Assert.ThrowsAsync<FileNotFoundException>(() => storage.OpenReadAsync("nope/missing.txt"));
            // Deleting a symlink itself removes only the link, never the target.
            File.CreateSymbolicLink(Path.Combine(root, "selflink.txt"), Path.Combine(outside, "secret.txt"));
            await storage.DeleteAsync("selflink.txt");
            Assert.False(File.Exists(Path.Combine(root, "selflink.txt")));
            Assert.Equal("outside-secret", await File.ReadAllTextAsync(Path.Combine(outside, "secret.txt")));
            // Normal nested operations still work.
            var tenant = Guid.NewGuid();
            var saved = await storage.SaveAsync(tenant, new MemoryStream("roundtrip"u8.ToArray()), "ok.txt");
            await using var stream = await storage.OpenReadAsync(saved);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            Assert.Equal("roundtrip", System.Text.Encoding.UTF8.GetString(ms.ToArray()));
            await storage.DeleteAsync(saved);
            await Assert.ThrowsAsync<FileNotFoundException>(() => storage.OpenReadAsync(saved));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* best effort */ }
            try { Directory.Delete(outside, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task ExternalScanner_RuntimeReplacementAndEarlyExit_FailClosed()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-scan-" + Guid.NewGuid().ToString("N")));
        var script = Path.Combine(dir.FullName, "scanner.sh");
        File.WriteAllText(script, "#!/bin/sh" + Environment.NewLine + "cat >/dev/null; exit 0" + Environment.NewLine);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var scanner = new ExternalCommandDocumentScanner(
            Options.Create(new DocumentScannerOptions { Enabled = true, Command = script, TimeoutSeconds = 10 }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ExternalCommandDocumentScanner>.Instance);
        var small = System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 x");
        Assert.Equal(DocumentScanVerdict.Clean, (await scanner.ScanAsync("a.pdf", small)).Verdict);
        // Runtime replacement with a failing scanner must fail closed, never fall back to Clean.
        File.WriteAllText(script, "#!/bin/sh" + Environment.NewLine + "cat >/dev/null; exit 2" + Environment.NewLine);
        Assert.Equal(DocumentScanVerdict.Unavailable, (await scanner.ScanAsync("a.pdf", small)).Verdict);
        // Scanner exits immediately without reading stdin; large-ish input cannot be accepted.
        File.WriteAllText(script, "#!/bin/sh" + Environment.NewLine + "exit 1" + Environment.NewLine);
        var big = new byte[2_000_000];
        System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 ").CopyTo(big, 0);
        var early = await scanner.ScanAsync("a.pdf", big);
        Assert.NotEqual(DocumentScanVerdict.Clean, early.Verdict);
    }

    // ---- Round-37 storage collision / atomic publication tests ----

    private sealed class GatedReadStream(byte[] data, TaskCompletionSource started, TaskCompletionSource release) : Stream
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

    private sealed class FailingReadStream(byte[] firstChunk) : Stream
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

    private static async Task WithTimeout(Task task, string what)
    {
        var done = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.True(done == task, $"{what} did not complete within 10s");
        await task;
    }

    private static async Task<T> WithTimeout<T>(Task<T> task, string what)
    {
        var done = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.True(done == task, $"{what} did not complete within 10s");
        return await task;
    }

    private static LocalDocumentStorage StorageFor(string root) =>
        new(Options.Create(new DocumentStorageOptions { RootPath = root }));

    private static async Task<string> ReadAllTextAsync(LocalDocumentStorage storage, string path)
    {
        await using var stream = await storage.OpenReadAsync(path);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    [Fact]
    public async Task Storage_SameFilenameSequential_DistinctPathsContentIntactNeverTruncated()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-store-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var storage = StorageFor(root);
            var tenant = Guid.NewGuid();
            var first = await storage.SaveAsync(tenant, new MemoryStream("ORIGINAL-LONG-CONTENT"u8.ToArray()), "report.pdf");
            var second = await storage.SaveAsync(tenant, new MemoryStream("x"u8.ToArray()), "report.pdf");
            Assert.NotEqual(first, second);
            Assert.Equal("ORIGINAL-LONG-CONTENT", await ReadAllTextAsync(storage, first)); // not truncated by second save
            Assert.Equal("x", await ReadAllTextAsync(storage, second));
            Assert.DoesNotContain("report.pdf", first); // physical name independent of user filename, opaque
        }
        finally { try { Directory.Delete(root, true); } catch { /* best effort */ } }
    }

    [Fact]
    public async Task Storage_ConcurrentSameFilename_DistinctPathsNoOverwriteOrCorruption()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-store-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var storage = StorageFor(root);
            var tenant = Guid.NewGuid();
            var startedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var startedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var saveA = storage.SaveAsync(tenant, new GatedReadStream("AAAA-content"u8.ToArray(), startedA, release), "same.pdf");
            var saveB = storage.SaveAsync(tenant, new GatedReadStream("BBBB-content"u8.ToArray(), startedB, release), "same.pdf");
            await WithTimeout(Task.WhenAll(startedA.Task, startedB.Task), "both gated uploads inside copy");
            Assert.False(saveA.IsCompleted); Assert.False(saveB.IsCompleted); // genuinely overlapping
            release.SetResult();
            var paths = await WithTimeout(Task.WhenAll(saveA, saveB), "concurrent saves");
            Assert.NotEqual(paths[0], paths[1]);
            Assert.Equal("AAAA-content", await ReadAllTextAsync(storage, paths[0]));
            Assert.Equal("BBBB-content", await ReadAllTextAsync(storage, paths[1]));
        }
        finally { try { Directory.Delete(root, true); } catch { /* best effort */ } }
    }

    [Fact]
    public async Task Storage_CancelledWrite_LeavesNoObjectAndRetrySucceeds()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-store-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var storage = StorageFor(root);
            var tenant = Guid.NewGuid();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var neverRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cts = new CancellationTokenSource();
            var save = storage.SaveAsync(tenant, new GatedReadStream("partial-data"u8.ToArray(), started, neverRelease), "cancel.pdf", cts.Token);
            await WithTimeout(started.Task, "gated write start");
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await save);
            // No completed object and no temp leftover anywhere under the root.
            var leftovers = Directory.Exists(root) ? Directory.GetFiles(root, "*", SearchOption.AllDirectories) : [];
            Assert.Empty(leftovers);
            // Retry after failure works and yields a readable object.
            var ok = await storage.SaveAsync(tenant, new MemoryStream("recovered"u8.ToArray()), "cancel.pdf");
            Assert.Equal("recovered", await ReadAllTextAsync(storage, ok));
        }
        finally { try { Directory.Delete(root, true); } catch { /* best effort */ } }
    }

    [Fact]
    public async Task Storage_FailedWrite_CleansOwnTempOnly_OtherObjectIntact()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-store-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var storage = StorageFor(root);
            var tenant = Guid.NewGuid();
            var good = await storage.SaveAsync(tenant, new MemoryStream("good-content"u8.ToArray()), "shared.pdf");
            await Assert.ThrowsAsync<IOException>(() =>
                storage.SaveAsync(tenant, new FailingReadStream("partial"u8.ToArray()), "shared.pdf"));
            Assert.Equal("good-content", await ReadAllTextAsync(storage, good)); // untouched
            var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
            Assert.Single(files); // only the good object; failed attempt's temp was cleaned
            Assert.Equal(good.Replace('/', Path.DirectorySeparatorChar), files[0][root.Length..].TrimStart(Path.DirectorySeparatorChar));
        }
        finally { try { Directory.Delete(root, true); } catch { /* best effort */ } }
    }

    [Fact]
    public async Task Upload_DuplicateFilenames_SeparateMetadataAndDownloads()
    {
        // Service-level duplicate-filename regression (sequential form): two uploads named
        // dup.pdf must produce two metadata rows with distinct opaque storage paths, the
        // original filename preserved as display metadata, and independent contents.
        // Byte-level overlap concurrency is proven at the storage layer
        // (Storage_ConcurrentSameFilename_*); at the service level same-tenant uploads
        // serialise on the tenant row lock on PostgreSQL (and SQLite permits one writer).
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        var pdf1 = System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 first-contents");
        var pdf2 = System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 second");
        var doc1 = await service.UploadAsync(new MemoryStream(pdf1), "dup.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerAId);
        var doc2 = await service.UploadAsync(new MemoryStream(pdf2), "dup.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerAId);
        Assert.NotEqual(doc1.StoragePath, doc2.StoragePath);
        Assert.All(new[] { doc1, doc2 }, d => Assert.Equal("dup.pdf", d.FileName));
        Assert.All(new[] { doc1, doc2 }, d => Assert.DoesNotContain("dup.pdf", d.StoragePath));
        foreach (var (doc, expected) in new[] { (doc1, pdf1), (doc2, pdf2) })
        {
            await using var stream = await service.OpenReadAsync(doc.Id);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            Assert.Equal(expected, ms.ToArray());
        }
    }

    // ---- Round-38 reconciliation tests ----

    private string TenantDir(Guid tenantId) => Path.Combine(_factory.DocsPath, tenantId.ToString("D"));

    private static string WriteAged(string dir, string name, string content, TimeSpan age)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }

    [Fact]
    public async Task Reconcile_DeletesStaleTempAndOrphan_KeepsReferencedYoungUnknownAndSymlinks()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        var dir = TenantDir(_ids.TenantA);

        // Referenced upload, aged beyond every threshold: must be KEPT.
        var referenced = await service.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 keep-me")),
            "keep.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerAId);
        var referencedPath = Path.Combine(_factory.DocsPath, referenced.StoragePath.Replace('/', Path.DirectorySeparatorChar));
        File.SetLastWriteTimeUtc(referencedPath, DateTime.UtcNow.AddDays(-30));

        var staleTemp = WriteAged(dir, ".tmp-" + Guid.NewGuid().ToString("N"), "partial", TimeSpan.FromDays(2));
        var youngTemp = WriteAged(dir, ".tmp-" + Guid.NewGuid().ToString("N"), "inflight", TimeSpan.Zero);
        var staleOrphan = WriteAged(dir, Guid.NewGuid().ToString("N"), "orphan", TimeSpan.FromDays(30));
        var youngOrphan = WriteAged(dir, Guid.NewGuid().ToString("N"), "recent", TimeSpan.Zero);
        var legacyStale = WriteAged(dir, "legacy-stale.txt", "old", TimeSpan.FromDays(30));
        var linkPath = Path.Combine(dir, "oldlink.txt");
        File.CreateSymbolicLink(linkPath, staleOrphan);
        File.SetLastWriteTimeUtc(linkPath, DateTime.UtcNow.AddDays(-30));

        var summary = await service.ReconcileAsync();
        Assert.Equal(1, summary.DeletedTempFiles);
        Assert.Equal(1, summary.DeletedOrphanFiles);
        Assert.Equal(0, summary.MissingReferencedFiles);
        Assert.False(File.Exists(staleTemp));
        Assert.False(File.Exists(staleOrphan));
        Assert.True(File.Exists(referencedPath));
        Assert.True(File.Exists(youngTemp));
        Assert.True(File.Exists(youngOrphan));
        Assert.True(File.Exists(legacyStale)); // unknown names are never auto-deleted
        Assert.True(File.Exists(linkPath));    // symlinks are never auto-deleted

        var second = await service.ReconcileAsync();
        Assert.Equal(0, second.DeletedTempFiles); // idempotent
        Assert.Equal(0, second.DeletedOrphanFiles);
    }

    [Fact]
    public async Task Reconcile_MissingReferencedFile_CountedAndRowUntouched()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        var doc = await service.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 gone")),
            "gone.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerAId);
        var storage = new LocalDocumentStorage(Options.Create(new DocumentStorageOptions { RootPath = _factory.DocsPath }));
        await storage.DeleteAsync(doc.StoragePath);
        var summary = await service.ReconcileAsync();
        Assert.Equal(1, summary.MissingReferencedFiles);
        Assert.True(await db.Documents.AsNoTracking().AnyAsync(d => d.Id == doc.Id)); // row left for operator restore decisions
    }

    [Fact]
    public async Task Reconcile_CancelledToken_NoDeletions()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        var staleTemp = WriteAged(TenantDir(_ids.TenantA), ".tmp-" + Guid.NewGuid().ToString("N"), "partial", TimeSpan.FromDays(2));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await service.ReconcileAsync(cts.Token));
        Assert.True(File.Exists(staleTemp));
    }

    [Fact]
    public async Task Reconcile_ConcurrentUploadInFlight_TempFileKept()
    {
        // Storage-level overlap: the temp object exists while the write is gated mid-copy.
        // Reconciliation (via the service over the same storage root) must not delete it.
        // NOTE: service-level uploads read the whole stream into memory before storage, so
        // temp-file overlap is a storage-layer phenomenon; service concurrency is serialized
        // by the tenant lock on PostgreSQL.
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-store-" + Guid.NewGuid().ToString("N"))).FullName;
        var (db1, tenant1) = await TenantDbAsync();
        var (db2, tenant2) = await TenantDbAsync();
        var storage = StorageFor(root);
        var reconciler = new DocumentService((IApplicationDbContext)db2, tenant2, storage,
            _factory.Services.GetRequiredService<ITenantUserDirectory>(),
            new ExternalCommandDocumentScanner(Options.Create(new DocumentScannerOptions()), Microsoft.Extensions.Logging.Abstractions.NullLogger<ExternalCommandDocumentScanner>.Instance));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var save = storage.SaveAsync(_ids.TenantA, new GatedReadStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 inflight"), started, release), "inflight.pdf");
        try
        {
            await WithTimeout(started.Task, "storage temp write in flight");
            var tenantDir = Path.Combine(root, _ids.TenantA.ToString("D"));
            var tempFiles = Directory.GetFiles(tenantDir, ".tmp-*");
            Assert.NotEmpty(tempFiles); // temp object exists mid-write
            var summary = await reconciler.ReconcileAsync();
            Assert.Equal(0, summary.DeletedTempFiles); // young/in-flight temp must survive reconciliation
            Assert.All(tempFiles, f => Assert.True(File.Exists(f)));
        }
        finally
        {
            release.TrySetResult();
            try { await WithTimeout(save, "gated save completion (cleanup)"); } catch { /* test cleanup only */ }
        }
        var path = await save;
        Assert.Equal("%PDF-1.7 inflight", await ReadAllTextAsync(storage, path));
        _ = db1; _ = tenant1;
    }

    [Fact]
    public async Task Reconcile_TenantIsolation_OtherTenantOrphansUntouched()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        var otherOrphan = WriteAged(TenantDir(_ids.TenantB), Guid.NewGuid().ToString("N"), "other-tenant", TimeSpan.FromDays(30));
        var summary = await service.ReconcileAsync();
        Assert.Equal(0, summary.DeletedOrphanFiles);
        Assert.True(File.Exists(otherOrphan));
    }

    [Fact]
    public void StorageFsync_InvalidDirectoryFd_ThrowsIOException()
    {
        Assert.Throws<IOException>(() => LocalDocumentStorage.FsyncDirectory(-1));
    }

    private sealed class CancellingDeleteStorage(IDocumentStorage inner, CancellationTokenSource cancelAfter, int cancelAtCount) : IDocumentStorage
    {
        private int _deletes;
        public int DeleteCalls => Volatile.Read(ref _deletes);
        public Task<string> SaveAsync(Guid tenantId, Stream content, string fileName, CancellationToken cancellationToken = default) => inner.SaveAsync(tenantId, content, fileName, cancellationToken);
        public Task<Stream> OpenReadAsync(string storagePath, CancellationToken cancellationToken = default) => inner.OpenReadAsync(storagePath, cancellationToken);
        public Task<TenantFileListing> ListTenantFilesAsync(Guid tenantId, CancellationToken cancellationToken = default) => inner.ListTenantFilesAsync(tenantId, cancellationToken);
        public Task<bool> ExistsAsync(string storagePath, CancellationToken cancellationToken = default) => inner.ExistsAsync(storagePath, cancellationToken);
        public async Task<DocumentDeleteOutcome> DeleteRegularFileAsync(string storagePath, CancellationToken cancellationToken = default)
        {
            var outcome = await inner.DeleteRegularFileAsync(storagePath, cancellationToken);
            if (outcome == DocumentDeleteOutcome.Deleted && Interlocked.Increment(ref _deletes) >= cancelAtCount) cancelAfter.Cancel();
            return outcome;
        }
        public async Task DeleteAsync(string storagePath, CancellationToken cancellationToken = default)
        {
            await inner.DeleteAsync(storagePath, cancellationToken);
            if (Interlocked.Increment(ref _deletes) >= cancelAtCount) cancelAfter.Cancel();
        }
    }

    [Fact]
    public async Task Reconcile_LargeCandidateSet_BatchedAndIdempotent()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        service.BatchSize = 200;
        await service.ReconcileAsync(); // clear aged leftovers from sibling tests sharing this tenant dir
        var dir = TenantDir(_ids.TenantA);
        for (var i = 0; i < 450; i++) WriteAged(dir, Guid.NewGuid().ToString("N"), "orphan", TimeSpan.FromDays(30));
        for (var i = 0; i < 250; i++) WriteAged(dir, ".tmp-" + Guid.NewGuid().ToString("N"), "temp", TimeSpan.FromDays(2));
        var referenced = await service.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 keep")),
            "keep.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerAId);
        var summary = await service.ReconcileAsync();
        Assert.Equal(450, summary.DeletedOrphanFiles);
        Assert.Equal(250, summary.DeletedTempFiles);
        Assert.Equal(0, summary.FailedDeletions);
        Assert.Equal(0, summary.MissingReferencedFiles);
        Assert.True(File.Exists(Path.Combine(_factory.DocsPath, referenced.StoragePath.Replace('/', Path.DirectorySeparatorChar))));
        var second = await service.ReconcileAsync();
        Assert.Equal(0, second.DeletedOrphanFiles + second.DeletedTempFiles);
    }

    [Fact]
    public async Task Reconcile_CancelBetweenBatches_RetryConverges()
    {
        var (db, tenant) = await TenantDbAsync();
        var dir = TenantDir(_ids.TenantA);
        await DocService(db, tenant).ReconcileAsync(); // deterministic baseline in the shared tenant dir
        var baselineGuids = Directory.GetFiles(dir).Count(f => Guid.TryParseExact(Path.GetFileName(f), "N", out _));
        for (var i = 0; i < 350; i++) WriteAged(dir, Guid.NewGuid().ToString("N"), "orphan", TimeSpan.FromDays(30));
        using var cts = new CancellationTokenSource();
        var cancelling = new CancellingDeleteStorage(
            new LocalDocumentStorage(Options.Create(new DocumentStorageOptions { RootPath = _factory.DocsPath })), cts, cancelAtCount: 250);
        var service = DocService(db, tenant, storage: cancelling);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await service.ReconcileAsync(cts.Token));
        var remainingGuids = Directory.GetFiles(dir).Count(f => Guid.TryParseExact(Path.GetFileName(f), "N", out _));
        var remainingAfterCancel = remainingGuids - baselineGuids;
        Assert.True(remainingAfterCancel is >= 1 and < 350, $"expected partial progress, {remainingAfterCancel} orphans remain");
        // Retry with the plain storage: converges, referenced set unaffected.
        var retry = await DocService(db, tenant).ReconcileAsync();
        Assert.Equal(remainingAfterCancel, retry.DeletedOrphanFiles);
        Assert.Equal(baselineGuids, Directory.GetFiles(dir).Count(f => Guid.TryParseExact(Path.GetFileName(f), "N", out _)));
        var third = await DocService(db, tenant).ReconcileAsync();
        Assert.Equal(0, third.DeletedOrphanFiles);
    }

    [Fact]
    public async Task Reconcile_DeleteFailuresCountedAndRetried()
    {
        var (db, tenant) = await TenantDbAsync();
        var dir = TenantDir(_ids.TenantA);
        await DocService(db, tenant).ReconcileAsync(); // clear aged leftovers from sibling tests
        var orphans = Enumerable.Range(0, 3).Select(_ => WriteAged(dir, Guid.NewGuid().ToString("N"), "orphan", TimeSpan.FromDays(30))).ToList();
        var service = DocService(db, tenant);
        // Make the tenant directory unwritable: every unlink fails (EACCES), sweep must report
        // failures honestly and delete nothing (also: referenced-set read already succeeded).
        if (OperatingSystem.IsWindows()) return; // unix permission-bit manipulation is Linux-only; CI runs Linux
        var mode = File.GetUnixFileMode(dir);
        try
        {
            File.SetUnixFileMode(dir, mode & ~UnixFileMode.UserWrite);
            var summary = await service.ReconcileAsync();
            Assert.Equal(3, summary.FailedDeletions);
            Assert.Equal(0, summary.DeletedOrphanFiles);
            Assert.All(orphans, f => Assert.True(File.Exists(f)));
        }
        finally { File.SetUnixFileMode(dir, mode); }
        var retry = await service.ReconcileAsync();
        Assert.Equal(3, retry.DeletedOrphanFiles);
        Assert.All(orphans, f => Assert.False(File.Exists(f)));
    }

    [Fact]
    public async Task Reconcile_DatabaseDisposed_NoDeletions()
    {
        var (db, tenant) = await TenantDbAsync();
        var orphan = WriteAged(TenantDir(_ids.TenantA), Guid.NewGuid().ToString("N"), "orphan", TimeSpan.FromDays(30));
        var service = DocService(db, tenant);
        db.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(async () => await service.ReconcileAsync());
        Assert.True(File.Exists(orphan)); // DB failure before any deletion decision: nothing deleted
        File.Delete(orphan); // self-cleanup: do not leak aged orphans into sibling tests sharing this tenant dir
    }

    private static void MkFifo(string path)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("mkfifo") { UseShellExecute = false };
        psi.ArgumentList.Add(path);
        using var proc = System.Diagnostics.Process.Start(psi)!;
        Assert.True(proc.WaitForExit(5000));
        Assert.Equal(0, proc.ExitCode);
    }

    private sealed class GateListStorage(IDocumentStorage inner, TaskCompletionSource started, TaskCompletionSource release) : IDocumentStorage
    {
        private int _listCalls;
        public Task<string> SaveAsync(Guid tenantId, Stream content, string fileName, CancellationToken cancellationToken = default) => inner.SaveAsync(tenantId, content, fileName, cancellationToken);
        public Task<Stream> OpenReadAsync(string storagePath, CancellationToken cancellationToken = default) => inner.OpenReadAsync(storagePath, cancellationToken);
        public Task DeleteAsync(string storagePath, CancellationToken cancellationToken = default) => inner.DeleteAsync(storagePath, cancellationToken);
        public Task<bool> ExistsAsync(string storagePath, CancellationToken cancellationToken = default) => inner.ExistsAsync(storagePath, cancellationToken);
        public Task<DocumentDeleteOutcome> DeleteRegularFileAsync(string storagePath, CancellationToken cancellationToken = default) => inner.DeleteRegularFileAsync(storagePath, cancellationToken);
        public async Task<TenantFileListing> ListTenantFilesAsync(Guid tenantId, CancellationToken cancellationToken = default)
        {
            var result = await inner.ListTenantFilesAsync(tenantId, cancellationToken);
            if (Interlocked.Increment(ref _listCalls) == 1)
            {
                started.TrySetResult();
                await release.Task;
            }
            return result;
        }
    }

    [Fact]
    public async Task Reconcile_SpecialFilesUnderReconciledTenant_PreservedAndCounted()
    {
        // Round-42 correction: special entries are planted under the ACTUAL tenant being
        // reconciled (TenantA via the service), so the sweep itself must classify and preserve
        // them. (The Round-41 version planted them under a random tenant directory and its
        // reconciliation assertions were vacuous.)
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        for (var i = 0; i < 10; i++) { var pre = await service.ReconcileAsync(); if (pre.DeletedOrphanFiles + pre.DeletedTempFiles == 0) break; } // baseline clean shared tenant dir
        var dir = TenantDir(_ids.TenantA);
        Directory.CreateDirectory(dir);
        var fifoName = Guid.NewGuid().ToString("N");
        var fifoPath = Path.Combine(dir, fifoName);
        MkFifo(fifoPath);
        File.SetLastWriteTimeUtc(fifoPath, DateTime.UtcNow.AddDays(-30));
        var socketName = "sock" + Guid.NewGuid().ToString("N")[..4];
        var socketPath = Path.Combine(dir, socketName);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(socketPath));
        File.SetLastWriteTimeUtc(socketPath, DateTime.UtcNow.AddDays(-30));
        var guidDirName = Guid.NewGuid().ToString("N");
        var guidDir = Path.Combine(dir, guidDirName);
        Directory.CreateDirectory(guidDir);
        File.SetLastWriteTimeUtc(guidDir, DateTime.UtcNow.AddDays(-30));
        try
        {
            var summary = await service.ReconcileAsync();
            Assert.Equal(0, summary.DeletedOrphanFiles);
            Assert.True(summary.SpecialFilesRetained >= 2, $"expected FIFO+socket counted special-retained, got {summary.SpecialFilesRetained}");
            Assert.True(summary.DirectoriesRetained >= 1, $"expected GUID directory counted retained, got {summary.DirectoriesRetained}");
            Assert.True(File.Exists(fifoPath));
            Assert.True(File.Exists(socketPath));
            Assert.True(Directory.Exists(guidDir));
        }
        finally
        {
            try { File.Delete(fifoPath); } catch { /* best effort */ }
            try { File.Delete(socketPath); } catch { /* best effort */ }
            try { Directory.Delete(guidDir, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Reconcile_HardLinkToReferencedFile_OrphanLinkDeletedContentPreserved()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        var doc = await service.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 linked")),
            "linked.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerAId);
        var dir = TenantDir(_ids.TenantA);
        var referencedPath = Path.Combine(_factory.DocsPath, doc.StoragePath.Replace('/', Path.DirectorySeparatorChar));
        var linkPath = Path.Combine(dir, Guid.NewGuid().ToString("N"));
        var lnPsi = new System.Diagnostics.ProcessStartInfo("ln") { UseShellExecute = false };
        lnPsi.ArgumentList.Add(referencedPath); lnPsi.ArgumentList.Add(linkPath);
        using (var ln = System.Diagnostics.Process.Start(lnPsi)!) Assert.True(ln.WaitForExit(5000) && ln.ExitCode == 0);
        File.SetLastWriteTimeUtc(linkPath, DateTime.UtcNow.AddDays(-30));
        var summary = await service.ReconcileAsync();
        Assert.Equal(1, summary.DeletedOrphanFiles); // the extra hard link name is unreferenced + aged
        Assert.False(File.Exists(linkPath));
        await using var stream = await service.OpenReadAsync(doc.Id); // referenced content intact via its own name
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        Assert.Equal("%PDF-1.7 linked", System.Text.Encoding.UTF8.GetString(ms.ToArray()));
    }

    [Fact]
    public async Task Reconcile_DanglingSymlink_PreservedAndOrphanDeleted()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        await service.ReconcileAsync(); // baseline
        var dir = TenantDir(_ids.TenantA);
        var orphan = WriteAged(dir, Guid.NewGuid().ToString("N"), "orphan", TimeSpan.FromDays(30));
        var danglingPath = Path.Combine(dir, Guid.NewGuid().ToString("N"));
        File.CreateSymbolicLink(danglingPath, Path.Combine(dir, "definitely-missing-target.txt"));
        File.SetLastWriteTimeUtc(danglingPath, DateTime.UtcNow.AddDays(-30));
        try
        {
            var summary = await service.ReconcileAsync();
            Assert.Equal(1, summary.DeletedOrphanFiles);
            // A dangling symlink stats fine as a link itself (no inspection failure on this
            // runtime); the guarantee asserted here is preservation + no deletion miscount.
            Assert.Equal(0, summary.FailedDeletions);
            Assert.False(File.Exists(orphan));
            Assert.True(File.Exists(danglingPath) || new FileInfo(danglingPath).LinkTarget is not null);
        }
        finally
        {
            try { File.Delete(danglingPath); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Storage_DeviceNodeOrDeviceSymlink_ClassifiedNonRegular()
    {
        var root = Directory.CreateDirectory("/tmp/bd-" + Guid.NewGuid().ToString("N")[..8]).FullName;
        try
        {
            var tenant = Guid.NewGuid();
            var dir = Path.Combine(root, tenant.ToString("D"));
            Directory.CreateDirectory(dir);
            var devName = Guid.NewGuid().ToString("N");
            var devPath = Path.Combine(dir, devName);
            var psi = new System.Diagnostics.ProcessStartInfo("mknod") { UseShellExecute = false };
            psi.ArgumentList.Add(devPath); psi.ArgumentList.Add("c"); psi.ArgumentList.Add("1"); psi.ArgumentList.Add("3");
            using var proc = System.Diagnostics.Process.Start(psi)!;
            Assert.True(proc.WaitForExit(5000));
            if (proc.ExitCode != 0)
            {
                // mknod requires CAP_MKNOD (unavailable to the app user in this environment).
                // Fall back to a symlink to a real character device: classification must still
                // report non-regular (and symlink) and never treat it as a deletable file.
                File.CreateSymbolicLink(devPath, "/dev/null");
            }
            File.SetLastWriteTimeUtc(devPath, DateTime.UtcNow.AddDays(-30));
            var storage = StorageFor(root);
            var entries = await storage.ListTenantFilesAsync(tenant);
            var entry = Assert.Single(entries.Files, e => e.RelativePath.EndsWith(devName));
            Assert.False(entry.IsRegularFile);
            File.Delete(devPath);
        }
        finally { try { Directory.Delete(root, true); } catch { /* best effort */ } }
    }

    [Fact]
    public async Task Reconcile_CandidateReplacedByFifo_SuspiciousSkippedNotFailed()
    {
        var (db, tenant) = await TenantDbAsync();
        await DocService(db, tenant).ReconcileAsync(); // baseline clean shared tenant dir
        var dir = TenantDir(_ids.TenantA);
        var victimName = Guid.NewGuid().ToString("N");
        var victimPath = WriteAged(dir, victimName, "orphan", TimeSpan.FromDays(30));
        var otherOrphan = WriteAged(dir, Guid.NewGuid().ToString("N"), "orphan2", TimeSpan.FromDays(30));

        var inner = new LocalDocumentStorage(Options.Create(new DocumentStorageOptions { RootPath = _factory.DocsPath }));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gated = new GateListStorage(inner, started, release);
        var service = DocService(db, tenant, storage: gated);
        var reconcile = service.ReconcileAsync();
        await WithTimeout(started.Task, "phase-1 listing gate");
        // Replace the candidate with a FIFO between enumeration and batch deletion.
        File.Delete(victimPath);
        MkFifo(victimPath);
        File.SetLastWriteTimeUtc(victimPath, DateTime.UtcNow.AddDays(-30));
        release.SetResult();
        var summary = await WithTimeout(reconcile, "reconciliation with replaced candidate");
        Assert.Equal(1, summary.DeletedOrphanFiles); // the untouched orphan
        Assert.Equal(1, summary.SuspiciousSkipped);  // the FIFO replacement
        Assert.Equal(0, summary.FailedDeletions);
        Assert.True(File.Exists(victimPath)); // FIFO preserved
        Assert.False(File.Exists(otherOrphan));
        File.Delete(victimPath); // test cleanup of the FIFO itself
    }

    [Fact]
    public async Task Reconcile_LargeTenant_MultiSweepConvergence()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        for (var i = 0; i < 10; i++) { var pre = await service.ReconcileAsync(); if (pre.DeletedOrphanFiles + pre.DeletedTempFiles == 0) break; } // baseline clean
        var dir = TenantDir(_ids.TenantA);
        var referenced = await service.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 keep-large")),
            "keep-large.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerAId);
        for (var i = 0; i < 4500; i++) WriteAged(dir, Guid.NewGuid().ToString("N"), "orphan", TimeSpan.FromDays(30));
        var totals = 0;
        for (var sweep = 0; sweep < 3; sweep++)
        {
            var s = await service.ReconcileAsync();
            totals += s.DeletedOrphanFiles;
            Assert.Equal(0, s.FailedDeletions);
        }
        Assert.Equal(4500, totals);
        var referencedPath = Path.Combine(_factory.DocsPath, referenced.StoragePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(referencedPath));
    }

    [Fact]
    public async Task Reconcile_DirectoryAccounting_NestedDirsCountedNotTraversed()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        var baseline = await service.ReconcileAsync();
        var dir = TenantDir(_ids.TenantA);
        var guidDir = Path.Combine(dir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(guidDir);
        var nestedFile = Path.Combine(guidDir, "nested.txt");
        await File.WriteAllTextAsync(nestedFile, "nested");
        File.SetLastWriteTimeUtc(guidDir, DateTime.UtcNow.AddDays(-30));
        var storage = new LocalDocumentStorage(Options.Create(new DocumentStorageOptions { RootPath = _factory.DocsPath }));
        var listing = await storage.ListTenantFilesAsync(_ids.TenantA);
        Assert.Contains(listing.Files, e => e.Kind == StoredEntryKind.Directory && e.RelativePath.EndsWith(Path.GetFileName(guidDir)));
        Assert.DoesNotContain(listing.Files, e => e.RelativePath.Contains("nested.txt")); // not traversed into
        var summary = await service.ReconcileAsync();
        Assert.True(summary.DirectoriesRetained > baseline.DirectoriesRetained);
        Assert.Equal(0, summary.DeletedOrphanFiles);
        Assert.True(Directory.Exists(guidDir));
        Assert.True(File.Exists(nestedFile));
        Directory.Delete(guidDir, true);
    }

    [Fact]
    public async Task Reconcile_VeryLargeTenant_ConvergesAcrossCappedSweeps()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        await service.ReconcileAsync(); // baseline clean
        var dir = TenantDir(_ids.TenantA);
        Directory.CreateDirectory(dir);
        var referenced = await service.UploadAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 keep12k")),
            "keep12k.pdf", "application/pdf", DocumentCategory.Other, "Customer", _ids.CustomerAId);
        const int orphanCount = 12000;
        for (var i = 0; i < orphanCount; i++)
            WriteAged(dir, Guid.NewGuid().ToString("N"), "orphan", TimeSpan.FromDays(30));

        var totalDeleted = 0;
        var incompleteSeen = false;
        for (var sweep = 0; sweep < 5; sweep++)
        {
            var s = await service.ReconcileAsync();
            totalDeleted += s.DeletedOrphanFiles;
            incompleteSeen |= s.SweepIncomplete;
            Assert.Equal(0, s.FailedDeletions);
            if (s.DeletedOrphanFiles == 0) break;
        }
        Assert.Equal(orphanCount, totalDeleted);
        Assert.True(incompleteSeen); // early sweeps hit the 20x200 batch cap and reported incomplete
        var referencedPath = Path.Combine(_factory.DocsPath, referenced.StoragePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(referencedPath));
        await using var stream = await service.OpenReadAsync(referenced.Id);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);
        Assert.Equal("%PDF-1.7 keep12k", System.Text.Encoding.UTF8.GetString(ms.ToArray()));
        // Leave no planted orphans behind for sibling tests sharing this tenant directory.
        foreach (var leftover in Directory.GetFiles(dir))
            if (Guid.TryParseExact(Path.GetFileName(leftover), "N", out _) && !File.Exists(Path.Combine(_factory.DocsPath, referenced.StoragePath.Replace('/', Path.DirectorySeparatorChar))))
                File.Delete(leftover);
    }

    // ---- Round-44 descriptor ownership + adversarial deletion ----

    [Fact]
    public async Task Storage_RootLevelDeletes_NoDoubleCloseCorruption()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-store-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var storage = StorageFor(root);
            await File.WriteAllTextAsync(Path.Combine(root, "rootfile.txt"), "root-content");
            await File.WriteAllTextAsync(Path.Combine(root, "rootfile2.txt"), "root-content-2");
            await storage.DeleteAsync("rootfile.txt"); // empty parent chain: helper must not alias rootFd
            Assert.False(File.Exists(Path.Combine(root, "rootfile.txt")));
            var outcome = await storage.DeleteRegularFileAsync("rootfile2.txt");
            Assert.Equal(DocumentDeleteOutcome.Deleted, outcome);
            Assert.False(File.Exists(Path.Combine(root, "rootfile2.txt")));
            // Repeated operations after root-level deletes still work (no stale/reused fd damage).
            var tenant = Guid.NewGuid();
            var saved = await storage.SaveAsync(tenant, new MemoryStream("after"u8.ToArray()), "ok.txt");
            Assert.Equal("after", await ReadAllTextAsync(storage, saved));
            await storage.DeleteAsync(saved);
            await Assert.ThrowsAsync<FileNotFoundException>(async () => await storage.OpenReadAsync(saved));
        }
        finally { try { Directory.Delete(root, true); } catch { /* best effort */ } }
    }

    [Fact]
    public async Task DeleteRegular_ReplacedBySymlinkOrFifoBeforeOpen_Preserved()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-store-" + Guid.NewGuid().ToString("N"))).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-out-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var storage = StorageFor(root);
            var tenant = Guid.NewGuid();
            var dir = Path.Combine(root, tenant.ToString("D"));
            Directory.CreateDirectory(dir);
            var secret = Path.Combine(outside, "secret.txt");
            await File.WriteAllTextAsync(secret, "outside-secret");
            var linkPath = Path.Combine(dir, "victim.txt");
            File.CreateSymbolicLink(linkPath, secret);
            Assert.Equal(DocumentDeleteOutcome.NotRegular, await storage.DeleteRegularFileAsync($"{tenant:D}/victim.txt"));
            Assert.Equal("outside-secret", await File.ReadAllTextAsync(secret));
            Assert.True(new FileInfo(linkPath).LinkTarget is not null);

            var fifoPath = Path.Combine(dir, "fifo-victim.txt");
            MkFifo(fifoPath);
            var fifoTask = Task.Run(async () => await storage.DeleteRegularFileAsync($"{tenant:D}/fifo-victim.txt"));
            var winner = await Task.WhenAny(fifoTask, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.True(winner == fifoTask, "DeleteRegularFileAsync blocked on a FIFO");
            Assert.Equal(DocumentDeleteOutcome.NotRegular, await fifoTask);
            Assert.True(File.Exists(fifoPath));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* best effort */ }
            try { Directory.Delete(outside, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task DeleteRegular_SwappedAfterOpenBeforeRename_IdentityMismatchRestoresOriginal()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-store-" + Guid.NewGuid().ToString("N"))).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-out-" + Guid.NewGuid().ToString("N"))).FullName;
        var trashSeen = (string?)null;
        try
        {
            var storage = StorageFor(root);
            var tenant = Guid.NewGuid();
            var saved = await storage.SaveAsync(tenant, new MemoryStream("candidate"u8.ToArray()), "cand.txt");
            var secret = Path.Combine(outside, "secret.txt");
            await File.WriteAllTextAsync(secret, "outside-secret");
            var fullPath = Path.Combine(root, saved.Replace('/', Path.DirectorySeparatorChar));
            LocalDocumentStorage.BeforeRenameForTests = (fileName, trashName) =>
            {
                trashSeen = trashName;
                File.Delete(fullPath);
                File.CreateSymbolicLink(fullPath, secret);
                return Task.CompletedTask;
            };
            var outcome = await storage.DeleteRegularFileAsync(saved);
            Assert.Equal(DocumentDeleteOutcome.NotRegular, outcome);
            // Restoration put the (swapped-in) symlink back under its original name; target intact.
            Assert.True(new FileInfo(fullPath).LinkTarget is not null);
            Assert.Equal("outside-secret", await File.ReadAllTextAsync(secret));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(fullPath)!, ".del-*"));
        }
        finally
        {
            LocalDocumentStorage.BeforeRenameForTests = null;
            try { Directory.Delete(root, true); } catch { /* best effort */ }
            try { Directory.Delete(outside, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task DeleteRegular_RestorationBlocked_TrashPreservedForOperator()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-store-" + Guid.NewGuid().ToString("N"))).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-out-" + Guid.NewGuid().ToString("N"))).FullName;
        string? trashSeen = null;
        try
        {
            var storage = StorageFor(root);
            var tenant = Guid.NewGuid();
            var saved = await storage.SaveAsync(tenant, new MemoryStream("candidate"u8.ToArray()), "cand.txt");
            var secret = Path.Combine(outside, "secret.txt");
            await File.WriteAllTextAsync(secret, "outside-secret");
            var fullPath = Path.Combine(root, saved.Replace('/', Path.DirectorySeparatorChar));
            LocalDocumentStorage.BeforeRenameForTests = (fileName, trashName) =>
            {
                trashSeen = trashName;
                File.Delete(fullPath);
                File.CreateSymbolicLink(fullPath, secret);
                return Task.CompletedTask;
            };
            LocalDocumentStorage.BeforeRestoreForTests = (fileName, trashName) =>
            {
                File.WriteAllText(fullPath, "occupier"); // original name now occupied: restore must not overwrite
                return Task.CompletedTask;
            };
            var outcome = await storage.DeleteRegularFileAsync(saved);
            Assert.Equal(DocumentDeleteOutcome.NotRegular, outcome);
            Assert.Equal("occupier", await File.ReadAllTextAsync(fullPath)); // occupier untouched
            Assert.Equal("outside-secret", await File.ReadAllTextAsync(secret));
            Assert.NotNull(trashSeen);
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(fullPath)!, trashSeen!))); // residual preserved for operator
        }
        finally
        {
            LocalDocumentStorage.BeforeRenameForTests = null;
            LocalDocumentStorage.BeforeRestoreForTests = null;
            try { Directory.Delete(root, true); } catch { /* best effort */ }
            try { Directory.Delete(outside, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task DeleteRegular_TrashCollisionAndUnlinkFailure_FailSafely()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-store-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var storage = StorageFor(root);
            var tenant = Guid.NewGuid();
            var saved = await storage.SaveAsync(tenant, new MemoryStream("candidate"u8.ToArray()), "cand.txt");
            var fullPath = Path.Combine(root, saved.Replace('/', Path.DirectorySeparatorChar));
            var dirPath = Path.GetDirectoryName(fullPath)!;
            string? trashSeen = null;
            LocalDocumentStorage.BeforeRenameForTests = (fileName, trashName) =>
            {
                trashSeen = trashName;
                File.WriteAllText(Path.Combine(dirPath, trashName), "collision"); // pre-create trash destination
                return Task.CompletedTask;
            };
            await Assert.ThrowsAsync<IOException>(async () => await storage.DeleteRegularFileAsync(saved));
            Assert.Equal("candidate", await ReadAllTextAsync(storage, saved)); // original untouched
            Assert.Equal("collision", await File.ReadAllTextAsync(Path.Combine(dirPath, trashSeen!)));
            LocalDocumentStorage.BeforeRenameForTests = null;

            // Unlink failure: replace renamed trash object with a directory before unlink.
            LocalDocumentStorage.BeforeUnlinkForTests = (fileName, trash) =>
            {
                var trashPath = Path.Combine(dirPath, trash);
                File.Delete(trashPath);
                Directory.CreateDirectory(trashPath);
                return Task.CompletedTask;
            };
            await Assert.ThrowsAsync<IOException>(async () => await storage.DeleteRegularFileAsync(saved));
            Assert.False(File.Exists(fullPath)); // candidate was renamed away; directory residual remains visible
            Assert.True(Directory.Exists(Path.Combine(dirPath, trashSeen!)) || Directory.EnumerateDirectories(dirPath).Any());
        }
        finally
        {
            LocalDocumentStorage.BeforeRenameForTests = null;
            LocalDocumentStorage.BeforeUnlinkForTests = null;
            try { Directory.Delete(root, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task DeleteRegular_MissingAndCancelled_Cases()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-store-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var storage = StorageFor(root);
            var tenant = Guid.NewGuid();
            Assert.Equal(DocumentDeleteOutcome.Missing, await storage.DeleteRegularFileAsync($"{tenant:D}/nope.txt"));
            var saved = await storage.SaveAsync(tenant, new MemoryStream("keep"u8.ToArray()), "keep.txt");
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await storage.DeleteRegularFileAsync(saved, cts.Token));
            Assert.Equal("keep", await ReadAllTextAsync(storage, saved));
        }
        finally { try { Directory.Delete(root, true); } catch { /* best effort */ } }
    }

    [Fact]
    public async Task Storage_ConcurrentRootAndNestedDeletes_AllSucceedSafely()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-store-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var storage = StorageFor(root);
            var tenant = Guid.NewGuid();
            var savedPaths = new List<string>();
            for (var i = 0; i < 10; i++)
            {
                savedPaths.Add(await storage.SaveAsync(tenant, new MemoryStream(System.Text.Encoding.UTF8.GetBytes($"nested-{i}")), $"n{i}.txt"));
                await File.WriteAllTextAsync(Path.Combine(root, $"root{i}.txt"), $"root-{i}");
            }
            var deletes = savedPaths.Select(p => storage.DeleteRegularFileAsync(p))
                .Concat(Enumerable.Range(0, 10).Select(i => storage.DeleteRegularFileAsync($"root{i}.txt"))).ToList();
            var outcomes = await Task.WhenAll(deletes);
            Assert.All(outcomes, o => Assert.Equal(DocumentDeleteOutcome.Deleted, o));
            Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
            var after = await storage.SaveAsync(tenant, new MemoryStream("still-works"u8.ToArray()), "after.txt");
            Assert.Equal("still-works", await ReadAllTextAsync(storage, after));
        }
        finally { try { Directory.Delete(root, true); } catch { /* best effort */ } }
    }

    [Fact]
    public async Task Listing_MetadataExactValues_SizeAndNanosecondMtime()
    {
        // Round-45 ABI regression: wrong struct-stat offsets (the ARM64 size/mtime fields)
        // would read atime-nsec / wrong fields and produce wildly wrong size/time. Controlled
        // distinct atime vs mtime makes any field mix-up obvious.
        var root = Directory.CreateDirectory("/tmp/bd-" + Guid.NewGuid().ToString("N")[..8]).FullName;
        try
        {
            var storage = StorageFor(root);
            var tenant = Guid.NewGuid();
            var dir = Path.Combine(root, tenant.ToString("D"));
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "sized.bin");
            var content = new byte[12345];
            Array.Fill(content, (byte)'A');
            await File.WriteAllBytesAsync(path, content);
            var mtime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567); // .1234567s
            var atime = new DateTime(2019, 6, 7, 8, 9, 10, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(path, mtime);
            File.SetLastAccessTimeUtc(path, atime);
            var emptyPath = Path.Combine(dir, "empty.bin");
            File.WriteAllBytes(emptyPath, []);
            File.SetLastWriteTimeUtc(emptyPath, mtime);

            var listing = await storage.ListTenantFilesAsync(tenant);
            var entry = Assert.Single(listing.Files, e => e.RelativePath.EndsWith("sized.bin"));
            Assert.Equal(StoredEntryKind.RegularFile, entry.Kind);
            Assert.Equal(12345, entry.Length);
            Assert.True(Math.Abs((entry.LastWriteUtc - mtime).TotalMilliseconds) < 1,
                $"mtime mismatch: got {entry.LastWriteUtc:o}, want {mtime:o} (atime was {atime:o})");
            var empty = Assert.Single(listing.Files, e => e.RelativePath.EndsWith("empty.bin"));
            Assert.Equal(0, empty.Length);
            Assert.True(Math.Abs((empty.LastWriteUtc - mtime).TotalMilliseconds) < 1);
        }
        finally { try { Directory.Delete(root, true); } catch { /* best effort */ } }
    }

    [Fact]
    public async Task Listing_SymlinkMetadataDescribesLinkItself()
    {
        var root = Directory.CreateDirectory("/tmp/bd-" + Guid.NewGuid().ToString("N")[..8]).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bd-out-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var storage = StorageFor(root);
            var tenant = Guid.NewGuid();
            var dir = Path.Combine(root, tenant.ToString("D"));
            Directory.CreateDirectory(dir);
            var target = Path.Combine(outside, "target.bin");
            await File.WriteAllBytesAsync(target, new byte[999]);
            var targetTime = new DateTime(2018, 3, 4, 5, 6, 7, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(target, targetTime);
            var linkPath = Path.Combine(dir, "link.bin");
            File.CreateSymbolicLink(linkPath, target);
            var listing = await storage.ListTenantFilesAsync(tenant);
            var entry = Assert.Single(listing.Files, e => e.RelativePath.EndsWith("link.bin"));
            Assert.Equal(StoredEntryKind.Symlink, entry.Kind);
            Assert.False(entry.IsRegularFile);
            Assert.True(entry.LastWriteUtc > targetTime.AddDays(365), "symlink mtime must be the link's own, not its target's");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* best effort */ }
            try { Directory.Delete(outside, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Reconcile_RetentionBoundary_AgedByControlledMtime()
    {
        var (db, tenant) = await TenantDbAsync();
        var service = DocService(db, tenant);
        await service.ReconcileAsync(); // baseline
        var dir = TenantDir(_ids.TenantA);
        var justAged = WriteAged(dir, Guid.NewGuid().ToString("N"), "x", TimeSpan.FromDays(7) + TimeSpan.FromHours(1));
        var justYoung = WriteAged(dir, Guid.NewGuid().ToString("N"), "x", TimeSpan.FromDays(7) - TimeSpan.FromHours(1));
        var summary = await service.ReconcileAsync();
        Assert.Equal(1, summary.DeletedOrphanFiles);
        Assert.False(File.Exists(justAged));
        Assert.True(File.Exists(justYoung));
    }

    // Round-46 native ABI contract: the raw struct-stat parser and syscall numbers are
    // only defined for Linux/glibc on x86-64 and aarch64. These pin the exact supported
    // values and prove unsupported architectures fail closed (PlatformNotSupportedException)
    // instead of silently interpreting memory with wrong offsets.

    [Fact]
    public void NativeAbi_SupportedArchitectures_HaveExactOffsetsAndSyscallNumbers()
    {
        Assert.Equal(24, LocalDocumentStorage.ModeOffsetFor(Architecture.X64));
        Assert.Equal(16, LocalDocumentStorage.ModeOffsetFor(Architecture.Arm64));
        Assert.Equal(144, LocalDocumentStorage.NativeStatSizeFor(Architecture.X64));
        Assert.Equal(128, LocalDocumentStorage.NativeStatSizeFor(Architecture.Arm64));
        Assert.True(LocalDocumentStorage.NativeStatSizeFor(Architecture.X64) <= LocalDocumentStorage.StatBufferSize);
        Assert.True(LocalDocumentStorage.NativeStatSizeFor(Architecture.Arm64) <= LocalDocumentStorage.StatBufferSize);
        Assert.Equal(437, LocalDocumentStorage.Openat2SyscallNumberFor(Architecture.X64));
        Assert.Equal(437, LocalDocumentStorage.Openat2SyscallNumberFor(Architecture.Arm64));
        Assert.Equal(316, LocalDocumentStorage.Renameat2SyscallNumberFor(Architecture.X64));
        Assert.Equal(276, LocalDocumentStorage.Renameat2SyscallNumberFor(Architecture.Arm64));
    }

    [Fact]
    public void NativeAbi_UnsupportedArchitecture_FailsClosed()
    {
        Assert.Throws<PlatformNotSupportedException>(() => LocalDocumentStorage.ModeOffsetFor(Architecture.X86));
        Assert.Throws<PlatformNotSupportedException>(() => LocalDocumentStorage.ModeOffsetFor(Architecture.Arm));
        Assert.Throws<PlatformNotSupportedException>(() => LocalDocumentStorage.Openat2SyscallNumberFor(Architecture.X86));
        Assert.Throws<PlatformNotSupportedException>(() => LocalDocumentStorage.Openat2SyscallNumberFor(Architecture.Arm));
        Assert.Throws<PlatformNotSupportedException>(() => LocalDocumentStorage.Renameat2SyscallNumberFor(Architecture.X86));
        Assert.Throws<PlatformNotSupportedException>(() => LocalDocumentStorage.Renameat2SyscallNumberFor(Architecture.Arm));
        Assert.Throws<PlatformNotSupportedException>(() => LocalDocumentStorage.NativeStatSizeFor(Architecture.X86));
        Assert.Throws<PlatformNotSupportedException>(() => LocalDocumentStorage.NativeStatSizeFor(Architecture.Arm));
    }

    [Fact]
    public void NativeRuntime_SupportedEnvironment_PassesGate()
    {
        // Runs on the glibc x86-64 container image and on the native ARM64 (glibc) CI
        // runner. On an unsupported libc/architecture this gate throws
        // PlatformNotSupportedException by design — the test failing there is the signal
        // that the environment is outside the documented support matrix (report §56),
        // not a silent pass with an unverified struct layout.
        LocalDocumentStorage.EnsureSupportedNativeRuntime();
    }

    // Round-47 invalid-metadata regression coverage. TryDecodeStatMetadata is pure, so
    // malformed values are exercised directly and deterministically (a real filesystem
    // cannot be made to return negative sizes or out-of-range nanoseconds). A false
    // result is exactly what makes ListTenantFilesAsync count the entry as an inspection
    // failure and retain it — malformed metadata can never become an aged candidate.

    private static byte[] StatBufferWith(long size, long sec, long nsec, uint mode = 0x81A4)
    {
        var buf = new byte[LocalDocumentStorage.StatBufferSize];
        BinaryPrimitives.WriteUInt32LittleEndian(
            buf.AsSpan(LocalDocumentStorage.ModeOffsetFor(RuntimeInformation.ProcessArchitecture), 4), mode);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(48, 8), size);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(88, 8), sec);
        BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(96, 8), nsec);
        return buf;
    }

    [Fact]
    public void NativeMetadata_ValidBoundaries_Accepted()
    {
        // Zero-byte file at the epoch with zero nanoseconds.
        Assert.True(LocalDocumentStorage.TryDecodeStatMetadata(
            StatBufferWith(0, 0, 0), out var mode, out var size, out var mtime));
        Assert.Equal(0x81A4u, mode);
        Assert.Equal(0, size);
        Assert.Equal(DateTime.UnixEpoch, mtime);

        // Upper legal nanosecond boundary: 999999999ns = 9999999 ticks (0.9999999s).
        Assert.True(LocalDocumentStorage.TryDecodeStatMetadata(
            StatBufferWith(12345, 0, 999_999_999), out _, out size, out mtime));
        Assert.Equal(12345, size);
        Assert.Equal(DateTime.UnixEpoch.AddTicks(9_999_999), mtime);

        // Valid negative (pre-epoch) timestamp must not be rejected for being negative.
        Assert.True(LocalDocumentStorage.TryDecodeStatMetadata(
            StatBufferWith(7, -1, 0), out _, out _, out mtime));
        Assert.Equal(new DateTime(1969, 12, 31, 23, 59, 59, DateTimeKind.Utc), mtime);

        // Sub-100ns remainder is truncated (documented): 123456789ns -> 1234567 ticks.
        Assert.True(LocalDocumentStorage.TryDecodeStatMetadata(
            StatBufferWith(1, 86400, 123_456_789), out _, out _, out mtime));
        Assert.Equal(DateTime.UnixEpoch.AddDays(1).AddTicks(1_234_567), mtime);
    }

    [Fact]
    public void NativeMetadata_InvalidValues_Rejected()
    {
        (long Size, long Sec, long Nsec, string Label)[] cases =
        [
            (-1, 0, 0, "negative size"),
            (long.MinValue, 0, 0, "size = long.MinValue"),
            (0, 0, -1, "negative nanoseconds"),
            (0, 0, 1_000_000_000, "nanoseconds = 1e9 (above upper legal bound)"),
            (0, long.MaxValue, 0, "timestamp seconds unrepresentable (max)"),
            (0, long.MinValue, 0, "timestamp seconds unrepresentable (min)"),
        ];
        foreach (var (size, sec, nsec, label) in cases)
        {
            Assert.True(
                !LocalDocumentStorage.TryDecodeStatMetadata(StatBufferWith(size, sec, nsec), out _, out _, out _),
                $"malformed metadata must be rejected: {label}");
        }

        // Truncated buffer: too short for the consumed fields must fail closed, not throw.
        Assert.False(LocalDocumentStorage.TryDecodeStatMetadata(new byte[16], out _, out _, out _));
    }

    // Round-47 native size verification (in-process sentinel method): glibc fstat writes
    // exactly sizeof(struct stat) bytes into a 0xFF-filled oversized buffer; every byte at
    // or beyond the struct size must remain untouched. Sizes differ by architecture
    // (144 on x86-64, 128 on aarch64). The authoritative offsetof proof from the system C
    // headers runs as the verify-stat-abi CI step on both runners
    // (scripts/verify-stat-abi.sh); this test proves the runtime library actually used by
    // LocalDocumentStorage writes the verified per-architecture structure on this host.
    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int AbiOpenat(int dirfd, byte[] path, int flags);
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int AbiFstat(int fd, byte[] buf);
    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int AbiClose(int fd);
    [DllImport("libc", EntryPoint = "gnu_get_libc_version", SetLastError = true)]
    private static extern IntPtr AbiGlibcVersion();

    [Fact]
    public void NativeAbi_StructStatSize_RuntimeSentinelVerification()
    {
        var arch = RuntimeInformation.ProcessArchitecture;
        var libcVersion = Marshal.PtrToStringAnsi(AbiGlibcVersion()) ?? "unknown";
        var buf = new byte[1024];
        Array.Fill(buf, (byte)0xFF);
        var fd = AbiOpenat(-100, System.Text.Encoding.UTF8.GetBytes("/\0"), 0x80000 /*O_CLOEXEC*/);
        Assert.True(fd >= 0, $"openat(/) failed with errno {Marshal.GetLastWin32Error()}");
        try { Assert.Equal(0, AbiFstat(fd, buf)); }
        finally { AbiClose(fd); }

        var lastWritten = -1;
        for (var i = buf.Length - 1; i >= 0; i--)
            if (buf[i] != 0xFF) { lastWritten = i; break; }
        var writtenSize = lastWritten + 1;
        var expectedSize = LocalDocumentStorage.NativeStatSizeFor(arch);
        _output.WriteLine($"arch={arch} libc=glibc-{libcVersion} sentinelWrittenBytes={writtenSize} expectedNativeSize={expectedSize} assumedStatBufferSize={LocalDocumentStorage.StatBufferSize}");

        Assert.Equal(expectedSize, writtenSize);
        Assert.True(expectedSize <= LocalDocumentStorage.StatBufferSize);
        // Every field LocalDocumentStorage consumes fits inside the verified size.
        Assert.True(LocalDocumentStorage.ModeOffsetFor(arch) + 4 <= writtenSize);
        Assert.True(48 + 8 <= writtenSize);   // st_size @48 (8 bytes)
        Assert.True(88 + 16 <= writtenSize);  // st_mtim @88..103
    }
}
