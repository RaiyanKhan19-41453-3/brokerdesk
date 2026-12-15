using Microsoft.Extensions.Logging;
using BrokerDesk.Domain;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Application;

public sealed class RenewalService(IApplicationDbContext db, ITenantContext tenant, NotificationService notifications, ITenantUserDirectory userDirectory)
{
    /// <summary>
    /// Idempotent renewal scan for the current tenant (tenant context must be set by caller —
    /// the background job sets it per agency). Creates one PolicyRenewal per policy cycle and
    /// queues reminder notifications at the agency's configured reminder offsets.
    /// Re-running never duplicates records because CycleKey is unique per tenant+policy+cycle.
    /// </summary>
    public async Task<int> RunScanAsync(CancellationToken ct = default)
    {
        var tenantId = Guard.RequireTenant(tenant);
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(tenantId, ct);
        // HTTP-initiated scans revalidate the actor; the background job runs with no user
        // identity (system context) and is guarded by its tenant-scoped execution instead.
        if (tenant.UserId.HasValue)
            await FinanceActorGuardCore.EnsureActorWithRolesAsync(userDirectory, tenant,
                RoleNames.Staff.Append(RoleNames.PlatformAdministrator).ToArray(), ct);
        var tenantEntity = await db.Tenants.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tenantId, ct);
        var reminderDays = ParseReminderDays(tenantEntity?.RenewalReminderDays);
        var now = DateTime.UtcNow;
        var horizon = now.AddDays(reminderDays.Length > 0 ? reminderDays.Max() : 30);

        var policies = await db.Policies
            .Where(p => p.Status == PolicyStatus.Active || p.Status == PolicyStatus.Expired)
            .Where(p => p.EndDateUtc > now.AddDays(-30) && p.EndDateUtc <= horizon.AddDays(1))
            .ToListAsync(ct);

        var created = 0;
        foreach (var policy in policies)
        {
            if (!WorkflowRules.IsRenewalEligible(policy.Status, policy.EndDateUtc, now)) continue;
            var cycle = WorkflowRules.RenewalCycleKey(policy.Id, policy.EndDateUtc);
            var exists = await db.PolicyRenewals.AnyAsync(r => r.CycleKey == cycle, ct);
            if (!exists)
            {
                db.PolicyRenewals.Add(new PolicyRenewal
                {
                    TenantId = tenantId, PolicyId = policy.Id, CustomerId = policy.CustomerId,
                    AssignedAgentUserId = policy.AgentUserId, Status = RenewalStatus.Pending,
                    DueDateUtc = policy.EndDateUtc, CycleKey = cycle
                });
                created++;
            }

            var daysLeft = (int)Math.Ceiling((policy.EndDateUtc - now).TotalDays);
            var dueReminder = reminderDays.Where(d => daysLeft <= d).OrderByDescending(d => d).FirstOrDefault();
            // Queue a new reminder only when the stage changes; keyed idempotently per policy+stage+cycle.
            var reminderKey = $"RENEW-{policy.Id:N}-{cycle}-{dueReminder}";
            var customer = await db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == policy.CustomerId, ct);
            if (customer is not null)
            {
                await notifications.QueueEmailIdempotentAsync(
                    tenantId, customer.Email,
                    $"Renewal reminder: policy {policy.Number}",
                    $"Your insurance policy {policy.Number} is due for renewal on {policy.EndDateUtc:yyyy-MM-dd} (in about {Math.Max(0, daysLeft)} day(s)). Your agency will contact you about renewing. Sum insured: {policy.SumInsured:N2} {policy.CurrencyCode}.",
                    reminderKey, nameof(Policy), policy.Id, ct);
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return created;
    }

