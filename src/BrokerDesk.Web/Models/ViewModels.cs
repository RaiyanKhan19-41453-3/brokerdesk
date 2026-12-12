using System.ComponentModel.DataAnnotations;
using BrokerDesk.Domain;

namespace BrokerDesk.Web.Models;

public static class Fmt
{
    public static string Money(decimal value, string? currency) => $"{value:N2} {(currency ?? string.Empty).Trim()}";
    public static string Date(DateTime value) => value.ToString("dd MMM yyyy");
    public static string DateTimeLocal(DateTime utc) => utc.ToString("dd MMM yyyy HH:mm") + " UTC";
    public static string StatusClass(string status) => status switch
    {
        "Active" or "Approved" or "Accepted" or "Settled" or "Paid" or "Sent" or "Renewed" => "badge-ok",
        "Rejected" or "Expired" or "Cancelled" or "Lapsed" or "Declined" or "Failed" or "Voided" => "badge-bad",
        "Pending" or "Draft" or "Reported" or "Queued" or "UnderReview" => "badge-warn",
        _ => "badge-info"
    };
}

public class PagedResult<T>
{
    public List<T> Items { get; set; } = new();
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
    public int TotalCount { get; set; }
    public int TotalPages => PageSize == 0 ? 1 : (int)Math.Ceiling(TotalCount / (double)PageSize);
}

public static class Paging
{
    public static PagedResult<T> Paginate<T>(IReadOnlyList<T> all, int page, int pageSize = 20)
    {
        page = Math.Max(1, page); pageSize = Math.Clamp(pageSize, 1, 100);
        return new PagedResult<T>
        {
            Items = all.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
            Page = page, PageSize = pageSize, TotalCount = all.Count
        };
    }
}

public class LoginViewModel
{
    [Required, EmailAddress] public string Email { get; set; } = string.Empty;
    [Required] public string Password { get; set; } = string.Empty;
    public bool RememberMe { get; set; }
}

public class RegisterViewModel
{
    [Required] public Guid TenantId { get; set; }
    [Required] public string FirstName { get; set; } = string.Empty;
    public string? LastName { get; set; }
    [Required, EmailAddress] public string Email { get; set; } = string.Empty;
    public string? Phone { get; set; }
    [Required, MinLength(8)] public string Password { get; set; } = string.Empty;
    [Required, Compare(nameof(Password))] public string ConfirmPassword { get; set; } = string.Empty;
    public List<Tenant> Tenants { get; set; } = new();
}

public class ForgotPasswordViewModel
{
    [Required, EmailAddress] public string Email { get; set; } = string.Empty;
}

public class ResetPasswordViewModel
{
    [Required, EmailAddress] public string Email { get; set; } = string.Empty;
    [Required] public string Token { get; set; } = string.Empty;
    [Required, MinLength(8)] public string NewPassword { get; set; } = string.Empty;
}

