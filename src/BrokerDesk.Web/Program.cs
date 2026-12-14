using System.Threading.RateLimiting;
using BrokerDesk.Application;
using BrokerDesk.Domain;
using BrokerDesk.Infrastructure;
using BrokerDesk.Web.Middleware;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// ---- Data protection keys on a Docker volume in container deployments ----
var keysPath = builder.Configuration["DataProtection:KeysPath"];
if (!string.IsNullOrWhiteSpace(keysPath))
{
    Directory.CreateDirectory(keysPath);
    builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keysPath));
}

// ---- EF Core / PostgreSQL (Sqlite only when tests replace the registration) ----
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
// Production must never fall back to a shipped default secret or demo data:
if (builder.Environment.IsProduction() && string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("ConnectionStrings:DefaultConnection must be provided (secret store / environment) in Production; no default is shipped.");
if (builder.Environment.IsProduction() && builder.Configuration.GetValue<bool>("Seed:DemoData"))
    throw new InvalidOperationException("Seed:DemoData must be false in Production; demo seeding is development-only.");
// PostgreSQL in all deployed environments. Integration tests replace this registration
// with SQLite via WebApplicationFactory (see tests/BrokerDesk.IntegrationTests).
// NOTE (Round-24 production defect): do NOT EnableRetryOnFailure here. EF Core's retrying
// execution strategy refuses user-initiated transactions, and the service layer deliberately
// uses explicit transactions (tenant-row lock -> actor revalidation -> mutation) throughout.
// With retry enabled, the first query inside any such transaction throws
// InvalidOperationException in Production (found by the real-image E2E recovery test; the test
// factories register Npgsql without retry, which masked it). Transient-failure retry would
// require wrapping every unit of work in Database.CreateExecutionStrategy().ExecuteAsync(...)
// -- a deliberate future refactor, not a registration flag.
builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));


// ---- Identity ----
builder.Services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
{
    options.Password.RequiredLength = 8;
    options.Password.RequireDigit = true;
    options.Password.RequireUppercase = true;
    options.Password.RequireLowercase = true;
    options.Password.RequireNonAlphanumeric = false;
    options.User.RequireUniqueEmail = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
    // Email confirmation is required to sign in. Administrator-created staff accounts and the
    // one-time provisioning flow set EmailConfirmed=true at creation (operator-verified channel);
    // self-registered customers remain unconfirmed until they prove email ownership, and are
    // additionally gated by agency activation (IsActive) in AccountController/middleware.
    options.SignIn.RequireConfirmedAccount = true;
})
.AddEntityFrameworkStores<AppDbContext>()
.AddDefaultTokenProviders();

// Revalidate the security stamp on every request so role changes/deactivation
// (which bump the stamp) take effect on the very next request, not up to 30 minutes later.
builder.Services.Configure<SecurityStampValidatorOptions>(options =>
{
    options.ValidationInterval = TimeSpan.Zero;
});

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.LogoutPath = "/Account/Logout";
    options.AccessDeniedPath = "/Account/AccessDenied";
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.SlidingExpiration = true;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    // Secure in Production (or when explicitly required): the auth cookie must never ride plain HTTP.
    if (builder.Environment.IsProduction() || builder.Configuration.GetValue<bool>("Cookies:RequireSecure"))
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
});
// Antiforgery note: SecurePolicy=Always THROWS on non-SSL requests (framework-enforced).
// Round-26 operator exercise demonstrated the trap: enabling ForwardedHeaders with a wrong
// proxy IP made every form 500. SameAsRequest (the default) still yields a Secure cookie when
// the scheme arrives as https — direct TLS or correctly forwarded — and degrades visibly (not
// catastrophically) when forwarding is misconfigured; the runbook's cookie verification step
// catches that. Always is therefore reserved for an explicit operator Cookies:RequireSecure.
// The auth cookie above has no such throw and stays Always in Production.
var forwardedEnabledEarly = builder.Configuration.GetValue<bool>("ForwardedHeaders:Enabled");
builder.Services.Configure<Microsoft.AspNetCore.Antiforgery.AntiforgeryOptions>(o =>
{
    if (builder.Configuration.GetValue<bool>("Cookies:RequireSecure"))
        o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
});

builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, BrokerDesk.Web.Authorization.CurrentDbRolesHandler>();

