using BrokerDesk.Domain;
using Microsoft.EntityFrameworkCore;

namespace BrokerDesk.Application;

public sealed record CustomerUpsert(
    CustomerType Type, string FirstName, string LastName, string? CompanyName, string Email,
    string? Phone, string? Mobile, string? Address, string? City, DateTime? DateOfBirth,
    string? Occupation, string? NationalId, CustomerStatus Status, string? Source,
    Guid? AssignedAgentUserId, string? Notes);

public sealed class CustomerService(IApplicationDbContext db, ITenantContext tenant, ITenantUserDirectory userDirectory)
{

    private async Task EnsureStaffActorAsync(CancellationToken ct) =>
        await FinanceActorGuardCore.EnsureActorWithRolesAsync(userDirectory, tenant,
            RoleNames.Staff.Append(RoleNames.PlatformAdministrator).ToArray(), ct);

    public async Task<List<Customer>> SearchAsync(string? search, CustomerStatus? status, Guid? agentId, CancellationToken ct = default)
    {
        var q = db.Customers.AsQueryable();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            q = q.Where(c => c.Email.ToLower().Contains(s) || c.FirstName.ToLower().Contains(s)
                || c.LastName.ToLower().Contains(s) || (c.CompanyName != null && c.CompanyName.ToLower().Contains(s))
                || (c.Phone != null && c.Phone.Contains(s)));
        }
        if (status.HasValue) q = q.Where(c => c.Status == status);
        if (agentId.HasValue) q = q.Where(c => c.AssignedAgentUserId == agentId);
        return await q.OrderBy(c => c.FirstName).ThenBy(c => c.LastName).ToListAsync(ct);
    }

    public async Task<Customer> GetAsync(Guid id, CancellationToken ct = default) =>
        await Guard.RequireFound(db.Customers.FirstOrDefaultAsync(c => c.Id == id, ct), "Customer");

    public async Task<Customer> CreateAsync(CustomerUpsert input, CancellationToken ct = default)
    {
        Validate(input);
        var tenantId = Guard.RequireTenant(tenant);
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(tenantId, ct);
        await EnsureStaffActorAsync(ct);
        var customer = new Customer
        {
            TenantId = tenantId,
            Type = input.Type, FirstName = input.FirstName.Trim(), LastName = input.LastName.Trim(),
            CompanyName = input.CompanyName, Email = input.Email.Trim().ToLower(),
            Phone = input.Phone, Mobile = input.Mobile, Address = input.Address, City = input.City,
            DateOfBirth = input.DateOfBirth, Occupation = input.Occupation, NationalId = input.NationalId,
            Status = input.Status, Source = input.Source, AssignedAgentUserId = input.AssignedAgentUserId, Notes = input.Notes
        };
        db.Customers.Add(customer);
        db.CustomerActivities.Add(new CustomerActivity { TenantId = customer.TenantId, CustomerId = customer.Id, Type = "Created", Description = "Customer record created.", CreatedByUserId = tenant.UserId });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Customer.Create", nameof(Customer), customer.Id.ToString(), customer.DisplayName, ct);
        return customer;
    }

    public async Task<Customer> UpdateAsync(Guid id, CustomerUpsert input, CancellationToken ct = default)
    {
        Validate(input);
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await EnsureStaffActorAsync(ct);
        var customer = await GetAsync(id, ct);
        await db.Entry(customer).ReloadAsync(ct);
        customer.Type = input.Type; customer.FirstName = input.FirstName.Trim(); customer.LastName = input.LastName.Trim();
        customer.CompanyName = input.CompanyName; customer.Email = input.Email.Trim().ToLower();
        customer.Phone = input.Phone; customer.Mobile = input.Mobile; customer.Address = input.Address; customer.City = input.City;
        customer.DateOfBirth = input.DateOfBirth; customer.Occupation = input.Occupation; customer.NationalId = input.NationalId;
        customer.Status = input.Status; customer.Source = input.Source; customer.AssignedAgentUserId = input.AssignedAgentUserId; customer.Notes = input.Notes;
        customer.UpdatedAtUtc = DateTime.UtcNow;
        db.CustomerActivities.Add(new CustomerActivity { TenantId = customer.TenantId, CustomerId = customer.Id, Type = "Updated", Description = "Customer record updated.", CreatedByUserId = tenant.UserId });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await AuditWriter.WriteAsync(db, tenant, "Customer.Update", nameof(Customer), customer.Id.ToString(), customer.DisplayName, ct);
        return customer;
    }

    public async Task AddNoteAsync(Guid customerId, string body, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(body)) throw new BusinessException("Note text is required.");
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await EnsureStaffActorAsync(ct);
        var customer = await GetAsync(customerId, ct);
        await db.Entry(customer).ReloadAsync(ct);
        db.CustomerNotes.Add(new CustomerNote { TenantId = customer.TenantId, CustomerId = customerId, AuthorUserId = tenant.UserId ?? Guid.Empty, Body = body.Trim() });
        db.CustomerActivities.Add(new CustomerActivity { TenantId = customer.TenantId, CustomerId = customerId, Type = "Note", Description = body.Trim(), CreatedByUserId = tenant.UserId });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task AddActivityAsync(Guid customerId, string type, string description, CancellationToken ct = default)
    {
        using var tx = db.BeginTransaction();
        await db.LockTenantRowAsync(Guard.RequireTenant(tenant), ct);
        await EnsureStaffActorAsync(ct);
        var customer = await GetAsync(customerId, ct);
        await db.Entry(customer).ReloadAsync(ct);
        db.CustomerActivities.Add(new CustomerActivity { TenantId = customer.TenantId, CustomerId = customerId, Type = type, Description = description, CreatedByUserId = tenant.UserId });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<List<CustomerActivity>> GetActivitiesAsync(Guid customerId, CancellationToken ct = default)
    {
        await GetAsync(customerId, ct);
        return await db.CustomerActivities.Where(a => a.CustomerId == customerId).OrderByDescending(a => a.ActivityAtUtc).ToListAsync(ct);
    }

    public static void Validate(CustomerUpsert input)
    {
        if (string.IsNullOrWhiteSpace(input.Email) || !input.Email.Contains('@'))
            throw new BusinessException("A valid customer email address is required.");
        if (input.Type == CustomerType.Individual && string.IsNullOrWhiteSpace(input.FirstName))
            throw new BusinessException("First name is required for an individual customer.");
        if (input.Type == CustomerType.Business && string.IsNullOrWhiteSpace(input.CompanyName))
            throw new BusinessException("Company name is required for a business customer.");
    }
}