    public static int[] ParseReminderDays(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new[] { 30, 15, 7, 0 };
        var parsed = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => int.TryParse(s, out var v) ? v : -1).Where(v => v >= 0).ToArray();
        return parsed.Length > 0 ? parsed : new[] { 30, 15, 7, 0 };
    }

    public async Task<List<PolicyRenewal>> GetQueueAsync(RenewalStatus? status, CancellationToken ct = default)
    {
        var q = db.PolicyRenewals.Include(r => r.Policy).Include(r => r.Customer).AsQueryable();
        if (status.HasValue) q = q.Where(r => r.Status == status);
        return await q.OrderBy(r => r.DueDateUtc).ToListAsync(ct);
    }

    public async Task UpdateStatusAsync(Guid renewalId, RenewalStatus status, string? notes, CancellationToken ct = default)
    {
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await FinanceActorGuardCore.EnsureActorWithRolesAsync(userDirectory, tenant,
            RoleNames.Staff.Append(RoleNames.PlatformAdministrator).ToArray(), ct);
        var renewal = await Guard.RequireFound(db.PolicyRenewals.FirstOrDefaultAsync(r => r.Id == renewalId, ct), "Renewal");
        renewal.Status = status;
        if (!string.IsNullOrWhiteSpace(notes)) renewal.Notes = notes;
        renewal.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}

public sealed record ClaimCreate(Guid PolicyId, DateTime IncidentDateUtc, string Description, decimal EstimatedAmount, string CurrencyCode);

