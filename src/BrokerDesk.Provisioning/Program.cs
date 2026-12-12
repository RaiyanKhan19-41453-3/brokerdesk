using BrokerDesk.Application;
using BrokerDesk.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// One-time production bootstrap CLI. Ships inside the production image; run via:
//   docker run --rm --network <app-network> --entrypoint dotnet \
//     -e ConnectionStrings__DefaultConnection="Host=...;Database=...;Username=...;Password=..." \
//     -e PROVISION_ADMIN_EMAIL=admin@example.com \
//     -e PROVISION_ADMIN_PASSWORD=<secret> \
//     brokerdesk /app/provisioning/BrokerDesk.Provisioning.dll
// No default credentials exist. Refuses to run once a platform administrator exists.

var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
    ?? Environment.GetEnvironmentVariable("ConnectionStrings:DefaultConnection");
var email = Environment.GetEnvironmentVariable("PROVISION_ADMIN_EMAIL");
var password = Environment.GetEnvironmentVariable("PROVISION_ADMIN_PASSWORD");
var fullName = Environment.GetEnvironmentVariable("PROVISION_ADMIN_NAME");

if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("ERROR: ConnectionStrings__DefaultConnection is not set.");
    return 3;
}
if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
{
    Console.Error.WriteLine("ERROR: PROVISION_ADMIN_EMAIL and PROVISION_ADMIN_PASSWORD must be supplied via environment secrets.");
    return 3;
}

var hostBuilder = Host.CreateApplicationBuilder(args);
hostBuilder.Logging.AddConsole().SetMinimumLevel(LogLevel.Warning);
var services = hostBuilder.Services;
services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));
services.AddScoped<ITenantContext>(_ =>
{
    var context = new TenantContext();
    context.Set(null, null, "provisioning-cli", isPlatformAdmin: true);
    return context;
});
services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
{
    options.Password.RequiredLength = 8;
    options.Password.RequireDigit = true;
    options.Password.RequireUppercase = true;
    options.Password.RequireLowercase = true;
    options.Password.RequireNonAlphanumeric = false;
    options.User.RequireUniqueEmail = true;
})
.AddEntityFrameworkStores<AppDbContext>()
.AddDefaultTokenProviders();

using var host = hostBuilder.Build();
await using var scope = host.Services.CreateAsyncScope();
var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();

await db.Database.MigrateAsync();
var result = await ProvisioningService.ProvisionPlatformAdminAsync(db, users, roles, email, password, fullName);
if (!result.Success)
{
    Console.Error.WriteLine($"ERROR: {result.Error}");
    return result.Error?.Contains("already exists") == true ? 2 : 4;
}
Console.WriteLine($"Platform administrator provisioned: {email} (user id {result.UserId}). Rotate the password after first sign-in if it was shared for provisioning.");
return 0;