// ---- Authorization policies ----
builder.Services.AddAuthorization(options =>
{
    // Database-authoritative: evaluated against current Identity roles on every request,
    // never from (potentially stale) cookie claims. See Authorization/PlatformAdminAuthorization.cs.
    // EVERY policy is database-authoritative: roles are reloaded from Identity storage and
    // intersected with these lists (see CurrentDbRolesAuthorization.cs). Role lists themselves
    // are unchanged from the claims-based definitions.
    options.AddPolicy("PlatformAdminOnly", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.PlatformAdministrator)));
    options.AddPolicy("AgencyOwnerOrAdmin", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.PlatformAdministrator, RoleNames.AgencyOwner, RoleNames.AgencyAdministrator)));
    options.AddPolicy("StaffOnly", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.Staff)));
    options.AddPolicy("FinanceAccess", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.PlatformAdministrator, RoleNames.AgencyOwner, RoleNames.AgencyAdministrator, RoleNames.FinanceOfficer)));
    options.AddPolicy("ClaimsAccess", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.PlatformAdministrator, RoleNames.AgencyOwner, RoleNames.AgencyAdministrator, RoleNames.ClaimsOfficer, RoleNames.Agent)));
    options.AddPolicy("SalesAccess", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.PlatformAdministrator, RoleNames.AgencyOwner, RoleNames.AgencyAdministrator, RoleNames.Agent, RoleNames.OperationsOfficer)));
    options.AddPolicy("CustomerOnly", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.Customer)));
    options.AddPolicy("ReportsAccess", p => p.AddRequirements(new BrokerDesk.Web.Authorization.CurrentDbRolesRequirement(RoleNames.PlatformAdministrator, RoleNames.AgencyOwner, RoleNames.AgencyAdministrator, RoleNames.FinanceOfficer)));
});

// ---- Rate limiting for authentication-sensitive endpoints ----
builder.Services.AddRateLimiter(options =>
{
    options.AddFixedWindowLimiter("auth", opt =>
    {
        opt.PermitLimit = builder.Configuration.GetValue<int>("RateLimiting:AuthPermitLimit", 10);
        opt.Window = TimeSpan.FromMinutes(1);
        opt.QueueLimit = 0;
    });
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
});

// ---- Forwarded headers (opt-in: only behind a trusted reverse proxy) ----
var forwardedEnabled = forwardedEnabledEarly;
if (forwardedEnabled)
{
    builder.Services.Configure<ForwardedHeadersOptions>(o =>
    {
        o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedHost | ForwardedHeaders.XForwardedProto;
        o.KnownProxies.Clear();
        o.KnownIPNetworks.Clear();
        foreach (var proxy in builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [])
        {
            if (System.Net.IPAddress.TryParse(proxy, out var ip)) o.KnownProxies.Add(ip);
        }
    });
}

// ---- Application services ----
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddApplicationServices();
builder.Services.AddHttpContextAccessor();
builder.Services.AddControllersWithViews(options =>
{
    options.Filters.Add(new Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute());
});
builder.Services.AddHealthChecks().AddDbContextCheck<AppDbContext>("database").AddCheck<BrokerDesk.Web.Health.DocumentStorageHealthCheck>("documents");

var app = builder.Build();

// ---- Startup: migrate (or create for Sqlite/tests) and optionally seed demo data ----
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        if (db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true)
        {
            var retries = 10;
            while (true)
            {
                try { await db.Database.MigrateAsync(); break; }
                catch (Exception ex) when (retries-- > 0)
                {
                    logger.LogWarning(ex, "Database migration attempt failed; retrying ({Retries} left).", retries);
                    await Task.Delay(TimeSpan.FromSeconds(3));
                }
            }
        }
        else
        {
            await db.Database.EnsureCreatedAsync();
        }

        if (builder.Configuration.GetValue<bool>("Seed:DemoData"))
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
            var passwords = builder.Configuration.GetSection("Seed:DemoPasswords").Get<SeedData.DemoPasswords>() ?? new SeedData.DemoPasswords();
            // Platform-admin context bypasses tenant query filters during seeding.
            var tenantContext = (TenantContext)scope.ServiceProvider.GetRequiredService<ITenantContext>();
            tenantContext.Set(null, null, "seed", isPlatformAdmin: true);
            await SeedData.SeedAsync(db, users, roles, passwords, logger);
            tenantContext.Clear();
        }
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Database initialization failed.");
        if (!app.Environment.IsDevelopment()) throw;
    }
}

// ---- Middleware pipeline ----
if (forwardedEnabled) app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}
if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Testing"))
    app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<TenantContextMiddleware>();
// Correlation scope for structured logs (Round 25 observability): every log line emitted by
// downstream handlers/services carries the ASP.NET request id and tenant id (no PII/secrets).
app.Use(async (context, next) =>
{
    var tenantContext = context.RequestServices.GetService<ITenantContext>();
    using (app.Logger.BeginScope(new Dictionary<string, object>
    {
        ["RequestId"] = context.TraceIdentifier,
        ["TenantId"] = tenantContext?.TenantId?.ToString() ?? "-"
    }))
    {
        await next();
    }
});
app.UseAuthorization();

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'";
    await next();
});

app.MapStaticAssets();
app.MapControllerRoute(name: "default", pattern: "{controller=Home}/{action=Index}/{id?}");
app.MapHealthChecks("/health");
app.Run();