public sealed class ClaimService(IApplicationDbContext db, ITenantContext tenant, ITenantUserDirectory userDirectory, NumberService numbers)
{
    public async Task<List<Claim>> SearchAsync(string? search, ClaimStatus? status, Guid? customerId, CancellationToken ct = default)
    {
        var q = db.Claims.Include(c => c.Policy).Include(c => c.Customer).AsQueryable();
        if (status.HasValue) q = q.Where(c => c.Status == status);
        if (customerId.HasValue) q = q.Where(c => c.CustomerId == customerId);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            q = q.Where(c => c.Number.ToLower().Contains(s) || (c.InsurerReference != null && c.InsurerReference.ToLower().Contains(s)));
        }
        return await q.OrderByDescending(c => c.ReportedDateUtc).ToListAsync(ct);
    }

    public async Task<Claim> GetAsync(Guid id, CancellationToken ct = default) =>
        await Guard.RequireFound(db.Claims.Include(c => c.Policy).Include(c => c.Customer).Include(c => c.History)
            .FirstOrDefaultAsync(c => c.Id == id, ct), "Claim");

    /// <summary>First notification of loss (FNOL). Customers may only report against their own policies (enforced by caller + tenant/customer checks here).</summary>
    public async Task<Claim> ReportAsync(ClaimCreate input, Guid? reportedByCustomerId, CancellationToken ct = default)
    {
        MoneyRules.ValidateCurrency(input.CurrencyCode);
        MoneyRules.ValidateAmount(input.EstimatedAmount, "Estimated amount");
        var tenantId = Guard.RequireTenant(tenant);
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(tenantId, ct);
        // Actor revalidated from current DB state inside the transaction (tenant lock held):
        // portal reporters must be the policy's own customer; staff reporters need a claims role.
        var reportingActor = await FinanceActorGuardCore.EnsureActorInCurrentTenantAsync(userDirectory, tenant, ct);
        var policy = await db.Policies.FirstOrDefaultAsync(p => p.Id == input.PolicyId, ct)
            ?? throw new BusinessException("Policy was not found.");
        if (policy.TenantId != tenantId)
            throw new BusinessException("Policy was not found.");
        if (reportedByCustomerId.HasValue)
        {
            if (policy.CustomerId != reportedByCustomerId || reportingActor.CustomerId != reportedByCustomerId)
                throw new BusinessException("You can only report a claim against your own policy.");
        }
        else if (!reportingActor.Roles.Intersect(new[] { RoleNames.PlatformAdministrator, RoleNames.AgencyOwner, RoleNames.AgencyAdministrator, RoleNames.ClaimsOfficer, RoleNames.Agent }).Any())
        {
            throw new BusinessException("The acting user is no longer authorized to report claims.");
        }
        if (policy.Status is PolicyStatus.Cancelled or PolicyStatus.Lapsed)
            throw new BusinessException("Claims cannot be reported against a cancelled or lapsed policy.");
        if (!string.Equals(policy.CurrencyCode, input.CurrencyCode.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new BusinessException("Claim currency must match the policy currency.");
        var number = await numbers.NextAsync(NumberService.Claim, "CL", () => numbers.MaxClaimSuffixAsync(ct), ct);
        var claim = new Claim
        {
            TenantId = tenantId, Number = number, PolicyId = policy.Id, CustomerId = policy.CustomerId,
            ReportedByUserId = tenant.UserId, IncidentDateUtc = DateTime.SpecifyKind(input.IncidentDateUtc, DateTimeKind.Utc),
            Description = input.Description, EstimatedAmount = MoneyRules.Round(input.EstimatedAmount),
            CurrencyCode = input.CurrencyCode.Trim().ToUpperInvariant(), Status = ClaimStatus.Reported,
            History = new List<ClaimHistory> { new() { TenantId = tenantId, Status = ClaimStatus.Reported, Note = "First notification of loss received.", ChangedByUserId = tenant.UserId } }
        };
        db.Claims.Add(claim);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Claim.Report", nameof(Claim), claim.Id.ToString(), claim.Number, ct);
        return claim;
    }

    /// <summary>Record an insurer-driven decision. The agency records the carrier's outcome; it does not approve claims itself.</summary>
    public async Task TransitionAsync(Guid claimId, ClaimStatus to, string? insurerReference, decimal? approvedAmount, decimal? paidAmount, string? notes, Guid? assignOfficerId, CancellationToken ct = default)
    {
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await db.LockClaimRowAsync(claimId, ct);
        var claim = await GetAsync(claimId, ct);
        var actingClaims = await FinanceActorGuardCore.EnsureActorInCurrentTenantAsync(userDirectory, tenant, ct);
        if (!actingClaims.Roles.Intersect(new[] { RoleNames.PlatformAdministrator, RoleNames.AgencyOwner, RoleNames.AgencyAdministrator, RoleNames.ClaimsOfficer, RoleNames.Agent }).Any())
            throw new BusinessException("The acting user is no longer authorized to manage claims.");
        WorkflowRules.EnsureClaimCanTransition(claim.Status, to);
        claim.Status = to;
        if (!string.IsNullOrWhiteSpace(insurerReference)) claim.InsurerReference = insurerReference.Trim();
        if (approvedAmount.HasValue)
        {
            MoneyRules.EnsureNotNegative(approvedAmount.Value, "Approved amount");
            claim.ApprovedAmount = MoneyRules.Round(approvedAmount.Value);
        }
        if (paidAmount.HasValue)
        {
            MoneyRules.EnsureNotNegative(paidAmount.Value, "Paid amount");
            claim.PaidAmount = MoneyRules.Round(paidAmount.Value);
        }
        if (!string.IsNullOrWhiteSpace(notes)) claim.SettlementNotes = notes;
        if (assignOfficerId.HasValue)
        {
            // Service-level invariant (not controller-only): assignee must be an active user
            // of the claim's own tenant holding a claims-appropriate role.
            var officer = await userDirectory.GetByIdAsync(assignOfficerId.Value, ct)
                ?? throw new BusinessException("Claims officer was not found.");
            if (officer.TenantId != claim.TenantId || !officer.IsActive)
                throw new BusinessException("Claims can only be assigned to an active user of the same agency.");
            if (!officer.Roles.Intersect(RolePolicy.ClaimsAssignableRoles).Any())
                throw new BusinessException("Claims can only be assigned to a claims officer or agency administrator/owner of this agency.");
            claim.AssignedOfficerUserId = assignOfficerId;
        }
        claim.UpdatedAtUtc = DateTime.UtcNow;
        db.ClaimHistories.Add(new ClaimHistory { TenantId = claim.TenantId, ClaimId = claim.Id, Status = to, Note = notes, ChangedByUserId = tenant.UserId });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Claim.Transition", nameof(Claim), claim.Id.ToString(), $"{claim.Number} -> {to}", ct);
    }
}

public sealed class NotificationService(IApplicationDbContext db, IEmailSender email)
{
    public async Task<Notification> QueueEmailAsync(Guid tenantId, Guid? userId, Guid? customerId, string? toEmail, string subject, string body, string? relatedType = null, Guid? relatedId = null, CancellationToken ct = default)
    {
        var n = new Notification
        {
            TenantId = tenantId, UserId = userId, CustomerId = customerId, Channel = "Email",
            Subject = subject, Body = body, RecipientEmail = toEmail,
            RelatedEntityType = relatedType, RelatedEntityId = relatedId,
            IdempotencyKey = Guid.NewGuid().ToString("N")
        };
        db.Notifications.Add(n);
        await db.SaveChangesAsync(ct);
        return n;
    }

    public async Task<Notification?> QueueEmailIdempotentAsync(Guid tenantId, string? toEmail, string subject, string body, string idempotencyKey, string? relatedType = null, Guid? relatedId = null, CancellationToken ct = default)
    {
        if (await db.Notifications.AnyAsync(n => n.IdempotencyKey == idempotencyKey, ct)) return null;
        var n = new Notification
        {
            TenantId = tenantId, Channel = "Email", Subject = subject, Body = body, RecipientEmail = toEmail,
            RelatedEntityType = relatedType, RelatedEntityId = relatedId, IdempotencyKey = idempotencyKey
        };
        db.Notifications.Add(n);
        await db.SaveChangesAsync(ct);
        return n;
    }

    public const int MaxAttempts = 5;
    public static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Durable, recoverable dispatch (at-least-once; see ADR-004 amendment):
    /// candidates are atomically claimed with a lease token (ExecuteUpdate) so two workers
    /// cannot process the same row; crashed workers' leases expire and are reclaimed;
    /// transient SMTP failures retry with exponential backoff; invalid recipients and
    /// exhausted attempts are dead-lettered. A row becomes Sent only after SMTP accepts,
    /// and completion updates are fenced by the claim token. A crash between SMTP acceptance
    /// and the completion update can still re-send on recovery — duplicates are possible
    /// in that narrow window and are accepted/documented rather than hidden.
    /// </summary>
    public async Task<(int Sent, int Failed)> DispatchPendingAsync(Guid? tenantId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var query = db.Notifications.AsNoTracking().Where(n =>
            ((n.Status == NotificationStatus.Queued || n.Status == NotificationStatus.Failed)
                && (n.NextAttemptAtUtc == null || n.NextAttemptAtUtc <= now)
                && n.AttemptCount < MaxAttempts)
            || (n.Status == NotificationStatus.Processing && n.LeaseExpiresAtUtc != null && n.LeaseExpiresAtUtc <= now));
        if (tenantId.HasValue) query = query.Where(n => n.TenantId == tenantId);
        var candidates = await query.OrderBy(n => n.CreatedAtUtc).Take(50).ToListAsync(ct);

        var sent = 0; var failed = 0;
        foreach (var candidate in candidates)
        {
            var claimToken = Guid.NewGuid();
            if (!await TryClaimAsync(candidate.Id, claimToken, now.Add(LeaseDuration), ct)) continue;
            var attempt = candidate.AttemptCount + 1;

            if (string.IsNullOrWhiteSpace(candidate.RecipientEmail) || !candidate.RecipientEmail.Contains('@'))
            {
                await CompleteAsync(candidate.Id, claimToken, NotificationStatus.DeadLettered, "Invalid recipient address.", attempt, null, ct);
                failed++;
                continue;
            }

            try
            {
                await email.SendAsync(candidate.RecipientEmail!, candidate.Subject, candidate.Body, ct);
                await CompleteAsync(candidate.Id, claimToken, NotificationStatus.Sent, null, attempt, null, ct);
                sent++;
            }
            catch (Exception ex)
            {
                if (attempt >= MaxAttempts)
                {
                    await CompleteAsync(candidate.Id, claimToken, NotificationStatus.DeadLettered, ex.Message, attempt, null, ct);
                }
                else
                {
                    var backoff = TimeSpan.FromSeconds(Math.Min(900, 30 * Math.Pow(2, attempt - 1)));
                    await CompleteAsync(candidate.Id, claimToken, NotificationStatus.Failed, ex.Message, attempt, DateTime.UtcNow.Add(backoff), ct);
                }
                failed++;
            }
        }
        return (sent, failed);
    }

    /// <summary>Atomically claim a notification for processing. Returns false when another worker already holds it (or it is not dispatchable).</summary>
    public async Task<bool> TryClaimAsync(Guid notificationId, Guid claimToken, DateTime leaseExpiresUtc, CancellationToken ct = default)
    {
        var snapshot = await db.Notifications.AsNoTracking().FirstOrDefaultAsync(n => n.Id == notificationId, ct);
        if (snapshot is null) return false;
        var now = DateTime.UtcNow;
        var dispatchable = snapshot.Status is NotificationStatus.Queued or NotificationStatus.Failed
            || (snapshot.Status == NotificationStatus.Processing && snapshot.LeaseExpiresAtUtc is not null && snapshot.LeaseExpiresAtUtc <= now);
        if (!dispatchable) return false;
        if (snapshot.Status is NotificationStatus.Queued or NotificationStatus.Failed
            && snapshot.NextAttemptAtUtc is not null && snapshot.NextAttemptAtUtc > now) return false;
        if (snapshot.AttemptCount >= MaxAttempts && snapshot.Status != NotificationStatus.Processing) return false;

        var rows = await db.Notifications
            .Where(n => n.Id == notificationId && n.Status == snapshot.Status && n.AttemptCount == snapshot.AttemptCount)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(n => n.Status, NotificationStatus.Processing)
                .SetProperty(n => n.ClaimToken, claimToken)
                .SetProperty(n => n.LeaseExpiresAtUtc, leaseExpiresUtc)
                .SetProperty(n => n.AttemptCount, snapshot.AttemptCount + 1)
                .SetProperty(n => n.LastAttemptAtUtc, now), ct);
        return rows == 1;
    }

    private async Task CompleteAsync(Guid id, Guid claimToken, NotificationStatus status, string? failureReason, int attemptCount, DateTime? nextAttemptAtUtc, CancellationToken ct)
    {
        var sentAt = status == NotificationStatus.Sent ? DateTime.UtcNow : (DateTime?)null;
        await db.Notifications
            .Where(n => n.Id == id && n.ClaimToken == claimToken && n.Status == NotificationStatus.Processing)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(n => n.Status, status)
                .SetProperty(n => n.FailureReason, failureReason)
                .SetProperty(n => n.AttemptCount, attemptCount)
                .SetProperty(n => n.NextAttemptAtUtc, nextAttemptAtUtc)
                .SetProperty(n => n.ClaimToken, (Guid?)null)
                .SetProperty(n => n.LeaseExpiresAtUtc, (DateTime?)null)
                .SetProperty(n => n.SentAtUtc, sentAt), ct);
    }

    public async Task<List<Notification>> GetRecentAsync(int take = 50, CancellationToken ct = default) =>
        await db.Notifications.AsNoTracking().OrderByDescending(n => n.CreatedAtUtc).Take(take).ToListAsync(ct);
}