public class CustomerFormViewModel
{
    public Guid? Id { get; set; }
    [Required] public CustomerType Type { get; set; } = CustomerType.Individual;
    public string FirstName { get; set; } = string.Empty;
    public string? LastName { get; set; }
    public string? CompanyName { get; set; }
    [Required, EmailAddress] public string Email { get; set; } = string.Empty;
    public string? Phone { get; set; }
    public string? Mobile { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public DateTime? DateOfBirth { get; set; }
    public string? Occupation { get; set; }
    public string? NationalId { get; set; }
    [Required] public CustomerStatus Status { get; set; } = CustomerStatus.Lead;
    public string? Source { get; set; }
    public Guid? AssignedAgentUserId { get; set; }
    public string? Notes { get; set; }
}

public class CarrierFormViewModel
{
    public Guid? Id { get; set; }
    [Required] public string Name { get; set; } = string.Empty;
    [Required] public string Code { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Website { get; set; }
    public string? Address { get; set; }
    [Required] public CarrierStatus Status { get; set; } = CarrierStatus.Active;
    public string? SupportedBusinessLines { get; set; }
    public string? Notes { get; set; }
}

public class ProductFormViewModel
{
    public Guid? Id { get; set; }
    [Required] public Guid CarrierId { get; set; }
    [Required] public string Name { get; set; } = string.Empty;
    [Required] public BusinessLine BusinessLine { get; set; }
    public string? Description { get; set; }
    public string? CoverageSummary { get; set; }
    public string? Exclusions { get; set; }
    public string? EligibilityNotes { get; set; }
    [Required, Range(0.01, double.MaxValue)] public decimal DefaultSumInsured { get; set; }
    public decimal MinSumInsured { get; set; }
    public decimal MaxSumInsured { get; set; }
    public decimal BasePremiumFlat { get; set; }
    public decimal RatePerThousandOfSumInsured { get; set; }
    [Range(0, 100)] public decimal DeductiblePercent { get; set; }
    public decimal PolicyFee { get; set; }
    [Range(0, 100)] public decimal DefaultCommissionPercent { get; set; }
    public bool IsActive { get; set; } = true;
    public List<InsuranceCarrier> Carriers { get; set; } = new();
}

public class QuotationCreateViewModel
{
    [Required] public Guid CustomerId { get; set; }
    public Guid? ProductId { get; set; }
    [Required] public BusinessLine BusinessLine { get; set; } = BusinessLine.Motor;
    [Required, Range(0.01, double.MaxValue)] public decimal SumInsured { get; set; }
    [Required, StringLength(3, MinimumLength = 3)] public string CurrencyCode { get; set; } = "BDT";
    public string? RiskSummary { get; set; }
    public DateTime DesiredStartDate { get; set; } = DateTime.UtcNow.AddDays(7);
    [Range(1, 90)] public int ValidDays { get; set; } = 14;
    public List<Customer> Customers { get; set; } = new();
    public List<InsuranceProduct> Products { get; set; } = new();
}

public class CalcOptionViewModel
{
    [Required] public Guid CarrierId { get; set; }
    public Guid? ProductId { get; set; }
    [Required, Range(0.01, double.MaxValue)] public decimal SumInsured { get; set; }
    public decimal AddOnPremium { get; set; }
    [Required, StringLength(3, MinimumLength = 3)] public string CurrencyCode { get; set; } = "BDT";
    public List<InsuranceCarrier> Carriers { get; set; } = new();
    public List<InsuranceProduct> Products { get; set; } = new();
}

public class ManualOptionViewModel
{
    [Required] public Guid CarrierId { get; set; }
    public string? CarrierQuoteReference { get; set; }
    [Range(0, double.MaxValue)] public decimal BasePremium { get; set; }
    public decimal AddOnPremium { get; set; }
    public decimal PolicyFee { get; set; }
    [Range(0, 100)] public decimal TaxRatePercent { get; set; }
    public decimal DeductibleAmount { get; set; }
    public decimal CoverageLimit { get; set; }
    public string? CoverageNotes { get; set; }
    public string? ExclusionsNotes { get; set; }
    public DateTime ValidUntil { get; set; } = DateTime.UtcNow.AddDays(14);
    public List<InsuranceCarrier> Carriers { get; set; } = new();
}

public class PaymentFormViewModel
{
    [Required] public Guid CustomerId { get; set; }
    public Guid? PolicyId { get; set; }
    [Required, Range(0.01, double.MaxValue)] public decimal Amount { get; set; }
    [Required, StringLength(3, MinimumLength = 3)] public string CurrencyCode { get; set; } = "BDT";
    [Required] public PaymentMethod Method { get; set; } = PaymentMethod.BankTransfer;
    public string? Reference { get; set; }
    public DateTime PaymentDate { get; set; } = DateTime.UtcNow;
    public string? Notes { get; set; }
    /// <summary>Stable client-generated idempotency key for this form instance: generated on GET, preserved through retries.</summary>
    public string IdempotencyKey { get; set; } = string.Empty;
    public List<Customer> Customers { get; set; } = new();
    public List<Policy> Policies { get; set; } = new();
}

public class ClaimReportViewModel
{
    [Required] public Guid PolicyId { get; set; }
    [Required] public DateTime IncidentDate { get; set; } = DateTime.UtcNow;
    [Required] public string Description { get; set; } = string.Empty;
    [Required, Range(0.01, double.MaxValue)] public decimal EstimatedAmount { get; set; }
    [Required, StringLength(3, MinimumLength = 3)] public string CurrencyCode { get; set; } = "BDT";
    public List<Policy> Policies { get; set; } = new();
}

public class UserCreateViewModel
{
    [Required, EmailAddress] public string Email { get; set; } = string.Empty;
    [Required] public string FullName { get; set; } = string.Empty;
    [Required] public string Role { get; set; } = RoleNames.Agent;
    [Required, MinLength(8)] public string Password { get; set; } = string.Empty;
    public Guid? TenantId { get; set; }
    public List<Tenant> Tenants { get; set; } = new();
    public List<string> Roles { get; set; } = new();
}
