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
    /// <summary>Canonical containment check with a directory-separator boundary (a naive string-prefix check would let "/data/documents-evil" pass for root "/data/documents").</summary>
    private string ResolveUnderRoot(string relativePath)
    {
        var root = Path.GetFullPath(options.Value.RootPath);
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));
        if (!fullPath.StartsWith(rootWithSeparator, StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid storage path.");
        return fullPath;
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
    public async Task<DocumentScanResult> ScanAsync(string fileName, byte[] content, CancellationToken cancellationToken = default)
    {
        var o = options.Value;
        if (!o.Enabled)
            return new DocumentScanResult(DocumentScanVerdict.Clean, "scanner disabled by configuration");
        if (string.IsNullOrWhiteSpace(o.Command))
        {
            logger.LogWarning("Document scanner enabled but no command configured; rejecting upload");
            return new DocumentScanResult(DocumentScanVerdict.Unavailable, "no scanner command configured");
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(o.TimeoutSeconds <= 0 ? 30 : o.TimeoutSeconds));
        Process? proc = null;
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
            await proc.StandardInput.BaseStream.WriteAsync(content, cts.Token);
            proc.StandardInput.Close();
            await proc.WaitForExitAsync(cts.Token);
            return proc.ExitCode switch
            {
                0 => new DocumentScanResult(DocumentScanVerdict.Clean, null),
                1 => new DocumentScanResult(DocumentScanVerdict.Infected, "scanner reported malware"),
                var code => new DocumentScanResult(DocumentScanVerdict.Unavailable, $"scanner exit code {code}")
            };
        }
        catch (OperationCanceledException)
        {
            try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { /* process already gone */ }
            logger.LogWarning("Document scanner timed out or was cancelled; rejecting upload fail-closed");
            return new DocumentScanResult(DocumentScanVerdict.Unavailable, "scanner timeout/cancelled");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Document scanner unavailable");
            return new DocumentScanResult(DocumentScanVerdict.Unavailable, ex.GetType().Name);
        }
        finally
        {
            proc?.Dispose();
        }
    }
}