public sealed class DocumentService(IApplicationDbContext db, ITenantContext tenant, IDocumentStorage storage, ITenantUserDirectory userDirectory, IDocumentScanner scanner, Microsoft.Extensions.Logging.ILogger<DocumentService>? logger = null)
{
    private static readonly string[] AllowedExtensions = [".pdf", ".png", ".jpg", ".jpeg", ".txt", ".doc", ".docx"];
    public const long MaxBytes = 10 * 1024 * 1024;

    /// <summary>
    /// Upload with defence in depth: the linked entity must exist in the caller's tenant
    /// (and belong to the caller for customer actors); content is size-limited while reading
    /// and its signature must match the file extension (client MIME is never trusted);
    /// if metadata persistence fails the stored blob is deleted so no orphans remain.
    /// </summary>
    public async Task<StoredDocument> UploadAsync(Stream content, string fileName, string contentType, DocumentCategory category, string entityType, Guid entityId, CancellationToken ct = default)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (!AllowedExtensions.Contains(ext)) throw new BusinessException("File type is not allowed. Allowed: pdf, png, jpg, jpeg, txt, doc, docx.");
        var tenantId = Guard.RequireTenant(tenant);
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(tenantId, ct);
        await FinanceActorGuardCore.EnsureActorInCurrentTenantAsync(userDirectory, tenant, ct);
        await EnsureEntityAccessibleAsync(entityType, entityId, ct);

