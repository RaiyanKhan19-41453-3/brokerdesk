namespace BrokerDesk.Domain;

public enum BusinessLine { Motor = 1, Travel = 2, Property = 3, Sme = 4, Health = 5, Life = 6, Other = 7 }
public enum CustomerType { Individual = 1, Business = 2 }
public enum CustomerStatus { Lead = 1, Active = 2, Inactive = 3, Churned = 4 }
public enum CarrierStatus { Active = 1, Inactive = 2, Onboarding = 3 }
public enum QuotationStatus { Draft = 1, QuotesReceived = 2, Presented = 3, Accepted = 4, Rejected = 5, Expired = 6, Converted = 7 }
public enum ProposalStatus { Draft = 1, Submitted = 2, UnderReview = 3, InfoRequested = 4, Approved = 5, Rejected = 6, Withdrawn = 7 }
public enum PolicyStatus { Pending = 1, Active = 2, Expired = 3, Cancelled = 4, Lapsed = 5, Renewed = 6 }
public enum RenewalStatus { Pending = 1, Contacted = 2, Quoted = 3, Renewed = 4, Declined = 5, Lapsed = 6 }
public enum PaymentMethod { Cash = 1, BankTransfer = 2, Card = 3, Cheque = 4, MobileFinancialService = 5, Other = 6 }
public enum PaymentStatus { Recorded = 1, Voided = 2, Reversed = 3 }
public enum LedgerEntryType { PremiumReceipt = 1, PremiumReversal = 2, CommissionEarned = 3, CommissionPaid = 4, CommissionReversal = 5, EndorsementPremium = 6 }
public enum CommissionStatus { Pending = 1, Recognized = 2, Payable = 3, Paid = 4, Reversed = 5 }
public enum CommissionType { Percentage = 1, Fixed = 2 }
public enum ClaimStatus { Reported = 1, SubmittedToInsurer = 2, Acknowledged = 3, UnderReview = 4, InfoRequired = 5, Approved = 6, PartiallyApproved = 7, Rejected = 8, Settled = 9, Closed = 10 }
public enum NotificationStatus { Queued = 1, Sent = 2, Failed = 3, Processing = 4, DeadLettered = 5 }
public enum DocumentCategory { Identification = 1, ApplicationForm = 2, Quotation = 3, Proposal = 4, Policy = 5, Endorsement = 6, PaymentReceipt = 7, ClaimEvidence = 8, Settlement = 9, Other = 10 }
public enum AppRole
{
    PlatformAdministrator = 1,
    AgencyOwner = 2,
    AgencyAdministrator = 3,
    Agent = 4,
    OperationsOfficer = 5,
    FinanceOfficer = 6,
    ClaimsOfficer = 7,
    Customer = 8
}

public static class RoleNames
{
    public const string PlatformAdministrator = nameof(AppRole.PlatformAdministrator);
    public const string AgencyOwner = nameof(AppRole.AgencyOwner);
    public const string AgencyAdministrator = nameof(AppRole.AgencyAdministrator);
    public const string Agent = nameof(AppRole.Agent);
    public const string OperationsOfficer = nameof(AppRole.OperationsOfficer);
    public const string FinanceOfficer = nameof(AppRole.FinanceOfficer);
    public const string ClaimsOfficer = nameof(AppRole.ClaimsOfficer);
    public const string Customer = nameof(AppRole.Customer);

    public static readonly string[] Staff =
        [AgencyOwner, AgencyAdministrator, Agent, OperationsOfficer, FinanceOfficer, ClaimsOfficer];
    public static readonly string[] All = Enum.GetNames<AppRole>();
}
