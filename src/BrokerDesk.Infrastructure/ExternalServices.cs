using System.Diagnostics;
using System.Net;
using System.Net.Mail;
using BrokerDesk.Application;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BrokerDesk.Infrastructure;

public sealed class SmtpOptions
{
    public string Host { get; set; } = "localhost";
    public int Port { get; set; } = 1025;
    public string FromAddress { get; set; } = "no-reply@brokerdesk.local";
    public string FromName { get; set; } = "BrokerDesk";
    public string? Username { get; set; }
    public string? Password { get; set; }
    public bool EnableSsl { get; set; }
}

/// <summary>SMTP sender used with Mailpit in development. Delivery is only reported after the SMTP server accepts the message.</summary>
public sealed class SmtpEmailSender(IOptions<SmtpOptions> options, ILogger<SmtpEmailSender> logger) : IEmailSender
{
    public async Task SendAsync(string toEmail, string subject, string body, CancellationToken cancellationToken = default)
    {
        var o = options.Value;
        using var message = new MailMessage
        {
            From = new MailAddress(o.FromAddress, o.FromName),
            Subject = subject,
            Body = body,
            IsBodyHtml = false
        };
        message.To.Add(toEmail);
        using var client = new SmtpClient(o.Host, o.Port)
        {
            EnableSsl = o.EnableSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network
        };
        if (!string.IsNullOrWhiteSpace(o.Username))
            client.Credentials = new NetworkCredential(o.Username, o.Password);
        await client.SendMailAsync(message, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Email accepted by SMTP server."); // recipient intentionally not logged (PII)
    }
}

public sealed class DocumentStorageOptions
{
    public string RootPath { get; set; } = "/data/documents";
}

/// <summary>
/// Filesystem document storage on a Docker volume, outside the web root. The IDocumentStorage
/// boundary allows swapping this for S3/MinIO later without touching business services.
/// </summary>
public sealed class LocalDocumentStorage(IOptions<DocumentStorageOptions> options) : IDocumentStorage
{
    /// <summary>Canonical containment check with a directory-separator boundary (a naive string-prefix check would let "/data/documents-evil" pass for root "/data/documents").
    /// Also resolves symlinks in the existing portion of the path (Round 35): a symlink planted
    /// inside the root (file or tenant directory) that points outside canonicalizes outside the
    /// canonical root and is rejected, so writes/reads can never escape the storage root through
    /// a link. The non-existent suffix is appended after canonicalization of its existing parent.</summary>
    private string ResolveUnderRoot(string relativePath)
    {
        var root = Canonicalize(Path.GetFullPath(options.Value.RootPath));
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));
        var canonical = Canonicalize(fullPath);
        if (!canonical.StartsWith(rootWithSeparator, StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid storage path.");
        return canonical;
    }

    /// <summary>Resolves symlinks in the existing prefix of <paramref name="path"/> (file or
    /// directory), preserving any not-yet-existing suffix verbatim.</summary>
    private static string Canonicalize(string path)
    {
        var existing = path;
        var suffix = string.Empty;
        while (!File.Exists(existing) && !Directory.Exists(existing))
        {
            var parent = Path.GetDirectoryName(existing);
            if (string.IsNullOrEmpty(parent) || parent == existing) break;
            suffix = existing[parent.Length..] + suffix;
            existing = parent;
        }
        string resolved;
        FileSystemInfo? info = Directory.Exists(existing) ? new DirectoryInfo(existing) : File.Exists(existing) ? new FileInfo(existing) : null;
        var linkTarget = info?.ResolveLinkTarget(returnFinalTarget: true);
        resolved = linkTarget?.FullName ?? existing;
        return resolved + suffix;
    }

    public async Task<string> SaveAsync(Guid tenantId, Stream content, string fileName, CancellationToken cancellationToken = default)
    {
        var safeName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = "document.bin";
        var relative = Path.Combine(tenantId.ToString("D"), $"{Guid.NewGuid():N}-{safeName}");
        var fullPath = ResolveUnderRoot(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await using var file = File.Create(fullPath);
        await content.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
        return relative.Replace('\\', '/');
    }

    public Task<Stream> OpenReadAsync(string storagePath, CancellationToken cancellationToken = default)
    {
        var fullPath = ResolveUnderRoot(storagePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Stored document was not found.", storagePath);
        Stream stream = File.OpenRead(fullPath);
        return Task.FromResult(stream);
    }

    public Task DeleteAsync(string storagePath, CancellationToken cancellationToken = default)
    {
        var fullPath = ResolveUnderRoot(storagePath);
        if (File.Exists(fullPath))
            File.Delete(fullPath);
        return Task.CompletedTask;
    }
}


public sealed class DocumentScannerOptions
{
    /// <summary>False (default) = scanning not configured; uploads proceed after signature/size
    /// validation only. This is an operator safety decision (see runbook) — never claim scanning
    /// exists unless Enabled with a working Command.</summary>
    public bool Enabled { get; set; }
    /// <summary>Executable invoked with the file bytes on stdin (no shell). Exit 0 = clean,
    /// 1 = infected, anything else = unavailable. E.g. clamdscan --stream.</summary>
    public string? Command { get; set; }
    public int TimeoutSeconds { get; set; } = 30;
}

/// <summary>
/// Provider-neutral external-command scanner. Fails closed: missing command, spawn failure,
/// timeout (process tree killed), or unexpected exit code all yield Unavailable, which the
/// upload path rejects. When disabled it returns Clean immediately (operator opted out —
/// documented as no scanning, never as protection).
/// </summary>
public sealed class ExternalCommandDocumentScanner(IOptions<DocumentScannerOptions> options, ILogger<ExternalCommandDocumentScanner> logger) : IDocumentScanner
{
    private const int DiagnosticCapBytes = 8192;

    public async Task<DocumentScanResult> ScanAsync(string fileName, byte[] content, CancellationToken cancellationToken = default)
    {
        var o = options.Value;
        // Caller cancellation always propagates (never converted to a verdict), even when
        // scanning is disabled — a cancelled upload must abort, not proceed unscanned.
        cancellationToken.ThrowIfCancellationRequested();
        if (!o.Enabled)
            return new DocumentScanResult(DocumentScanVerdict.Clean, "scanner disabled by configuration");
        if (string.IsNullOrWhiteSpace(o.Command))
        {
            logger.LogWarning("Document scanner enabled but no command configured; rejecting upload");
            return new DocumentScanResult(DocumentScanVerdict.Unavailable, "no scanner command configured");
        }

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(o.TimeoutSeconds <= 0 ? 30 : o.TimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        Process? proc = null;
        var drainOut = Task.FromResult(string.Empty);
        var drainErr = Task.FromResult(string.Empty);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = o.Command,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            proc = Process.Start(psi) ?? throw new InvalidOperationException("scanner process did not start");
            // Drain BOTH streams concurrently from the start, keeping only a bounded diagnostic
            // prefix. Without draining, a scanner emitting >pipe-buffer output blocks forever.
            drainOut = DrainBoundedAsync(proc.StandardOutput.BaseStream);
            drainErr = DrainBoundedAsync(proc.StandardError.BaseStream);
            await proc.StandardInput.BaseStream.WriteAsync(content, linked.Token);
            proc.StandardInput.Close();
            await proc.WaitForExitAsync(linked.Token);
            await DrainQuietlyAsync(drainOut);
            await DrainQuietlyAsync(drainErr);
            return proc.ExitCode switch
            {
                0 => new DocumentScanResult(DocumentScanVerdict.Clean, null),
                1 => new DocumentScanResult(DocumentScanVerdict.Infected, "scanner reported malware"),
                var code => new DocumentScanResult(DocumentScanVerdict.Unavailable, $"scanner exit code {code}")
            };
        }
        catch (OperationCanceledException)
        {
            TryKillTree(proc);
            // Observe drain completion before disposing (no unobserved background tasks).
            await DrainQuietlyAsync(drainOut);
            await DrainQuietlyAsync(drainErr);
            if (cancellationToken.IsCancellationRequested)
                throw; // caller/request cancellation propagates — never converted to a verdict
            logger.LogWarning("Document scanner timed out; rejecting upload fail-closed");
            return new DocumentScanResult(DocumentScanVerdict.Unavailable, "scanner timeout");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryKillTree(proc);
            await DrainQuietlyAsync(drainOut);
            await DrainQuietlyAsync(drainErr);
            logger.LogWarning(ex, "Document scanner unavailable");
            return new DocumentScanResult(DocumentScanVerdict.Unavailable, ex.GetType().Name);
        }
        finally
        {
            proc?.Dispose();
        }
    }

    private static void TryKillTree(Process? proc)
    {
        try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); }
        catch { /* process already gone */ }
    }

    private static async Task DrainQuietlyAsync(Task drain)
    {
        try { await drain.ConfigureAwait(false); } catch { /* torn down on process kill; diagnostic only */ }
    }

    /// <summary>Drains a stream to EOF (so the writer never blocks on a full pipe) while retaining
    /// only the first <see cref="DiagnosticCapBytes"/> bytes for diagnostics. Document contents
    /// are never retained beyond that bounded prefix and are never logged by this class.</summary>
    private async Task<string> DrainBoundedAsync(Stream stream)
    {
        var buffer = new byte[4096];
        using var kept = new MemoryStream();
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                if (kept.Length < DiagnosticCapBytes)
                {
                    var take = (int)Math.Min(buffer.Length, DiagnosticCapBytes - kept.Length);
                    if (take > 0) kept.Write(buffer, 0, take);
                }
            }
        }
        catch { /* stream torn down (process killed); partial diagnostic retained */ }
        return System.Text.Encoding.UTF8.GetString(kept.ToArray());
    }
}
