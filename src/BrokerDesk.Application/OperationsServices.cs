using BrokerDesk.Domain;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Application;

public sealed class RenewalService(IApplicationDbContext db, ITenantContext tenant, NotificationService notifications)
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
        var renewal = await Guard.RequireFound(db.PolicyRenewals.FirstOrDefaultAsync(r => r.Id == renewalId, ct), "Renewal");
        renewal.Status = status;
        if (!string.IsNullOrWhiteSpace(notes)) renewal.Notes = notes;
        renewal.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }
}

public sealed record ClaimCreate(Guid PolicyId, DateTime IncidentDateUtc, string Description, decimal EstimatedAmount, string CurrencyCode);

public sealed class ClaimService(IApplicationDbContext db, ITenantContext tenant)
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
        var policy = await db.Policies.FirstOrDefaultAsync(p => p.Id == input.PolicyId, ct)
            ?? throw new BusinessException("Policy was not found.");
        if (reportedByCustomerId.HasValue && policy.CustomerId != reportedByCustomerId)
            throw new BusinessException("You can only report a claim against your own policy.");
        if (policy.Status is PolicyStatus.Cancelled or PolicyStatus.Lapsed)
            throw new BusinessException("Claims cannot be reported against a cancelled or lapsed policy.");
        var tenantId = Guard.RequireTenant(tenant);
        var count = await db.Claims.CountAsync(c => c.TenantId == tenantId, ct);
        var claim = new Claim
        {
            TenantId = tenantId, Number = $"CL-{count + 1:D5}", PolicyId = policy.Id, CustomerId = policy.CustomerId,
            ReportedByUserId = tenant.UserId, IncidentDateUtc = DateTime.SpecifyKind(input.IncidentDateUtc, DateTimeKind.Utc),
            Description = input.Description, EstimatedAmount = MoneyRules.Round(input.EstimatedAmount),
            CurrencyCode = input.CurrencyCode.Trim().ToUpperInvariant(), Status = ClaimStatus.Reported,
            History = new List<ClaimHistory> { new() { TenantId = tenantId, Status = ClaimStatus.Reported, Note = "First notification of loss received.", ChangedByUserId = tenant.UserId } }
        };
        db.Claims.Add(claim);
        await db.SaveChangesAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Claim.Report", nameof(Claim), claim.Id.ToString(), claim.Number, ct);
        return claim;
    }

    /// <summary>Record an insurer-driven decision. The agency records the carrier's outcome; it does not approve claims itself.</summary>
    public async Task TransitionAsync(Guid claimId, ClaimStatus to, string? insurerReference, decimal? approvedAmount, decimal? paidAmount, string? notes, Guid? assignOfficerId, CancellationToken ct = default)
    {
        var claim = await GetAsync(claimId, ct);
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
        if (assignOfficerId.HasValue) claim.AssignedOfficerUserId = assignOfficerId;
        claim.UpdatedAtUtc = DateTime.UtcNow;
        db.ClaimHistories.Add(new ClaimHistory { TenantId = claim.TenantId, ClaimId = claim.Id, Status = to, Note = notes, ChangedByUserId = tenant.UserId });
        await db.SaveChangesAsync(ct);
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

    /// <summary>Dispatch queued notifications. A row becomes Sent only after the SMTP server accepts it.</summary>
    public async Task<(int Sent, int Failed)> DispatchPendingAsync(Guid? tenantId, CancellationToken ct = default)
    {
        var pendingQuery = db.Notifications.Where(n => n.Status == NotificationStatus.Queued);
        if (tenantId.HasValue) pendingQuery = pendingQuery.Where(n => n.TenantId == tenantId);
        var pending = await pendingQuery.OrderBy(n => n.CreatedAtUtc).Take(50).ToListAsync(ct);
        var sent = 0; var failed = 0;
        foreach (var n in pending)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(n.RecipientEmail)) throw new InvalidOperationException("No recipient address.");
                await email.SendAsync(n.RecipientEmail!, n.Subject, n.Body, ct);
                n.Status = NotificationStatus.Sent; n.SentAtUtc = DateTime.UtcNow; sent++;
            }
            catch (Exception ex)
            {
                n.Status = NotificationStatus.Failed; n.FailureReason = ex.Message; failed++;
            }
        }
        if (pending.Any()) await db.SaveChangesAsync(ct);
        return (sent, failed);
    }

    public async Task<List<Notification>> GetRecentAsync(int take = 50, CancellationToken ct = default) =>
        await db.Notifications.AsNoTracking().OrderByDescending(n => n.CreatedAtUtc).Take(take).ToListAsync(ct);
}

public sealed class DocumentService(IApplicationDbContext db, ITenantContext tenant, IDocumentStorage storage)
{
    private static readonly string[] AllowedExtensions = [".pdf", ".png", ".jpg", ".jpeg", ".txt", ".doc", ".docx"];
    public const long MaxBytes = 10 * 1024 * 1024;

    public async Task<StoredDocument> UploadAsync(Stream content, string fileName, string contentType, DocumentCategory category, string entityType, Guid entityId, CancellationToken ct = default)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (!AllowedExtensions.Contains(ext)) throw new BusinessException("File type is not allowed. Allowed: pdf, png, jpg, jpeg, txt, doc, docx.");
        if (content.Length > MaxBytes) throw new BusinessException("File exceeds the 10 MB limit.");
        var tenantId = Guard.RequireTenant(tenant);
        await using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();
        string sha;
        using (var sha256 = System.Security.Cryptography.SHA256.Create())
            sha = Convert.ToHexString(sha256.ComputeHash(bytes));
        var path = await storage.SaveAsync(tenantId, new MemoryStream(bytes), fileName, ct);
        var doc = new StoredDocument
        {
            TenantId = tenantId, FileName = Path.GetFileName(fileName), ContentType = contentType,
            SizeBytes = bytes.LongLength, StoragePath = path, Sha256 = sha, Category = category,
            EntityType = entityType, EntityId = entityId, UploadedByUserId = tenant.UserId
        };
        db.Documents.Add(doc);
        await db.SaveChangesAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Document.Upload", nameof(StoredDocument), doc.Id.ToString(), doc.FileName, ct);
        return doc;
    }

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
