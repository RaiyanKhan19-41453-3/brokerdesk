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