        // Bounded read: never materialise more than the limit from an untrusted stream.
        await using var ms = new MemoryStream();
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await content.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > MaxBytes) throw new BusinessException("File exceeds the 10 MB limit.");
            await ms.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        if (total == 0) throw new BusinessException("File is empty.");
        var bytes = ms.ToArray();

        var detected = DetectKind(bytes);
        var expected = ext switch
        {
            ".pdf" => "pdf", ".png" => "png", ".jpg" or ".jpeg" => "jpg",
            ".txt" => "txt", ".docx" => "docx", ".doc" => "doc", _ => "unknown"
        };
        if (detected is null || detected != expected)
            throw new BusinessException($"File content does not match its extension ({ext}). Uploads are validated by content signature, not by name or MIME type.");

        string sha;
        using (var sha256 = System.Security.Cryptography.SHA256.Create())
            sha = Convert.ToHexString(sha256.ComputeHash(bytes));

        var canonicalContentType = expected switch
        {
            "pdf" => "application/pdf", "png" => "image/png", "jpg" => "image/jpeg",
            "txt" => "text/plain", "docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            "doc" => "application/msword", _ => "application/octet-stream"
        };
        // Malware scan BEFORE storage: infected files are never persisted, and an unavailable
        // scanner (when enabled) rejects the upload fail-closed. See ExternalCommandDocumentScanner.
        var scan = await scanner.ScanAsync(fileName, bytes, ct);
        if (scan.Verdict == DocumentScanVerdict.Infected)
            throw new BusinessException("Document rejected: malware was detected in the uploaded file.");
        if (scan.Verdict == DocumentScanVerdict.Unavailable)
            throw new BusinessException("Document scanning is unavailable; upload rejected. Contact your administrator.");

        var path = await storage.SaveAsync(tenantId, new MemoryStream(bytes), fileName, ct);
        var doc = new StoredDocument
        {
            TenantId = tenantId, FileName = Path.GetFileName(fileName), ContentType = canonicalContentType,
            SizeBytes = bytes.LongLength, StoragePath = path, Sha256 = sha, Category = category,
            EntityType = entityType, EntityId = entityId, UploadedByUserId = tenant.UserId
        };
        try
        {
            db.Documents.Add(doc);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            // Metadata persistence failed: remove the blob so no orphaned file remains.
            try { await storage.DeleteAsync(path, ct); } catch { /* best-effort cleanup */ }
            throw;
        }
        await AuditWriter.WriteAsync(db, tenant, "Document.Upload", nameof(StoredDocument), doc.Id.ToString(), doc.FileName, ct);
        return doc;
    }

    private async Task EnsureEntityAccessibleAsync(string entityType, Guid entityId, CancellationToken ct)
    {
        var isCustomer = tenant.IsCustomer;
        var customerId = tenant.CustomerId ?? Guid.Empty;
        var exists = entityType switch
        {
            "Customer" => !isCustomer && await db.Customers.AnyAsync(c => c.Id == entityId, ct)
                || isCustomer && customerId == entityId && await db.Customers.AnyAsync(c => c.Id == entityId, ct),
            "Policy" => await db.Policies.AnyAsync(p => p.Id == entityId && (!isCustomer || p.CustomerId == customerId), ct),
            "Claim" => await db.Claims.AnyAsync(c => c.Id == entityId && (!isCustomer || c.CustomerId == customerId), ct),
            "Quotation" => await db.Quotations.AnyAsync(q => q.Id == entityId && (!isCustomer || q.CustomerId == customerId), ct),
            "Proposal" => !isCustomer && await db.Proposals.AnyAsync(p => p.Id == entityId, ct),
            "Payment" => !isCustomer && await db.Payments.AnyAsync(p => p.Id == entityId, ct),
            "Carrier" => !isCustomer && await db.Carriers.AnyAsync(c => c.Id == entityId, ct),
            _ => false
        };
        if (!exists) throw new BusinessException($"The {entityType} record was not found in your agency, or you do not have access to it.");
    }

    private static string? DetectKind(byte[] bytes)
    {
        if (bytes.Length >= 5 && bytes[0] == (byte)'%' && bytes[1] == (byte)'P' && bytes[2] == (byte)'D' && bytes[3] == (byte)'F' && bytes[4] == (byte)'-') return "pdf";
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A) return "png";
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "jpg";
        if (bytes.Length >= 4 && bytes[0] == 0x50 && bytes[1] == 0x4B && bytes[2] == 0x03 && bytes[3] == 0x04) return "docx";
        if (bytes.Length >= 8 && bytes[0] == 0xD0 && bytes[1] == 0xCF && bytes[2] == 0x11 && bytes[0 + 3] == 0xE0) return "doc";
        // Plain text: sampled bytes contain no NUL and are decodable control-free text.
        var sample = Math.Min(bytes.Length, 4096);
        for (var i = 0; i < sample; i++)
            if (bytes[i] == 0x00) return null;
        return "txt";
    }

    /// <summary>Document reconciliation summary for one tenant-cycle.</summary>
    public sealed record ReconciliationSummary(int DeletedTempFiles, int DeletedOrphanFiles, int MissingReferencedFiles, int UnknownFilesKept, int FailedDeletions, int SuspiciousSkipped, int FilesEnumerated, int BatchesProcessed, int InspectionFailures, bool SweepIncomplete, int DirectoriesRetained, int SymlinksRetained, int SpecialFilesRetained, int CandidatesFound);

    internal TimeSpan TempMaxAge { get; set; } = TimeSpan.FromHours(24);
    internal TimeSpan OrphanMaxAge { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// Conservative filesystem/database reconciliation for the current tenant (Round 38):
    /// - `.tmp-*` files older than <see cref="TempMaxAge"/> are deleted (abandoned uploads).
    /// - Unreferenced GUID-named files older than <see cref="OrphanMaxAge"/> are deleted
    ///   (published but the process died before metadata commit).
    /// - Referenced files (in the DB set), young files (possibly in-flight uploads), symlinks,
    ///   and any other names are NEVER deleted. The tenant lock (held for the whole sweep) is the
    ///   primary exclusion mechanism — uploads cannot be in flight while reconciliation runs;
    ///   conservative ages are a second layer for process-kill orphans. The DB set is read after
    ///   lock acquisition, never before.
    /// - Metadata rows whose files are missing are counted and warned (bytes cannot be
    ///   recreated; rows are left for operator restore-from-backup decisions).
    /// Idempotent: repeated runs converge to zero deletions. Per-file delete failures are
    /// logged and skipped (never abort the whole sweep); a cancelled token stops before
    /// further deletions. Tenant safety: operates only on the current tenant context's
    /// directory and document set.
    /// </summary>
    public async Task<ReconciliationSummary> ReconcileAsync(CancellationToken ct = default)
    {
        var tenantId = Guard.RequireTenant(tenant);
        ct.ThrowIfCancellationRequested();

        // Round 40 design — snapshot, then locked revalidation batches:
        // Phase 1 (NO lock): read the referenced set and enumerate the tenant directory to
        //   nominate candidates (aged temps / aged unreferenced GUID files). A snapshot race
        //   here is harmless: nomination only ever over-approximates, and every deletion is
        //   revalidated under the lock in phase 2. An idle sweep (the common case every two
        //   minutes) therefore takes no tenant lock at all.
        // Phase 2 (bounded batches, tenant lock held per batch): re-read the referenced set
        //   under the lock, then delete only candidates still unreferenced. Uploads cannot be
        //   in flight during a batch (same lock), and an aged candidate cannot become referenced
        //   afterwards (GUID names are never adopted by later uploads). Between batches the lock
        //   is released and uploads proceed. At most BatchSize deletions per lock acquisition,
        //   and at most MaxBatches batches per sweep (the remainder converges next cycle).
        // Safety invariant unchanged: no deletion decision is ever made from phase-1 data alone.
        var referencedSnapshot = await db.Documents.AsNoTracking().Select(d => d.StoragePath).ToListAsync(ct);
        var snapshotSet = new HashSet<string>(referencedSnapshot, StringComparer.Ordinal);
        var listing = await storage.ListTenantFilesAsync(tenantId, ct);
        var files = listing.Files;
        var present = new HashSet<string>(files.Select(f => f.RelativePath), StringComparer.Ordinal);
        var missing = snapshotSet.Count(r => !present.Contains(r));
        if (missing > 0)
            logger?.LogWarning("Document reconciliation tenant {TenantId}: {Missing} referenced document file(s) missing from storage", tenantId, missing);

        var now = DateTime.UtcNow;
        var candidates = new List<(StoredFileEntry File, bool IsTemp)>();
        var unknownKept = 0; var directoriesRetained = 0; var symlinksRetained = 0; var specialFilesRetained = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            // Non-regular entries are accounted by kind and are never candidates (Round 43).
            switch (file.Kind)
            {
                case StoredEntryKind.Directory: directoriesRetained++; continue;
                case StoredEntryKind.Symlink: symlinksRetained++; continue;
                case StoredEntryKind.Special: specialFilesRetained++; continue;
            }
            if (snapshotSet.Contains(file.RelativePath)) continue;
            var name = file.RelativePath[(file.RelativePath.IndexOf('/') + 1)..];
            var isTemp = name.StartsWith(".tmp-", StringComparison.Ordinal);
            var isGuidName = Guid.TryParseExact(name, "N", out _);
            var eligible = (isTemp && now - file.LastWriteUtc > TempMaxAge) || (isGuidName && now - file.LastWriteUtc > OrphanMaxAge);
            if (eligible) candidates.Add((file, isTemp)); else unknownKept++;
        }
        if (candidates.Count == 0)
            return new ReconciliationSummary(0, 0, missing, unknownKept, 0, 0, files.Count, 0, listing.InspectionFailures, false, directoriesRetained, symlinksRetained, specialFilesRetained, 0);

        var deletedTemp = 0; var deletedOrphans = 0; var failedDeletions = 0; var suspiciousSkipped = 0; var batchesProcessed = 0;
        for (var batchStart = 0; batchStart < candidates.Count && batchStart / BatchSize < MaxBatches; batchStart += BatchSize)
        {
            batchesProcessed++;
            ct.ThrowIfCancellationRequested();
            using var tx = db.BeginTransaction();
            await db.LockTenantRowAsync(tenantId, ct);
            var referencedNow = await db.Documents.AsNoTracking().Select(d => d.StoragePath).ToListAsync(ct);
            var referencedNowSet = new HashSet<string>(referencedNow, StringComparer.Ordinal);
            foreach (var (file, isTemp) in candidates.Skip(batchStart).Take(BatchSize))
            {
                ct.ThrowIfCancellationRequested();
                if (referencedNowSet.Contains(file.RelativePath)) continue; // became referenced since snapshot: never delete
                try
                {
                    // Descriptor-verified delete (Round 43): type + identity are rechecked on the
                    // opened object and the rename-to-trash identity check guards the unlink, so
                    // a candidate swapped after enumeration is preserved, never miscounted.
                    var outcome = await storage.DeleteRegularFileAsync(file.RelativePath, ct);
                    switch (outcome)
                    {
                        case DocumentDeleteOutcome.Deleted:
                            if (isTemp) deletedTemp++; else deletedOrphans++;
                            break;
                        case DocumentDeleteOutcome.Missing:
                            break; // already gone (e.g. concurrent sweep): don't double-count
                        case DocumentDeleteOutcome.NotRegular:
                            suspiciousSkipped++;
                            break;
                    }
                }
                catch (OperationCanceledException) { throw; } // caller cancellation propagates, never a counted failure
                catch (Exception ex)
                {
                    failedDeletions++;
                    logger?.LogWarning(ex, "Document reconciliation could not process {RelativePath}", file.RelativePath);
                }
            }
            await tx.CommitAsync(ct);
        }
        var sweepIncomplete = batchesProcessed * BatchSize < candidates.Count;
        return new ReconciliationSummary(deletedTemp, deletedOrphans, missing, unknownKept, failedDeletions, suspiciousSkipped, files.Count, batchesProcessed, listing.InspectionFailures, sweepIncomplete, directoriesRetained, symlinksRetained, specialFilesRetained, candidates.Count);
    }

    internal int BatchSize { get; set; } = 200;
    internal int MaxBatches { get; set; } = 20;

    public async Task<StoredDocument> GetAsync(Guid id, CancellationToken ct = default) =>
        await Guard.RequireFound(db.Documents.FirstOrDefaultAsync(d => d.Id == id, ct), "Document");

    public async Task<List<StoredDocument>> ListForEntityAsync(string entityType, Guid entityId, CancellationToken ct = default) =>
        await db.Documents.Where(d => d.EntityType == entityType && d.EntityId == entityId).OrderByDescending(d => d.CreatedAtUtc).ToListAsync(ct);

    public async Task<Stream> OpenReadAsync(Guid id, CancellationToken ct = default)
    {
        var doc = await GetAsync(id, ct);
        return await storage.OpenReadAsync(doc.StoragePath, ct);
    }
}
