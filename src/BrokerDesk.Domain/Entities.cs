namespace BrokerDesk.Domain;

public abstract class BaseEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAtUtc { get; set; }
}

public abstract class TenantEntity : BaseEntity
{
    public Guid TenantId { get; set; }
}

public class Tenant : BaseEntity
{
    public string Name { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string CurrencyCode { get; set; } = "BDT";
    public string TimeZoneId { get; set; } = "Asia/Dhaka";
    public decimal DefaultTaxRatePercent { get; set; } = 0m;
    public string? RenewalReminderDays { get; set; } = "30,15,7,0";
    public bool IsActive { get; set; } = true;
    public string? ContactEmail { get; set; }
    public string? ContactPhone { get; set; }
    public string? Address { get; set; }
}

public class Customer : TenantEntity
{
    public CustomerType Type { get; set; } = CustomerType.Individual;
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string? CompanyName { get; set; }
    public string Email { get; set; } = string.Empty;
    public string? Phone { get; set; }
    public string? Mobile { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public DateTime? DateOfBirth { get; set; }
    public string? Occupation { get; set; }
    public string? NationalId { get; set; }
    public CustomerStatus Status { get; set; } = CustomerStatus.Lead;
    public string? Source { get; set; }
    public Guid? AssignedAgentUserId { get; set; }
    public string? Notes { get; set; }
    public string DisplayName => Type == CustomerType.Business && !string.IsNullOrWhiteSpace(CompanyName)
        ? CompanyName : $"{FirstName} {LastName}".Trim();
}

public class CustomerNote : TenantEntity
{
    public Guid CustomerId { get; set; }
    public Guid AuthorUserId { get; set; }
    public string Body { get; set; } = string.Empty;
}

public class CustomerActivity : TenantEntity
{
    public Guid CustomerId { get; set; }
    public string Type { get; set; } = "Note";
    public string Description { get; set; } = string.Empty;
    public Guid? CreatedByUserId { get; set; }
    public DateTime ActivityAtUtc { get; set; } = DateTime.UtcNow;
}

public class InsuranceCarrier : TenantEntity
{
    public string Name { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Website { get; set; }
    public string? Address { get; set; }
    public CarrierStatus Status { get; set; } = CarrierStatus.Active;
    public string? SupportedBusinessLines { get; set; }
    public string? Notes { get; set; }
    public bool IsDemoData { get; set; }
}

public class InsuranceProduct : TenantEntity
{
    public Guid CarrierId { get; set; }
    public string Name { get; set; } = string.Empty;
    public BusinessLine BusinessLine { get; set; }
    public string? Description { get; set; }
    public string? CoverageSummary { get; set; }
    public string? Exclusions { get; set; }
    public string? EligibilityNotes { get; set; }
    public decimal DefaultSumInsured { get; set; }
    public decimal MinSumInsured { get; set; }
    public decimal MaxSumInsured { get; set; }
    public decimal BasePremiumFlat { get; set; }
    public decimal RatePerThousandOfSumInsured { get; set; }
    public decimal DeductiblePercent { get; set; }
    public decimal PolicyFee { get; set; }
    public decimal DefaultCommissionPercent { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsDemoData { get; set; }
    public InsuranceCarrier? Carrier { get; set; }
}

public class CommissionAgreement : TenantEntity
{
    public Guid CarrierId { get; set; }
    public Guid? ProductId { get; set; }
    public CommissionType Type { get; set; } = CommissionType.Percentage;
    public decimal Percent { get; set; }
    public decimal FixedAmount { get; set; }
    public string CurrencyCode { get; set; } = "BDT";
    public DateTime EffectiveFromUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EffectiveToUtc { get; set; }
    public bool IsActive { get; set; } = true;
}

public class Quotation : TenantEntity
{
    public string Number { get; set; } = string.Empty;
    public Guid CustomerId { get; set; }
    public Guid? ProductId { get; set; }
    public BusinessLine BusinessLine { get; set; }
    public QuotationStatus Status { get; set; } = QuotationStatus.Draft;
    public decimal SumInsured { get; set; }
    public string CurrencyCode { get; set; } = "BDT";
    public string? RiskSummary { get; set; }
    public DateTime DesiredStartDateUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; } = DateTime.UtcNow.AddDays(14);
    public Guid? AssignedAgentUserId { get; set; }
    public Guid? SelectedOptionId { get; set; }
    public string? CustomerDecisionNotes { get; set; }
    public DateTime? AcceptedAtUtc { get; set; }
    public Customer? Customer { get; set; }
    public InsuranceProduct? Product { get; set; }
    public ICollection<QuotationOption> Options { get; set; } = new List<QuotationOption>();
}

public class QuotationOption : TenantEntity
{
    public Guid QuotationId { get; set; }
    public Guid CarrierId { get; set; }
    public string? CarrierQuoteReference { get; set; }
    public decimal BasePremium { get; set; }
    public decimal AddOnPremium { get; set; }
    public decimal PolicyFee { get; set; }
    public decimal TaxRatePercent { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal TotalPremium { get; set; }
    public decimal CommissionablePremium { get; set; }
    public decimal CoverageLimit { get; set; }
    public decimal DeductibleAmount { get; set; }
    public string CurrencyCode { get; set; } = "BDT";
    public string? ExclusionsNotes { get; set; }
    public string? CoverageNotes { get; set; }
    public DateTime ValidUntilUtc { get; set; } = DateTime.UtcNow.AddDays(14);
    public bool IsSelected { get; set; }
    public InsuranceCarrier? Carrier { get; set; }
}

public class Proposal : TenantEntity
{
    public string Number { get; set; } = string.Empty;
    public Guid QuotationId { get; set; }
    public Guid QuotationOptionId { get; set; }
    public Guid CustomerId { get; set; }
    public Guid CarrierId { get; set; }
    public Guid? ProductId { get; set; }
    public ProposalStatus Status { get; set; } = ProposalStatus.Draft;
    public string? CarrierReference { get; set; }
    public string? DocumentChecklist { get; set; }
    public string? UnderwritingNotes { get; set; }
    public DateTime? SubmittedAtUtc { get; set; }
    public DateTime? ReviewedAtUtc { get; set; }
    public Guid? PreparedByUserId { get; set; }
    public Customer? Customer { get; set; }
    public InsuranceCarrier? Carrier { get; set; }
    public ICollection<ProposalHistory> History { get; set; } = new List<ProposalHistory>();
}

public class ProposalHistory : TenantEntity
{
    public Guid ProposalId { get; set; }
    public ProposalStatus Status { get; set; }
    public string? Note { get; set; }
    public Guid? ChangedByUserId { get; set; }
}

public class Policy : TenantEntity
{
    public string Number { get; set; } = string.Empty;
    public string? CarrierPolicyNumber { get; set; }
    public Guid CustomerId { get; set; }
    public Guid CarrierId { get; set; }
    public Guid? ProductId { get; set; }
    public Guid? QuotationId { get; set; }
    public Guid? ProposalId { get; set; }
    public Guid? AgentUserId { get; set; }
    public PolicyStatus Status { get; set; } = PolicyStatus.Pending;
    public decimal SumInsured { get; set; }
    public decimal Premium { get; set; }
    public decimal CommissionablePremium { get; set; }
    public string CurrencyCode { get; set; } = "BDT";
    public decimal DeductibleAmount { get; set; }
    public string? CoverageSummary { get; set; }
    public DateTime StartDateUtc { get; set; }
    public DateTime EndDateUtc { get; set; }
    public DateTime RenewalDateUtc { get; set; }
    public Customer? Customer { get; set; }
    public InsuranceCarrier? Carrier { get; set; }
    public InsuranceProduct? Product { get; set; }
    public ICollection<PolicyEndorsement> Endorsements { get; set; } = new List<PolicyEndorsement>();
    public ICollection<PolicyHistory> History { get; set; } = new List<PolicyHistory>();
}

public class PolicyEndorsement : TenantEntity
{
    public Guid PolicyId { get; set; }
    public string Type { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public decimal AdditionalPremium { get; set; }
    public string CurrencyCode { get; set; } = "BDT";
    public DateTime EffectiveDateUtc { get; set; } = DateTime.UtcNow;
    public Guid? CreatedByUserId { get; set; }
}

public class PolicyHistory : TenantEntity
{
    public Guid PolicyId { get; set; }
    public string Action { get; set; } = string.Empty;
    public string? Description { get; set; }
    public Guid? ChangedByUserId { get; set; }
}

public class PolicyRenewal : TenantEntity
{
    public Guid PolicyId { get; set; }
    public Guid CustomerId { get; set; }
    public Guid? AssignedAgentUserId { get; set; }
    public RenewalStatus Status { get; set; } = RenewalStatus.Pending;
    public DateTime DueDateUtc { get; set; }
    public string CycleKey { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public DateTime? LastReminderAtUtc { get; set; }
    public Policy? Policy { get; set; }
    public Customer? Customer { get; set; }
}

public class Payment : TenantEntity
{
    public string ReceiptNumber { get; set; } = string.Empty;
    public Guid CustomerId { get; set; }
    public Guid? PolicyId { get; set; }
    public decimal Amount { get; set; }
    public string CurrencyCode { get; set; } = "BDT";
    public PaymentMethod Method { get; set; } = PaymentMethod.BankTransfer;
    public string? Reference { get; set; }
    public DateTime PaymentDateUtc { get; set; } = DateTime.UtcNow;
    public PaymentStatus Status { get; set; } = PaymentStatus.Recorded;
    public Guid? RecordedByUserId { get; set; }
    public string? Notes { get; set; }
    public string? IdempotencyKey { get; set; }
    public Customer? Customer { get; set; }
    public Policy? Policy { get; set; }
}

public class FinancialLedgerEntry : TenantEntity
{
    public LedgerEntryType Type { get; set; }
    public decimal Amount { get; set; }
    public string CurrencyCode { get; set; } = "BDT";
    public string ReferenceType { get; set; } = string.Empty;
    public Guid ReferenceId { get; set; }
    public Guid? ReversalOfEntryId { get; set; }
    public string? Description { get; set; }
}

public class CommissionEntry : TenantEntity
{
    public Guid? PolicyId { get; set; }
    public Guid? PaymentId { get; set; }
    public Guid CarrierId { get; set; }
    public Guid? AgentUserId { get; set; }
    public CommissionType Type { get; set; } = CommissionType.Percentage;
    public decimal RatePercent { get; set; }
    public decimal FixedAmount { get; set; }
    public decimal CommissionablePremium { get; set; }
    public decimal Amount { get; set; }
    public string CurrencyCode { get; set; } = "BDT";
    public CommissionStatus Status { get; set; } = CommissionStatus.Pending;
    public string IdempotencyKey { get; set; } = string.Empty;
    public DateTime? RecognizedAtUtc { get; set; }
    public DateTime? PaidAtUtc { get; set; }
    /// <summary>For adjustment/clawback entries created when a paid commission must be reversed: the original entry this entry reverses. Null for ordinary entries.</summary>
    public Guid? ReversesEntryId { get; set; }
    public Policy? Policy { get; set; }
    public InsuranceCarrier? Carrier { get; set; }
}

/// <summary>Allocation of part of a carrier commission payment to one commission entry. Supports partial settlements; an entry is Paid only when its allocations cover it in full.</summary>
public class CommissionPaymentAllocation : TenantEntity
{
    public Guid CommissionPaymentId { get; set; }
    public Guid CommissionEntryId { get; set; }
    public decimal Amount { get; set; }
    public string CurrencyCode { get; set; } = "BDT";
    public DateTime? ReversedAtUtc { get; set; }
    public Guid? ReversedByUserId { get; set; }
    public string? ReversalReason { get; set; }
    public CommissionPayment? CommissionPayment { get; set; }
    public CommissionEntry? CommissionEntry { get; set; }
}

/// <summary>
/// Append-only partial reversal of a carrier-payment allocation. Net allocated for an
/// allocation = Amount − Σ reversal amounts. The original allocation row is never modified
/// (its ReversedAtUtc is set only when its net reaches zero, as a convenience flag).
/// </summary>
public class CommissionAllocationReversal : TenantEntity
{
    public Guid AllocationId { get; set; }
    public Guid CommissionEntryId { get; set; }
    public Guid CommissionPaymentId { get; set; }
    public decimal Amount { get; set; }
    public string CurrencyCode { get; set; } = "BDT";
    public string? Reason { get; set; }
    public Guid? ReversedByUserId { get; set; }
    public CommissionPaymentAllocation? Allocation { get; set; }
}

/// <summary>Per-tenant durable business-number sequence (quotation/proposal/policy/payment/claim numbers). Allocated inside a transaction with an atomic increment.</summary>
public class TenantSequence : TenantEntity
{
    public string SequenceName { get; set; } = string.Empty;
    public int NextValue { get; set; } = 1;
}

public class CommissionPayment : TenantEntity
{
    public Guid CarrierId { get; set; }
    public decimal Amount { get; set; }
    public string CurrencyCode { get; set; } = "BDT";
    public DateTime PaymentDateUtc { get; set; } = DateTime.UtcNow;
    public string? Reference { get; set; }
    public string? Notes { get; set; }
    public Guid? RecordedByUserId { get; set; }
    public ICollection<CommissionPaymentAllocation> Allocations { get; set; } = new List<CommissionPaymentAllocation>();
}

public class Claim : TenantEntity
{
    public string Number { get; set; } = string.Empty;
    public Guid PolicyId { get; set; }
    public Guid CustomerId { get; set; }
    public Guid? ReportedByUserId { get; set; }
    public DateTime IncidentDateUtc { get; set; }
    public DateTime ReportedDateUtc { get; set; } = DateTime.UtcNow;
    public string Description { get; set; } = string.Empty;
    public decimal EstimatedAmount { get; set; }
    public string CurrencyCode { get; set; } = "BDT";
    public decimal? ApprovedAmount { get; set; }
    public decimal PaidAmount { get; set; }
    public string? InsurerReference { get; set; }
    public ClaimStatus Status { get; set; } = ClaimStatus.Reported;
    public Guid? AssignedOfficerUserId { get; set; }
    public string? SettlementNotes { get; set; }
    public Policy? Policy { get; set; }
    public Customer? Customer { get; set; }
    public ICollection<ClaimHistory> History { get; set; } = new List<ClaimHistory>();
}

public class ClaimHistory : TenantEntity
{
    public Guid ClaimId { get; set; }
    public ClaimStatus Status { get; set; }
    public string? Note { get; set; }
    public Guid? ChangedByUserId { get; set; }
}

public class StoredDocument : TenantEntity
{
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string StoragePath { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public DocumentCategory Category { get; set; } = DocumentCategory.Other;
    public string EntityType { get; set; } = string.Empty;
    public Guid EntityId { get; set; }
    public Guid? UploadedByUserId { get; set; }
}

public class Notification : TenantEntity
{
    public Guid? UserId { get; set; }
    public Guid? CustomerId { get; set; }
    public string Channel { get; set; } = "Email";
    public string Subject { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public NotificationStatus Status { get; set; } = NotificationStatus.Queued;
    public string? RecipientEmail { get; set; }
    public string? FailureReason { get; set; }
    public DateTime? SentAtUtc { get; set; }
    public string? RelatedEntityType { get; set; }
    public Guid? RelatedEntityId { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    // Durable dispatch state (at-least-once delivery; see ADR-004 amendment).
    public int AttemptCount { get; set; }
    public DateTime? LastAttemptAtUtc { get; set; }
    public DateTime? NextAttemptAtUtc { get; set; }
    public Guid? ClaimToken { get; set; }
    public DateTime? LeaseExpiresAtUtc { get; set; }
}

public class AuditLog : BaseEntity
{
    public Guid? TenantId { get; set; }
    public Guid? ActorUserId { get; set; }
    public string? ActorName { get; set; }
    public string Action { get; set; } = string.Empty;
    public string EntityType { get; set; } = string.Empty;
    public string? EntityId { get; set; }
    public string? Description { get; set; }
    public string? IpAddress { get; set; }
    public string? CorrelationId { get; set; }
}
